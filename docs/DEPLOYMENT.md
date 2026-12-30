# EpisodeAlert — Deployment & Local Development

## Quick start (Docker)

```bash
cp .env.example .env        # optional: add TMDB token, VAPID keys, SMTP
docker compose up --build
```

| Service | URL |
|---|---|
| Web (nginx + SPA, proxies `/api`) | http://localhost:8080 |
| API (direct) | http://localhost:5080 — Swagger at `/swagger` |
| Worker (Hangfire dashboard, dev only) | http://localhost:5090/hangfire |
| PostgreSQL | localhost:5432 (`episodealert` / see `.env`) |

The API applies EF Core migrations on startup (`Database__MigrateOnStartup=true`). Development seed data is enabled in Compose by default (`Seed__DevData=true`) and marked "Demo data" in the UI; set it to `false` to use only real provider data.

Without a TMDB token the app still works: TVmaze (TV) and AniList (anime) need no credentials. TMDB-backed features (popular/trending TV, posters for TMDB-only titles, regional streaming availability) report `not_configured`.

## Environment variables

| Variable | Required | Description |
|---|---|---|
| `POSTGRES_USER` / `POSTGRES_PASSWORD` / `POSTGRES_DB` | yes | Database credentials used by Compose |
| `ConnectionStrings__Default` | yes (non-Compose) | Npgsql connection string |
| `Jwt__SigningKey` | yes | ≥ 32 random bytes (base64 or text) |
| `Jwt__Issuer`, `Jwt__Audience` | no | defaults `episodealert` |
| `TMDB__ApiReadAccessToken` | no | TMDB v4 read token |
| `WebPush__PublicKey`, `WebPush__PrivateKey`, `WebPush__Subject` | no | VAPID keys (auto-generated, encrypted with DataProtection and stored in DB if unset) |
| `DataProtection__CertificatePath`, `DataProtection__CertificateBase64`, `DataProtection__CertificatePassword` | prod* | X.509 PFX/PKCS#12 certificate used via `.ProtectKeysWithCertificate(...)` to encrypt the DataProtection master key ring (`data_protection_keys.xml`) at rest. Optional in local development (keys remain unencrypted in PostgreSQL when unset); **required in production** if VAPID keys are stored in PostgreSQL rather than injected via `WebPush__*` secrets |
| `DataProtection__FallbackCertificatePath`, `DataProtection__FallbackCertificateBase64`, `DataProtection__FallbackCertificatePassword` | no | Optional previous X.509 PFX certificate(s) registered via `.UnprotectKeysWithAnyCertificate(...)` for zero-downtime certificate rotation (also supports indexed `DataProtection__DecryptionCertificates__0__Path` / `Base64` / `Password`) |
| `ReverseProxy__Enabled`, `ReverseProxy__ForwardLimit`, `ReverseProxy__KnownProxies`, `ReverseProxy__KnownNetworks` | no | Forwarded-header trust settings (default `Enabled=false` locally; enabled in Docker Compose for private bridge networks) |
| `Hangfire__DashboardEnabled`, `Hangfire__DashboardToken`, `Hangfire__AllowPrivateNetworks` | no | Hangfire Dashboard exposure & authorization (bound to `127.0.0.1:5090` in Compose; disabled in Production unless `DashboardEnabled=true` and `DashboardToken` are configured) |
| `Smtp__Host`, `Smtp__Port`, `Smtp__User`, `Smtp__Password`, `Smtp__From`, `Smtp__EnableSsl` | no | Password-reset emails. Without SMTP the reset link is logged (Development only) |
| `App__PublicUrl` | no | Public web URL used in emails and notification links |
| `Cors__AllowedOrigins` | no | Comma separated; only needed when web and API are on different origins |
| `Seed__DevData` | no | `true` to load demo data (refused in Production) |
| `Providers__Mode` | no | `Live` (default) or `Fixtures` (tests only, refused in Production) |
| `Jobs__*Cron` | no | Override job schedules |

## Local development without Docker for apps

```bash
docker compose up -d postgres
# backend
dotnet run --project backend/src/EpisodeAlert.API      # http://localhost:5080
dotnet run --project backend/src/EpisodeAlert.Worker   # http://localhost:5090
# frontend
pnpm install
pnpm --filter @episodealert/web dev                     # http://localhost:5173 (proxies /api → 5080)
```

## Migrations

See [DATABASE.md](DATABASE.md#migrations). In production, prefer running migrations as a release step (`dotnet EpisodeAlert.API.dll migrate`) and set `Database__MigrateOnStartup=false`.

## Production checklist

* Serve over HTTPS (secure cookies require it). Put the web container (or any reverse proxy) in front so the SPA and `/api` share an origin.
* Set strong `Jwt__SigningKey`, database password and explicit VAPID keys (or configure DataProtection certificate encryption below).
* `ASPNETCORE_ENVIRONMENT=Production` disables Swagger UI, the Hangfire dashboard, dev seed data and fixture providers.
* Configure SMTP for password resets.
* Back up the PostgreSQL volume.
* Scale: run one API replica per CPU core budget; Worker can scale horizontally (Hangfire distributed locks + `SKIP LOCKED` outbox).

## DataProtection Key Ring Encryption & Certificate Rotation

Both `EpisodeAlert.API` and `EpisodeAlert.Worker` share the ASP.NET Core DataProtection key ring persisted in PostgreSQL (`data_protection_keys`, application discriminator `EpisodeAlert`), which encrypts auto-generated VAPID private keys stored in `app_secrets`.

* **Local Development:** `DATAPROTECTION_CERTIFICATE_*` variables are optional so `docker compose up` works out of the box. When unset, `data_protection_keys.xml` is persisted without an XML key encryptor.
* **Production Requirement:** If you store VAPID keys in PostgreSQL (rather than injecting `WebPush__PublicKey` and `WebPush__PrivateKey` via runtime secrets), you **must** configure an X.509 PFX/PKCS#12 certificate via `DataProtection__CertificatePath` (mounted read-only volume, e.g. `/certs/dp.pfx`) or `DataProtection__CertificateBase64` plus `DataProtection__CertificatePassword` on **both** `api` and `worker`.
* **Persistence & Fail-Fast Behavior:** Keep the certificate in durable secret storage (volume/Kubernetes Secret/Vault) so existing `data_protection_keys` remain decryptable across container recreations. If a configured certificate path is missing or the password is invalid, the service fails fast at startup with an `InvalidOperationException` rather than silently falling back to unencrypted keys.
* **Zero-Downtime Certificate Rotation Procedure:**
  1. Generate a new PFX certificate (`cert-v2.pfx`).
  2. Set `DataProtection__CertificatePath` / `CertificateBase64` + `CertificatePassword` to `cert-v2`, and move the previous certificate (`cert-v1`) into `DataProtection__FallbackCertificatePath` / `FallbackCertificateBase64` + `FallbackCertificatePassword` (or `DataProtection__DecryptionCertificates__0__*`).
  3. Rolling-restart `api` and `worker`. New DataProtection keys are encrypted with `cert-v2` while `UnprotectKeysWithAnyCertificate` continues decrypting existing `cert-v1`-protected keys seamlessly.
  4. Once all active keys in `data_protection_keys` have rotated to `cert-v2` (or `app_secrets` has been re-encrypted), remove the `FallbackCertificate*` variables.

## Notification Delivery Guarantees

* **In-App Notifications (`InApp`):** **Effectively-once** within PostgreSQL, enforced by the unique index `ix_notification_history_outbox_id_channel_device_id` (`NULLS NOT DISTINCT`).
* **Web Push Notifications (`WebPush`):** **At-least-once delivery** with per-device immediate persistence and best-effort deduplication:
  * Each device's outcome is persisted to `notification_history` immediately after that device is processed, preventing cross-device duplicates if a worker crashes mid-batch.
  * Concurrent delivery is guarded by 5-minute `FOR UPDATE SKIP LOCKED` leases on both `scheduled_notifications` and `notification_outbox`.
  * Every Web Push request includes an RFC 8030 `Topic` header (`ep-{episodeId}`) so push services collapse queued duplicates while a device is offline.
  * **Irreducible Duplicate Window:** Because external push providers (FCM, Mozilla Autopush, APNs, WNS) do not support distributed two-phase commit with PostgreSQL, if a worker crashes *after* the push provider accepts the HTTP request and *before* `NotificationHistory` is committed to PostgreSQL, the outbox lease will expire after 5 minutes and retry delivery, which may deliver a duplicate push to an online device.

## Production Deployment (Single VPS + Docker Compose + Caddy)

Production uses `docker-compose.prod.yml`, `infrastructure/caddy/Caddyfile`, and `.env.prod` (copied from `.env.prod.example`, `chmod 600`).

### First-time VPS setup

1. Install Docker Engine + Compose plugin, `age`, and AWS CLI v2 on the VPS.
2. Generate an `age` keypair **off the VPS** (e.g., on an operator workstation) and store the private key in a password manager/vault. Put **only** the public key (`age1...`) in `.env.prod` (`BACKUP_AGE_RECIPIENT`).
3. Create `/srv/episodealert/certs` with the DataProtection X.509 PFX (`dp.pfx`, readable by UID `1654`), and create `/var/backups/episodealert` (`chmod 700`).
4. Configure AWS CLI v2 credentials for backup uploads:
   * Because `episodealert-backup.service` sets `ProtectHome=true`, default user credentials under `~/.aws/credentials` (including `/root/.aws/credentials`) are intentionally inaccessible to the service.
   * Prefer an IAM instance role attached to the VPS, or uncomment `Environment=AWS_SHARED_CREDENTIALS_FILE=/etc/episodealert/aws-backup-credentials` (`chmod 600`, scoped to write-only `s3:PutObject` on the backup bucket). Manage remote retention via bucket lifecycle rules.
5. Install the daily backup timer and run an immediate smoke test:
   ```bash
   sudo cp infrastructure/systemd/episodealert-backup.service /etc/systemd/system/
   sudo cp infrastructure/systemd/episodealert-backup.timer /etc/systemd/system/
   sudo systemctl daemon-reload
   sudo systemctl enable --now episodealert-backup.timer
   sudo systemctl start episodealert-backup.service
   sudo journalctl -u episodealert-backup.service -n 30 --no-pager
   ```

### Release image publishing (GHCR)

Automated public container image publishing via `.github/workflows/release-images.yml` is **disabled by default** behind both a manual `workflow_dispatch` trigger and the repository variable gate `ENABLE_PUBLIC_GHCR_RELEASE=true` (plus explicit `confirm_release=PUBLISH_APPROVED` input). It remains disabled until an independent Hangfire LGPLv3 compliance review is signed off and distinct public package names are approved.

Ordinary pushes and pull requests validate all three Dockerfiles (`api`, `worker`, `web`) with `push: false` in `.github/workflows/ci.yml` and never publish release images.

* **Self-hosted / local builds:** Build images directly from source with `docker compose build` (or point `GHCR_REGISTRY` / `GHCR_NAMESPACE` / `IMAGE_TAG` in `.env.prod` to your own private registry and tag).
* **Planned tagging strategy (once publishing is enabled):** Every release publishes the exact SemVer tag (e.g. `v0.2.0`) and a commit-traceability short SHA tag (e.g. `sha-<short>`), with floating `:latest` disabled (`latest=false`). The OCI image digest (`@sha256:...`) is the immutable content identifier.
* **Selecting `IMAGE_TAG`:** Set `IMAGE_TAG=v0.2.0` (or your chosen immutable tag) in `.env.prod`. Never use `:latest`.

### Release deployment procedure

1. **Pre-deployment checks:** Confirm CI is green on the target release tag, review EF Core migrations for backward compatibility, and verify disk space (`df -h`).
2. **Pre-release backup:**
   ```bash
   ./infrastructure/scripts/backup-postgres.sh --compose-file docker-compose.prod.yml --env-file .env.prod
   ```
3. **Pull versioned release images** (update `IMAGE_TAG` in `.env.prod`; never use `:latest`):
   ```bash
   docker compose -f docker-compose.prod.yml --env-file .env.prod pull
   ```
4. **Run database migrations explicitly** (`Database__MigrateOnStartup` is `false` in production):
   ```bash
   docker compose -f docker-compose.prod.yml --env-file .env.prod --profile migrate run --rm migrate
   ```
   Abort immediately if migrations fail.
5. **Update running services:**
   ```bash
   docker compose -f docker-compose.prod.yml --env-file .env.prod up -d
   ```
6. **Verify health & smoke tests:**
   - Confirm `api`, `worker`, `web`, `caddy`, and `postgres` report `healthy` in `docker compose -f docker-compose.prod.yml --env-file .env.prod ps`.
   - Confirm `https://<APP_DOMAIN>/` loads the SPA, `/health/ready` and `/hangfire` return `404` externally, and login/refresh cookies work over HTTPS.

### Rollback procedure

* **Backward-compatible / additive migration:** Set `IMAGE_TAG` back to the previous release tag in `.env.prod`, pull, and run `docker compose -f docker-compose.prod.yml --env-file .env.prod up -d`.
* **Breaking schema change:** Reverting container tags does **not** automatically undo EF Core migrations. Restore the Step 2 pre-release backup with `restore-postgres.sh`, then start the previous release image tags.

## Encrypted PostgreSQL Backups, Restore & Verification Drills

* **Daily backup (`infrastructure/scripts/backup-postgres.sh`):** Streams `pg_dump --format=custom --compress=6` directly into `age -r "$BACKUP_AGE_RECIPIENT"` (zero plaintext dump on disk), atomically writes both `.dump.age` and `.sha256` via temporary files, uploads both files via AWS CLI v2 (`--endpoint-url` supported for Cloudflare R2, Backblaze B2, and MinIO), and prunes **only** expired local staging files (`BACKUP_LOCAL_RETENTION_DAYS`). Off-site backups are never deleted by the VPS; enforce remote retention (e.g., 7 daily / 4 weekly / 3 monthly) via bucket lifecycle rules.
* **Integrity & encryption guarantees:**
  * The `.sha256` sidecar is **mandatory** for both `restore-postgres.sh` and `verify-backup.sh` (missing or mismatched sidecars fail closed before decryption or any database operation) and provides fast pre-decryption detection of accidental bit-rot or truncated transfers without requiring the private key.
  * `age` (X25519 + ChaCha20-Poly1305 AEAD) provides confidentiality and cryptographically rejects any ciphertext modification during `age -d`.
  * Because a compromised host with write access could theoretically upload a replacement archive + checksum, pair write-only credentials with bucket-side Object Lock / immutable retention (WORM) to prevent malicious overwrite or deletion of historical backups.
* **Restore (`infrastructure/scripts/restore-postgres.sh`):**
  ```bash
  # Temporarily copy the off-VPS age private key to a chmod-600 path, run restore, then shred/remove the key.
  ./infrastructure/scripts/restore-postgres.sh \
    --backup /var/backups/episodealert/episodealert_YYYYMMDDTHHMMSSZ.dump.age \
    --identity /tmp/episodealert-age.key \
    --confirm-restore
  ```
  The script verifies the `.sha256` checksum, decrypts the archive before stopping services, stops `api` and `worker` while keeping `postgres` running, restores transactionally with `pg_restore --clean --if-exists --no-owner --no-privileges --single-transaction --exit-on-error`, and prints `__ef_migrations_history` and core table row counts.
  * **Post-restore procedure:**
    1. Review the printed `__ef_migrations_history` and core table counts to confirm expected data was restored.
    2. Securely remove the temporary `age` private identity file from the VPS (`shred -u /tmp/episodealert-age.key` or `rm -f /tmp/episodealert-age.key`).
    3. Restart application services: `docker compose -f docker-compose.prod.yml --env-file .env.prod start api worker`.
    4. Verify all services report `healthy`: `docker compose -f docker-compose.prod.yml --env-file .env.prod ps`.
  * **If restoration fails:** Because `--single-transaction` is used, PostgreSQL automatically rolls back the failed restore transaction, leaving the prior database state intact while `api` and `worker` remain stopped. Inspect `docker compose -f docker-compose.prod.yml --env-file .env.prod logs postgres`, validate the archive with `verify-backup.sh`, and either retry with a verified archive or restart `api`/`worker` if the prior database state is healthy.
* **Monthly restore drill (`infrastructure/scripts/verify-backup.sh`):**
  ```bash
  ./infrastructure/scripts/verify-backup.sh \
    --backup /var/backups/episodealert/episodealert_YYYYMMDDTHHMMSSZ.dump.age \
    --identity /tmp/episodealert-age.key \
    --min-migrations 5 \
    --min-rows shows:1
  ```
  Restores the encrypted archive into an isolated ephemeral `postgres:17-alpine` container (`tmpfs` data, no host ports), verifies `__ef_migrations_history` and core tables (`users`, `shows`, `seasons`, `episodes`, `episode_releases`, `user_shows`, `user_calendar_feeds`, `notification_outbox`, `scheduled_notifications`, `data_protection_keys`, `app_secrets`), and tears down the container cleanly.

## Monitoring

Structured logs (Serilog) are written to stdout with `X-Correlation-Id` propagation, and `EpisodeAlertMetrics` emits bounded-cardinality `System.Diagnostics.Metrics` counters and histograms. Health endpoints (`/health/live`, `/health/ready`) are internal-only in `docker-compose.prod.yml` (blocked externally by Caddy). See `infrastructure/monitoring/README.md` for log-shipping notes.

## Notification Email SMTP Configuration & Operational Runbook

### Configuration overlay

Notification emails resolve `Notifications:Email:Smtp:*` as a strict per-key overlay over legacy `Smtp:*` (explicitly configured dedicated values override legacy keys; invalid dedicated values never silently fall back). Password-reset emails continue to read only legacy `Smtp:*`.

Key settings:
* `Notifications__Email__Enabled` (default `true`; user opt-in remains disabled by default)
* `Notifications__Email__RequireVerifiedEmail` (default `true` in Production, `false` outside Production)
* `Notifications__Email__UnsubscribeTokenLifetimeDays` (default `30`, clamped `7..90`)
* `Notifications__Email__EmailVerificationTokenLifetimeHours` (default `24`, clamped `1..72`)
* `Notifications__Email__MaxUnavailableDeferralHours` (default `24`, clamped `1..72`)
* `Notifications__Email__Smtp__Host`, `Port`, `User`, `Password`, `From`, `EnableSsl`, `UseAuthentication`, `SecurityMode` (`Auto`, `StartTls`, `SslOnConnect`, `None`). In Production, authenticated SMTP with `SecurityMode=None` is rejected structurally.

**Docker Compose prerequisite:** When enabling real notification email delivery in Docker Compose, both `api` (verification emails and readiness) and `worker` (outbox delivery) must receive the `Smtp__*` / `Notifications__Email__*` environment variables.

### Local development with SMTP capture (no external credentials)

Run a local SMTP capture tool such as Mailpit (e.g., SMTP on `127.0.0.1:1025`, UI on `127.0.0.1:8025`) and configure `Notifications__Email__Smtp__Host=localhost`, `Notifications__Email__Smtp__Port=1025`, `Notifications__Email__Smtp__SecurityMode=None`, `Notifications__Email__Smtp__UseAuthentication=false`, and `Notifications__Email__Smtp__From=EpisodeAlert <no-reply@episodealert.local>`.

### Operator recovery CLI (run inside API container or host with DB access)

These commands expose only aggregate diagnostics (zero PII, email addresses, hostnames, credentials, or tokens) and never delete original terminal history rows:

```bash
# 1. Inspect config readiness, live breaker state, and email outbox counts
dotnet EpisodeAlert.API.dll email-diagnostics

# 2. After fixing SMTP configuration/credentials, reset the shared circuit breaker
dotnet EpisodeAlert.API.dll email-breaker-reset --reason smtp_config_fixed

# 3. Preview non-destructive requeue of operational/transient failures (skips delivered, permanent bounces, and poison payloads)
dotnet EpisodeAlert.API.dll email-requeue-failed --since-hours 24 --max-rows 100 --dry-run

# 4. Execute idempotent requeue (creates new outbox rows with idempotency key requeue:{oldId})
dotnet EpisodeAlert.API.dll email-requeue-failed --since-hours 24 --max-rows 100
```

