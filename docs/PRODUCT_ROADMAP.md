# EpisodeAlert — Product Roadmap

> **Canonical current product roadmap.**
>
> **Baseline:** `main` at `3b6ead249c0252a1a43cfdf603143a3d9be04381` (post-PR #48).
>
> This document supersedes [PHASE2_ROADMAP.md](PHASE2_ROADMAP.md) and [PHASE2_CLOSURE.md](PHASE2_CLOSURE.md) for current product status and post-Phase-2 direction. Historical Phase 2 records are preserved intact in those files.

No release dates or arbitrary deadlines are committed here.

---

## Status Legend

| Status | Meaning |
|---|---|
| **Shipped** | Implemented on `main` with automated test coverage verified in the repository. |
| **Partially shipped** | Core capability is on `main`, with explicitly scoped gaps noted. |
| **Planned** | Committed next milestone with approved scope. |
| **Deferred** | Explicitly out of scope for the current cycle; revisit on separate approval. |
| **Needs product decision** | Requires prioritization or scope confirmation before implementation begins. |

---

## Shipped Milestones & Tracks

| Milestone / Track | Status | Summary | Primary Evidence |
|---|---|---|---|
| **Phase 2 (M2.1–M2.4)** | **Shipped** | Route-level lazy loading & chunk recovery, mobile calendar & timezone polish, batch season progress, on-demand TMDB season sync, cross-provider release reconciliation, Playwright E2E in CI, monolithic file splits. | [PHASE2_CLOSURE.md](PHASE2_CLOSURE.md) |
| **M3.1** | **Shipped** | Up Next queue, Watchlist status filtering & pagination, Discover pagination. | `apps/web/tests/m31.test.tsx`, `MilestoneM31IntegrationTests.cs` |
| **M3.2** | **Shipped** | Per-show notification mute and status-aware reminder handling. | `apps/web/tests/m32.test.tsx`, `MilestoneM32IntegrationTests.cs`, migration `20261122164709_AddUserShowNotificationsMuted` |
| **M3.3** | **Shipped** | User viewing statistics, personal iCalendar (`.ics`) subscription feeds (rotate/revoke), JSON/CSV export. | `apps/web/tests/m33.test.tsx`, `MilestoneM33IntegrationTests.cs`, migration `20261123122547_AddUserCalendarFeeds` |
| **M3.4 & Backup Import** | **Shipped** | Worker health endpoints (`/health/live`, `/health/ready`) and non-destructive JSON backup import (`POST /api/users/me/import` with `dryRun`). | `MilestoneM34IntegrationTests.cs`, `MilestoneM342HealthTests.cs`, `UserImportIntegrationTests.cs` |
| **M5.1** | **Shipped** | First-run dashboard onboarding, Discover quick-follow, immediate availability sync, Show Detail streaming availability UI, My Shows platform filtering. | `apps/web/tests/m51-*.test.tsx`, `M51*IntegrationTests.cs` |
| **M5.2** | **Shipped** | Show-level related/similar recommendations, personalized recommendations (Dashboard & Discover), Discover regional streaming platform & monetization filtering (`GET /api/platforms/discover`). | `apps/web/tests/m52-*.test.tsx`, `M52*IntegrationTests.cs` |
| **PROD-014** | **Shipped** | Calendar URL filter state, watched episode indicators, mobile responsiveness & WCAG 2.2 AA contrast polish. | `apps/web/tests/prod014-*.test.tsx`, `apps/web/tests/e2e/prod014-calendar-a11y-mobile.spec.ts` |
| **PROD-015** | **Shipped** | Account lifecycle & active session management (session list, revoke, logout-all, account deletion). | `apps/web/tests/settings-account-lifecycle.test.tsx`, `AccountLifecycleIntegrationTests.cs` |
| **PROD-016** | **Shipped** | UX, WCAG 2.2 AA contrast, region/timezone sync, theme & PWA safety improvements. | `apps/web/tests/prod016-ux-a11y-pwa.test.tsx`, `apps/web/tests/e2e/prod016-a11y-pwa.spec.ts` |
| **PROD-017** | **Shipped** | **My Streaming Services**: T1 backend table & `GET`/`PUT /api/users/me/streaming-services` API, T2 Settings management card (`/settings#streaming-services`), T3 Discover one-click My Services toggle & regional intersection (incl. verified `tmdb:9` ↔ `tmdb:119` Prime Video equivalence), T4 E2E/mobile/WCAG 2.2 AA audit. | `UserStreamingServicesService.cs`, `StreamingServicesCard.tsx`, `apps/web/tests/prod017-*`, `apps/web/tests/e2e/prod017-my-streaming-services.spec.ts`, migration `20261225171406_AddUserStreamingServices` |
| **PROD-018** | **Shipped** | **My Services Everywhere**: saved streaming-service matching & filtering across My Shows, Calendar, and Show Detail (`MyServicesFilterControl`). | `apps/web/tests/prod018-*`, `Prod018MyServicesEverywhereIntegrationTests.cs`, `apps/web/tests/e2e/prod018-my-services-everywhere.spec.ts` |
| **PROD-019** | **Shipped** | **Smart Watchlist**: URL filter persistence, unwatched-only discovery, quick-watch actions, mark-watched-up-to-episode, and automatic tracking status transitions (`TrackingStatusTransitionPolicy`). | `apps/web/tests/prod019-*`, `Prod019*IntegrationTests.cs`, `apps/web/tests/e2e/prod019-smart-watchlist.spec.ts` |
| **Email Notification Track (PRs #39–#47)** | **Shipped** | Dedicated SMTP notification channel, `EmailOutboxWorkerService` & shared PostgreSQL SMTP circuit breaker, verification & RFC 8058 unsubscribe/resubscribe/suppression APIs, pre-send error classification, Docker Compose parity & local Mailpit profile, TLS/wire E2E tests, configuration drift diagnostics, Settings Email UI. | `EmailOutboxWorkerService.cs`, `apps/web/tests/email-notifications.test.tsx`, `apps/web/tests/e2e/email-notifications.spec.ts`, migrations `20261229123000_AddEmailNotificationSupport` & `20261229153000_AddEmailSmtpCircuitBreaker` |

*(Recent stabilization PR #48 fixed test flakiness in `apps/web/tests/prod019-my-shows-url-and-unwatched.test.tsx`.)*

---

## Next Milestone

| ID | Status | Notes |
|---|---|---|
| **PROD-020** | **Needs product decision** | Scope is intentionally unassigned pending product prioritization of the candidates below (or new user feedback). |

---

## Candidate Future Improvements (Not Committed Scope)

All items below are **Needs product decision** (except native mobile, which is **Deferred**) and are backed by concrete gaps observed in the current repository.

### 1. Optional My Streaming Services Setup During Onboarding
- **Status:** Needs product decision
- **Description:** Add an optional streaming-service selection step (or link to `/settings#streaming-services`) inside `DashboardOnboarding` (`apps/web/src/features/dashboard/DashboardOnboarding.tsx`). Currently onboarding covers primary country, timezone, starter shows, and a reminder/Web Push CTA.
- **User value:** Helps new users immediately benefit from My Services filtering on Discover, My Shows, Calendar, and Show Detail without navigating to Settings separately.
- **Dependencies:** Reuses existing `GET`/`PUT /api/users/me/streaming-services` and `GET /api/platforms/discover` APIs.
- **Open questions:** Should it be embedded inline or a lightweight CTA link? Should it be skippable with zero API calls on skip?

### 2. Include Streaming-Service Preferences in JSON Backup Export/Import
- **Status:** Needs product decision
- **Description:** Currently `UserExportDto` (`schemaVersion: 1`) intentionally excludes `user_streaming_services` (documented in [API.md](API.md)). Adding streaming-service preferences would preserve them across account backup/restore.
- **User value:** Ensures full portability of personal streaming preferences alongside exported preferences, regions, and reminder rules, and imported watchlist/watch history.
- **Dependencies:** Decide backup schema compatibility (`schemaVersion: 1` optional field vs. `schemaVersion: 2`), export/import contract updates, and non-destructive merge rules against the 30-service limit.
- **Open questions:** How should import handle a backup whose saved services exceed 30 when merged with existing services, or reference platforms unavailable in the current region?

### 3. Multi-Region Unsaved Additions in Settings My Streaming Services
- **Status:** Needs product decision
- **Description:** `StreamingServicesCard` (`apps/web/src/features/settings/StreamingServicesCard.tsx`) currently blocks adding new (not-already-saved) services from a second browse region while unsaved additions from the first region exist, because `PUT /api/users/me/streaming-services` accepts a single optional `countryCode` hint per request.
- **User value:** Smoother editing for multi-country users who want to pick services from multiple regions in a single Save click.
- **Dependencies:** Either per-key region hints in `UpdateUserStreamingServicesRequest` or backend resolution across the user's configured regions/fallback catalogs without excessive provider calls.
- **Open questions:** Is this friction frequent enough to justify changing the `PUT` API contract?

### 4. Native Mobile App (`apps/mobile`)
- **Status:** Deferred
- **Description:** `apps/mobile/README.md` reserves the directory structure for a future React Native + Expo iOS/Android client consuming `@episodealert/shared-types` and `@episodealert/api-client`. No mobile application code exists yet.
- **User value:** Native mobile notifications and app experience beyond the installable PWA.
- **Dependencies:** Push notification channel extension (`ExpoPushNotificationChannel` / FCM / APNs) and shared localization package extraction.
- **Open questions:** Confirm whether PWA coverage is sufficient before investing in native builds.

---

## Deferred / Out of Scope

- OpenTelemetry / Prometheus `/metrics` scrape endpoint — **Deferred** (not implemented; see [PHASE2_CLOSURE.md](PHASE2_CLOSURE.md)).
- Optional foreign-key cleanup (`DB-02`) and `CleanupService` relational store abstraction (`ARCH-02`) — **Deferred** (see [PHASE2_CLOSURE.md](PHASE2_CLOSURE.md)).
- Social features, user-generated content, payments — **Deferred** (out of scope).
- Kubernetes / multi-node orchestration — **Deferred** (single-VPS Docker Compose baseline).

---

## Related Documentation

- [README.md](../README.md) — project overview, setup, and testing commands.
- [API.md](API.md) — REST endpoint and DTO reference.
- [DATABASE.md](DATABASE.md) — PostgreSQL schema and migrations.
- [ARCHITECTURE.md](ARCHITECTURE.md) — system layers, background jobs, and frontend layout.
- [NOTIFICATIONS.md](NOTIFICATIONS.md) — reminder engine, Web Push, and email lifecycle.
- [PRD.md](PRD.md) — vision, principles, historical MVP scope, and current capabilities.
