#!/usr/bin/env bash
# EpisodeAlert — Isolated PostgreSQL Backup Verification / Restore Drill Script
# Spins up a disposable postgres:17-alpine container (no host ports, tmpfs data),
# verifies checksum, decrypts the age archive, restores it with pg_restore,
# verifies __ef_migrations_history and real EpisodeAlert tables/row counts, and tears down cleanly.

set -euo pipefail
umask 077

BACKUP_FILE=""
IDENTITY_FILE=""
POSTGRES_IMAGE="postgres:17-alpine"
MIN_MIGRATIONS=1
MIN_ROWS_SPECS=()

usage() {
  cat <<'EOF'
Usage: verify-backup.sh --backup <file.dump.age> --identity <age-key-file> [options]

Required:
  --backup <path>            Path to encrypted .dump.age archive
  --identity <path>          Path to age private identity file

Options:
  --postgres-image <image>   Disposable PostgreSQL image (default: postgres:17-alpine)
  --min-migrations <n>       Minimum expected rows in __ef_migrations_history (default: 1)
  --min-rows <table:n>       Assert table has at least n rows (repeatable, e.g. --min-rows shows:1)
  -h, --help                 Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --backup) BACKUP_FILE="$2"; shift 2 ;;
    --identity) IDENTITY_FILE="$2"; shift 2 ;;
    --postgres-image) POSTGRES_IMAGE="$2"; shift 2 ;;
    --min-migrations) MIN_MIGRATIONS="$2"; shift 2 ;;
    --min-rows) MIN_ROWS_SPECS+=("$2"); shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "ERROR: Unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done

require_cmd() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "ERROR: Required command not found: $1" >&2
    exit 1
  fi
}

if [[ -z "$BACKUP_FILE" || ! -f "$BACKUP_FILE" ]]; then
  echo "ERROR: Backup archive not found: ${BACKUP_FILE:-<unset>}" >&2
  exit 1
fi
if [[ -z "$IDENTITY_FILE" || ! -f "$IDENTITY_FILE" ]]; then
  echo "ERROR: Age identity file not found: ${IDENTITY_FILE:-<unset>}" >&2
  exit 1
fi
if [[ ! "$MIN_MIGRATIONS" =~ ^[0-9]+$ ]]; then
  echo "ERROR: --min-migrations must be a non-negative integer." >&2
  exit 1
fi

require_cmd docker
require_cmd age
require_cmd sha256sum

CHECKSUM_FILE="${BACKUP_FILE}.sha256"
if [[ ! -f "$CHECKSUM_FILE" ]]; then
  echo "ERROR: Required SHA-256 sidecar checksum file not found: ${CHECKSUM_FILE}" >&2
  exit 1
fi
echo "[verify] Verifying SHA-256 checksum (${CHECKSUM_FILE})..."
(
  cd "$(dirname "$BACKUP_FILE")"
  sha256sum -c "$(basename "$CHECKSUM_FILE")"
)

TMP_DIR="$(mktemp -d)"
DECRYPTED_DUMP="${TMP_DIR}/verify.dump"
CONTAINER_NAME="episodealert-backup-verify-$$"

cleanup() {
  docker rm -f "$CONTAINER_NAME" >/dev/null 2>&1 || true
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT INT TERM

echo "[verify] Decrypting backup archive..."
age -d -i "$IDENTITY_FILE" -o "$DECRYPTED_DUMP" "$BACKUP_FILE"
if [[ ! -s "$DECRYPTED_DUMP" ]]; then
  echo "ERROR: Decrypted dump file is empty." >&2
  exit 1
fi

echo "[verify] Starting disposable PostgreSQL container (${POSTGRES_IMAGE})..."
docker run -d --name "$CONTAINER_NAME" \
  --security-opt no-new-privileges:true \
  --tmpfs /var/lib/postgresql/data:rw,noexec,nosuid \
  -e POSTGRES_USER=verify_user \
  -e POSTGRES_PASSWORD=verify_ephemeral_pass \
  -e POSTGRES_DB=episodealert_verify \
  "$POSTGRES_IMAGE" >/dev/null

ready=false
for _ in $(seq 1 30); do
  if docker exec "$CONTAINER_NAME" pg_isready -U verify_user -d episodealert_verify >/dev/null 2>&1; then
    ready=true
    break
  fi
  sleep 1
done
if [[ "$ready" != "true" ]]; then
  echo "ERROR: Disposable PostgreSQL container did not become ready in time." >&2
  exit 1
fi

echo "[verify] Restoring decrypted archive via pg_restore..."
docker exec -i "$CONTAINER_NAME" \
  pg_restore -U verify_user -d episodealert_verify \
    --clean --if-exists --no-owner --no-privileges --single-transaction --exit-on-error \
  < "$DECRYPTED_DUMP"

echo "[verify] Checking __ef_migrations_history and core schema tables..."
MIGRATION_COUNT="$(docker exec "$CONTAINER_NAME" \
  psql -U verify_user -d episodealert_verify -tAc "SELECT COUNT(*) FROM __ef_migrations_history;")"
echo "[verify] Applied EF Core migrations: ${MIGRATION_COUNT}"
if [[ "$MIGRATION_COUNT" -lt "$MIN_MIGRATIONS" ]]; then
  echo "ERROR: Expected at least ${MIN_MIGRATIONS} migrations, found ${MIGRATION_COUNT}." >&2
  exit 1
fi

CORE_TABLES=(
  users
  shows
  seasons
  episodes
  episode_releases
  user_shows
  user_calendar_feeds
  notification_outbox
  scheduled_notifications
  data_protection_keys
  app_secrets
)

for tbl in "${CORE_TABLES[@]}"; do
  cnt="$(docker exec "$CONTAINER_NAME" \
    psql -U verify_user -d episodealert_verify -tAc "SELECT COUNT(*) FROM \"${tbl}\";")"
  echo "[verify] Table ${tbl}: ${cnt} row(s)"
done

for spec in "${MIN_ROWS_SPECS[@]}"; do
  tbl="${spec%%:*}"
  min_cnt="${spec##*:}"
  if [[ ! "$tbl" =~ ^[a-z_][a-z0-9_]*$ || ! "$min_cnt" =~ ^[0-9]+$ ]]; then
    echo "ERROR: Invalid --min-rows spec '${spec}' (expected table:count)." >&2
    exit 2
  fi
  actual_cnt="$(docker exec "$CONTAINER_NAME" \
    psql -U verify_user -d episodealert_verify -tAc "SELECT COUNT(*) FROM \"${tbl}\";")"
  if [[ "$actual_cnt" -lt "$min_cnt" ]]; then
    echo "ERROR: Table '${tbl}' has ${actual_cnt} row(s), expected at least ${min_cnt}." >&2
    exit 1
  fi
  echo "[verify] Assertion passed: ${tbl} (${actual_cnt} >= ${min_cnt})"
done

echo "[verify] Backup verification drill PASSED."
