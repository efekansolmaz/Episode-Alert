#!/usr/bin/env bash
# EpisodeAlert — Encrypted Streaming PostgreSQL Backup Script
# Streams pg_dump (custom format) directly into age public-key encryption (no plaintext on disk),
# writes atomically with SHA-256 checksum, optionally uploads to S3-compatible storage (AWS CLI v2),
# and prunes expired LOCAL staging files only (never deletes off-site backups).

set -euo pipefail
umask 077

COMPOSE_FILE="docker-compose.prod.yml"
ENV_FILE=".env.prod"
OUTPUT_DIR=""
LOCAL_ONLY=false
POSTGRES_SERVICE="postgres"

usage() {
  cat <<'EOF'
Usage: backup-postgres.sh [options]

Options:
  --compose-file <path>      Compose file (default: docker-compose.prod.yml)
  --env-file <path>          Environment file (default: .env.prod)
  --output-dir <dir>         Local backup staging directory (default: BACKUP_LOCAL_DIR or /var/backups/episodealert)
  --postgres-service <name>  Compose service name for PostgreSQL (default: postgres)
  --local-only               Skip off-site S3 upload (keep encrypted backup locally)
  -h, --help                 Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --compose-file) COMPOSE_FILE="$2"; shift 2 ;;
    --env-file) ENV_FILE="$2"; shift 2 ;;
    --output-dir) OUTPUT_DIR="$2"; shift 2 ;;
    --postgres-service) POSTGRES_SERVICE="$2"; shift 2 ;;
    --local-only) LOCAL_ONLY=true; shift ;;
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

if [[ ! -f "$COMPOSE_FILE" ]]; then
  echo "ERROR: Compose file not found: $COMPOSE_FILE" >&2
  exit 1
fi
if [[ ! -f "$ENV_FILE" ]]; then
  echo "ERROR: Environment file not found: $ENV_FILE" >&2
  exit 1
fi

POSTGRES_USER="${POSTGRES_USER:-$(read_env_value POSTGRES_USER "$ENV_FILE")}"
POSTGRES_DB="${POSTGRES_DB:-$(read_env_value POSTGRES_DB "$ENV_FILE")}"
BACKUP_AGE_RECIPIENT="${BACKUP_AGE_RECIPIENT:-$(read_env_value BACKUP_AGE_RECIPIENT "$ENV_FILE")}"
BACKUP_LOCAL_DIR="${BACKUP_LOCAL_DIR:-$(read_env_value BACKUP_LOCAL_DIR "$ENV_FILE")}"
BACKUP_LOCAL_RETENTION_DAYS="${BACKUP_LOCAL_RETENTION_DAYS:-$(read_env_value BACKUP_LOCAL_RETENTION_DAYS "$ENV_FILE")}"
BACKUP_S3_BUCKET="${BACKUP_S3_BUCKET:-$(read_env_value BACKUP_S3_BUCKET "$ENV_FILE")}"
BACKUP_S3_PREFIX="${BACKUP_S3_PREFIX:-$(read_env_value BACKUP_S3_PREFIX "$ENV_FILE")}"
BACKUP_S3_ENDPOINT="${BACKUP_S3_ENDPOINT:-$(read_env_value BACKUP_S3_ENDPOINT "$ENV_FILE")}"

OUTPUT_DIR="${OUTPUT_DIR:-${BACKUP_LOCAL_DIR:-/var/backups/episodealert}}"
BACKUP_LOCAL_RETENTION_DAYS="${BACKUP_LOCAL_RETENTION_DAYS:-7}"
BACKUP_S3_PREFIX="${BACKUP_S3_PREFIX:-postgres}"

if [[ -z "$POSTGRES_USER" || -z "$POSTGRES_DB" ]]; then
  echo "ERROR: POSTGRES_USER and POSTGRES_DB must be set in $ENV_FILE or environment." >&2
  exit 1
fi
if [[ -z "$BACKUP_AGE_RECIPIENT" ]]; then
  echo "ERROR: BACKUP_AGE_RECIPIENT (age public key) must be set." >&2
  exit 1
fi
if [[ ! "$BACKUP_LOCAL_RETENTION_DAYS" =~ ^[0-9]+$ ]]; then
  echo "ERROR: BACKUP_LOCAL_RETENTION_DAYS must be a non-negative integer." >&2
  exit 1
fi

require_cmd docker
require_cmd age
require_cmd sha256sum
if [[ "$LOCAL_ONLY" == "false" ]]; then
  require_cmd aws
  if [[ -z "$BACKUP_S3_BUCKET" ]]; then
    echo "ERROR: BACKUP_S3_BUCKET must be set unless --local-only is used." >&2
    exit 1
  fi
fi

mkdir -p "$OUTPUT_DIR"
chmod 700 "$OUTPUT_DIR"

TIMESTAMP="$(date -u +%Y%m%dT%H%M%SZ)"
BASENAME="episodealert_${TIMESTAMP}.dump.age"
FINAL_FILE="${OUTPUT_DIR}/${BASENAME}"
CHECKSUM_FILE="${FINAL_FILE}.sha256"
TMP_FILE="${OUTPUT_DIR}/.${BASENAME}.tmp.$$"
CHECKSUM_TMP="${OUTPUT_DIR}/.${BASENAME}.sha256.tmp.$$"

cleanup() {
  rm -f "$TMP_FILE" "$CHECKSUM_TMP"
}
trap cleanup EXIT INT TERM

echo "[backup] Starting encrypted PostgreSQL backup (db=${POSTGRES_DB}, service=${POSTGRES_SERVICE})..."
docker compose -f "$COMPOSE_FILE" --env-file "$ENV_FILE" exec -T "$POSTGRES_SERVICE" \
  pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" --format=custom --compress=6 \
  | age -r "$BACKUP_AGE_RECIPIENT" -o "$TMP_FILE"

if [[ ! -s "$TMP_FILE" ]]; then
  echo "ERROR: Encrypted backup file is empty; aborting." >&2
  exit 1
fi

chmod 600 "$TMP_FILE"
mv "$TMP_FILE" "$FINAL_FILE"

(
  cd "$OUTPUT_DIR"
  sha256sum "$BASENAME" > "$CHECKSUM_TMP"
  chmod 600 "$CHECKSUM_TMP"
  mv "$CHECKSUM_TMP" "$CHECKSUM_FILE"
)

echo "[backup] Created encrypted archive: ${FINAL_FILE}"
echo "[backup] Created checksum file:     ${CHECKSUM_FILE}"

if [[ "$LOCAL_ONLY" == "false" ]]; then
  S3_KEY_PREFIX="${BACKUP_S3_PREFIX#/}"
  S3_KEY_PREFIX="${S3_KEY_PREFIX%/}"
  S3_DEST="s3://${BACKUP_S3_BUCKET}/${S3_KEY_PREFIX}"

  AWS_ARGS=()
  if [[ -n "$BACKUP_S3_ENDPOINT" ]]; then
    AWS_ARGS+=(--endpoint-url "$BACKUP_S3_ENDPOINT")
  fi

  echo "[backup] Uploading archive and checksum to ${S3_DEST}/ ..."
  aws "${AWS_ARGS[@]}" s3 cp "$FINAL_FILE" "${S3_DEST}/${BASENAME}" --only-show-errors
  aws "${AWS_ARGS[@]}" s3 cp "$CHECKSUM_FILE" "${S3_DEST}/${BASENAME}.sha256" --only-show-errors
  echo "[backup] Off-site upload complete (remote retention is enforced by bucket lifecycle policy)."
fi

# Prune ONLY expired local staging backups; never delete off-site backups.
if [[ "$BACKUP_LOCAL_RETENTION_DAYS" -gt 0 ]]; then
  find "$OUTPUT_DIR" -maxdepth 1 -type f \
    \( -name 'episodealert_*.dump.age' -o -name 'episodealert_*.dump.age.sha256' \) \
    -mtime "+${BACKUP_LOCAL_RETENTION_DAYS}" -delete
  echo "[backup] Local staging retention applied (>${BACKUP_LOCAL_RETENTION_DAYS} days pruned locally)."
fi

echo "[backup] Backup completed successfully."
