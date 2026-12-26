#!/usr/bin/env bash
# EpisodeAlert — Safe PostgreSQL Restore Script
# Verifies checksum, decrypts an age-encrypted pg_dump archive into a 0600 temp dir,
# stops api/worker while keeping postgres running, restores transactionally with pg_restore,
# and verifies schema migrations and core table accessibility.

set -euo pipefail
umask 077

COMPOSE_FILE="docker-compose.prod.yml"
ENV_FILE=".env.prod"
BACKUP_FILE=""
IDENTITY_FILE=""
CONFIRM_RESTORE=false
POSTGRES_SERVICE="postgres"
STOP_SERVICES=("api" "worker")

usage() {
  cat <<'EOF'
Usage: restore-postgres.sh --backup <file.dump.age> --identity <age-key-file> --confirm-restore [options]

Required:
  --backup <path>            Path to encrypted .dump.age archive
  --identity <path>          Path to off-VPS age private identity file (remove from VPS after restore)
  --confirm-restore          Explicit confirmation to overwrite the target PostgreSQL database

Options:
  --compose-file <path>      Compose file (default: docker-compose.prod.yml)
  --env-file <path>          Environment file (default: .env.prod)
  --postgres-service <name>  Compose service name for PostgreSQL (default: postgres)
  -h, --help                 Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --backup) BACKUP_FILE="$2"; shift 2 ;;
    --identity) IDENTITY_FILE="$2"; shift 2 ;;
    --confirm-restore) CONFIRM_RESTORE=true; shift ;;
    --compose-file) COMPOSE_FILE="$2"; shift 2 ;;
    --env-file) ENV_FILE="$2"; shift 2 ;;
    --postgres-service) POSTGRES_SERVICE="$2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "ERROR: Unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done

read_env_value() {
  local key="$1"
  local file="$2"
  local line value
  [[ -f "$file" ]] || return 0
  line="$(grep -E "^[[:space:]]*${key}=" "$file" | tail -n 1 || true)"
  [[ -n "$line" ]] || return 0
  value="${line#*=}"
  value="${value%$'\r'}"
  value="${value#\"}"
  value="${value%\"}"
  value="${value#\'}"
  value="${value%\'}"
  printf '%s' "$value"
}

require_cmd() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "ERROR: Required command not found: $1" >&2
    exit 1
  fi
}

if [[ "$CONFIRM_RESTORE" != "true" ]]; then
  echo "ERROR: Refusing destructive restore without explicit --confirm-restore flag." >&2
  usage >&2
  exit 2
fi
if [[ -z "$BACKUP_FILE" || ! -f "$BACKUP_FILE" ]]; then
  echo "ERROR: Backup archive not found: ${BACKUP_FILE:-<unset>}" >&2
  exit 1
fi
if [[ -z "$IDENTITY_FILE" || ! -f "$IDENTITY_FILE" ]]; then
  echo "ERROR: Age identity file not found: ${IDENTITY_FILE:-<unset>}" >&2
  exit 1
fi
if [[ ! -f "$COMPOSE_FILE" ]]; then
  echo "ERROR: Compose file not found: $COMPOSE_FILE" >&2
  exit 1
fi
if [[ ! -f "$ENV_FILE" ]]; then
  echo "ERROR: Environment file not found: $ENV_FILE" >&2
  exit 1
fi

require_cmd docker
require_cmd age
require_cmd sha256sum

POSTGRES_USER="${POSTGRES_USER:-$(read_env_value POSTGRES_USER "$ENV_FILE")}"
POSTGRES_DB="${POSTGRES_DB:-$(read_env_value POSTGRES_DB "$ENV_FILE")}"

if [[ -z "$POSTGRES_USER" || -z "$POSTGRES_DB" ]]; then
  echo "ERROR: POSTGRES_USER and POSTGRES_DB must be set in $ENV_FILE or environment." >&2
  exit 1
fi

CHECKSUM_FILE="${BACKUP_FILE}.sha256"
if [[ ! -f "$CHECKSUM_FILE" ]]; then
  echo "ERROR: Required SHA-256 sidecar checksum file not found: ${CHECKSUM_FILE}" >&2
  exit 1
fi
echo "[restore] Verifying SHA-256 checksum (${CHECKSUM_FILE})..."
(
  cd "$(dirname "$BACKUP_FILE")"
  sha256sum -c "$(basename "$CHECKSUM_FILE")"
)

TMP_DIR="$(mktemp -d)"
DECRYPTED_DUMP="${TMP_DIR}/restore.dump"
cleanup() {
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT INT TERM

echo "[restore] Target compose file:     ${COMPOSE_FILE}"
echo "[restore] Target postgres service: ${POSTGRES_SERVICE}"
echo "[restore] Target database:         ${POSTGRES_DB} (user: ${POSTGRES_USER})"
echo "[restore] Decrypting backup archive into restricted temp directory..."
age -d -i "$IDENTITY_FILE" -o "$DECRYPTED_DUMP" "$BACKUP_FILE"

if [[ ! -s "$DECRYPTED_DUMP" ]]; then
  echo "ERROR: Decrypted dump file is empty; aborting before touching database." >&2
  exit 1
fi

echo "[restore] Stopping application services (${STOP_SERVICES[*]}) while keeping ${POSTGRES_SERVICE} running..."
docker compose -f "$COMPOSE_FILE" --env-file "$ENV_FILE" stop "${STOP_SERVICES[@]}"

echo "[restore] Restoring database transactionally via pg_restore..."
if ! docker compose -f "$COMPOSE_FILE" --env-file "$ENV_FILE" exec -T "$POSTGRES_SERVICE" \
  pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" \
    --clean --if-exists --no-owner --no-privileges --single-transaction --exit-on-error \
  < "$DECRYPTED_DUMP"; then
  cat >&2 <<'EOF'
ERROR: pg_restore failed.
Because --single-transaction was used, PostgreSQL rolled back the failed restore transaction.
Recovery steps:
  1. Inspect PostgreSQL logs: docker compose -f <compose> --env-file <env> logs postgres
  2. Verify the backup archive with infrastructure/scripts/verify-backup.sh
  3. Re-run restore-postgres.sh with a verified archive, or start api/worker if the previous DB state is healthy.
EOF
  exit 1
fi

echo "[restore] Verifying restored schema and record counts..."
docker compose -f "$COMPOSE_FILE" --env-file "$ENV_FILE" exec -T "$POSTGRES_SERVICE" \
  psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 -c "
    SELECT 'migrations' AS entity, COUNT(*) AS row_count FROM __ef_migrations_history
    UNION ALL SELECT 'users', COUNT(*) FROM users
    UNION ALL SELECT 'shows', COUNT(*) FROM shows
    UNION ALL SELECT 'episodes', COUNT(*) FROM episodes
    UNION ALL SELECT 'user_shows', COUNT(*) FROM user_shows
    UNION ALL SELECT 'notification_outbox', COUNT(*) FROM notification_outbox;
  "

echo "[restore] Restore completed cleanly."
echo "[restore] Next steps:"
echo "  1. Remove the temporary age private identity file from the VPS."
echo "  2. Start services: docker compose -f ${COMPOSE_FILE} --env-file ${ENV_FILE} start ${STOP_SERVICES[*]}"
echo "  3. Verify health:  docker compose -f ${COMPOSE_FILE} --env-file ${ENV_FILE} ps"
