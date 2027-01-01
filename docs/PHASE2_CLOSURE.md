# EpisodeAlert — Phase 2 Official Closure Report

> [!NOTE]
> **Historical Phase 2 closure snapshot.** This document records the state accepted at Phase 2 close (`2026-11-22`). For current product status, shipped post-Phase-2 milestones, and upcoming priorities, see the canonical [PRODUCT_ROADMAP.md](PRODUCT_ROADMAP.md).

**Status:** **ACCEPTED & CLOSED**  
**Branch:** `phase2/m2.1-m2.3`  
**Phase 1 Baseline:** `phase1-security-reliability-v1` (`dd441d6`)  
**Remote CI Verification Run:** Archived pre-public CI verification run (PASS)  
**Closure Date:** 2026-11-22

---

## 1. Executive Summary

Phase 2 of EpisodeAlert focused on frontend performance and UX polish, core product and provider data completeness, automated full-stack testing and CI integration, and codebase maintainability through structural refactoring — while preserving every Phase 1 security and reliability safeguard.

All four Phase 2 milestones have been implemented, verified against full regression suites, independently audited where required, and formally accepted:

| Milestone | Scope | Status |
| --- | --- | --- |
| **M2.1** | Frontend Performance, Security Hygiene & Core UX Polish | **ACCEPTED** |
| **M2.2** | Core Product Completeness & Backend/Notification Polish (+ Audit Remediation) | **ACCEPTED** |
| **M2.3** | Automated QA Hardening & CI E2E Pipeline (+ Remote GitHub Actions Run) | **ACCEPTED** |
| **M2.4** | Codebase Maintainability & Modularity (+ Independent Read-Only Review & Remediation) | **ACCEPTED** |

---

## 2. Milestone Summary

### M2.1 — Frontend Performance, Security Hygiene & Core UX
- **Route-level lazy loading & chunk recovery (`P2-FE-01`):** Converted route pages to `React.lazy` wrapped in `lazyWithRetry` and `ChunkErrorBoundary` (`apps/web/src/lib/lazy.tsx`) with safe `sessionStorage` handling, reload-loop protection, and application-owned Service Worker cache cleanup.
- **Production source map hardening (`P2-FE-01`):** Set `build.sourcemap: false` in `apps/web/vite.config.ts` so `.map` files are never shipped in production bundles.
- **UX, timezone, calendar, notification & settings improvements (`P2-FE-02`, `P2-UX-01`, `P2-UX-02`, `P2-UX-03`):**
  - Mounted global Sonner `<Toaster />` and added explicit error handling on failed Discover show imports.
  - Built timezone-accurate local date keys using `Intl.DateTimeFormat.formatToParts()` in `preferences.timeZone` (including DST boundaries) and preserved the 7-column calendar grid on mobile with compact empty cells.
  - Added explicit keyboard-accessible (`Esc`) unfollow confirmation and 250ms debounced search on `MyShowsPage`, dark-mode `<select>` contrast styling, and 40px+ mobile touch targets.
  - Replaced hardcoded additional countries in `SettingsPage` with the full supported regions list, added timezone-aware Dashboard greetings, live countdown updates, and hid the raw reset token field when `?token=` is present in the URL.
- **Frontend regression coverage:** Added `apps/web/tests/m21.test.tsx` (8 tests) alongside the 5 existing `apps/web/tests/app.test.tsx` integration tests.

### M2.2 — Core Product & Data Completeness
- **Batch season progress (`P2-PROD-01`):** Added transactional, idempotent `PUT` and `DELETE /api/shows/{id}/seasons/{seasonNumber}/progress` endpoints enforcing strict `currentUser.UserId` ownership, preserving existing `WatchedAt` values, preventing duplicates, and exposing a **Mark season watched / Unmark season watched** control on `ShowDetailPage` and `@episodealert/api-client`.
- **TMDB on-demand season synchronization (`P2-PROV-01`):** Added `GetSeasonEpisodesAsync` to `ITmdbProvider`/`TmdbProvider` and lazy season synchronization in `ShowQueries.GetEpisodesAsync` backed by `TmdbSeasonSyncCoordinator` and `TmdbSeasonSyncService`.
- **Cross-provider release reconciliation (`P2-NOTIF-01`):** Implemented transactional, idempotent pruning of unconfirmed (`Scheduled`/`Delayed`/`Unknown`) `Confidence.Low` TMDB placeholder releases when a precise schedule provider (`TVmaze` or `AniList`) is linked, preserving `AiredConfirmed` releases, `Sent`/`Enqueued` scheduled notifications, and all `notification_history` records, while cancelling obsolete pending reminders and re-anchoring via `ReminderScheduler.ReconcileEpisodesAsync`.
- **WebPush device warning (`P2-NOTIF-01`):** Added an accessible `role="alert"` warning banner on `NotificationsPage` (Rules tab) linking to `/settings` when enabled `web_push` rules exist with zero active push devices.
- **Calendar single-pass optimization (`P2-PERF-01`):** Refactored `CalendarService.GetTodayAsync` to load `UserContext`, `episode_releases`, `UserShows`, and `UserEpisodeProgress` in a single pass with in-memory followed vs. regional partitioning.
- **Independent M2.2 audit remediation:**
  - Fixed PostgreSQL `25P02` transaction poisoning by adding savepoint create/rollback/release handling and targeted ChangeTracker detachment for `23505` unique-constraint collisions in `ReminderScheduler.ReconcileUserAsync` and `ReleaseEventNotifier.CreateForFollowersAsync`.
  - Replaced the empty-season cache in `TmdbSeasonSyncCoordinator` with a strictly bounded $O(1)$ cache capped at `MaxTrackedEmptyEntries` (`1024` default).
  - Isolated shared single-flight TMDB season sync execution into an independent `AsyncServiceScope` via `TmdbSeasonSyncService` and `IServiceScopeFactory` so initiating caller cancellation cannot dispose the `AppDbContext` used by other active waiters.

### M2.3 — Integration & E2E Testing
- **Authentication & authorization integration coverage (`P2-QA-01`):** Added PostgreSQL 17 integration tests (`backend/tests/EpisodeAlert.IntegrationTests/MilestoneM23IntegrationTests.cs`) verifying refresh-token rotation and reuse family revocation, CSRF `X-EpisodeAlert-Client` header enforcement, 8-attempt account lockout, password reset with full session revocation, and non-enumerating forgot-password responses.
- **Provider import & deduplication tests (`P2-QA-01`):** Verified TMDB↔TVmaze cross-provider deduplication via IMDb cross-references and invalid source-key handling.
- **API documentation path fix (`P2-DEVOPS-01`):** Corrected `docs/API.md` OpenAPI path from `/openapi/v1.json` to `/swagger/v1/swagger.json` and added an integration test verifying `200 OK` response at `/swagger/v1/swagger.json`.
- **API-client tests (`P2-QA-01`):** Added `packages/api-client/tests/client.test.ts` (4 Vitest tests) covering single-flight concurrent 401 token refresh, failed refresh session clearing, anonymous 401 non-refresh, query string serialization, `204 No Content`, and RFC 7807 `ProblemDetails` + `Retry-After` parsing.
- **Playwright E2E & isolated PostgreSQL 17 stack (`P2-DEVOPS-01`):** Added `docker-compose.e2e.yml` (ephemeral `postgres:17-alpine` on `tmpfs`, `Providers__Mode=Fixtures` API, built Nginx PWA on `127.0.0.1:18080`) and expanded `apps/web/tests/e2e/journey.spec.ts` covering authentication → discovery → import → watchlist & batch season progress → calendar → notifications & quiet hours persistence.
- **GitHub Actions CI verification:** Updated `.github/workflows/ci.yml` with `@episodealert/api-client` checks, `e2e` job (`needs: [backend, frontend]`), failure artifact/log collection, and `if: always()` Docker Compose teardown. Verified via archived pre-public CI verification run (PASS).

### M2.4 — Maintainability Refactoring
- **Controller extraction:** Split `backend/src/EpisodeAlert.API/Controllers/Controllers.cs` into 8 individual controller files (`AuthController.cs`, `UsersController.cs`, `RegionsController.cs`, `ShowsController.cs`, `EpisodesController.cs`, `CalendarController.cs`, `PlatformsController.cs`, `NotificationsController.cs`).
- **DTO extraction:** Split `backend/src/EpisodeAlert.Application/Contracts/Dtos.cs` into 47 individual DTO record files organized under feature folders (`Auth/`, `Users/`, `Shows/`, `Progress/`, `Platforms/`, `Calendar/`, `Notifications/`, `Common/`) while preserving `namespace EpisodeAlert.Application.Contracts;`.
- **Service extraction:** Split `backend/src/EpisodeAlert.Application/Features/SyncServices.cs` into 6 individual service files (`AvailabilitySyncService.cs`, `PlatformService.cs`, `ScheduleSyncService.cs`, `FollowedShowsSyncService.cs`, `ReleaseVerificationService.cs`, `CleanupService.cs`) preserving constructors, namespaces, and DI registrations.
- **Frontend page extraction:** Split `apps/web/src/features/shows/ShowPages.tsx` into `ShowDetailPage.tsx` and `MyShowsPage.tsx`, updating lazy imports in `apps/web/src/App.tsx`.
- **Cleanup & independent review:** Removed all 4 original monolithic files (`Controllers.cs`, `Dtos.cs`, `SyncServices.cs`, and `ShowPages.tsx`), verified exact behavioral preservation in an independent read-only review, and completed final remediation.

---

## 3. Final Verification Results

| Check | Result |
| --- | --- |
| Backend formatting (`dotnet format backend/EpisodeAlert.slnx --verify-no-changes`) | **PASS** |
| Backend Release build (`dotnet build backend/EpisodeAlert.slnx -c Release --no-incremental`) | **PASS** (`0` warnings, `0` errors) |
| Backend Architecture tests (`EpisodeAlert.ArchitectureTests`) | **6 / 6 PASS** |
| Backend Unit tests (`EpisodeAlert.UnitTests`) | **67 / 67 PASS** |
| Backend PostgreSQL 17 Integration tests (`EpisodeAlert.IntegrationTests`) | **17 / 17 PASS** |
| **Total Backend Tests** | **90 / 90 PASS** |
| Frontend formatting (`pnpm format:check`) | **PASS** |
| Frontend ESLint (`pnpm --filter @episodealert/web lint`) | **PASS** |
| Frontend & API-client TypeScript (`tsc --noEmit` & `tsc -b`) | **PASS** |
| API-client Vitest (`pnpm --filter @episodealert/api-client test`) | **4 / 4 PASS** |
| Frontend Vitest (`pnpm --filter @episodealert/web test`) | **16 / 16 PASS** |
| Frontend production build (`pnpm --filter @episodealert/web build`) | **PASS** (separate `ShowDetailPage` and `MyShowsPage` lazy chunks; zero `.map` files) |
| Playwright E2E (`E2E_BASE_URL=http://127.0.0.1:18080 pnpm --filter @episodealert/web test:e2e`) | **1 / 1 PASS** (clean `docker compose ... down -v` teardown) |
| Remote GitHub Actions CI (`phase2/m2.1-m2.3`) | **PASS** (archived pre-public CI verification run) |

---

## 4. Preserved Safeguards & Documented Operational Limitations

All Phase 1 and Phase 2 security and reliability controls remain intact and verified:

- **Authentication & CSRF protections:** In-memory JWT access tokens, `HttpOnly`/`SameSite=Strict` refresh cookies, `X-EpisodeAlert-Client` CSRF header enforcement, refresh-token reuse family revocation, 8-attempt account lockout, and password-reset session revocation.
- **DataProtection key encryption & rotation:** Persisted in PostgreSQL with X.509 certificate protection and multi-certificate decryption rotation support.
- **Outbox reliability & crash recovery:** Transactional outbox claiming, stale `enqueued` lease recovery, and per-device delivery persistence.
- **WebPush SSRF protections:** Strict HTTPS/port validation, IPv4/IPv6 private/link-local/metadata blocking, non-redirecting `SocketsHttpHandler`, and DNS-rebinding permanent failure classification.
- **Notification idempotency & history:** Unique `(outbox_id, channel, device_id)` index and savepoint-protected `23505` recovery inside explicit transactions.
- **Cross-provider reconciliation safety:** `AiredConfirmed` releases, `Sent`/`Enqueued` scheduled notifications, and `notification_history` records are never deleted.
- **TMDB season synchronization protections:** Per-`(showId, seasonNumber)` single-flight coalescing, bounded $O(1)$ empty-season TTL cache, non-caching of transient errors, and independent DI scope lifetime.
- **Lazy chunk recovery:** `lazyWithRetry` and `ChunkErrorBoundary` with app-owned cache cleanup.

**Retained Operational Limitations (Unchanged from Phase 1 Acceptance):**
1. **WebPush at-least-once delivery guarantee:** The irreducible post-provider-acceptance / pre-database-commit crash window remains an inherent distributed-systems limitation of WebPush delivery (since push services do not provide universal idempotency keys).
2. **Production DataProtection certificate requirement:** Production deployments must supply, persist, and rotate X.509 DataProtection certificates per the Phase 1 operational runbook; losing all decryption certificates renders existing protected secrets unreadable.

---

## 5. Deferred Scope (Not Included in Phase 2)

The following optional enhancements were explicitly deferred **at Phase 2 close** (`2026-11-22`). Post-Phase-2 updates are annotated inline for traceability:

- Email notification channel (`INotificationChannel` via SMTP) — *Shipped post-Phase-2 (PRs #39–#47)*
- iCalendar (`.ics`) personal subscription feed — *Shipped post-Phase-2 (M3.3)*
- Watchlist JSON import/export — *Shipped post-Phase-2 (M3.3 export / backup import)*
- OpenTelemetry / Prometheus `/metrics` endpoint — *Still deferred / not implemented*
- Optional foreign-key cleanup (`DB-02`) — *Still deferred*
- `CleanupService` relational store abstraction (`ARCH-02`) beyond the approved M2.4 file extraction — *Still deferred*
