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

### API / Worker Configuration Parity

Both `docker-compose.yml` and `docker-compose.prod.yml` define a single shared `x-email-env` YAML anchor (`&shared-email-env`) merged into both `api` and `worker`. This ensures `api` (verification emails, test sends, readiness diagnostics) and `worker` (outbox delivery, unsubscribe/CTA link generation via `App__PublicUrl`) receive identical effective settings with no configuration drift.

Notification emails resolve `Notifications:Email:Smtp:*` as a strict per-key overlay over legacy `Smtp:*` (explicitly configured dedicated values override legacy keys; invalid or whitespace-only dedicated values never silently fall back). Unset optional Compose `${VAR:-}` empty strings are treated as unset. Password-reset emails continue to read only legacy `Smtp:*`.

### Environment Variable Reference

| Env Variable | App Setting | Default (dev / prod) | Notes |
|---|---|---|---|
| `NOTIFICATIONS_EMAIL_ENABLED` | `Notifications__Email__Enabled` | `true` / `true` | User opt-in remains disabled by default |
| `NOTIFICATIONS_EMAIL_REQUIRE_VERIFIED_EMAIL` | `Notifications__Email__RequireVerifiedEmail` | unset (`false`) / `true` | Rejects unverified email opt-in when `true` |
| `NOTIFICATIONS_EMAIL_REQUIRE_CONFIGURED_IN_PRODUCTION` | `Notifications__Email__RequireConfiguredInProduction` | `false` / `false` | When `true`, Production fails fast if SMTP is `NotConfigured` |
| `NOTIFICATIONS_EMAIL_MAX_UNAVAILABLE_DEFERRAL_HOURS` | `Notifications__Email__MaxUnavailableDeferralHours` | `24` | Clamped `1..72` |
| `NOTIFICATIONS_EMAIL_VERIFICATION_TOKEN_LIFETIME_HOURS` | `Notifications__Email__EmailVerificationTokenLifetimeHours` | `24` | Clamped `1..72` |
| `NOTIFICATIONS_EMAIL_UNSUBSCRIBE_TOKEN_LIFETIME_DAYS` | `Notifications__Email__UnsubscribeTokenLifetimeDays` | `30` | Clamped `7..90` |
| `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SMTP_PASSWORD`, `SMTP_PASSWORD_FILE`, `SMTP_FROM`, `SMTP_ENABLE_SSL`, `SMTP_USE_AUTHENTICATION`, `SMTP_SECURITY_MODE` | `Smtp__*` | empty / `587` / `true` | Legacy fallback shared with password reset |
| `NOTIFICATIONS_EMAIL_SMTP_HOST`, `PORT`, `USER`, `PASSWORD`, `PASSWORD_FILE`, `FROM`, `ENABLE_SSL`, `USE_AUTHENTICATION`, `SECURITY_MODE` | `Notifications__Email__Smtp__*` | empty | Dedicated notification-email overlay |

### Production TLS & Fail-Safe Requirements (Inherited from PR A)

* **Strict TLS modes:** In Production, only `StartTls` (e.g., port `587`) and `SslOnConnect` (e.g., port `465`) are permitted. `None`, `Auto`, and `EnableSsl=false` are rejected. When `SecurityMode` is omitted with `EnableSsl=true`, port `465` resolves to `SslOnConnect` and other ports resolve to `StartTls`.
* **Certificate validation:** MailKit/OS X.509 certificate validation is never disabled.
* **Sender domains:** Production rejects placeholder/reserved sender domains (`example.com`, `example.org`, `example.net`, `.example`, `.invalid`, `localhost`/`.localhost`, `.local`). `docker-compose.prod.yml` sets no placeholder `SMTP_FROM` default; supply a real verified sender address when enabling SMTP.
* **Startup behavior:** In Production, both `api` and `worker` fail fast on `Misconfigured` SMTP (and on `NotConfigured` when `NOTIFICATIONS_EMAIL_REQUIRE_CONFIGURED_IN_PRODUCTION=true`). Completely unconfigured SMTP remains allowed by default so the app boots safely before SMTP is provisioned.

### Docker Secret Files (`PasswordFile`)

To keep SMTP passwords out of environment variables, explicitly layer the opt-in `docker-compose.secrets.yml` overlay alongside either `docker-compose.yml` or `docker-compose.prod.yml`. Neither base Compose file mounts or creates any host secret file automatically.

| Env Variable | App Setting | Container Mount Path | Purpose |
|---|---|---|---|
| `SMTP_PASSWORD_FILE` | `Smtp__PasswordFile` | `/run/secrets/smtp_password` | Legacy SMTP password file used as notification-email fallback when dedicated credentials are unset. *(Password-reset `EmailSender.cs` remains untouched and reads `Smtp__Password` only.)* |
| `NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE` | `Notifications__Email__Smtp__PasswordFile` | `/run/secrets/notifications_email_smtp_password` | Dedicated notification-email password file; takes strict precedence over both legacy `Smtp__Password` and `Smtp__PasswordFile`. |

1. Create host secret files outside Git (for example in `./secrets/` for local development or `/srv/episodealert/secrets/` in production — `./secrets/` is git-ignored; no host files are created automatically):
   * Single-line UTF-8 secret (optional trailing newline; max 16 KiB; regular file only — FIFOs, sockets, devices, and directories are rejected).
   * Ensure container UID `1654` has read permission (e.g., `chmod 600` owned by UID `1654`, or `chown root:1654 && chmod 640`).
   * Docker mounts both secret files read-only (`mode: 0440`) into **both** `api` and `worker`. Note that when using `docker-compose.secrets.yml` as-is, both host paths referenced by `SMTP_PASSWORD_SECRET_HOST_PATH` and `NOTIFICATIONS_EMAIL_SMTP_PASSWORD_SECRET_HOST_PATH` must exist on disk (or pass a single-secret override if only one file is used).
   * On non-Swarm Docker Compose, verify host file permissions directly because `mode: 0440` is not uniformly enforced across all host filesystems.
2. Set `SMTP_PASSWORD_SECRET_HOST_PATH` and/or `NOTIFICATIONS_EMAIL_SMTP_PASSWORD_SECRET_HOST_PATH` to the host file paths.
3. Point the corresponding `*_PASSWORD_FILE` variable to the exact container mount path and leave the matching inline `*_PASSWORD` variable empty (never set both simultaneously):
   ```dotenv
   NOTIFICATIONS_EMAIL_SMTP_HOST=smtp.your-provider.tld
   NOTIFICATIONS_EMAIL_SMTP_PORT=587
   NOTIFICATIONS_EMAIL_SMTP_SECURITY_MODE=StartTls
   NOTIFICATIONS_EMAIL_SMTP_USER=replace-with-smtp-username
   NOTIFICATIONS_EMAIL_SMTP_PASSWORD=
   NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE=/run/secrets/notifications_email_smtp_password
   NOTIFICATIONS_EMAIL_SMTP_FROM=EpisodeAlert <no-reply@your-domain.tld>
   NOTIFICATIONS_EMAIL_SMTP_PASSWORD_SECRET_HOST_PATH=/srv/episodealert/secrets/notifications_email_smtp_password
   ```
4. Launch with the secrets overlay:
   * **Development (local testing):**
     ```bash
     docker compose -f docker-compose.yml -f docker-compose.secrets.yml up -d
     ```
   * **Production (VPS):**
     ```bash
     docker compose -f docker-compose.prod.yml -f docker-compose.secrets.yml --env-file .env.prod up -d
     ```

Missing, empty, unreadable, non-regular, or conflicting (`Password` + `PasswordFile`) secret files fail safely with only the configuration key name reported (never secret contents, file paths, usernames, or hostnames).

### Local Development with Optional Mailpit Profile

`docker-compose.yml` includes an opt-in `mailpit` service behind `profiles: ["mailpit"]` (`docker-compose.prod.yml` never includes Mailpit).

* **Disabled by default:** Standard `docker compose up` does **not** start Mailpit and does **not** redirect any existing SMTP configuration.
* **Loopback-only exposure:** Host ports bind exclusively to `127.0.0.1:1025` (SMTP) and `127.0.0.1:8025` (Web UI) with no public network exposure.
* **Security boundary:** Mailpit is strictly for local development and testing (`MP_SMTP_AUTH_ACCEPT_ANY=1`, `MP_SMTP_AUTH_ALLOW_INSECURE=1`). **Never use Mailpit in Production.**

To capture emails locally without external credentials:

1. Start Compose with the `mailpit` profile:
   ```bash
   docker compose --profile mailpit up -d
   ```
2. Explicitly opt in via your local `.env` (using the Docker service hostname `mailpit` inside containers):
   ```dotenv
   NOTIFICATIONS_EMAIL_SMTP_HOST=mailpit
   NOTIFICATIONS_EMAIL_SMTP_PORT=1025
   NOTIFICATIONS_EMAIL_SMTP_SECURITY_MODE=None
   NOTIFICATIONS_EMAIL_SMTP_USE_AUTHENTICATION=false
   NOTIFICATIONS_EMAIL_SMTP_FROM=EpisodeAlert <no-reply@episodealert.local>
   ```
3. Inspect captured messages at http://127.0.0.1:8025.

### Configuration Drift Diagnostics & Fingerprinting

Both `api` and `worker` share a single deterministic, sanitized configuration diagnostics evaluator (`EmailConfigDiagnosticsEvaluator`) and emit the same JSON schema:

```json
{
  "service": "worker",
  "status": "Configured",
  "configSource": "dedicated_email_smtp",
  "effectiveSecurityMode": "starttls",
  "credentialMode": "password_file",
  "configFingerprint": "v1:0123456789abcdef0123456789abcdef",
  "invalidSettingKey": null
}
```

* **API surfaces:**
  * Authenticated HTTP `GET /api/notifications/email/config` includes `configFingerprint`, `configSource`, `effectiveSecurityMode`, `credentialMode`, and `invalidSettingKey` alongside existing readiness fields.
  * CLI `dotnet EpisodeAlert.API.dll email-diagnostics` includes the same fields together with live circuit-breaker state and outbox counts.
* **Worker CLI (read-only, zero DB/Hangfire/SMTP startup):**
  ```bash
  dotnet EpisodeAlert.Worker.dll email-config-check
  ```
  * Runs before Hangfire initialization, hosted services, startup validation, and `app.Run()`.
  * Never opens database or SMTP connections.
  * Exits `0` whenever sanitized diagnostics JSON is successfully emitted — including when `status` is `InvalidConfiguration`. Exits non-zero only on invalid CLI arguments (`2`) or internal diagnostics/output failure (`1`).
* **Fingerprint format & parity:**
  * Format: `v1:<32 lowercase hex chars>` (first 128 bits of SHA-256 over normalized canonical effective settings).
  * Changes when effective behavior changes (environment mode, enabled/verification flags, status, invalid key, source, normalized host/port/From, effective TLS mode, auth mode, credential mode, credential presence booleans, normalized `App__PublicUrl`, or clamped operational timeouts/limits).
  * **Password-only rotation and `PasswordFile` path changes intentionally do not change the fingerprint**, as long as credential mode and password presence remain unchanged.
  * Compare `configFingerprint` between API and Worker: matching values confirm parity; differing values indicate configuration drift between services.
* **Startup & reload logging:** Both services emit structured sanitized logs at startup and only when the effective fingerprint changes on configuration reload (unchanged reloads and password-only rotations are suppressed).
* **Secret-handling guarantees:** Diagnostics, logs, and JSON output never include raw passwords, password-file contents, `PasswordFile` paths, raw usernames, raw SMTP hostnames, raw `From` addresses, tokens, connection strings, JWT keys, or DataProtection secrets.
* **Worker email poll metric:** `EpisodeAlertMetrics` emits `episodealert.email.worker.poll.duration_ms` (histogram, unit `ms`) with a single bounded tag `outcome` (`ok`, `error`, or `cancelled`) and zero high-cardinality/PII labels.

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

