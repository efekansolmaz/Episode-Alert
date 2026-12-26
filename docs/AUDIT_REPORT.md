# EpisodeAlert — Comprehensive Code Review, Architecture Audit & UI/UX Evaluation

**Audit Date:** 2026-11-19  
**Auditor Roles:** Principal Software Engineer, Senior .NET Architect, Senior React Engineer, Database Specialist, Security Engineer, QA Engineer, UI/UX Auditor  
**Audit Mode:** Strictly read-only inspection, build/test verification, and runtime analysis (zero source code, schema, or configuration modifications performed).  
**Remediation Status (Updated 2026-11-19):** Phase 1 remediation (`SEC-01`, `SEC-02`, `SEC-03`, `SEC-04`, `SEC-06`, `ARCH-01 / NOTIF-01`, `BE-01 / DEVOPS-01`, `BE-02`, `BE-03`, `BE-04`, `BE-05`, `BE-06`, `PROV-01`, `DB-01`) has been completed and verified. See [AUDIT_REMEDIATION_PROGRESS.md](AUDIT_REMEDIATION_PROGRESS.md) for the complete remediation report and test matrix.

---

## Executive Summary

### Overall Project Quality & Implementation Maturity
EpisodeAlert is a **functional, end-to-end working MVP** rather than a mock prototype. Unlike typical scaffolded repositories, it genuinely implements:
- A clean 5-project .NET 10 modular monolith (`Domain`, `Application`, `Infrastructure`, `API`, `Worker`) enforced by NetArchTest architecture rules.
- A normalized PostgreSQL 17 schema (25 tables, snake_case naming, `pg_trgm` GIN index, partial unique index for primary region, composite unique constraints, and `NULLS NOT DISTINCT` notification history deduplication).
- Real HTTP/GraphQL adapters for **TVmaze**, **TMDB**, and **AniList** with token-bucket rate limiters, Polly standard resilience handlers, cross-reference external ID linking (`imdb`, `thetvdb`, `mal`), and strict separation between streaming platform availability and episode release schedules.
- A PostgreSQL-backed notification engine with timezone/DST/quiet-hours calculation (`ReminderPlanner`), source-specific aired verification (`ReleaseVerificationPolicy`), a `FOR UPDATE SKIP LOCKED` transactional outbox, and VAPID Web Push delivery.
- A responsive, dark-first React 19 + TypeScript + Tailwind CSS v4 + Vite 7 PWA with complete English (`en`) and Turkish (`tr`) localization across 8 feature namespaces.

### Most Important Findings (Why It Is Not Yet Production-Ready)
Despite its strong architectural skeleton, a rigorous code, database, security, performance, and UX audit uncovered several high-impact flaws that **must** be addressed before production deployment or public open-source traffic:

1. **[P0 — CI & Build Failure] `dotnet format --verify-no-changes` fails in CI**: `.github/workflows/ci.yml` runs `dotnet format backend/EpisodeAlert.slnx --verify-no-changes`, which currently exits with code `-1` due to 25+ multi-statement single-line formatting violations across `Program.cs`, `Mapping.cs`, `NotificationSettingsService.cs`, `ShowSyncService.cs`, and `SyncServices.cs`.
2. **[P0 — Security / Proxy Spoofing] Unconstrained `UseForwardedHeaders()` allows IP spoofing to bypass rate limiting**: `EpisodeAlert.API/Program.cs` enables `XForwardedFor` without configuring `KnownProxies`/`KnownNetworks` or `ForwardLimit`, allowing any client to spoof `X-Forwarded-For` and bypass the 10 req/min IP-based authentication rate limiter.
3. **[P0 — Security / Cryptographic Storage] Auto-generated VAPID private keys are stored in plaintext in PostgreSQL (`app_secrets`)**: `PushKeyProvider` stores `vapid_private_key` unencrypted in `app_secrets`. Furthermore, `EpisodeAlert.Worker` calls `AddDataProtection()` without a shared persistent key ring across containers.
4. **[P1 — Reliability / Background Jobs] Severe N+1 database queries inside `ReminderScheduler`, `ReleaseEventNotifier`, and `WatchlistService.GetAsync`**:
   - `WatchlistService.GetAsync` loads **all** `UserShows` into memory (`await query.ToListAsync(ct)`) before sorting and paginating in C#.
   - `ReleaseEventNotifier.CreateForFollowersAsync` executes 3 separate database queries *inside a `foreach (var userId in followers)` loop* (`NotificationPreferences`, `UserContextLoader`, and `ScheduledNotifications.AnyAsync`). For a popular show with 5,000 followers, a single aired episode triggers **15,000+ sequential DB round-trips**.
5. **[P1 — Reliability / Singleton Capturing Scoped Dependencies & Memory Leak]**:
   - `RateLimitingHandler` creates a new `TokenBucketRateLimiter` instance inside `AddProviderClient`, which is never disposed and is captured by the handler factory lambda (`new RateLimitingHandler(limiter)`). Because `IHttpClientFactory` rotates handler chains every 2 minutes while keeping the closure alive, the `TokenBucketRateLimiter` timer lives forever.
   - `ShowSyncService` (a scoped service) maintains an instance dictionary `_platformCache` that is never cleared across multiple shows synced within the same scope, and if `SaveChangesAsync` fails or isn't called between operations in `ApplyScheduleEntriesAsync`, duplicate platform normalization across batches can conflict.
6. **[P1 — Database Integrity / Concurrency Bug] `UserProfileService.UpdateRegionsAsync` deletes and re-inserts regions across two separate `SaveChangesAsync` calls without an explicit transaction**: If the second `SaveChangesAsync` fails or the request is aborted, the user is left with **zero regions** (no primary country).
7. **[P1 — Notification Engine Subtlety] `ReminderScheduler` only reconciles `NotificationChannel` configured on the `ReminderRule`, ignoring `NotificationPreferences.PreferredChannels`, while `OutboxDispatcher` always delivers `InApp` even when the user only created a `WebPush` rule**: This creates a mismatch between what the user configures in Settings ("Preferred Channels") and what each rule/dispatcher executes.
8. **[P1 — UI/UX & Accessibility Gaps]**:
   - Native browser `<select>` elements are used across dark-themed filters (`Discover`, `Calendar`, `ShowDetail`, `Settings`), rendering jarring OS-default light/gray dropdown menus on Windows/Linux browsers.
   - `MyShowsPage` deletes a show from the watchlist immediately on clicking the trash icon without confirmation, despite `common.json` defining `"confirmRemove": "Remove from watchlist?"` (unused translation key).
   - No route-level code splitting (`React.lazy`), resulting in a single **619.12 KB** (185.03 KB gzip) production JavaScript bundle and a Vite chunk-size warning.

---

## 1. Architecture Review

### Strengths
- **Clean Dependency Direction**: Verified by 6 passing NetArchTest rules in [CleanArchitectureTests.cs](../backend/tests/EpisodeAlert.ArchitectureTests/CleanArchitectureTests.cs). `EpisodeAlert.Domain` has zero NuGet or project dependencies; `EpisodeAlert.Application` depends only on `Domain` and EF Core abstractions; provider wire DTOs are `internal` to `EpisodeAlert.Infrastructure`.
- **Pragmatic CQRS without Ceremony**: Using `IAppDbContext` directly in Application feature services avoids boilerplate pass-through repositories while keeping controllers thin (`backend/src/EpisodeAlert.API/Controllers/Controllers.cs`).
- **Modular Monolith + Worker Split**: Sharing `Application` and `Infrastructure` between `EpisodeAlert.API` and `EpisodeAlert.Worker` over a single PostgreSQL database avoids premature microservices and distributed transaction complexity.

### Weaknesses & Architectural Risks

#### ARCH-01 — Dual Execution of `DueNotificationProcessor` and `OutboxDispatcher` in Worker (Medium / P2)
- **Location**: [backend/src/EpisodeAlert.Worker/Program.cs](../backend/src/EpisodeAlert.Worker/Program.cs#L95-L133)
- **What is wrong**: `WorkerCoordinatorService` registers a Hangfire recurring job `due-notifications` (every minute) that runs `DueNotificationProcessor.ProcessAsync` + `OutboxDispatcher.DispatchAsync`, **and** simultaneously runs an infinite `while (!stoppingToken.IsCancellationRequested)` loop every 5 seconds in `ExecuteAsync` that *also* runs `DueNotificationProcessor.ProcessAsync` + `OutboxDispatcher.DispatchAsync`.
- **Why it matters**: While `OutboxStore.ClaimBatchAsync` uses `FOR UPDATE SKIP LOCKED`, `DueNotificationProcessor.ProcessAsync` does **not** use row locking (`FOR UPDATE SKIP LOCKED`) when querying `scheduled_notifications WHERE status = 'pending' AND due_at_utc <= now`. When the 5-second loop and the 1-minute Hangfire job overlap, both load the same `ScheduledNotification` rows, both try to insert identical `IdempotencyKey` rows into `notification_outbox`, and one throws a `DbUpdateException`, aborting its entire batch of up to 200 notifications.
- **Recommended solution**: Remove `DueNotificationProcessor` from the 5-second polling loop (keep it exclusively in a single concurrency-locked Hangfire job or use `FOR UPDATE SKIP LOCKED` on `scheduled_notifications` as well).

#### ARCH-02 — `Application` Layer References `Microsoft.EntityFrameworkCore.Relational` for `ILike` / `AsSplitQuery` / `ExecuteDeleteAsync` (Low / P3)
- **Location**: [backend/src/EpisodeAlert.Application/EpisodeAlert.Application.csproj](../backend/src/EpisodeAlert.Application/EpisodeAlert.Application.csproj#L6)
- **What is wrong**: `Application` takes a dependency on `Microsoft.EntityFrameworkCore.Relational`, and several services (`NotificationSettingsService.MarkAllReadAsync`, `CleanupService.CleanupAsync`) have to branch on `db.Database.IsRelational()` or use relational-only `ExecuteDeleteAsync`.
- **Why it matters**: `CleanupService.CleanupAsync` cannot be unit-tested with the EF Core InMemory provider because `ExecuteDeleteAsync` throws on non-relational providers.
- **Recommended solution**: Encapsulate bulk relational operations behind small store interfaces (similar to `IOutboxStore`) or test all Application services against Testcontainers PostgreSQL.

#### ARCH-03 — Monolithic File Grouping in Backend and Frontend (Medium / P2)
- **Location**:
  - `backend/src/EpisodeAlert.API/Controllers/Controllers.cs` (7 controllers in 1 file)
  - `backend/src/EpisodeAlert.Application/Contracts/Dtos.cs` (35+ DTOs in 1 file)
  - `backend/src/EpisodeAlert.Application/Features/SyncServices.cs` (5 distinct services in 1 file)
  - `apps/web/src/features/shows/ShowPages.tsx` (`ShowDetailPage` and `MyShowsPage` in 1 file)
- **What is wrong**: Multiple public classes, controllers, and pages are bundled into single files rather than following the one-primary-type-per-file convention.
- **Why it matters**: Increases merge conflicts in an open-source repository and makes navigation and code-splitting harder.
- **Recommended solution**: Split into one controller/service/page per file within their respective feature directories.

---

## 2. Backend Code Quality Audit

### Findings

#### BE-01 — `dotnet format` Fails with 25+ Whitespace/Formatting Errors (Critical / P0)
- **Location**: [backend/src/EpisodeAlert.API/Program.cs](../backend/src/EpisodeAlert.API/Program.cs#L119-L120), [Mapping.cs](../backend/src/EpisodeAlert.Application/Common/Mapping.cs#L33), [NotificationSettingsService.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationSettingsService.cs#L69-L70), [ShowSyncService.cs](../backend/src/EpisodeAlert.Application/Features/Shows/ShowSyncService.cs#L220), `backend/src/EpisodeAlert.Application/Features/SyncServices.cs` (L68–L69)
- **What is wrong**: Compressed single-line `if (...) { stmt1; stmt2; }` and multi-property single-line initializers violate `.NET` default formatting rules. Running `dotnet format backend/EpisodeAlert.slnx --verify-no-changes` fails with exit code `-1`.
- **Why it matters**: The GitHub Actions workflow ([.github/workflows/ci.yml](../.github/workflows/ci.yml#L29)) runs `dotnet format backend/EpisodeAlert.slnx --verify-no-changes` and will fail on every push/PR.
- **Recommended solution**: Run `dotnet format backend/EpisodeAlert.slnx` and commit the formatted C# files.

#### BE-02 — Severe N+1 Queries in `ReleaseEventNotifier.CreateForFollowersAsync` (High / P1)
- **Location**: [backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs#L29-L60)
- **What is wrong**: Inside `foreach (var userId in followers)`, the method executes:
  1. `await db.NotificationPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct)`
  2. `await contexts.LoadAsync(userId, ct)` (which executes **2 more queries**: `UserPreferences` and `UserRegions`)
  3. `await db.ScheduledNotifications.AnyAsync(s => s.IdempotencyKey == key, ct)`
- **Why it matters**: That is **4 sequential database queries per follower**. If 1,000 users follow an anime episode that airs, `OnReleaseAiredAsync` executes **4,003 database queries** in a single loop.
- **Recommended solution**: Batch-load `NotificationPreferences`, `UserPreferences`, `UserRegions`, and existing `ScheduledNotifications` for `followers` in 4 `WHERE user_id = ANY(...)` queries before the loop.

#### BE-03 — In-Memory Pagination & Full Table Load in `WatchlistService.GetAsync` (High / P1)
- **Location**: [backend/src/EpisodeAlert.Application/Features/Shows/ShowQueries.cs](../backend/src/EpisodeAlert.Application/Features/Shows/ShowQueries.cs#L140-L170)
- **What is wrong**:
  1. Line 146 uses `.Where(us => us.Show!.Title.ToLower().Contains(term))` instead of `EF.Functions.ILike`, bypassing the `pg_trgm` GIN index `ix_shows_title` on PostgreSQL.
  2. Line 151 calls `var all = await query.ToListAsync(ct);`, pulling every followed show (and its `Show` + `ExternalIds`) into memory, then loads `NextReleasesAsync`, `totals`, and `watched` for **all** followed shows before applying `.Skip(q.Page.Skip).Take(q.Page.SafePageSize)` in memory.
- **Why it matters**: Defeats database pagination and trigram indexing for users with large watchlists.
- **Recommended solution**: Apply database pagination first for `title` and `added_desc` sorts, and only compute `NextReleasesAsync` / `totals` / `watched` for the page's `showIds` (or project next release in SQL for `next_episode` sort).

#### BE-04 — Non-Transactional Region Replacement in `UserProfileService.UpdateRegionsAsync` (High / P1)
- **Location**: [backend/src/EpisodeAlert.Application/Features/Users/UserProfileService.cs](../backend/src/EpisodeAlert.Application/Features/Users/UserProfileService.cs#L65-L79)
- **What is wrong**: `UpdateRegionsAsync` removes all existing `UserRegions`, calls `await db.SaveChangesAsync(ct)`, and then inserts the new primary and additional regions in a second `await db.SaveChangesAsync(ct)` without wrapping both in `db.Database.BeginTransactionAsync(ct)`.
- **Why it matters**: If the second save fails (or the process crashes between lines 70 and 75), the user permanently loses all region records.
- **Recommended solution**: Wrap the delete + insert in an explicit database transaction (when `db.Database.IsRelational()`).

#### BE-05 — Sequential Per-User Queries in `ReminderScheduler.ReconcileAllAsync` (Medium / P2)
- **Location**: [backend/src/EpisodeAlert.Application/Features/Notifications/ReminderScheduler.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/ReminderScheduler.cs#L18-L31)
- **What is wrong**: `ReconcileAllAsync` runs every 5 minutes and calls `ReconcileUserAsync(userId, ct)` sequentially for every distinct user in `user_shows`. Each `ReconcileUserAsync` performs 6 database queries.
- **Why it matters**: At 2,000 active users, a single 5-minute cron run executes 12,000 queries sequentially and can easily exceed the 5-minute window.
- **Recommended solution**: Since `FollowAsync`, `UnfollowAsync`, `UpdatePreferencesAsync`, `UpdateRegionsAsync`, `CreateRuleAsync`, `UpdateRuleAsync`, `DeleteRuleAsync`, and `ShowSyncService.HandleReleaseEventsAsync` **already** trigger immediate per-user/per-show reconciliation, the periodic `ReconcileAllAsync` job only needs to run hourly (or only for users whose horizon window newly includes releases in day +31).

#### BE-06 — `FollowAsync` Performs Synchronous External Provider HTTP Calls Inside the User's API Request (Medium / P2)
- **Location**: [backend/src/EpisodeAlert.Application/Features/Shows/ShowQueries.cs](../backend/src/EpisodeAlert.Application/Features/Shows/ShowQueries.cs#L181-L190)
- **What is wrong**: When a user clicks "Follow", `FollowAsync` synchronously calls `sync.SyncShowAsync(showId, ct)` and `availability.SyncShowAsync(showId, ct)` before returning the HTTP response.
- **Why it matters**: If TMDB or TVmaze is slow or throttling, the "Follow" button spinner can hang for 5–25 seconds even though the show was already imported seconds earlier on `POST /api/shows/import`.
- **Recommended solution**: Skip `SyncShowAsync` in `FollowAsync` if `LastSyncedAt` is recent (which it already checks via `< now.AddHours(-12)`), and move `availability.SyncShowAsync` to a background job or skip if `PlatformAvailability` was checked within the last 12 hours.

---

## 3. Database Design Audit

### Evaluation against Core Domain Requirements
| Requirement | Implementation Status | Verdict |
|---|---|---|
| **Show & Episode Relationships** | `shows` → `seasons` (`UNIQUE (show_id, season_number)`) → `episodes` (`UNIQUE (show_id, season_number, episode_number)`). Denormalized `season_number` on `episodes` speeds up queries. | **Pass** |
| **External Provider IDs** | `show_external_ids` with `UNIQUE (provider, external_id)` and FK to `shows`. Supports `tvmaze`, `tmdb`, `anilist`, `imdb`, `thetvdb`, `mal`, `dev_seed`. | **Pass** |
| **Regional Release Data** | `episode_releases` with `UNIQUE (episode_id, country_code, source)`, `country_code CHAR(2)` (`WW` for worldwide), `scheduled_at_utc timestamptz`, `is_time_known`, `status`, `confidence`. | **Pass** |
| **Streaming Availability Separation** | `platform_availability` (`show_id`, `streaming_platform_id`, `country_code`, `availability_type`) is completely separate from `episode_releases`. | **Pass** |
| **Multiple Reminder Rules & Deduplication** | `reminder_rules` (`UNIQUE (user_id, offset_minutes, notification_channel)`), `scheduled_notifications` (`UNIQUE (idempotency_key)`), `notification_outbox` (`UNIQUE (idempotency_key)`), `notification_history` (`UNIQUE (outbox_id, channel, device_id) NULLS NOT DISTINCT`). | **Pass** |
| **User Data Isolation** | All user tables (`user_preferences`, `user_regions`, `user_shows`, `user_episode_progress`, `reminder_rules`, `notification_devices`, `scheduled_notifications`, `notification_outbox`, `notification_history`, `refresh_tokens`) have `user_id` FK with `ON DELETE CASCADE`. | **Pass** |

### Database Schema Findings & Risks

#### DB-01 — Missing Unique Index on `users.normalized_email` at the Database Level (Medium / P2)
- **Location**: [backend/src/EpisodeAlert.Infrastructure/Persistence/Migrations/20261118210505_InitialCreate.cs](../backend/src/EpisodeAlert.Infrastructure/Persistence/Migrations/20261118210505_InitialCreate.cs#L957-L961)
- **What is wrong**: ASP.NET Core Identity's default `EmailIndex` on `users(normalized_email)` is created **non-unique** (`unique: false`), while `UserNameIndex` on `normalized_user_name` is unique. Although `AuthService.RegisterAsync` sets `UserName = Email`, nothing at the database constraint level prevents an update from setting a duplicate `normalized_email` if `UserName` and `Email` ever diverge.
- **Recommended solution**: Configure `.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique()` on `ApplicationUser`.

#### DB-02 — Missing Foreign Keys on `notification_outbox` and `notification_history` Optional References (Low / P3)
- **Location**: [UserAndNotificationConfigurations.cs](../backend/src/EpisodeAlert.Infrastructure/Persistence/Configurations/UserAndNotificationConfigurations.cs#L139-L167)
- **What is wrong**: `notification_outbox.scheduled_notification_id`, `notification_outbox.episode_release_id`, `notification_outbox.show_id`, and `notification_history.outbox_id` / `show_id` / `episode_release_id` are stored as bare `uuid` columns without foreign key constraints (`ON DELETE SET NULL`).
- **Why it matters**: If a show or episode release is deleted, `notification_history.show_id` points to a non-existent UUID (causing a 404 if the user clicks the notification link `/shows/{showId}`).
- **Recommended solution**: Add optional FKs with `DeleteBehavior.SetNull` or handle deleted shows gracefully in the UI.

#### DB-03 — `episodes.season_number` Could Drift from `seasons.season_number` (Low / P3)
- **Location**: [ContentConfigurations.cs](../backend/src/EpisodeAlert.Infrastructure/Persistence/Configurations/ContentConfigurations.cs#L55-L67)
- **What is wrong**: `episodes` has both `season_id` (FK to `seasons.id`) and a denormalized `season_number`.
- **Why it matters**: While `ShowSyncService` always sets both consistently, a composite FK `(show_id, season_number) REFERENCES seasons(show_id, season_number)` would enforce consistency at the schema level.

---

## 4. Security Audit

| ID | Severity | Vulnerability / Finding | Location | Mitigation |
|---|---|---|---|---|
| **SEC-01** | **High (P0)** | **IP Spoofing via Unconstrained `UseForwardedHeaders()` Bypasses Rate Limiting**: `ForwardedHeaders.XForwardedFor` is enabled without configuring `KnownProxies` or `KnownNetworks`. Because `HttpContext.Connection.RemoteIpAddress` is used as the partition key for the `auth` rate limiter (10 req/min on `/api/auth/login`, `/register`, `/forgot-password`), an attacker can send a random `X-Forwarded-For` header on every request to brute-force credentials or flood password-reset emails without ever hitting 429. | [EpisodeAlert.API/Program.cs](../backend/src/EpisodeAlert.API/Program.cs#L132-L133) | Configure `KnownNetworks` / `KnownProxies` from configuration (or only trust loopback/Docker bridge networks when `TrustProxy=true`), and set `ForwardLimit = 1`. |
| **SEC-02** | **High (P0)** | **Plaintext VAPID Private Key in `app_secrets` & Ephemeral DataProtection Key Ring**: When `WebPush:PrivateKey` is not provided via environment variables, `PushKeyProvider` stores `vapid_private_key` in plaintext in the `app_secrets` table. Additionally, `AddDataProtection()` does not persist keys to a shared volume or database, so password-reset tokens generated before a container restart become invalid immediately after restart. | [PushAndOutbox.cs](../backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs#L94-L98), [DependencyInjection.cs](../backend/src/EpisodeAlert.Infrastructure/DependencyInjection.cs#L33) | Persist the ASP.NET Core DataProtection key ring (e.g. `PersistKeysToDbContext<AppDbContext>()` or a mounted volume) and protect `app_secrets.value` using `IDataProtector`. |
| **SEC-03** | **Medium (P1)** | **SSRF / Arbitrary HTTPS Endpoint in Web Push Device Registration**: `RegisterDeviceRequestValidator` validates that `Endpoint` is any `https://` URL (`u.Scheme == Uri.UriSchemeHttps`). When a notification is dispatched, the Worker's `PushServiceClient` performs an HTTP POST to `device.PushEndpoint`. A malicious authenticated user could register an internal or third-party HTTPS URL (`https://internal-service.local/...` or `https://127.0.0.1:...`) and trigger the Worker to POST encrypted binary payloads to it via `/api/notifications/test`. | [Validators.cs](../backend/src/EpisodeAlert.Application/Validation/Validators.cs#L133-L135) | Reject loopback, private/RFC1918, link-local IPs, and non-allowlisted push hostnames (e.g., allow `*.push.services.mozilla.com`, `fcm.googleapis.com`, `*.notify.windows.com`, `*.push.apple.com`, plus configurable test hosts in non-Production). |
| **SEC-04** | **Medium (P1)** | **Hangfire Dashboard Unauthenticated in Non-Production Containers**: `EpisodeAlert.Worker` exposes `/hangfire` on port `5090` (`0.0.0.0:5090->8080/tcp` in `docker-compose.yml`) with `LocalDashboardAuth.Authorize() => true` whenever `Environment != Production` (and `docker-compose.yml` defaults `ASPNETCORE_ENVIRONMENT` to `Development`). Anyone able to reach port 5090 on the host network can trigger or delete jobs. | [EpisodeAlert.Worker/Program.cs](../backend/src/EpisodeAlert.Worker/Program.cs#L36-L37), [docker-compose.yml](../docker-compose.yml#L68) | Bind port 5090 to `127.0.0.1:5090:8080` in `docker-compose.yml` and check `context.GetHttpContext().Connection.RemoteIpAddress` in `LocalDashboardAuth`. |
| **SEC-05** | **Medium (P2)** | **Production Source Maps Exposed by Frontend Build**: `apps/web/vite.config.ts` sets `build: { sourcemap: true }`, and `apps/web/Dockerfile` copies the entire `dist/` folder (including `3.02 MB` `index-*.js.map` and `sw.js.map`) into the public nginx web root. | [apps/web/vite.config.ts](../apps/web/vite.config.ts#L63-L65) | Set `sourcemap: false` (or `'hidden'`) for production builds. |
| **SEC-06** | **Low (P3)** | **Missing Security Headers in `nginx.conf` and API**: Neither `apps/web/nginx.conf` nor `EpisodeAlert.API` sets `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: strict-origin-when-cross-origin`, or a `Content-Security-Policy`. | [apps/web/nginx.conf](../apps/web/nginx.conf) | Add standard security response headers in `nginx.conf` and API middleware. |

### Security Controls Verified Working
- **No tokens in `localStorage`**: Verified in `packages/api-client/src/client.ts` and `apps/web/src/lib/auth.tsx`—access tokens live strictly in memory (`private accessToken: string | null = null`), while refresh tokens use `HttpOnly; SameSite=Strict; Path=/api/auth` cookies. (`localStorage` only stores `ea_theme` and `ea_lang`).
- **Refresh Token Reuse Detection**: Verified in `AuthService.RefreshAsync`—reusing an already-rotated refresh token revokes the entire `FamilyId`.
- **CSRF Protection on Cookie Endpoints**: Verified by integration test—`POST /api/auth/refresh` and `/api/auth/logout` require `X-EpisodeAlert-Client: web` and return `403 Forbidden` without it.
- **IDOR Prevention**: All queries in `WatchlistService`, `ProgressService`, `NotificationSettingsService`, and `UserProfileService` scope queries by `currentUser.UserId` (verified by unit test `User_Cannot_Update_Or_Delete_Another_Users_Reminder_Rule`).
- **Password Hashing**: Handled by ASP.NET Core Identity's PBKDF2 (`PasswordHasher<ApplicationUser>`).

---

## 5. External API Integration Audit

### Genuine Implementation Verification
All three external provider integrations are **genuinely implemented** (no fake/mocked data in `Live` mode; `FixtureProviders.cs` is strictly gated behind `Providers:Mode=Fixtures` and throws `InvalidOperationException` if enabled in `Production`):

1. **TVmaze ([TvMazeProvider.cs](../backend/src/EpisodeAlert.Infrastructure/Providers/TvMaze/TvMazeProvider.cs))**:
   - Calls `search/shows?q=`, `shows/{id}?embed[]=episodes&embed[]=seasons`, `schedule?country={cc}&date={yyyy-MM-dd}`, `schedule/web?date={yyyy-MM-dd}`, and `lookup/shows?imdb=|thetvdb=`.
   - Correctly distinguishes network broadcasts (assigned to `show.Network.Country.Code`) from global streaming web-channel releases (`show.WebChannel` with `Country == null` → `WW`) and country-specific web channels.
   - Preserves exact UTC `airstamp` when `airtime` is known (`Confidence.High`), and falls back to `isTimeKnown = false` (`12:00Z` date-only marker, `Confidence.Medium`) when only `airdate` is provided.
2. **TMDB ([TmdbProvider.cs](../backend/src/EpisodeAlert.Infrastructure/Providers/Tmdb/TmdbProvider.cs))**:
   - Supports both v4 Bearer `ApiReadAccessToken` and v3 `ApiKey`.
   - Calls `search/tv`, `trending/tv/week`, `discover/tv`, `genre/tv/list`, `tv/{id}?append_to_response=external_ids`, `tv/{id}/season/{n}`, `tv/{id}/watch/providers`, and `find/{id}?external_source=`.
   - **Crucial Domain Rule Respected**: TMDB watch providers (`flatrate`, `free`, `ads`, `rent`, `buy`) are stored exclusively in `platform_availability` via `AvailabilitySyncService` and are **never** used to fabricate `episode_releases`. Furthermore, in `ShowSyncService.SyncShowAsync` (line 145), TMDB date-only episode releases (`Confidence.Low`) are only created when the show has **no** TVmaze or AniList schedule (`var createReleases = kind != ProviderKind.Tmdb || !hasPreciseSchedule;`).
3. **AniList ([AniListProvider.cs](../backend/src/EpisodeAlert.Infrastructure/Providers/AniList/AniListProvider.cs))**:
   - Executes real GraphQL `POST` queries against `https://graphql.anilist.co` for `Page.media` (search & browse) and `Media` (details, `studios`, `airingSchedule`, `nextAiringEpisode`).
   - Maps `airingAt` UNIX timestamps to exact UTC instants (`Confidence.High`) in the anime's `countryOfOrigin` (`JP`, `KR`, `CN`) and sets `HasPostAirEvidence = finished || (nextEp > ep)`.

### Provider Integration Issues Found

#### PROV-01 — `TokenBucketRateLimiter` Instances Are Never Disposed and Captured in Handler Factory Closure (Medium / P2)
- **Location**: [backend/src/EpisodeAlert.Infrastructure/DependencyInjection.cs](../backend/src/EpisodeAlert.Infrastructure/DependencyInjection.cs#L120-L137)
- **What is wrong**: `RateLimitingHandler` inherits `DelegatingHandler`. When `IHttpClientFactory` disposes expired handler chains every 2 minutes, `DelegatingHandler.Dispose(bool)` does not dispose the shared `RateLimiter` (nor should it, since the limiter must be shared across handler rotations), but `limiter` is created as a local variable rather than registered in DI as a keyed singleton, so it is never disposed on application shutdown.
- **Recommended solution**: Register each provider's `RateLimiter` in DI (or in a singleton dictionary disposed on host shutdown).

#### PROV-02 — `TmdbProvider.GetShowDetailsAsync` Only Syncs the Latest 5 Seasons (`MaxSeasonsPerSync = 5`) (Medium / P2)
- **Location**: [backend/src/EpisodeAlert.Infrastructure/Providers/Tmdb/TmdbProvider.cs](../backend/src/EpisodeAlert.Infrastructure/Providers/Tmdb/TmdbProvider.cs#L18-L78)
- **What is wrong**: `foreach (var season in seasons.OrderByDescending(s => s.SeasonNumber).Take(MaxSeasonsPerSync))` only fetches episode lists for the 5 highest-numbered seasons from TMDB.
- **Why it matters**: For a show imported via TMDB that is not linked to TVmaze and has more than 5 seasons, seasons 1..(N-5) appear in the UI season tabs with `(0)` episodes. (When linked to TVmaze, TVmaze's `embed[]=episodes` returns all seasons, masking the issue for most western shows).
- **Recommended solution**: Either fetch earlier seasons on demand when `GetEpisodesAsync(id, season)` sees 0 episodes for an existing `Season`, or increase the cap when importing.

#### PROV-03 — `ShowCatalogService.SearchAsync` Awaits Provider Tasks Sequentially in a Loop Instead of `Task.WhenAll` (Low / P2)
- **Location**: [backend/src/EpisodeAlert.Application/Features/Shows/ShowCatalogService.cs](../backend/src/EpisodeAlert.Application/Features/Shows/ShowCatalogService.cs#L35-L49)
- **What is wrong**: Although `tasks` are started before the `foreach` loop (so the HTTP calls do run concurrently), if the first task in the list is slow and the second task faults immediately, or when collecting results, using `foreach (var (provider, task) in tasks) { await task; }` is fine, **except** if a provider's `SearchAsync` does synchronous work before its first `await`. Wrapping each provider call in a helper `Task<(ProviderKind, IReadOnlyList<ProviderShowSummary>?, ProviderStatusDto)>` and awaiting `Task.WhenAll` is cleaner and guarantees parallel observation.

---

## 6. Background Job and Notification Audit

### Verification of Core Requirements
- **PostgreSQL as Source of Truth**: Verified. Scheduled reminders are persisted in `scheduled_notifications` (`ReminderScheduler`), moved to `notification_outbox` (`DueNotificationProcessor`), and recorded in `notification_history` (`OutboxDispatcher`). Hangfire is used purely as a trigger mechanism.
- **Transactional Outbox**: Verified. `DueNotificationProcessor.ProcessAsync` inserts `NotificationOutboxMessage` and updates `ScheduledNotification.Status = Enqueued` in a **single `db.SaveChangesAsync(ct)` transaction**. `OutboxStore.ClaimBatchAsync` uses `FOR UPDATE SKIP LOCKED` with a 5-minute lease (`next_attempt_at = now + lease`).
- **Timezone & DST Handling**: Verified by unit tests (`WholeDay_Offset_Preserves_Local_WallClock_Across_Dst_Boundary`, `QuietHours_Shifts_Due_Time_Before_Window_When_In_Future_Or_After_Window_Otherwise`).
- **Source-Specific Aired Verification**: Verified by unit & integration tests. Episodes are never auto-marked as aired solely because the clock passed `scheduled_at_utc`.

### Notification Engine Findings & Reliability Risks

#### NOTIF-01 — Race Condition Between Hangfire `due-notifications` Job and 5s Polling Loop in `DueNotificationProcessor` (High / P1)
- **Location**: [EpisodeAlert.Worker/Program.cs](../backend/src/EpisodeAlert.Worker/Program.cs#L95-L128), [NotificationProcessing.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs#L70-L128)
- **What is wrong**: As noted in `ARCH-01`, `DueNotificationProcessor.ProcessAsync` is called both by the 5-second background loop and by the 1-minute Hangfire job without a distributed lock or `FOR UPDATE SKIP LOCKED` on `scheduled_notifications`.
- **Impact**: Concurrent execution can select the same pending `scheduled_notifications` rows and throw a unique constraint violation on `ix_notification_outbox_idempotency_key`, causing the batch transaction to roll back and delaying delivery.
- **Recommended fix**: Remove `due-notifications` from Hangfire recurring jobs (since the 5-second hosted loop already runs it) OR remove `DueNotificationProcessor` from the 5-second loop and let only `[DisableConcurrentExecution]` Hangfire run it, or claim `scheduled_notifications` with `FOR UPDATE SKIP LOCKED`.

#### NOTIF-02 — `NotificationPreferences.PreferredChannels` Is Ignored for `UpcomingReminder` Rules (Medium / P2)
- **Location**: [ReminderScheduler.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/ReminderScheduler.cs#L48-L68), [NotificationProcessing.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs#L183-L185)
- **What is wrong**:
  1. Each `ReminderRule` has its own `NotificationChannel` (`in_app` or `web_push`).
  2. `NotificationPreferences` also has `PreferredChannels` (`text[]`). However, `PreferredChannels` is only checked for `Aired` and `ReleaseChanged` notifications (`NotificationProcessing.cs` line 49), while Settings UI does not even expose checkboxes for `PreferredChannels` (it only auto-adds `web_push` when a device is registered, and never removes `web_push` when the last device is deleted).
  3. In `OutboxDispatcher.DispatchOneAsync` (line 184), if `message.Channel == WebPush`, it delivers to `[InApp, WebPush]`. While having every push notification also appear in the in-app feed is good UX, if a user has `message.Channel == WebPush` and **zero active push devices** (e.g. they deleted their device), `WebPushNotificationChannel.DeliverAsync` returns `[]` and the outbox message is marked `Processed` (delivered only to `InApp`) without warning the user that their Web Push rule has no active device.

#### NOTIF-03 — `ReleaseEventNotifier.OnReleaseAiredAsync` Can Skip Users When Multiple Regional Releases Confirm at Different Times (Medium / P2)
- **Location**: [NotificationProcessing.cs](../backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs#L36-L38)
- **What is wrong**: In `CreateForFollowersAsync`, line 37 resolves the user's effective release across all releases of the episode (`var effective = ReleaseRegionResolver.Resolve(allReleases, ctx.PrimaryCountry, ctx.AdditionalCountries);`) and checks `if (effective?.Id != release.Id) continue;`. That is **correct** when the user's effective release is verified. However, if a show has a `TR` release (`Confidence.Medium`, date-only from TMDB) and a `WW` release (`Confidence.High`, exact time from TVmaze), `ReleaseRegionResolver` always prefers `TR` for a Turkish user because primary country beats worldwide regardless of confidence. If the `TR` TMDB release never gets `vote_count > 0`, it never confirms as aired, whereas the `WW` Netflix release confirms immediately—yet the Turkish user receives no aired notification.
- **Recommended fix**: In `ReleaseRegionResolver.Resolve`, a date-only `Confidence.Low` TMDB release inferred from `origin_country` should not shadow a `Confidence.High` `WW` release, or `TmdbProvider` should only emit a release for `origin_country` (which it does—so this only affects users whose primary country is the show's `origin_country`, e.g., `US`). For `US` users, if a show has both a `US` TMDB `Confidence.Low` release and a `WW` TVmaze `Confidence.High` release, `ShowSyncService` already skips creating TMDB releases when TVmaze is linked (`createReleases = kind != ProviderKind.Tmdb || !hasPreciseSchedule`). However, if TMDB was imported *first* and TVmaze was linked *later*, the old `Confidence.Low` TMDB release remains in `episode_releases` and wins over `WW` in `US`!
- **Recommended solution**: When a show gains a precise schedule source (TVmaze or AniList), delete or downgrade unconfirmed `Confidence.Low` TMDB releases for that show.

---

## 7. Frontend Code Quality Audit

### Architecture & TypeScript Quality
- **Strict TypeScript (`tsc -b`)**: Passes with **0 errors** across `tsconfig.app.json`, `tsconfig.sw.json`, `tsconfig.test.json`, and `tsconfig.node.json`.
- **ESLint (`eslint .`)**: Passes with **0 errors and 0 warnings**.
- **Prettier (`pnpm format:check`)**: Passes across all 59 workspace files.
- **Zero `any` types**: No `: any` or `as any` exists anywhere in `packages/shared-types`, `packages/api-client`, or `apps/web/src`.

### Frontend Code Issues Found

#### FE-01 — No Route-Level Code Splitting (`619.12 KB` Single JS Bundle) (Medium / P2)
- **Location**: [apps/web/src/App.tsx](../apps/web/src/App.tsx#L6-L18)
- **What is wrong**: All 11 page components (`LandingPage`, `DashboardPage`, `LoginPage`, `RegisterPage`, `ForgotPasswordPage`, `ResetPasswordPage`, `DiscoverPage`, `ShowDetailPage`, `MyShowsPage`, `CalendarPage`, `NotificationsPage`, `SettingsPage`) are statically imported in `App.tsx`.
- **Why it matters**: `vite build` emits a single `index-*.js` chunk of **619.12 KB** (185.03 KB gzip) and prints a `(!) Some chunks are larger than 500 kB after minification` warning.
- **Recommended solution**: Use `React.lazy` + `<Suspense>` for route components and configure `manualChunks` in `vite.config.ts` to separate `vendor` (React, Router, Query, i18next, date-fns).

#### FE-02 — `DiscoverPage.handleSelectShow` Has No `catch` Block for Failed Imports (High / P1)
- **Location**: [apps/web/src/features/discover/DiscoverPage.tsx](../apps/web/src/features/discover/DiscoverPage.tsx#L73-L84)
- **What is wrong**:
  ```tsx
  setImportingKey(show.sourceKey);
  try {
    const res = await api.shows.import(show.sourceKey);
    void navigate(`/shows/${res.id}`);
  } finally {
    setImportingKey(null);
  }
  ```
  If `POST /api/shows/import` fails (e.g., 503 `provider_unavailable` or network error), the promise rejection is unhandled (`onClick={(s) => void handleSelectShow(s)}`) and the user sees the spinner stop with **zero error feedback**.
- **Recommended solution**: Catch the error in `handleSelectShow` and render an error alert/toast on `DiscoverPage`.

#### FE-03 — `computeCountdown` in `EpisodeReleaseCard` Does Not Tick in Real Time and Uses `Date.now()` During Render (Low / P3)
- **Location**: [apps/web/src/components/shared.tsx](../apps/web/src/components/shared.tsx#L140-L202)
- **What is wrong**: `EpisodeReleaseCard` calls `computeCountdown(item.scheduledAtUtc, ...)` directly during render without a 60-second timer interval, so the `"in 25m"` badge only updates when TanStack Query refetches.
- **Recommended solution**: Add a lightweight `useNow(60_000)` hook so countdown badges under 24 hours tick every minute.

#### FE-04 — Unused Dependency `sonner` in `apps/web/package.json` (Low / P3)
- **Location**: [apps/web/package.json](../apps/web/package.json#L32)
- **What is wrong**: `sonner` is listed in `dependencies`, but no `<Toaster />` or `toast(...)` call is used in `src/` (Settings uses an inline status banner instead, and Watchlist/ShowDetail mutations have no toast feedback).
- **Recommended solution**: Mount `<Toaster />` in `App.tsx` and trigger toasts on follow/unfollow, rule creation, and import errors.

---

## 8. UI/UX Design Audit

### Inspection Methodology
The running application was inspected across all 10 routes (`/`, `/login`, `/register`, `/forgot-password`, `/reset-password`, `/discover`, `/shows/:id`, `/my-shows`, `/calendar`, `/notifications`, `/settings`) in both English (`en`) and Turkish (`tr`) and across desktop (`1280×800`) and mobile (`390×844`) viewports.

### What Is Good
- **Cohesive Dark-First Palette**: The CSS design tokens (`#0B0D12` primary background, `#121620` secondary surface, `#191F2B` cards, `#8B5CF6` violet primary, `#22D3EE` cyan accent) match the product specification and provide strong WCAG AA text contrast (`#F8FAFC` on `#191F2B` is ~14.8:1).
- **Accessible Status Indicators**: `ReleaseStatusBadge` ([shared.tsx](../apps/web/src/components/shared.tsx#L53-L70)) pairs color, border, distinct Lucide icon (`CalendarClock`, `CheckCircle2`, `AlertTriangle`, `HelpCircle`), and localized text label—never relying on color alone.
- **Tasteful Poster Fallbacks**: `PosterArtwork` renders a 2:3 aspect-ratio violet-to-cyan gradient card with the show's initial and title when `posterUrl` is null or fails to load, completely avoiding stock placeholder imagery.
- **Honest Data Presentation**: Demo titles display an amber `Demo data` / `Demo verisi` badge; unconfigured providers show an amber banner (`TMDB is not configured on this server; showing available sources`); date-only episodes clearly display `Time unknown` / `Saat bilinmiyor`; original broadcasts in other countries display `Original broadcast · JP`.

### Page-by-Page UI/UX Findings & Weaknesses

#### 1. Landing (`/`) & Auth Pages (`/login`, `/register`, `/forgot-password`, `/reset-password`)
- **Strengths**: Clean hero typography, instant `EN`/`TR` switcher in the top header, inline Zod validation errors, `role="alert"` server error banners.
- **Weaknesses**:
  - **UX-01 (Medium / P2)**: The landing page has no visual preview or interactive sample of the release calendar / countdown cards below the 3 feature cards, making it feel slightly sparse on large desktop monitors (`1440px+`).
  - **UX-02 (Low / P3)**: On `/reset-password`, the raw `Reset token` input field is visible and editable even when `?token=` is present in the URL query string. If `?token=` is already in the URL, the token field should be hidden (only shown if missing from the URL).

#### 2. Signed-In Home Dashboard (`/`)
- **Strengths**: Time-of-day localized greeting, region + IANA timezone subtitle, 3 quick-action cards, 2-column upcoming episode release grid with countdown badges, today's releases, and 6-column recently added poster grid.
- **Weaknesses**:
  - **UX-03 (Medium / P2)**: `new Date().getHours()` in `DashboardPage` ([DashboardPages.tsx](../apps/web/src/features/dashboard/DashboardPages.tsx#L118)) uses the **browser's OS timezone** rather than the user's configured `preferences.timeZone` to choose between "Good morning", "Good afternoon", and "Good evening".

#### 3. Discover (`/discover`) & Search Results
- **Strengths**: 250ms debounced search, `AbortSignal` request cancellation via TanStack Query, `All / TV Series / Anime` segmented control, Popular/Trending sort, genre & origin-country filters, and loading spinner overlay (`isImporting`) when clicking an unimported card.
- **Weaknesses**:
  - **UX-04 (High / P1)**: As noted in `FE-02`, if importing a search result fails, no error message is shown to the user.
  - **UX-05 (Medium / P2)**: Native `<select>` elements (`Select` in `primitives.tsx`) do not style their `<option>` popup list in dark mode on Windows Chrome/Edge without explicit `bg-[var(--bg-secondary)] text-[var(--text-main)]` on `<option>` elements or a custom Radix Select popover.
  - **UX-06 (Low / P3)**: No pagination controls ("Load more" / Next page) are exposed on the Popular TV / Popular Anime grids on `DiscoverPage` even though the API supports `page`.

#### 4. Show Detail (`/shows/:id`)
- **Strengths**: Hero backdrop with gradient fade, genre chips, follow/unfollow + favorite heart + tracking status selector, regional "Where to watch in {country}" card with JustWatch disclaimer and country switcher, upcoming releases card, season tabs with episode counts, per-episode release status badges, and watched toggles.
- **Weaknesses**:
  - **UX-07 (Medium / P2)**: No "Mark entire season as watched" button. Users catching up on a 24-episode anime season must click "Mark watched" 24 times individually.
  - **UX-08 (Low / P3)**: When `toggleProgressMutation` is in flight, the individual episode's "Mark watched" button is not disabled nor shows a pending indicator, allowing rapid double-clicks.

#### 5. My Shows / Watchlist (`/my-shows`)
- **Strengths**: Search within watchlist, sort by `A–Z`, `Next episode`, or `Recently added`, filter by `TV / Anime` and `Favorites only`, progress counter (`watched / total`), and next release preview.
- **Weaknesses**:
  - **UX-09 (Medium / P2)**: Clicking the red trash button (`Trash2`) immediately calls `unfollowMutation.mutate(showId)` without confirmation, even though `locales/en/common.json` and `locales/tr/common.json` define `actions.confirmRemove` (`"Remove from watchlist?"` / `"Takip listesinden kaldırılsın mı?"`).
  - **UX-10 (Low / P3)**: Search input on `MyShowsPage` is not debounced (`queryKey: ["watchlist", q, ...]`), firing an API request on every keystroke.

#### 6. Calendar (`/calendar`)
- **Strengths**: Supports **Month**, **Week**, and **Agenda** views; filters by region, content type, streaming platform, release status, "Followed shows only", and "Include original broadcasts"; groups events by local date in the user's configured IANA timezone.
- **Weaknesses**:
  - **UX-11 (High / P1)**: In **Month** view on mobile/tablet (`grid-cols-1 sm:grid-cols-2 lg:grid-cols-7`), a 35-to-42-day grid stacks vertically as 35 separate cards—including empty days with zero releases (`min-h-32`). On mobile screens (`< 1024px`), Month view requires excessive scrolling past empty day boxes; empty days on mobile should either collapse or mobile should default to Agenda/Week view.
  - **UX-12 (Medium / P2)**: The Month view grid lacks a dedicated 7-column weekday header row (`Mon Tue Wed Thu Fri Sat Sun`) above the grid on desktop (`lg:grid-cols-7`), instead repeating the short weekday inside every day cell.
  - **UX-13 (Medium / P2)**: `cursor` and calendar day cells (`startOfMonth(cursor)`, `format(day, "yyyy-MM-dd")`) are constructed using JavaScript `new Date()` in the browser's OS timezone rather than the user's configured `preferences.timeZone` for determining "today's highlight". Also, today's cell in the Month/Week grid has no visual highlight ring (e.g., `border-violet-500`) to distinguish today from other days.

#### 7. Notifications (`/notifications`)
- **Strengths**: 3 clear tabs (`Upcoming reminders`, `Notification history`, `Reminder rules`), unread indicator border (`border-violet-500/40`), "Mark all as read", quick preset buttons (`3 days`, `24 hours`, `2 hours`, `15 minutes`), and custom offset builder (`Minutes / Hours / Days` + `In-app / Browser Push`) with inline edit and enable/disable switch.
- **Weaknesses**:
  - **UX-14 (Low / P3)**: When clicking one of the 4 quick preset buttons (`addPreset(1440)`), if the user already has that exact rule, the server returns `409 duplicate_rule` and displays the error banner; disabling or badging already-added presets would be smoother.

#### 8. Settings (`/settings`)
- **Strengths**: Instant language (`EN`/`TR`) and theme (`Dark`/`Light`/`System`) toggles, primary country + additional countries chip picker, IANA timezone selector with "Detect automatically", notification master/aired/release-change/quiet-hours toggles, Web Push permission & subscription flow, "Send test notification", registered device list, inline reminder rules manager, display name update, and password change.
- **Weaknesses**:
  - **UX-15 (Medium / P2)**: `additionalCountries` chip picker in `SettingsPage.tsx` (line 368) hardcodes a 9-country array `["TR", "US", "GB", "DE", "JP", "KR", "FR", "CA", "AU"]` instead of letting the user add any of the 56 countries returned by `/api/regions`.
  - **UX-16 (Medium / P2)**: On mobile (`< 768px`), the bottom navigation bar has 5 items (`Home`, `Discover`, `My Shows`, `Calendar`, `Notifications`), while `Settings` is accessed via a gear icon in the mobile top header (`h-14`). That gear icon has padding `p-1.5` (`28×28px` touch target), which is below the recommended `44×44px` minimum mobile touch target size.

---

## 9. Performance Audit

### Measured Results
| Metric | Measured Value | Source / Method |
|---|---|---|
| **Frontend JS Bundle (`dist/assets/index-*.js`)** | **619.12 KB** raw / **185.03 KB** gzip | `vite build` output & `Get-ChildItem apps/web/dist` |
| **Frontend CSS Bundle (`dist/assets/index-*.css`)** | **39.64 KB** raw / **7.20 KB** gzip | `vite build` output |
| **Service Worker Bundle (`dist/sw.js`)** | **18.09 KB** raw / **5.91 KB** gzip | `vite build` output |
| **Production Source Maps in `dist/`** | **3,026.33 KB** (`index.js.map`) + **149.86 KB** (`sw.js.map`) | `Get-ChildItem apps/web/dist` |
| **Backend Unit Tests (12 tests)** | **945 ms – 1,000 ms** total | `dotnet test tests/EpisodeAlert.UnitTests` |
| **Backend Architecture Tests (6 tests)** | **460 ms – 899 ms** total | `dotnet test tests/EpisodeAlert.ArchitectureTests` |
| **Backend Integration Suite (Full Postgres Container + Migrations + 9 API Steps)** | **5.0 s – 7.0 s** total (including container startup) | `dotnet test tests/EpisodeAlert.IntegrationTests` |
| **Frontend Vitest Suite (5 integration tests)** | **2.12 s** test execution | `pnpm --filter @episodealert/web test` |

### Key Bottlenecks Identified
1. **Unbounded In-Memory Watchlist Loading (`BE-03`)**: `WatchlistService.GetAsync` loads all followed shows of a user into memory before paginating, and executes 3 aggregation queries across all `showIds` on every watchlist request.
2. **N+1 Follower Queries on Episode Airing (`BE-02`)**: `ReleaseEventNotifier.CreateForFollowersAsync` runs 4 sequential database queries per follower.
3. **Double Execution of `CalendarService.GetAsync` in `GetTodayAsync`**:
   - **Location**: [CalendarService.cs](../backend/src/EpisodeAlert.Application/Features/Calendar/CalendarService.cs#L139-L147)
   - `GetTodayAsync` calls `GetAsync` twice (`followedOnly: true, includeOriginal: true` and `followedOnly: false, includeOriginal: false`), executing `UserContextLoader.LoadAsync` **3 times** and querying `episode_releases` twice for the same date window.
4. **Monolithic Frontend Bundle (`FE-01`)**: 619 KB single JS chunk due to zero lazy-loaded routes.

---

## 10. Testing Audit

### Actual Test Execution Summary
All existing automated test suites were executed during this audit:

| Suite | Tooling | Tests Executed | Passed | Failed | Skipped |
|---|---|---|---|---|---|
| `EpisodeAlert.UnitTests` | xUnit + FluentAssertions + FakeTimeProvider | 12 | **12** | 0 | 0 |
| `EpisodeAlert.ArchitectureTests` | xUnit + NetArchTest | 6 | **6** | 0 | 0 |
| `EpisodeAlert.IntegrationTests` | xUnit + WebApplicationFactory + Testcontainers PostgreSQL 17 | 1 | **1** | 0 | 0 |
| `@episodealert/web` Unit/Component | Vitest + React Testing Library + MSW | 5 | **5** | 0 | 0 |
| `@episodealert/web` E2E (`journey.spec.ts`) | Playwright Chromium | 1 (defined & verified with `--list`) | — | — | — |
| `dotnet format --verify-no-changes` | .NET SDK 10 Formatter | Solution-wide | 0 | **Failed (exit -1)** | — |
| `eslint .` & `tsc -b` & `prettier --check .` | Frontend Static Analysis | Workspace-wide | **Passed (exit 0)** | 0 | — |

### Missing Test Coverage Identified
1. **TEST-01 — Refresh Token Reuse Detection & Lockout Not Covered by Integration Tests**: `AuthService.RefreshAsync` contains critical security logic that revokes an entire token family when a rotated token is reused, and locks out accounts after 8 failed logins, but neither scenario has an automated test.
2. **TEST-02 — Password Reset Flow (`forgot-password` / `reset-password` / `change-password`) Untested**: No unit or integration test exercises password reset token generation, validation, or session revocation on password reset.
3. **TEST-03 — Outbox Transient Failure Backoff & Device Expiration (`404`/`410`) Untested**: `WebPushNotificationChannel` deactivates devices on HTTP `404`/`410` and retries on `429`/`5xx` with exponential backoff (`NotificationOutboxMessage.ScheduleRetry`), but tests only cover the `201 Created` happy path.
4. **TEST-04 — Cross-Provider Deduplication in `ShowSyncService.ImportAsync` Untested**: Importing a TMDB show that shares an IMDb ID with an already-imported TVmaze show (or vice versa) is a core requirement, yet has no dedicated unit or integration test verifying that a single `Show` record is reused rather than duplicated.
5. **TEST-05 — `@episodealert/api-client` Single-Flight 401 Refresh Logic Untested**: `packages/api-client` has no unit test verifying that concurrent 401 responses share a single `POST /api/auth/refresh` request and retry once.

---

## 11. Developer Experience and DevOps Audit

### Findings

#### DEVOPS-01 — CI Workflow Fails on `dotnet format --verify-no-changes` and Does Not Run Playwright E2E Tests (Critical / P0)
- **Location**: [.github/workflows/ci.yml](../.github/workflows/ci.yml#L29)
- **What is wrong**:
  1. Step `Check formatting` (`dotnet format backend/EpisodeAlert.slnx --verify-no-changes`) currently fails with 25+ whitespace errors.
  2. `tests/e2e/journey.spec.ts` is never executed in `.github/workflows/ci.yml`.
- **Recommended solution**: Format the C# solution with `dotnet format` and add an E2E job in `ci.yml` (or configure `playwright.config.ts` `webServer` to launch the API with `Providers__Mode=Fixtures` and Vite preview).

#### DEVOPS-02 — `playwright.config.ts` Has No `webServer` Configuration (Medium / P2)
- **Location**: [apps/web/playwright.config.ts](../apps/web/playwright.config.ts)
- **What is wrong**: Running `pnpm --filter @episodealert/web test:e2e` requires a developer to manually start PostgreSQL, `EpisodeAlert.API` with `Providers__Mode=Fixtures`, and Vite on port 5173 in separate terminals first. Furthermore, when running against `docker compose up` (`http://localhost:8080`), `docker-compose.yml` runs with `Providers__Mode=Live` rather than `Fixtures`, so searching for `"Fixture"` in `journey.spec.ts` will only match if `Providers__Mode=Fixtures` is active.
- **Recommended solution**: Add a `webServer` array in `playwright.config.ts` (or a root `pnpm test:e2e` script) that automatically boots `EpisodeAlert.API` with `Providers__Mode=Fixtures` and the frontend server.

#### DEVOPS-03 — `docs/API.md` Documents `/openapi/v1.json`, While Swashbuckle Serves `/swagger/v1/swagger.json` (Low / P3)
- **Location**: [docs/API.md](../docs/API.md#L3), [EpisodeAlert.API/Program.cs](../backend/src/EpisodeAlert.API/Program.cs#L156)
- **What is wrong**: `docs/API.md` line 3 states `Interactive docs: /swagger (Development) and the OpenAPI document at /openapi/v1.json`, whereas `Program.cs` configures Swashbuckle at `/swagger/v1/swagger.json`.
- **Recommended solution**: Update `docs/API.md` (or add a route alias) so documentation matches the actual endpoint.

---

## 12. Prioritized Improvement Roadmap

### P0 — Critical (Fix Immediately Before Merge / Release)

| ID | Priority | Category | Location | Description & Impact | Recommended Fix | Complexity |
|---|---|---|---|---|---|---|
| **BE-01 / DEVOPS-01** | **P0** | Backend / CI | `backend/src/**/*.cs`, `.github/workflows/ci.yml` | `dotnet format backend/EpisodeAlert.slnx --verify-no-changes` fails with 25+ whitespace errors, breaking the GitHub Actions CI pipeline immediately. | Run `dotnet format backend/EpisodeAlert.slnx` and verify `--verify-no-changes` exits 0. | **Small** |
| **SEC-01** | **P0** | Security | `backend/src/EpisodeAlert.API/Program.cs:132-133` | Unconstrained `UseForwardedHeaders()` trusts `X-Forwarded-For` from any client, allowing attackers to spoof IPs and completely bypass the 10 req/min `auth` rate limiter. | Restrict `ForwardedHeadersOptions` to configured `KnownProxies`/`KnownNetworks` with `ForwardLimit = 1`, or only enable when `ReverseProxy:Enabled=true`. | **Small** |
| **SEC-02** | **P0** | Security | `backend/src/EpisodeAlert.Infrastructure/Notifications/PushAndOutbox.cs:94-98`, `DependencyInjection.cs:33` | Auto-generated VAPID private key is stored in plaintext in `app_secrets`; DataProtection key ring is in-memory only and lost on container restart. | Persist DataProtection keys (or encrypt `app_secrets` values with `IDataProtector` backed by a persisted key ring). | **Medium** |

### P1 — High (Reliability, Data Integrity, Security & Core UX)

| ID | Priority | Category | Location | Description & Impact | Recommended Fix | Complexity |
|---|---|---|---|---|---|---|
| **ARCH-01 / NOTIF-01** | **P1** | Worker / Notifications | `backend/src/EpisodeAlert.Worker/Program.cs:95-128`, `NotificationProcessing.cs:70-128` | `DueNotificationProcessor.ProcessAsync` is executed concurrently by both the 5-second worker loop and the 1-minute Hangfire job without row locking, causing `DbUpdateException` rollbacks on `notification_outbox.idempotency_key`. | Claim `scheduled_notifications` using `FOR UPDATE SKIP LOCKED` or run `DueNotificationProcessor` from a single concurrency-guarded runner. | **Small** |
| **BE-02** | **P1** | Performance / DB | `backend/src/EpisodeAlert.Application/Features/Notifications/NotificationProcessing.cs:29-60` | `ReleaseEventNotifier.CreateForFollowersAsync` executes 4 sequential DB queries inside `foreach (var userId in followers)` (4,000+ queries when an episode with 1,000 followers airs). | Batch-load `NotificationPreferences`, `UserPreferences`, `UserRegions`, and existing `IdempotencyKey`s for all `followers` before the loop. | **Medium** |
| **BE-03** | **P1** | Performance / DB | `backend/src/EpisodeAlert.Application/Features/Shows/ShowQueries.cs:140-170` | `WatchlistService.GetAsync` loads the user's entire watchlist into memory before paginating, and uses `.ToLower().Contains()` instead of `EF.Functions.ILike` (bypassing the `pg_trgm` GIN index). | Paginate in SQL where possible, use `EF.Functions.ILike` on relational databases, and only compute `NextReleasesAsync`/counts for the current page's `showIds`. | **Medium** |
| **BE-04** | **P1** | Database Integrity | `backend/src/EpisodeAlert.Application/Features/Users/UserProfileService.cs:65-79` | `UpdateRegionsAsync` deletes all user regions in one `SaveChangesAsync` and inserts the new regions in a second `SaveChangesAsync` without a transaction. | Wrap both `SaveChangesAsync` calls in `await using var tx = await db.Database.BeginTransactionAsync(ct);`. | **Small** |
| **SEC-03** | **P1** | Security (SSRF) | `backend/src/EpisodeAlert.Application/Validation/Validators.cs:133-135` | `RegisterDeviceRequestValidator` accepts any `https://` URL as a Web Push endpoint, allowing SSRF POSTs from the Worker via `/api/notifications/test`. | Validate the endpoint host against private/loopback IP ranges and an allowlist of Web Push service domains. | **Small** |
| **SEC-04** | **P1** | Security | `backend/src/EpisodeAlert.Worker/Program.cs:36`, `docker-compose.yml:68` | Hangfire Dashboard on port `5090` is exposed on `0.0.0.0` with `Authorize() => true` in `Development` (the default in `docker-compose.yml`). | Bind port `5090` to `127.0.0.1:5090:8080` in `docker-compose.yml` and restrict `LocalDashboardAuth` to loopback/private requests or require basic auth. | **Small** |
| **FE-02 / UX-04** | **P1** | Frontend / UX | `apps/web/src/features/discover/DiscoverPage.tsx:73-84` | Clicking an unimported search result calls `api.shows.import` with `try / finally` and no `catch`, silently swallowing errors with zero user feedback. | Catch `ApiError` and display an error banner/toast when import fails. | **Small** |
| **UX-11** | **P1** | UI/UX (Mobile) | `apps/web/src/features/calendar/CalendarPage.tsx:266-322` | Month view on mobile (`< 1024px`) renders 35–42 `min-h-32` day cards stacked vertically, forcing users to scroll through dozens of empty day boxes. | Compact empty days on `< lg` viewports, add a 7-column desktop weekday header, and highlight today's date cell. | **Medium** |

### P2 — Medium (Performance, Maintainability, Testing & UX Polish)

| ID | Priority | Category | Location | Description & Impact | Recommended Fix | Complexity |
|---|---|---|---|---|---|---|
| **FE-01** | **P2** | Frontend Perf | `apps/web/src/App.tsx:6-18`, `vite.config.ts` | No route-level code splitting; single `619.12 KB` JS bundle triggers Vite chunk size warning. | Lazy-load routes with `React.lazy` + `<Suspense>` and add `manualChunks` in `vite.config.ts`. | **Small** |
| **SEC-05** | **P2** | Security / Perf | `apps/web/vite.config.ts:63-65` | `sourcemap: true` ships `3.17 MB` of `.map` files in the production nginx container. | Disable or hide sourcemaps in production builds. | **Small** |
| **PROV-01** | **P2** | Backend / Memory | `backend/src/EpisodeAlert.Infrastructure/DependencyInjection.cs:120-137` | `TokenBucketRateLimiter` instances are created as local variables captured in handler closures and never disposed on shutdown. | Register provider rate limiters in DI as singletons so the container disposes them cleanly. | **Small** |
| **PROV-02** | **P2** | Providers | `backend/src/EpisodeAlert.Infrastructure/Providers/Tmdb/TmdbProvider.cs:18,74` | `MaxSeasonsPerSync = 5` leaves older seasons of TMDB-only shows with 0 episodes. | Fetch missing season episodes on demand in `ShowQueries.GetEpisodesAsync` or increase the sync limit. | **Medium** |
| **NOTIF-03** | **P2** | Notifications | `backend/src/EpisodeAlert.Application/Features/Shows/ShowSyncService.cs:145` | If a show is imported via TMDB first and linked to TVmaze later, stale `Confidence.Low` TMDB releases remain in `episode_releases` and can shadow `WW` releases in `origin_country`. | Prune unconfirmed `Confidence.Low` TMDB releases when a show has TVmaze/AniList releases. | **Small** |
| **DB-01** | **P2** | Database | `backend/src/EpisodeAlert.Infrastructure/Persistence/AppDbContext.cs:59-63` | `EmailIndex` on `users(normalized_email)` is non-unique in the migration. | Mark `EmailIndex` unique in `AppDbContext.OnModelCreating` and add a migration. | **Small** |
| **UX-05** | **P2** | UI/UX | `apps/web/src/components/ui/primitives.tsx:52-66` | Native `<select>` dropdown popup lists render with light OS backgrounds on Windows browsers in dark mode. | Add explicit dark/light classes on `<option>` elements (`bg-[var(--bg-secondary)] text-[var(--text-main)]`). | **Small** |
| **UX-07** | **P2** | UI/UX | `apps/web/src/features/shows/ShowPages.tsx:277-357` | Users cannot mark an entire season as watched at once. | Add a "Mark season watched" action on `ShowDetailPage` (and batch endpoint or sequential call). | **Medium** |
| **UX-09** | **P2** | UI/UX | `apps/web/src/features/shows/ShowPages.tsx:480-487` | Clicking the trash button on `MyShowsPage` immediately unfollows a show without confirmation (`common:actions.confirmRemove` is unused). | Confirm before unfollowing on `MyShowsPage` and show a toast notification. | **Small** |
| **UX-15** | **P2** | UI/UX | `apps/web/src/features/settings/SettingsPage.tsx:368` | Additional countries selector in Settings hardcodes 9 country codes instead of using `regionsQuery.data`. | Allow adding any supported country from `regionsQuery.data` to `additionalRegions`. | **Small** |
| **UX-16** | **P2** | Accessibility / Mobile | `apps/web/src/components/layout.tsx:114-120` | Mobile Settings gear button has a `28×28px` touch target (`p-1.5`). | Increase mobile header icon button size to `h-10 w-10` (`40×40px+`). | **Small** |
| **TEST-01..05** | **P2** | QA / Testing | `backend/tests/*`, `apps/web/tests/*`, `packages/api-client` | Missing automated tests for refresh-token reuse revocation, password reset, outbox backoff/410 device expiry, cross-provider deduplication, and `api-client` 401 single-flight refresh. | Add unit and integration tests covering these 5 scenarios. | **Medium** |
| **DEVOPS-02** | **P2** | DevOps / E2E | `apps/web/playwright.config.ts` | Playwright has no `webServer` block and is not run in GitHub Actions CI. | Configure `webServer` in `playwright.config.ts` to auto-start the API (`Providers__Mode=Fixtures`) and web server, and add a Playwright step to `ci.yml`. | **Medium** |

### P3 — Low (Polish, Code Organization & Minor Enhancements)

| ID | Priority | Category | Location | Description & Impact | Recommended Fix | Complexity |
|---|---|---|---|---|---|---|
| **ARCH-03** | **P3** | Maintainability | `Controllers.cs`, `Dtos.cs`, `SyncServices.cs`, `ShowPages.tsx` | Multiple classes/controllers/pages grouped into single files. | Split into one primary type per file. | **Medium** |
| **SEC-06** | **P3** | Security Headers | `apps/web/nginx.conf`, `EpisodeAlert.API/Program.cs` | Missing `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, and `CSP` headers. | Add security headers to `nginx.conf` and API middleware. | **Small** |
| **FE-03 / FE-04** | **P3** | Frontend Polish | `apps/web/src/components/shared.tsx`, `App.tsx` | Countdown badge does not tick every minute while page is open; `sonner` package is installed but unused. | Add a 60s clock hook for countdowns and wire `sonner` toasts for user mutations. | **Small** |
| **UX-02 / UX-03 / UX-10** | **P3** | UX Polish | `AuthPages.tsx`, `DashboardPages.tsx`, `ShowPages.tsx` | Reset token field shown even when in URL; dashboard greeting uses OS timezone instead of `preferences.timeZone`; `MyShowsPage` search is not debounced. | Hide token input when `?token=` is present; compute greeting hour via `Intl.DateTimeFormat` in `preferences.timeZone`; debounce watchlist search by 250ms. | **Small** |
| **DEVOPS-03** | **P3** | Documentation | `docs/API.md:3` | Documents `/openapi/v1.json` instead of `/swagger/v1/swagger.json`. | Update `docs/API.md` line 3 to `/swagger/v1/swagger.json`. | **Small** |

---

## 13. Overall Scorecard

| Category | Score (1–10) | Justification |
|---|---|---|
| **Architecture** | **8.5 / 10** | Clean modular monolith + worker separation, strict dependency rules enforced by NetArchTest, zero provider model leakage. Deducted 1.5 points for duplicate due-notification scheduling between Hangfire and the 5s loop (`ARCH-01`) and multi-class file bundling (`ARCH-03`). |
| **Backend Code Quality** | **7.5 / 10** | Idiomatic .NET 10, strong domain services, clean validation and ProblemDetails mapping. Deducted 2.5 points for `dotnet format` CI failure (`BE-01`), N+1 follower queries (`BE-02`), in-memory watchlist pagination (`BE-03`), and non-transactional region updates (`BE-04`). |
| **Frontend Code Quality** | **8.0 / 10** | Strict TypeScript (`0` errors, `0` `any`), clean ESLint/Prettier, well-designed `@episodealert/api-client` with single-flight refresh. Deducted 2.0 points for missing route code-splitting (`FE-01`), unhandled import errors on Discover (`FE-02`), and unused `sonner` toast integration (`FE-04`). |
| **Database Design** | **9.0 / 10** | Normalized 25-table PostgreSQL schema, `timestamptz` everywhere, `pg_trgm` GIN index, partial unique index on primary region, composite unique constraints, `NULLS NOT DISTINCT` on notification history. Deducted 1.0 point for non-unique `EmailIndex` (`DB-01`) and missing optional FKs on history/outbox (`DB-02`). |
| **Security** | **7.0 / 10** | Memory-only JWTs, rotating `HttpOnly; SameSite=Strict` refresh cookies, token family reuse revocation, CSRF client header, and strict IDOR scoping are excellent. Deducted 3.0 points for unconstrained `UseForwardedHeaders()` allowing rate-limit bypass (`SEC-01`), plaintext VAPID private key in `app_secrets` (`SEC-02`), and unvalidated Web Push endpoint hosts (`SEC-03`). |
| **API Integration** | **8.5 / 10** | Genuine TVmaze, TMDB, and AniList adapters with Polly resilience, token-bucket rate limiting, cross-ID deduplication, and strict separation of streaming availability vs. release schedules. Deducted 1.5 points for 5-season TMDB cap (`PROV-02`) and undisposed rate limiters (`PROV-01`). |
| **Notification Reliability** | **8.0 / 10** | Accurate DST/timezone/quiet-hours math, source-specific aired verification, PostgreSQL source-of-truth, and `FOR UPDATE SKIP LOCKED` outbox. Deducted 2.0 points for the concurrent `DueNotificationProcessor` race (`NOTIF-01`) and stale TMDB low-confidence release shadowing (`NOTIF-03`). |
| **UI/UX** | **7.8 / 10** | Cohesive dark-first aesthetic, accessible status badges (color + icon + text), complete English & Turkish localization, honest uncertainty badges. Deducted 2.2 points for mobile Month calendar vertical scrolling (`UX-11`), unconfirmed watchlist deletion (`UX-09`), hardcoded 9 additional countries in Settings (`UX-15`), and native `<select>` popup styling (`UX-05`). |
| **Performance** | **7.2 / 10** | Fast in-memory provider caching and indexed SQL queries for most endpoints, but penalized for `WatchlistService` full-table in-memory pagination (`BE-03`), `ReleaseEventNotifier` N+1 loop (`BE-02`), double calendar query in `GetTodayAsync`, and a 619 KB single JS bundle (`FE-01`). |
| **Testing** | **8.0 / 10** | 24 automated tests passing across Unit (12), Architecture (6), real Testcontainers PostgreSQL Integration (1 comprehensive 9-step flow), and Frontend RTL/MSW (5), plus Playwright E2E spec. Deducted 2.0 points for missing negative/edge-case tests (`TEST-01..05`) and Playwright not wired into CI. |
| **DevOps** | **7.5 / 10** | Working 4-container `docker-compose.yml` with health checks, multi-stage Dockerfiles, `.dockerignore`, and GitHub Actions workflow. Deducted 2.5 points because `dotnet format --verify-no-changes` currently fails in CI (`DEVOPS-01`) and Playwright `webServer` is not automated (`DEVOPS-02`). |
| **Maintainability** | **8.2 / 10** | Clear documentation (`docs/*.md`), shared TypeScript contracts, and small focused domain services make the codebase easy to reason about. Splitting multi-class files (`ARCH-03`) and fixing formatting (`BE-01`) will bring this to 9+. |
| **Overall Average** | **7.93 / 10** | **Strong, authentic MVP foundation with clear, actionable P0/P1 items before production release.** |
