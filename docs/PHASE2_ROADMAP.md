# EpisodeAlert — Phase 2 Approved Technical & Product Roadmap

> [!NOTE]
> **Historical Phase 2 record.** Phase 2 (`M2.1`–`M2.4`) is complete and closed (see [PHASE2_CLOSURE.md](PHASE2_CLOSURE.md)). For current product status, shipped post-Phase-2 milestones, and upcoming priorities, see the canonical [PRODUCT_ROADMAP.md](PRODUCT_ROADMAP.md).

**Status:** Historical — Phase 2 Complete & Closed (see [PHASE2_CLOSURE.md](PHASE2_CLOSURE.md))
**Baseline:** Phase 1 closed and tagged at `phase1-security-reliability-v1` (`dd441d6`, 70/70 backend tests, 5/5 frontend tests, 0 warnings/errors).  
**Execution Sequence:** `M2.1` → `M2.2` → `M2.3` → `M2.4` (strictly one milestone at a time; next milestone starts only after the current milestone passes full verification).

---

## Execution Rules & Guardrails

1. Implement **only one milestone at a time**, starting with **M2.1**.
2. Before each milestone, inspect the affected code and identify relevant existing tests.
3. After each milestone, run all relevant new tests **plus** the full regression suite (`dotnet format --verify-no-changes`, Release build, all backend Architecture/Unit/Integration tests, `pnpm format:check`, `eslint`, `tsc -b`, Vitest, and Vite build).
4. Provide a concise completion report after each milestone listing changed files, tests added, results, and remaining risks.
5. Preserve every Phase 1 security and reliability guarantee (`SEC-01..06`, `DP-03/04`, `REC-01/04`, `SSRF-01..04`, `LIVE-03`).
6. Do **not** implement optional enhancements during Phase 2 without separate approval.

---

## Milestone 2.1 — Frontend Performance, Security Hygiene & Core UX Polish

| ID | Item | User Value | Technical Scope & Amended Acceptance Criteria | Testing Strategy |
|---|---|---|---|---|
| **P2-FE-01** | **Route-Level Lazy Loading & Production Source Map Hardening** (`FE-01`, `SEC-05`) | Smaller initial JS bundle and no public exposure of 3.17 MB `.map` files in production Nginx. | - Prioritize `React.lazy` + `<Suspense>` route-level code splitting over unnecessary `manualChunks` complexity.<br>- Set `build.sourcemap: false` (or `'hidden'`) in `vite.config.ts` so production source maps are never publicly shipped.<br>- Add a resilient lazy-chunk error boundary / reload recovery handler (`lazyWithRetry` / `ChunkErrorBoundary`) so stale service-worker caches or newly deployed chunk hashes recover cleanly without a broken screen. | - Verify `vite build` produces split route chunks with zero `.map` files in `dist/`.<br>- Unit test `lazyWithRetry` / `ChunkErrorBoundary` simulating a failed dynamic import (`ChunkLoadError` / stale SW cache) and verifying recovery behavior. |
| **P2-FE-02** | **Import Error Handling & Global Toast Feedback** (`FE-02`, `FE-04`) | Immediate localized feedback on failed Discover imports and user mutations instead of silent failures. | - Mount `<Toaster />` (`sonner`) in `App.tsx`.<br>- Add `catch` handling in `DiscoverPage.handleSelectShow` displaying a localized error toast/banner on failed `POST /api/shows/import`.<br>- Wire clean toast feedback on follow/unfollow, watchlist removal, and rule changes (avoiding duplicate alerts alongside Settings inline banners). | - Vitest test simulating `POST /api/shows/import` returning `503` and asserting visible error feedback. |
| **P2-UX-01** | **Mobile Calendar Month View & Timezone-Accurate Today Highlight** (`UX-11`) | Usable mobile Month view and accurate local "today" highlighting regardless of browser/OS timezone. | - Calculate today's local date key (`YYYY-MM-DD`) and initial cursor using the user's configured IANA timezone (`preferences.timeZone`), **never** browser-local `new Date()` date parts.<br>- Compact empty day cells on `< lg` viewports, add a 7-column desktop weekday header, and highlight today's date cell. | - Unit + component regression tests covering timezone-boundary dates (e.g., `23:30 UTC` = next day in `Asia/Tokyo` and previous day in `America/Los_Angeles`) and DST transitions (spring-forward / fall-back in `America/New_York` and `Europe/London`). |
| **P2-UX-02** | **Watchlist Confirmation, Debounced Search, Dark `<select>` & Mobile Touch Targets** (`UX-05`, `UX-09`, `UX-10`, `UX-16`) | Prevents accidental unfollows, eliminates per-keystroke search requests, fixes dark-mode native `<select>` contrast, and meets 40px+ mobile tap targets. | - Require explicit inline/dialog confirmation (`common:actions.confirmRemove`) before unfollowing on `MyShowsPage` (keyboard-accessible with `Esc`).<br>- Debounce `MyShowsPage` search input by 250ms.<br>- Style `<select>`/`<option>` dark/light surfaces in `primitives.tsx` / `index.css`.<br>- Resize mobile Settings button in `layout.tsx` to `h-10 w-10`. | - Vitest tests for cancel vs. confirm unfollow and debounced watchlist query. |
| **P2-UX-03** | **Full Additional Countries Picker & Minor UX Polish** (`UX-02`, `UX-03`, `UX-15`, `FE-03`) | Any supported country can be added as a secondary region; live ticking countdowns; timezone-accurate Dashboard greeting; cleaner Reset Password form. | - Replace hardcoded 9-country array in `SettingsPage.tsx` with searchable/selectable `regionsQuery.data`.<br>- Add a local 60-second `useNow` hook inside the countdown badge component for `<24h` releases.<br>- Compute Dashboard greeting hour in `preferences.timeZone` via `Intl.DateTimeFormat`.<br>- Hide raw token input on `ResetPasswordPage` when `?token=` is already present in URL. | - Vitest tests for dynamic country picker, timezone-aware greeting hour, and `?token=` hiding. |

---

## Milestone 2.2 — Core Product Completeness & Backend/Notification Polish

| ID | Item | User Value | Technical Scope & Amended Acceptance Criteria | Testing Strategy |
|---|---|---|---|---|
| **P2-PROD-01** | **Batch "Mark Season Watched / Unwatched"** (`UX-07`) | One-click season catch-up without toggling 20+ episodes individually. | - Add `PUT /api/shows/{id}/seasons/{seasonNumber}/progress` (mark all episodes in season watched) and `DELETE /api/shows/{id}/seasons/{seasonNumber}/progress` (unmark all episodes in season).<br>- **Strict Acceptance Criteria:**<br>  1. Transactional (`BeginTransactionAsync` on relational DB) and idempotent.<br>  2. Enforce strict user ownership (`currentUser.UserId`) and verify show/season existence (`404` if not found).<br>  3. Prevent duplicate `user_episode_progress` records (insert only missing episode IDs; unique index `(user_id, episode_id)` preserved).<br>  4. Exact semantics: `PUT` marks all episodes in the season watched (preserving existing `WatchedAt` for already-watched episodes, setting `now` for newly watched ones); `DELETE` removes progress rows for all episodes in that season for the current user and returns updated count/204. | - PostgreSQL 17 integration tests verifying transactionality, idempotency on repeated `PUT`/`DELETE`, strict user isolation, and zero duplicate rows; frontend Vitest test on `ShowDetailPage`. |
| **P2-PROV-01** | **On-Demand Older Season Sync for TMDB-Only Shows** (`PROV-02`) | Long-running TMDB-only shows (>5 seasons) load older season episodes cleanly on demand. | - Add `GetSeasonEpisodesAsync(tmdbId, seasonNumber)` on `ITmdbProvider`/`TmdbProvider` and trigger lazy sync in `ShowQueries.GetEpisodesAsync` for unsynchronized TMDB seasons.<br>- **Strict Acceptance Criteria:**<br>  1. Prevent concurrent duplicate season sync requests using per-`(showId, seasonNumber)` single-flight coalescing (`SemaphoreSlim` / in-flight task dictionary).<br>  2. Distinguish unsynchronized seasons from successfully synchronized empty seasons (e.g., `EpisodesSyncedAt` marker or cache entry) so empty seasons are not re-fetched on every request.<br>  3. Cache successful empty responses appropriately with bounded TTL. | - Unit tests verifying single-flight concurrency coalescing, empty-season caching, and non-empty lazy population. |
| **P2-NOTIF-01** | **Cross-Provider Release Reconciliation Policy (`NOTIF-03`) & Web Push Device Warning (`NOTIF-02`)** | Accurate aired notifications when shows link across providers; clear UI warning when Web Push rules have no active device. | - **Explicit Cross-Provider Release Reconciliation Policy:**<br>  1. **Never delete `AiredConfirmed` releases** under any circumstance.<br>  2. **Preserve all `notification_history` records** intact.<br>  3. When a precise schedule provider (`TVmaze` or `AniList`) is linked/synced for an episode, prune only unconfirmed (`Scheduled`/`Delayed`/`Unknown`) `Confidence.Low` `Tmdb` releases for that episode inside a single **transactional, idempotent** operation.<br>  4. Reconcile affected `ScheduledNotification` records safely (cancel obsolete pending reminders referencing pruned releases, then run `ReminderScheduler.ReconcileEpisodesAsync` so active reminders re-anchor to the authoritative release).<br>  5. Handle conflicting provider dates explicitly: keep distinct `(episode_id, country_code, source)` records for precise providers (`TVmaze` / `AniList`) and resolve deterministically by region + confidence.<br>- Surface an inline warning in `NotificationsPage` / `SettingsPage` when enabled `web_push` rules exist with 0 active devices. | - PostgreSQL 17 integration tests covering: TMDB→TVmaze linking, preservation of `AiredConfirmed` releases and `notification_history`, safe `ScheduledNotification` reconciliation, idempotent re-runs, and conflicting provider dates. |
| **P2-PERF-01** | **Single-Pass `CalendarService.GetTodayAsync`** | Cuts Dashboard Today DB round-trips in half. | - Load `UserContext` once and query `episode_releases` once in `CalendarService.GetTodayAsync`, partitioning followed vs. regional items in memory while preserving exact ordering and deduplication. | - Integration test verifying identical response contract and ordering for followed + regional episodes. |

---

## Milestone 2.3 — Automated QA Hardening & CI E2E Pipeline

| ID | Item | User Value | Technical Scope & Amended Acceptance Criteria | Testing Strategy |
|---|---|---|---|---|
| **P2-QA-01** | **Auth, Provider & API-Client Edge-Case Suite** (`TEST-01..05`) | Protects critical auth security, cross-provider deduplication, and 401 token refresh logic against regressions. | - Integration tests for refresh-token reuse family revocation, 8-attempt account lockout, password reset + session revocation, and TMDB↔TVmaze IMDb deduplication.<br>- Vitest unit tests in `packages/api-client` for single-flight concurrent 401 refresh. | - All new tests pass deterministically in CI using `FakeTimeProvider` / MSW. |
| **P2-DEVOPS-01** | **Playwright E2E in Local & CI + API Docs Fix** (`DEVOPS-02`, `DEVOPS-03`) | Automated full-stack browser verification on every PR and one-command local execution. | - **Strict Acceptance Criteria:**<br>  1. Playwright runs cleanly both locally and in `.github/workflows/ci.yml`.<br>  2. Uses isolated test data and deterministic PostgreSQL + `Providers__Mode=Fixtures` setup.<br>  3. Covers the complete journey: authentication → discovery → import → watchlist → calendar → notifications.<br>- Update `docs/API.md` line 3 from `/openapi/v1.json` to `/swagger/v1/swagger.json`. | - Execute full Playwright E2E suite locally and verify CI workflow definition. |

---

## Milestone 2.4 — Codebase Maintainability & Modularity

| ID | Item | User Value | Technical Scope | Testing Strategy |
|---|---|---|---|---|
| **P2-ARCH-01** | **Split Monolithic Multi-Class Files** (`ARCH-03`) | Better maintainability and fewer merge conflicts without changing runtime behavior. | - Split `Controllers.cs`, `Dtos.cs`, `SyncServices.cs`, and `ShowPages.tsx` into one primary type per file, preserving all namespaces, routes, and public contracts. | - Full backend format, build, architecture/unit/integration tests, and frontend checks. |

---

## Deferred Optional Enhancements (Status as of Phase 2 Close & Post-Phase-2 Updates)

The items below were deferred during Phase 2; post-Phase-2 shipping status is annotated for traceability without altering Phase 2 history:

- Email notification channel (`INotificationChannel` via SMTP) — *Shipped post-Phase-2 (PRs #39–#47)*
- iCalendar (`.ics`) personal subscription feed — *Shipped post-Phase-2 (M3.3)*
- Watchlist JSON import/export — *Shipped post-Phase-2 (M3.3 export / backup import)*
- OpenTelemetry / Prometheus `/metrics` endpoint — *Still deferred / not implemented*
- Optional FK cleanup (`DB-02`) & `CleanupService` relational store abstraction (`ARCH-02`) — *Still deferred*
