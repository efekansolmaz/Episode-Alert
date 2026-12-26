# EpisodeAlert

EpisodeAlert is a full-stack TV and anime release-tracking platform for users who need accurate, region-aware airing schedules and configurable notifications. It combines metadata from TVmaze, TMDB, and AniList with a user's country, IANA timezone, watchlist, viewing progress, and notification rules.

The repository contains a React PWA, shared TypeScript contracts, an ASP.NET Core API, a Hangfire background worker, PostgreSQL persistence, Docker/Compose deployment configuration, and automated backend/frontend/E2E tests.

## Problem Statement and Motivation

Public catalog APIs represent different kinds of information: a show's metadata, an episode's original air date, a country-specific broadcast, and a country's streaming catalog availability. EpisodeAlert separates these concepts and lets users resolve an effective release from their own regions and timezone.

The implementation also treats scheduled notifications as persistent database state rather than disposable job arguments. This makes reminder reconciliation, release-change cancellation, Web Push delivery, deduplication, and retry behavior inspectable after restarts or worker failures.

## Key Features

- Search and import TV/anime metadata from TVmaze, TMDB, and AniList.
- Normalize provider identifiers and preserve source observations and provider provenance.
- Track one or more countries, with a primary region for calendar and release resolution.
- Follow shows, maintain tracking status/favorites, and mark episodes or seasons watched.
- Provide Month, Week, Agenda, Today, Upcoming, and Missed release views.
- Display separate regional streaming-platform availability.
- Build arbitrary pre-release reminder rules from 1 minute to 30 days.
- Support quiet hours, DST-aware local reminder planning, and aired-confirmation notifications.
- Store and paginate notification history, including read/unread state.
- Register Web Push subscriptions and deliver VAPID push notifications.
- Generate personal iCalendar subscription feeds and JSON/CSV account exports.
- Import account backup data with preview, limits, and idempotent merge semantics.
- Offer English and Turkish localization and a dark/light/system theme.
- Precache the PWA application shell and handle push notification clicks.
- Seed clearly marked demo data in local development.

## Technology Stack

| Area | Technologies |
|---|---|
| Backend | C#, .NET 10, ASP.NET Core Web API |
| Data | PostgreSQL 17, EF Core 10, Npgsql, EF Core migrations |
| Authentication | ASP.NET Core Identity, JWT bearer access tokens, rotating refresh cookies |
| Background jobs | Hangfire, Hangfire.PostgreSql |
| External providers | TVmaze REST, TMDB REST, AniList GraphQL, TMDB/JustWatch availability data |
| Backend libraries | FluentValidation, Serilog, Swashbuckle/OpenAPI, Polly resilience, ASP.NET Core rate limiting |
| Frontend | React 19, TypeScript, Vite 7, React Router 7 |
| Frontend state/UI | TanStack Query 5, React Hook Form, Zod, Tailwind CSS 4, Lucide |
| Localization/PWA | i18next, vite-plugin-pwa, Workbox |
| Shared frontend packages | `@episodealert/shared-types`, `@episodealert/api-client` |
| Testing | xUnit, FluentAssertions, Testcontainers, NetArchTest, Vitest, Testing Library, MSW, Playwright |
| DevOps | Docker, Docker Compose, Caddy, GitHub Actions, GHCR, systemd |

## System Architecture

EpisodeAlert is a modular monolith with a separately deployed API and Worker process. Both use the same domain/application/infrastructure assemblies and PostgreSQL database.

```mermaid
flowchart LR
  Browser["React 19 PWA"] -->|REST /api| Web["Nginx / PWA"]
  Web --> API["EpisodeAlert.API"]
  API --> PG[("PostgreSQL 17")]
  Worker["EpisodeAlert.Worker / Hangfire"] --> PG
  API --> Providers["Provider adapters"]
  Worker --> Providers
  Providers --> TVMaze["TVmaze"]
  Providers --> TMDB["TMDB"]
  Providers --> AniList["AniList"]
  Worker --> Push["VAPID push services"]
  Push --> Browser
```

The dependency boundaries are:

- `EpisodeAlert.Domain`: entities, enums, and pure domain rules.
- `EpisodeAlert.Application`: use cases, DTOs, validation, provider ports, notification abstractions.
- `EpisodeAlert.Infrastructure`: EF Core, Identity/JWT, provider adapters, Web Push, Hangfire storage.
- `EpisodeAlert.API`: REST controllers and HTTP infrastructure.
- `EpisodeAlert.Worker`: recurring jobs and hosted outbox processing.

The architecture tests enforce dependency direction and forbid Infrastructure/API dependencies in lower layers.

## Project Structure

```text
.
├── apps/
│   ├── web/                 # React PWA
│   └── mobile/              # Reserved future React Native/Expo app
├── backend/
│   ├── src/
│   │   ├── EpisodeAlert.API/
│   │   ├── EpisodeAlert.Application/
│   │   ├── EpisodeAlert.Domain/
│   │   ├── EpisodeAlert.Infrastructure/
│   │   └── EpisodeAlert.Worker/
│   └── tests/
│       ├── EpisodeAlert.ArchitectureTests/
│       ├── EpisodeAlert.IntegrationTests/
│       └── EpisodeAlert.UnitTests/
├── packages/
│   ├── api-client/          # Typed fetch client
│   └── shared-types/        # Shared API contracts
├── infrastructure/
│   ├── caddy/
│   ├── docker/
│   ├── monitoring/
│   ├── scripts/
│   └── systemd/
├── docs/                    # Architecture, API, database, deployment, provider docs
├── docker-compose.yml
├── docker-compose.prod.yml
└── docker-compose.e2e.yml
```

## Backend Architecture and Implementation

### Domain and application layers

The domain includes show, season, episode, release, region, tracking, progress, reminder, scheduled notification, outbox, refresh-token, and calendar-feed entities. Pure domain services implement:

- timezone and quiet-hours handling;
- effective-release region selection;
- DST-aware reminder planning;
- source-specific aired verification;
- notification policy and reversible cancellation rules;
- CSV/calendar/export formatting.

The Application layer uses feature services for commands and queries rather than a mediator framework. Controllers inject these services and leave business decisions in the application/domain layers.

### External provider integration

Provider ports map TVmaze, TMDB, and AniList responses into normalized provider models. Infrastructure implements token-bucket rate limiting, retries, timeout/circuit-breaker-style resilience, provider caching, and partial-result error handling.

- TVmaze: TV schedule and episode metadata.
- AniList: anime metadata and airing schedules.
- TMDB: TV metadata/popular lists and regional watch-provider availability.
- Streaming availability is stored separately from episode release schedules.

### Notification worker

The worker uses Hangfire recurring jobs and a hosted polling loop. Default jobs include:

| Job | Default schedule | Responsibility |
|---|---|---|
| Schedule sync | Every 6 hours | Sync upcoming provider schedules |
| Followed show sync | Every 3 hours | Refresh stale followed-show metadata |
| Availability sync | Daily at 03:00 UTC | Refresh watch-provider availability |
| Release verification | Every 15 minutes | Confirm, delay, or de-verify releases |
| Reminder scheduler | Every 5 minutes | Reconcile reminder records |
| Due notifications | Every minute | Move due reminders to the outbox |
| Outbox dispatch | 5-second hosted poll | Deliver in-app/Web Push messages |
| Cleanup | Daily at 04:00 UTC | Remove expired/stale records |

The outbox is claimed with PostgreSQL `FOR UPDATE SKIP LOCKED`. Externally delivered Web Push is at-least-once from a database/retry perspective; an accepted-but-unconfirmed provider request can leave an irreducible duplicate window.

### Health and observability

- `/health/live` and `/health/ready` endpoints are implemented.
- Ready checks include PostgreSQL when a relational connection is configured.
- Serilog provides structured console logging and path-sensitive log redaction.
- Metrics are registered for provider and worker operations.
- Correlation IDs and RFC 7807 Problem Details are used by the API.

## Frontend Architecture and Implementation

The web app uses route-level lazy loading and protected route shells. TanStack Query owns server-state caching; React contexts manage authentication/session state.

Main pages:

- Landing/dashboard
- Discover
- Show detail
- My Shows/watchlist
- Calendar
- Notifications
- Statistics
- Settings/account
- Login/register/password recovery

The shared API client keeps JWT access tokens in memory and attempts a single-flight refresh using the `HttpOnly` refresh cookie after a 401. Authentication-scoped TanStack Query caches are removed after logout/dead-session cleanup.

The PWA uses `injectManifest` with Workbox navigation fallbacks, app-shell precaching, an install manifest, and Web Push handlers. `en` and `tr` locale JSON namespaces are maintained separately.

## Database Design

PostgreSQL 17 is the source of truth. EF Core code-first migrations create snake_case tables and timestamptz columns for stored instants.

Principal entity groups:

```mermaid
erDiagram
  users ||--|| user_preferences : has
  users ||--o{ user_regions : follows
  users ||--o{ user_shows : tracks
  users ||--o{ user_episode_progress : watches
  users ||--o{ refresh_tokens : owns
  shows ||--o{ show_external_ids : identified_by
  shows ||--o{ seasons : has
  seasons ||--o{ episodes : contains
  episodes ||--o{ episode_releases : releases
  episodes ||--o{ episode_source_observations : observed_by
  shows ||--o{ platform_availability : available_on
  users ||--o{ reminder_rules : configures
  users ||--o{ scheduled_notifications : receives
  users ||--o{ notification_outbox : enqueues
  users ||--o{ notification_history : records
```

Important database behavior includes:

- unique external-provider identifiers and user normalized emails;
- unique user/show and user/episode watch progress rows;
- PostgreSQL trigram search support;
- unique reminder/outbox/idempotency keys;
- notification indexes for status/due-time dispatch and unread history;
- JSONB outbox payloads and Hangfire tables;
- EF Core migrations plus ASP.NET Core Identity tables.

The verified migration set currently contains seven EF Core migration implementations (`InitialCreate` plus six follow-up migrations) and `AppDbContextModelSnapshot.cs`. See [docs/DATABASE.md](docs/DATABASE.md) for the detailed schema.

## API Documentation and Important Endpoints

The REST API is rooted at `/api`. Swagger/OpenAPI is enabled outside Production.

| Area | Important endpoints |
|---|---|
| Auth | `POST /api/auth/register`, `login`, `refresh`, `logout`, `forgot-password`, `reset-password`, `change-password` |
| Sessions | `GET /api/auth/sessions`, `DELETE /api/auth/sessions/{familyId}`, `POST /api/auth/logout-all` |
| User/profile | `GET/PUT/DELETE /api/users/me`, preferences, regions, statistics |
| Data portability | `GET /api/users/me/export`, `POST /api/users/me/import` |
| Discovery | `GET /api/shows/search`, `popular`, `genres`, `POST /api/shows/import` |
| Show detail | `GET /api/shows/{id}`, seasons, episodes, releases, availability |
| Watchlist/progress | `POST/DELETE /api/shows/{id}/follow`, season/episode progress endpoints |
| Calendar | `GET /api/calendar`, today/upcoming/missed, personal iCalendar feed |
| Notifications | preferences, rules, devices, push config/test, upcoming/history/unread endpoints |
| Platforms | `GET /api/platforms`, regional availability |

Common conventions:

- camelCase JSON properties and snake_case enum strings;
- UUID resource identifiers;
- UTC ISO-8601 instants and `YYYY-MM-DD` dates;
- RFC 7807 Problem Details;
- 1-based pagination with a documented maximum;
- global and endpoint-specific fixed-window rate limiting.

See [docs/API.md](docs/API.md) for the endpoint and DTO reference.

## Authentication and Security

- ASP.NET Core Identity password hashing and lockout policy.
- Passwords require 8–128 characters with at least one letter and one digit.
- Short-lived in-memory JWT access tokens.
- Refresh tokens use a random 64-byte value, SHA-256 database storage, family IDs, expiry, rotation, and reuse detection.
- Refresh/logout cookies are `HttpOnly`, `SameSite=Strict`, and `Secure` outside Development.
- Cookie-authenticated actions require `X-EpisodeAlert-Client: web`.
- Access-token validation checks the Identity security stamp and an active refresh-token family.
- IP and user/ID-based rate limiting is implemented.
- CORS is environment-configured.
- Forwarded headers are explicitly bounded and can be restricted to configured proxies/networks.
- DataProtection keys are persisted in PostgreSQL and can be protected with PFX certificates.
- Web Push endpoints use HTTPS/DNS-rebinding-oriented validation.
- Open redirect/sensitive reset-token handling is covered by tests.
- API and worker containers run non-root in the production Compose setup.
- Production containers use `no-new-privileges` and internal database networks: the `web` container runs with `read_only: true` and `cap_drop: ALL`, while `api` and `worker` run with `no-new-privileges` and `cap_drop: ALL`.

Security guarantees should be interpreted against local test coverage; no external penetration test or public production audit result is documented.

## Testing and Quality Assurance

### Backend

Verified from a Cycle 9 local Release run (`main` `3109f435`):

| Project | Passing tests |
|---|---|
| Architecture | 6 |
| Unit | 187 |
| Integration (PostgreSQL 17) | 132 |
| **Backend total** | **325** |

Integration tests use PostgreSQL 17 through Testcontainers or the E2E fixture stack where the test environment requires it.

### Frontend (Vitest)

Verified from a Cycle 9 local Vitest run (`main` `3109f435`):

| Package | Passing tests |
|---|---|
| `@episodealert/api-client` | 15 |
| `@episodealert/web` | 103 |
| **Frontend Vitest total** | **118** |

The frontend Vitest suites use Vitest, React Testing Library, jsdom, and MSW.

### End-to-End (Playwright)

Verified separately from unit/integration totals against the isolated PostgreSQL 17 Docker Compose E2E stack: **5/5** Playwright specifications passing, covering critical user journeys, M3.1–M3.3 workflows, proxy request-size limits, and computed-style WCAG 2.2 AA contrast / PWA checks.

### CI

GitHub Actions runs:

- backend restore, format verification, Release build, and tests;
- frontend frozen pnpm install, Prettier check, ESLint, typecheck, Vitest, and PWA build;
- Docker Buildx validation for API, worker, and web images;
- Playwright against an isolated PostgreSQL 17 Docker Compose stack.

The release workflow validates strict SemVer tags and publishes versioned API, worker, and web images to GHCR. It does not create `latest` tags.

No centralized code coverage percentage or external load-test result is verified in this repository.

## Docker and Deployment

### Local Compose

```bash
cp .env.example .env
docker compose up --build
```

| Service | Local address |
|---|---|
| Web PWA | http://localhost:8080 |
| API + Swagger | http://localhost:5080/swagger |
| Worker + Hangfire dashboard | http://localhost:5090/hangfire |
| PostgreSQL | localhost:5432 |

Development seed data is enabled by default in local Compose and marked as demo data in the UI.

### Production-oriented Compose

`docker-compose.prod.yml` adds Caddy/automatic HTTPS, internal Docker networks, private GHCR images, explicit migrations, no startup migrations, non-root web delivery, hardened container settings, PostgreSQL, and separate API/worker services.

Production migration, backup, restore, certificate rotation, and rollback procedures are documented in [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md).

The repository includes:

- encrypted PostgreSQL backup scripts;
- `.sha256` sidecar verification;
- systemd backup service/timer;
- Caddy configuration;
- GHCR release publishing;
- Docker image build validation.

No live VPS or production deployment is assumed in this workspace.

## Environment Variables and Configuration

| Variable | Required | Purpose |
|---|---|---|
| `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_DB` | Compose | PostgreSQL identity and database |
| `ConnectionStrings__Default` | Non-Compose | Npgsql connection string |
| `JWT_SIGNING_KEY` / `Jwt__SigningKey` | Yes | JWT signing key, at least 32 characters |
| `APP_PUBLIC_URL` / `App__PublicUrl` | No | Links in emails and notifications |
| `TMDB_API_READ_ACCESS_TOKEN` / `TMDB__ApiReadAccessToken` | No | TMDB metadata and availability |
| `WEBPUSH_PUBLIC_KEY`, `WEBPUSH_PRIVATE_KEY` | No | VAPID push keys |
| `WEBPUSH_SUBJECT` / `WebPush__Subject` | No | VAPID subject |
| `SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SMTP_PASSWORD`, `SMTP_FROM` | No | Password-reset email delivery |
| `SEED_DEV_DATA` / `Seed__DevData` | No | Development demo data |
| `DataProtection__Certificate*` | Production | X.509 encryption for persisted DataProtection keys |
| `Cors__AllowedOrigins` | No | Comma-separated allowed browser origins |
| `ReverseProxy__*` | No | Forwarded-header trust configuration |
| `Hangfire__*` | No | Worker dashboard exposure and authorization |
| `Jobs__*Cron` | No | Override background job schedules |

`.env.example` provides safe local placeholders. `.env.prod.example` defines production Compose variables. Never commit real credentials.

## Installation and Setup

### Prerequisites

- Docker with Compose
- .NET 10 SDK for direct backend development
- Node.js 22+
- pnpm 9.15+
- PostgreSQL 17 for direct use outside Compose

On Windows, if `dotnet` resolves to .NET 9, use the repository-documented local .NET 10 executable at `%USERPROFILE%\.dotnet\dotnet.exe`.

### Local setup

```bash
git clone https://github.com/efekansolmaz/Episode-Alert.git && cd Episode-Alert
pnpm install
docker compose up -d postgres

dotnet restore backend/EpisodeAlert.slnx
dotnet run --project backend/src/EpisodeAlert.API
dotnet run --project backend/src/EpisodeAlert.Worker
pnpm --filter @episodealert/web dev
```

Service ports in direct development (using default `launchSettings.json` profiles) are:

- API: `http://localhost:5155` (set `VITE_DEV_API_TARGET=http://localhost:5155` when running `pnpm --filter @episodealert/web dev`, or start the API with `--urls http://localhost:5080`, which is the Vite proxy default)
- Worker/Hangfire: `http://localhost:5238`
- Web: `http://localhost:5173`
- PostgreSQL: `localhost:5432`

## Running Tests

```bash
# Backend
dotnet test backend/EpisodeAlert.slnx -c Release

# Frontend
pnpm --filter @episodealert/api-client test
pnpm --filter @episodealert/web test

# Browser E2E (after starting the isolated stack)
docker compose -p episodealert-e2e -f docker-compose.e2e.yml up -d --build --wait
E2E_BASE_URL=http://127.0.0.1:18080 pnpm --filter @episodealert/web test:e2e
docker compose -p episodealert-e2e -f docker-compose.e2e.yml down -v
```

## Known Limitations and Future Improvements

- The native mobile application exists only as a reserved/future structure; no React Native/Expo implementation is present.
- TMDB-backed popularity and watch-provider features depend on an API read token.
- Provider quality and availability vary by provider, region, and upstream terms.
- Web Push guarantees depend on third-party provider confirmation and may duplicate in the documented crash window.
- No verified production traffic metrics, external uptime SLA, or independent penetration-test report are included.
- No code-coverage percentage is currently reported.
- Docker Compose is for local or a single-VPS deployment; Kubernetes manifests and autoscaling are not implemented.
- A live production environment is explicitly outside the current workspace baseline.
- Release and backup workflows require operator-managed secrets, domains, certificates, object storage, and external infrastructure.

## License and Attribution

The source code is licensed under the MIT License — see [LICENSE](LICENSE).

Third-party content and software notices (including provider data terms and Hangfire LGPLv3 notice) are documented in [NOTICE](NOTICE). To report a security vulnerability privately, see [SECURITY.md](SECURITY.md).

Third-party data remains subject to its provider terms:

- TMDB data; TMDB attribution and JustWatch streaming attribution are required where applicable.
- TVmaze schedule and episode data under CC BY-SA 4.0.
- AniList metadata and schedule data.
- Posters, backdrops, logos, and other assets remain property of their respective owners.
