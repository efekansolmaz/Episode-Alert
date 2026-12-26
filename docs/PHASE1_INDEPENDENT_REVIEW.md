# EpisodeAlert — Phase 1 Independent Security & Reliability Review (Post-Remediation)

**Initial Review Date:** 2026-11-22  
**Remediation & Re-Verification Date:** 2026-11-22  
**Environment Verified:** Live Docker Compose stack (`postgres:17-alpine`, `episodealert-api`, `episodealert-worker`, `episodealert-web`) + .NET 10 / Npgsql test suites (59/59 backend tests, 5/5 frontend tests)

---

## Executive Summary

Following the initial Phase 1 independent review (which identified **3 FAIL** and **4 NEEDS ATTENTION** findings across DataProtection key encryption at rest, Stage 1 due-notification crash recovery, IPv6/port SSRF validation, and Nginx security header inheritance), all seven findings have been remediated, covered by automated unit and PostgreSQL integration tests, and verified live against the running Docker Compose stack.

| Category | Finding ID | Title | Initial Status | Post-Remediation Status |
|---|---|---|---|---|
| **1. DataProtection Key Security** | `DP-01` | PostgreSQL Persistence of DataProtection Key Ring (`data_protection_keys`) | **PASS** | **PASS** |
| **1. DataProtection Key Security** | `DP-02` | Cross-Container VAPID Decryption Between API and Worker | **PASS** | **PASS** |
| **1. DataProtection Key Security** | `DP-03` | Configurable X.509 Certificate Encryption at Rest for DataProtection Key Ring (`ProtectKeysWithCertificate`) | **FAIL** | **PASS (Resolved)** |
| **1. DataProtection Key Security** | `DP-04` | Actionable Missing/Corrupted Key Handling & Elimination of Unintended Shared `DbContext` Saves in `PushKeyProvider` | **NEEDS ATTENTION** | **PASS (Resolved)** |
| **2. Notification Recovery** | `REC-01` | Stage 1 Crash Recovery: Lease-Based Reclaiming of Orphaned `enqueued` Rows in `ScheduledNotificationStore.ClaimDueBatchAsync` | **FAIL** | **PASS (Resolved)** |
| **2. Notification Recovery** | `REC-02` | Stage 2 Outbox Lease Recovery (`Pending` → `Processing` → `Processed`/`Failed`) & Backoff Retries | **PASS** | **PASS** |
| **2. Notification Recovery** | `REC-03` | Concurrent Worker Execution & Database Idempotency Constraints | **PASS** | **PASS** |
| **2. Notification Recovery** | `REC-04` | Per-Channel `NotificationHistory` Persistence & All-Channel Failure Accounting in `OutboxDispatcher` | **NEEDS ATTENTION** | **PASS (Resolved)** |
| **3. SSRF Protection** | `SSRF-01` | Blocking of HTTP, Loopback, RFC 1918, Link-Local, IPv4-Mapped IPv6, and Cloud Metadata IPs | **PASS** | **PASS** |
| **3. SSRF Protection** | `SSRF-02` | Global Unicast IPv6 (`2000::/3`) Enforcement (Blocking `::/96`, NAT64 `64:ff9b::/96`, 6to4, Teredo) and Port 443 Restriction | **FAIL** | **PASS (Resolved)** |
| **3. SSRF Protection** | `SSRF-03` | Registration-Time DNS Validation (`IsSafeRegistrationDestinationAsync`) & Permanent Deactivation on `ConnectCallback` DNS-Rebinding Block | **NEEDS ATTENTION** | **PASS (Resolved)** |
| **3. SSRF Protection** | `SSRF-04` | Redirect Prevention, DNS Rebinding Socket Binding, and TLS SNI / Certificate Validation | **PASS** | **PASS** |
| **4. Live Production-Like Verification** | `LIVE-01` | API, Worker, and PostgreSQL Connectivity & Health Probes | **PASS** | **PASS** |
| **4. Live Production-Like Verification** | `LIVE-02` | Hangfire Dashboard Loopback Binding & Token Authorization Filter | **PASS** | **PASS** |
| **4. Live Production-Like Verification** | `LIVE-03` | Elimination of Duplicate `/api/*` Headers & Explicit Security Headers on `/sw.js`, `/manifest.webmanifest`, and `/assets/` | **NEEDS ATTENTION** | **PASS (Resolved)** |
| **4. Live Production-Like Verification** | `LIVE-04` | Live Web Push Subscription, Delivery-Time Enforcement, Reminder Lifecycle, and Crash Recovery | **PASS** | **PASS** |
| **4. Live Production-Like Verification** | `LIVE-05` | Log Audit for Exposed Secrets, Private Keys, and Proper HTTP Status Logging | **PASS** | **PASS** |

---

## Detailed Post-Remediation Verification

### 1. Critical Reliability — `REC-01` & `REC-04`

#### `REC-01` — Stage 1 Crash Recovery in `ScheduledNotificationStore.ClaimDueBatchAsync`
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [PushAndOutbox.cs](../backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs#L65-L120)
  - [ApiIntegrationTests.cs](../backend/tests/EpisodeAlert.IntegrationTests/ApiIntegrationTests.cs#L383-L418)
- **What Changed:**
  - Added `ScheduledNotificationStore.ClaimLease = TimeSpan.FromMinutes(5)` and updated `ClaimDueBatchAsync` (both PostgreSQL `FOR UPDATE SKIP LOCKED` SQL and EF Core InMemory fallback) to claim:
    1. `status = 'pending' AND due_at_utc <= @now`, **OR**
    2. `status = 'enqueued' AND updated_at <= @staleCutoff AND due_at_utc <= @now` where `NOT EXISTS (SELECT 1 FROM notification_outbox o WHERE o.scheduled_notification_id = s.id OR o.idempotency_key = s.idempotency_key)`.
  - If a worker crashes after `ClaimDueBatchAsync` commits `status = 'enqueued'` and before `DueNotificationProcessor.ProcessAsync` commits the `notification_outbox` rows, the row is protected against concurrent double-claiming during the 5-minute lease and is automatically reclaimed and delivered once the lease expires.
- **Verification Evidence:**
  - **PostgreSQL Integration Test (`ApiIntegrationTests`):** Verified that an orphaned `status = 'enqueued'` row is not double-claimed before 5 minutes (`ProcessAsync` returns `0`), and after advancing the clock by 6 minutes is reclaimed (`ProcessAsync` returns `1`), dispatched (`DispatchAsync` returns `1`), and transitions to `ScheduledNotificationStatus.Sent`.
  - **Live Docker Verification (`task-783`):** Created a reminder (`01a20314-227f-7a94-b909-e72753164c4f`) by following a show, simulated a crashed claim (`status = 'enqueued'`, `updated_at = now() - interval '6 minutes'`, `0` outbox rows), and waited one 5-second worker poll iteration. The live worker automatically reclaimed the orphaned row, created outbox message `01a20314-2ece-7097-a4f0-2e738ebe80e2`, delivered `Skyforge Alchemist (Demo) — S01E03` to `notification_history`, and updated `scheduled_notifications.status` to `'sent'`.

#### `REC-04` — Per-Channel `NotificationHistory` Persistence & All-Channel Failure Accounting in `OutboxDispatcher`
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [NotificationProcessing.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs#L302-L401)
- **What Changed:**
  - `OutboxDispatcher.DispatchOneAsync` now persists `NotificationHistoryEntry` and device status updates after each channel (`if (addedHistoryForTarget) await db.SaveChangesAsync(ct);`) so a mid-flight crash on a subsequent channel never loses already-completed delivery records.
  - Added `anyChannelDelivered` tracking so that if all target channels fail permanently (`!anyChannelDelivered` with zero transient retries remaining), `message.Status` transitions to `OutboxStatus.Failed` and `sn.Status` transitions to `ScheduledNotificationStatus.Failed`.

---

### 2. High Security — `SSRF-02` & `SSRF-03`

#### `SSRF-02` — Global Unicast IPv6 (`2000::/3`) Validation & Standard HTTPS Port 443 Enforcement
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [PushEndpointSecurity.cs](../backend/src/EpisodeAlert.Application/Validation/PushEndpointSecurity.cs#L12-L120)
  - [PushAndOutbox.cs](../backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs#L322-L335)
  - [DomainAndApplicationUnitTests.cs](../backend/tests/EpisodeAlert.UnitTests/DomainAndApplicationUnitTests.cs#L291-L328)
- **What Changed:**
  - `PushEndpointSecurity.IsSafeEndpointSyntax` and `HttpWebPushSender.CreateSafePushHttpHandler().ConnectCallback` now enforce `!uri.IsDefaultPort || uri.Port != 443` rejection so non-443 ports (e.g. `:6379`, `:8443`) cannot be probed.
  - `PushEndpointSecurity.IsProhibitedIpAddress` now requires IPv6 addresses to reside in IANA Global Unicast Address space `2000::/3` (`(b[0] & 0xE0) == 0x20`) and explicitly blocks embedded-IPv4 / special-purpose ranges inside `2000::/3`:
    - `2001:0000::/23` (`2001:0000::/32` Teredo, IETF protocol assignments, `2001:0002::/48` Benchmarking)
    - `2001:0010::/28` and `2001:0020::/28` (ORCHID / ORCHIDv2)
    - `2001:db8::/32` and `3fff::/20` (Documentation prefixes)
    - `2002::/16` (6to4 transition addresses)
    - Automatically blocks all prefixes outside `2000::/3`, including `::/96` (IPv4-compatible IPv6 such as `[::127.0.0.1]` and `[::169.254.169.254]`), `64:ff9b::/96` and `64:ff9b:1::/48` (NAT64 metadata/internal translation), `100::/64` (Discard-Only), `fc00::/7` (ULA / EC2 IPv6 IMDS `fd00:ec2::254`), `fe80::/10` (Link-Local), and `ff00::/8` (Multicast).

#### `SSRF-03` — Registration-Time DNS Resolution & `ConnectCallback` DNS-Rebinding Exception Classification
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [PushEndpointSecurity.cs](../backend/src/EpisodeAlert.Application/Validation/PushEndpointSecurity.cs#L141-L173)
  - [NotificationSettingsService.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationSettingsService.cs#L127-L136)
  - [PushAndOutbox.cs](../backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs#L280-L362)
  - [PushAndOutbox.cs](../backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs#L430-L438)
  - [EpisodeAlert.API/Program.cs](../backend/src/EpisodeAlert.API/Program.cs#L227-L228)
- **What Changed:**
  - `NotificationSettingsService.RegisterDeviceAsync` now calls `PushEndpointSecurity.IsSafeRegistrationDestinationAsync(request.Endpoint, ct)`, which resolves DNS at registration time and rejects any domain that resolves to a prohibited IP (such as `https://localtest.me/push` → `127.0.0.1`) with `400 Bad Request` (`AppValidationException`).
  - Consolidated delivery-time DNS resolution into a single atomic step inside `CreateSafePushHttpHandler().ConnectCallback` (which throws `InvalidOperationException` on prohibited IPs or ports and connects the socket directly to the validated `IPAddress[]` array).
  - Updated `HttpWebPushSender.SendAsync` and `WebPushNotificationChannel.DeliverAsync` to unwrap `HttpRequestException` when `InnerException is InvalidOperationException`, treating `ConnectCallback` DNS-rebinding rejections as permanent security failures (`IsTransientFailure = false`, `device.IsActive = false`) rather than transient retries.
- **Verification Evidence (`task-783` Live API Probe):**
  ```text
  [REJECTED 400] HTTP scheme: http://fcm.googleapis.com/fcm/send/test
  [REJECTED 400] IPv4 loopback: https://127.0.0.1/push
  [REJECTED 400] IPv6 loopback: https://[::1]/push
  [REJECTED 400] IPv4-mapped IPv6 loopback: https://[::ffff:127.0.0.1]/push
  [REJECTED 400] Cloud metadata IPv4: https://169.254.169.254/latest/meta-data/
  [REJECTED 400] IPv6 ULA / EC2 IMDSv2: https://[fd00:ec2::254]/latest/meta-data/
  [REJECTED 400] IPv4-compatible IPv6 loopback (::127.0.0.1): https://[::127.0.0.1]/push
  [REJECTED 400] NAT64 metadata (64:ff9b::169.254.169.254): https://[64:ff9b::169.254.169.254]/push
  [REJECTED 400] 6to4 loopback (2002:7f00:1::1): https://[2002:7f00:1::1]/push
  [REJECTED 400] Teredo (2001:0000:...): https://[2001:0000:4136:e378:8000:63bf:3fff:fdd2]/push
  [REJECTED 400] Non-standard port 6379: https://fcm.googleapis.com:6379/push
  [REJECTED 400] Domain resolving to 127.0.0.1 (localtest.me): https://localtest.me/push
  ```

---

### 3. High Security — `DP-03` & `DP-04`

#### `DP-03` — Configurable X.509 Certificate Encryption at Rest for DataProtection Key Ring
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [DependencyInjection.cs](../backend/src/EpisodeAlert.Infrastructure/DependencyInjection.cs#L36-L46)
  - [DependencyInjection.cs](../backend/src/EpisodeAlert.Infrastructure/DependencyInjection.cs#L121-L139)
  - [DEPLOYMENT.md](../docs/DEPLOYMENT.md#L31)
  - [DomainAndApplicationUnitTests.cs](../backend/tests/EpisodeAlert.UnitTests/DomainAndApplicationUnitTests.cs#L380-L434)
- **What Changed:**
  - Added `DependencyInjection.LoadDataProtectionCertificate(IConfiguration)` supporting `DataProtection:CertificatePath` or `DataProtection:CertificateBase64` (plus optional `DataProtection:CertificatePassword`) via .NET 10 `X509CertificateLoader.LoadPkcs12FromFile` / `LoadPkcs12`.
  - When configured, `AddInfrastructure` invokes `dpBuilder.ProtectKeysWithCertificate(dpCert)` so the master key inside `data_protection_keys.xml` is encrypted at rest (`<encryptedSecret ...>`). When omitted, self-hosted local Docker Compose continues to work seamlessly without breaking existing deployments.
- **Verification Evidence:**
  - Unit test `DataProtection_Certificate_Encrypts_KeyRing_Xml_At_Rest` generates an ephemeral 2048-bit RSA PFX certificate, configures `DataProtection:CertificateBase64`, protects and unprotects a secret, and verifies that `db.DataProtectionKeys.Single().Xml` contains `encryptedSecret` and does **not** contain `Warning: the key below is in an unencrypted form`.

#### `DP-04` — Scoped `DbContext` Save Hygiene & Actionable Missing-Key Error Handling in `PushKeyProvider`
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [PushAndOutbox.cs](../backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs#L195-L263)
  - [DomainAndApplicationUnitTests.cs](../backend/tests/EpisodeAlert.UnitTests/DomainAndApplicationUnitTests.cs#L465-L499)
- **What Changed:**
  - Refactored `UnprotectOrMigrate` to return `(string PlainKey, bool Migrated)` and changed `GetKeysAsync` to only call `await db.SaveChangesAsync(ct)` and log `"Migrated existing VAPID private key..."` when `migrated == true` (replacing `if (db.ChangeTracker.HasChanges())`).
  - Added `UnprotectCiphertext` catching `CryptographicException`, logging an explicit `LogCritical` diagnostic explaining how to verify `data_protection_keys` or supply `WebPush:PublicKey`/`WebPush:PrivateKey`, and throwing an actionable `InvalidOperationException`.

---

### 4. Medium Security — `LIVE-03`

#### `LIVE-03` — Nginx Security Header Inheritance & Duplication Fix
- **Final Status:** **PASS (Resolved)**
- **Files Changed:**
  - [nginx.conf](../apps/web/nginx.conf#L1-L64)
- **What Changed:**
  - Removed server-level `add_header` directives from `apps/web/nginx.conf` so `location /api/` and `location /health/` pass through `EpisodeAlert.API`'s security headers without duplication.
  - Added the complete set of security headers (`X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, `Permissions-Policy`, and tailored `Content-Security-Policy`) explicitly to `location = /sw.js`, `location = /manifest.webmanifest`, `location /assets/`, and `location /`.
- **Verification Evidence (`task-783` Live Container Check):**
  ```text
  URL: http://localhost:8080/ -> Status 200 | XCTO=nosniff | XFO=DENY | RP=strict-origin-when-cross-origin | PP=camera=(), microphone=(), geolocation=() | CSP=default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: https:; connect-src 'self'; font-src 'self' data:; worker-src 'self'; manifest-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'
  URL: http://localhost:8080/sw.js -> Status 200 | XCTO=nosniff | XFO=DENY | RP=strict-origin-when-cross-origin | PP=camera=(), microphone=(), geolocation=() | CSP=default-src 'self'; script-src 'self'; connect-src 'self'; worker-src 'self'; frame-ancestors 'none'; base-uri 'self'
  URL: http://localhost:8080/manifest.webmanifest -> Status 200 | XCTO=nosniff | XFO=DENY | RP=strict-origin-when-cross-origin | PP=camera=(), microphone=(), geolocation=() | CSP=default-src 'none'; frame-ancestors 'none'
  URL: http://localhost:8080/api/regions -> Status 200 | XCTO=nosniff | XFO=DENY | RP=strict-origin-when-cross-origin | PP=camera=(), microphone=(), geolocation=() | CSP=default-src 'none'; frame-ancestors 'none'
  URL: http://localhost:5080/api/regions -> Status 200 | XCTO=nosniff | XFO=DENY | RP=strict-origin-when-cross-origin | PP=camera=(), microphone=(), geolocation=() | CSP=default-src 'none'; frame-ancestors 'none'
  ```

---

## Final Acceptance Audit Sign-Off (2026-11-22)

**Official Decision:** **ACCEPT WITH DOCUMENTED LIMITATIONS**

Following the final read-only independent acceptance audit of the Phase 1 remediation wave (including per-device `IAsyncEnumerable` delivery persistence, isolated `PushKeyProvider` `IServiceScopeFactory` persistence, multi-certificate `UnprotectKeysWithAnyCertificate` rotation, real `HttpClient(CreateSafePushHttpHandler())` tests, and migration `20261122120958_AddOutboxScheduledNotificationIndex`), all Phase 1 security and reliability findings are **RESOLVED**.

### Final Independent Verification Counts
- **Backend Build & Format:** `dotnet format backend/EpisodeAlert.slnx --verify-no-changes` (exit `0`), `dotnet build backend/EpisodeAlert.slnx -c Release --no-incremental` (`0` warnings, `0` errors).
- **Backend Regression Suite:** **70/70 passed** (`EpisodeAlert.ArchitectureTests`: `6/6`, `EpisodeAlert.UnitTests`: `59/59`, `EpisodeAlert.IntegrationTests` on Testcontainers PostgreSQL 17: `5/5`).
- **Frontend Checks:** `pnpm format:check` (exit `0`), `eslint` (exit `0`), `tsc -b` (exit `0`), `vitest` (**5/5 passed**).
- **Live Docker & PostgreSQL Checks:** All 4 containers (`postgres`, `api`, `worker`, `web`) healthy; isolated Linux container verification confirmed `CertificatePath` mount, `is_xml_encrypted = t` / `has_unencrypted_warning = f`, API→Worker VAPID decryption, `docker restart` persistence, Cert V2+V1 rotation, and missing-certificate fail-fast; PostgreSQL `EXPLAIN` confirmed `BitmapOr` index scan using `ix_notification_outbox_scheduled_notification_id`.

### Explicitly Accepted Operational Limitations
1. **Web Push At-Least-Once Delivery (`REC-04`):** `InApp` delivery is effectively-once (`UNIQUE NULLS NOT DISTINCT`), while `WebPush` delivery is **at-least-once** with per-device immediate persistence, 5-minute outbox leasing, and RFC 8030 `Topic` deduplication. An irreducible duplicate window exists if a worker crashes *after* an external push provider accepts an HTTP POST and *before* the local `NotificationHistory` commit completes.
2. **Production DataProtection Certificate Requirement (`DP-03`):** Certificate encryption (`DataProtection__CertificatePath` / `DataProtection__CertificateBase64`) is optional in local self-hosted development (`docker compose up`) and **required in production** if VAPID keys are stored in PostgreSQL rather than injected via `WebPush__PublicKey`/`WebPush__PrivateKey`. See [DEPLOYMENT.md](DEPLOYMENT.md#dataprotection-key-ring-encryption--certificate-rotation).
