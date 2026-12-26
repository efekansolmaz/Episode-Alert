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
  PUSH --> SW
```

## 2. Projects

| Project | Responsibility | May reference |
|---|---|---|
| `EpisodeAlert.Domain` | Entities, enums, value objects, pure domain services (`ReminderPlanner`, `ReleaseRegionResolver`, `ReleaseVerificationPolicy`, `QuietHours`) | nothing |
| `EpisodeAlert.Application` | Use cases (feature folders with commands/queries), DTOs, FluentValidation validators, abstractions (`IAppDbContext`, `ICurrentUser`, `IClock`, provider ports, `INotificationChannel`, `IEmailSender`) | Domain |
| `EpisodeAlert.Infrastructure` | EF Core `AppDbContext` + entity configurations + migrations, Identity, JWT, provider adapters (TVmaze/TMDB/AniList), HTTP resilience, Web Push, outbox processing, Hangfire storage setup, email | Application, Domain |
| `EpisodeAlert.API` | Controllers, auth configuration, ProblemDetails middleware, rate limiting, CORS, OpenAPI/Swagger, health checks | Application, Infrastructure |
| `EpisodeAlert.Worker` | Hangfire server + recurring jobs, outbox dispatcher hosted service | Application, Infrastructure |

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

See [NOTIFICATIONS.md](NOTIFICATIONS.md). Summary: reminder state lives in PostgreSQL (`scheduled_notifications`), Hangfire recurring jobs materialise due notifications into a **transactional outbox** (`notification_outbox`), and a dispatcher delivers via `INotificationChannel` implementations (in-app, Web Push) with idempotency keys and retry/backoff.

## 7. Background jobs (Worker)

| Job | Default schedule | Purpose |
|---|---|---|
| `schedule-sync` | every 6 h | TVmaze `/schedule` + `/schedule/web` for active regions (next 7 days) |
| `followed-shows-sync` | every 3 h | Incremental metadata/episode sync for followed shows (stale > 12 h) |
| `availability-sync` | daily 03:00 UTC | TMDB watch providers for followed shows |
| `release-verification` | every 15 min | Apply source-specific verification rules to past releases |
| `reminder-scheduler` | every 5 min | Reconcile `scheduled_notifications` with rules / releases |
| `due-notifications` | every minute | Move due reminders into the outbox |
| `outbox-dispatcher` | continuous (5 s poll) | Deliver outbox messages |
| `cleanup` | daily 04:00 UTC | Expired refresh tokens, old outbox rows, stale observations |

All schedules are configurable (`Jobs__*` settings, cron expressions).

## 8. Frontend architecture

```
apps/web/src
├── app/            # providers, router, layout shell
├── components/ui   # shadcn/ui primitives
├── components/     # shared composite components
├── features/
│   ├── auth/ dashboard/ discover/ shows/ watchlist/ calendar/ notifications/ settings/
├── lib/            # api client wiring, auth store, dates, push
├── locales/{en,tr}/*.json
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

