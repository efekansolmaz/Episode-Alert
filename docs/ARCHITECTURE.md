# EpisodeAlert — Architecture

## 1. Style

EpisodeAlert is a **modular monolith** (one API process) with a **separately deployable Worker** process. Both share the same Domain, Application and Infrastructure assemblies and the same PostgreSQL database, which is the single source of truth.

```mermaid
flowchart LR
  subgraph Browser
    WEB["React PWA (Vite)"]
    SW["Service Worker"]
  end
  WEB -- "REST /api (JWT)" --> NGINX["nginx (web container)"]
  NGINX -- "/api proxy" --> API["EpisodeAlert.API"]
  API --> PG[("PostgreSQL")]
  WORKER["EpisodeAlert.Worker (Hangfire)"] --> PG
  API -- "search / import" --> PROV["Provider adapters"]
  WORKER -- "sync / verify" --> PROV
  PROV --> TVMAZE["TVmaze REST"]
  PROV --> TMDB["TMDB REST"]
  PROV --> ANILIST["AniList GraphQL"]
  WORKER -- "Web Push (VAPID)" --> PUSH["Browser push services"]
  WORKER -- "Email (SMTP / MailKit)" --> SMTP["SMTP server"]
  PUSH --> SW
```

## 2. Projects

| Project | Responsibility | May reference |
|---|---|---|
| `EpisodeAlert.Domain` | Entities, enums, value objects, pure domain services (`ReminderPlanner`, `ReleaseRegionResolver`, `ReleaseVerificationPolicy`, `QuietHours`, `TrackingStatusTransitionPolicy`) | nothing |
| `EpisodeAlert.Application` | Use cases (feature folders with commands/queries), DTOs, FluentValidation validators, abstractions (`IAppDbContext`, `ICurrentUser`, provider ports, `INotificationChannel`, `IEmailSender`, `INotificationEmailTransport`) | Domain |
| `EpisodeAlert.Infrastructure` | EF Core `AppDbContext` + entity configurations + migrations, Identity, JWT, provider adapters (TVmaze/TMDB/AniList), HTTP resilience, Web Push, MailKit notification email transport, shared SMTP circuit breaker, outbox processing, Hangfire storage setup | Application, Domain |
| `EpisodeAlert.API` | Controllers, auth configuration, ProblemDetails middleware, rate limiting, CORS, OpenAPI/Swagger, health checks | Application, Infrastructure |
| `EpisodeAlert.Worker` | Hangfire server + recurring jobs, `WorkerCoordinatorService` and `EmailOutboxWorkerService` hosted services | Application, Infrastructure |

`EpisodeAlert.ArchitectureTests` enforces these dependency rules with NetArchTest.

### Application data access

The Application layer depends on `IAppDbContext` (a unit-of-work abstraction exposing `DbSet<T>` for aggregates). This is a deliberate pragmatic choice: it keeps queries strongly typed and testable against a real PostgreSQL database without a repository class per entity. The Application project only references `Microsoft.EntityFrameworkCore` (abstractions), never Npgsql or Infrastructure.

### CQRS-style organisation

Each feature folder (`Features/Shows`, `Features/Calendar`, `Features/Notifications`, …) contains:

* `*Queries.cs` — read-side services that project directly to DTOs with `AsNoTracking`.
* `*Commands.cs` — write-side services that load aggregates, apply rules, and call `SaveChangesAsync`.
* `*Validators.cs` — FluentValidation validators for request DTOs.

No mediator library is used; services are registered in DI and injected into controllers. Controllers contain no business logic.

## 3. Request pipeline (API)

1. Forwarded headers → exception handler (ProblemDetails) → HTTPS redirection (non-container) → CORS → rate limiter → authentication (JWT bearer) → authorization → controllers.
2. A global `ValidationFilter` resolves `IValidator<T>` for every action argument and returns `400 validation_failed`.
3. Domain/application exceptions (`NotFoundException`, `ConflictException`, `ForbiddenException`, `ProviderUnavailableException`) are mapped to ProblemDetails by `ApiExceptionHandler`.
4. Logging is structured (Serilog, JSON console in containers) with request logging and trace ids.

## 4. Authentication

* ASP.NET Core Identity (`ApplicationUser : IdentityUser<Guid>`) stores users and password hashes (PBKDF2 via Identity's hasher).
* Short-lived JWT access tokens (15 min) are kept **in memory** by the SPA.
* Refresh tokens are random 64-byte values; only their SHA-256 hash is stored (`refresh_tokens` table) with family id, expiry, revocation and replacement chain. They travel only in an `HttpOnly; SameSite=Strict` cookie restricted to `/api/auth`. Atomic rotation on every refresh (single conditional update inside a database transaction); concurrent or subsequent reuse of a rotated token revokes the family.
* Cookie endpoints additionally require the `X-EpisodeAlert-Client` header (CSRF defence in depth).
* Every user-owned query filters by `ICurrentUser.UserId`; IDs from routes are never trusted for ownership (IDOR protection). Request DTOs only contain explicitly bindable fields (mass-assignment protection).

## 5. Provider adapter pattern

```mermaid
flowchart TB
  APP["Application: IShowProvider / IAnimeProvider / IWatchProviderSource ports"] --> TVM["TvMazeProvider"]
  APP --> TMD["TmdbProvider"]
  APP --> ANI["AniListProvider"]
  TVM --> H1["HttpClient + RateLimiter + Resilience (retry, backoff, timeout, circuit breaker)"]
  TMD --> H2["…"]
  ANI --> H3["…"]
```

* Each adapter maps provider responses to normalised records (`ProviderShow`, `ProviderEpisode`, `ProviderRelease`, `ProviderAvailability`). Provider response classes are `internal` to Infrastructure.
* `ProviderRegistry` exposes only configured providers; TMDB is disabled when no key is set and reported as `not_configured`.
* `ShowCatalogService` (search/popular) calls providers concurrently and isolates failures: a failing provider yields a `ProviderStatusDto` of `unavailable` while other results are returned.
* `ShowSyncService` merges data from all external ids of a show into the internal model, writes `episode_source_observations`, upserts `episode_releases` and raises release-change signals for the notification engine.

## 6. Notification engine

See [NOTIFICATIONS.md](NOTIFICATIONS.md). Summary: reminder state lives in PostgreSQL (`scheduled_notifications`), release state transitions persist durable fan-out work items (`release_events`), and jobs materialise due notifications into a **transactional outbox** (`notification_outbox`). Three channels are implemented:

* **In-app** — writes rows to `notification_history`.
* **Web Push** — VAPID delivery dispatched by `WorkerCoordinatorService` / `OutboxDispatcher`.
* **Email** — MailKit delivery via `MailKitNotificationEmailTransport`, isolated in `EmailOutboxWorkerService` / `EmailOutboxDispatcher` with a shared PostgreSQL SMTP circuit breaker (`smtp_circuit_breaker_states`), verification/unsubscribe/suppression lifecycle, and configuration drift diagnostics. Password-reset emails (`EmailSender.cs`) remain separate.

All channels enforce idempotency keys and retry/backoff; external Web Push and SMTP deliveries are at-least-once from a database/retry perspective.

## 7. Background jobs (Worker)

Hangfire registers **7** recurring jobs (all schedules configurable via `Jobs__*` settings):

| Job | Default schedule | Purpose |
|---|---|---|
| `schedule-sync` | every 6 h | TVmaze `/schedule` + `/schedule/web` for active regions (default next 3 days via `Jobs:ScheduleSyncDays`) |
| `followed-shows-sync` | every 3 h | Incremental metadata/episode sync for followed shows (stale > 12 h) |
| `availability-sync` | daily 03:00 UTC | TMDB watch providers for followed shows |
| `release-verification` | every 15 min | Apply source-specific verification rules to past releases |
| `reminder-scheduler` | every 5 min | Reconcile `scheduled_notifications` with rules / releases |
| `due-notifications` | every minute | Drain pending `release_events`, move due reminders into the outbox, and dispatch outbox rows |
| `cleanup` | daily 04:00 UTC | Expired refresh tokens, old outbox/release-event rows, stale observations |

In addition, two hosted polling services run continuously inside `EpisodeAlert.Worker`:

* `WorkerCoordinatorService` (default 5 s poll via `Jobs:OutboxPollSeconds`) — processes pending `release_events`, enqueues due notifications, and dispatches in-app/Web Push outbox messages.
* `EmailOutboxWorkerService` (default 5 s poll via `Notifications:Email:EmailWorkerPollSeconds`, clamped 1–60 s) — dispatches email outbox messages through `EmailOutboxDispatcher`.

## 8. Frontend architecture

```text
apps/web/src/
├── components/
│   ├── ui/         # UI primitives
│   └── ...         # shared composite components (e.g., StreamingPlatform, MyServicesFilterControl, layout)
├── features/
│   ├── auth/
│   ├── calendar/
│   ├── dashboard/
│   ├── discover/
│   ├── notifications/
│   ├── settings/
│   ├── shows/      # ShowDetailPage, MyShowsPage, recommendations, progress helpers
│   └── stats/
├── hooks/          # shared hooks (e.g., useUserStreamingServices, useQuickFollow, useEpisodeWatchToggle)
├── lib/            # api client wiring, auth store, i18n, lazy loading, matching utils
├── locales/{en,tr}/*.json
├── App.tsx
├── index.css
├── main.tsx
└── sw.ts           # service worker (precache + push)
```

* TanStack Query for server state; query keys per feature.
* `packages/api-client` exposes a typed fetch client with automatic access-token refresh; `packages/shared-types` holds API contract types.
* React Hook Form + Zod for forms; i18next with lazy namespaces; dates formatted with `Intl` in the user's IANA zone.
* `vite-plugin-pwa` (injectManifest) for the manifest, offline app shell and push handling.

## 9. Cross-cutting decisions

* **UTC everywhere** in storage (`timestamptz`). Conversion only at the edges or in pure domain functions that take an explicit `TimeZoneInfo`.
* **No Redis**: in-process `IMemoryCache` for provider responses; PostgreSQL row locking (`FOR UPDATE SKIP LOCKED`) for outbox concurrency.
* **Snake_case** database naming via `EFCore.NamingConventions`.
* **Honest data**: unknown values stay `null`/`unknown`; nothing is inferred from streaming availability.

