# EpisodeAlert — REST API

Base path: `/api`. Interactive docs: `/swagger` (non-Production environments, e.g. Development) and the OpenAPI document at `/swagger/v1/swagger.json`.

## Conventions

| Topic | Convention |
|---|---|
| Content type | `application/json; charset=utf-8` |
| Property names | `camelCase` |
| Enum values | `snake_case` strings (e.g. `aired_confirmed`, `web_push`). Query enum parameters require strict defined enum strings (canonical `snake_case` or exact member name compatibility); numeric, undefined, and malformed-underscore values are rejected with `400 validation_failed`. |
| Instants | ISO-8601 UTC with `Z` (e.g. `2026-11-20T18:00:00Z`) |
| Dates | `YYYY-MM-DD` (calendar dates without a time) |
| Times of day | `HH:mm` (24h, e.g. quiet hours `22:00`) |
| Country codes | ISO-3166-1 alpha-2 upper case (`TR`, `US`). `WW` = worldwide (internal reserved code) |
| Time zones | IANA identifiers (`Europe/Istanbul`) |
| IDs | Internal IDs are UUIDs. External provider IDs never replace internal IDs. |
| Auth | `Authorization: Bearer <accessToken>` for all endpoints except `/api/auth/*`, `/api/regions`, `/health/*` |
| Caching | All `/api/*` responses (including `4xx`/`5xx` errors) default to `Cache-Control: no-store` and `Pragma: no-cache` unless an endpoint sets an explicit policy. Exception: `GET /api/calendar/feed/{token}.ics` emits `Cache-Control: private, max-age=300` without `Pragma: no-cache`. |

### Pagination

Query: `page` (1-based, default 1), `pageSize` (default 20, max 100).

```json
{ "items": [], "page": 1, "pageSize": 20, "totalCount": 0, "totalPages": 0 }
```

### Errors (RFC 7807 Problem Details)

```json
{
  "type": "https://httpstatuses.io/400",
  "title": "Validation failed",
  "status": 400,
  "detail": "One or more validation errors occurred.",
  "code": "validation_failed",
  "traceId": "00-…",
  "errors": { "offsetMinutes": ["'Offset Minutes' must be between 1 and 43200."] }
}
```

`code` values: `validation_failed`, `unauthorized`, `forbidden`, `not_found`, `conflict`, `rate_limited`, `provider_unavailable`, `invalid_credentials`, `invalid_refresh_token`, `email_taken`, `invalid_token`, `email_not_verified`, `email_unsubscribed`, `email_delivery_suppressed`, `email_unavailable`, `duplicate_rule`, `rule_limit_reached`, `device_limit_reached`, `internal_error`.

Status codes: 200, 201, 202, 204, 400, 401, 403, 404, 409, 429, 499 (client disconnected / request aborted before response started; returns no body without error logging, while server-side cancellations return 500), 502/503 (provider failures surfaced only when nothing could be served), 500.

### Rate limiting

* `auth` policy: 10 requests/minute per IP on login/register/refresh/logout/`DELETE /api/auth/sessions/{familyId}`/logout-all/forgot/reset/`verify-email`/change-password and `DELETE /api/users/me` (rate limiting runs before JWT session database validation).
* `calendar_feed` policy: 60 requests/minute per IP on `GET /api/calendar/feed/{token}.ics`.
* `user_import` policy: 10 requests/minute per user on `POST /api/users/me/import`.
* `users_recommendations` policy: 10 requests/minute per user on `GET /api/users/me/recommendations`.
* `user_streaming_services` policy: 30 requests/minute per user on `PUT /api/users/me/streaming-services`.
* `notifications_test` policy: 5 requests/minute per user on `POST /api/notifications/test`.
* `notifications_email_test` policy: 3 requests/minute per user on `POST /api/notifications/email/test`.
* `notifications_email_consent` policy: 10 requests/minute per user on `POST /api/notifications/email/resubscribe` and `POST /api/notifications/email/suppression/clear`.
* `email_verification_send` policy: 3 requests/15 minutes per user on `POST /api/notifications/email/verification/send`.
* `email_unsubscribe` policy: 20 requests/minute per IP on `POST /api/notifications/email/unsubscribe` and `POST /api/notifications/email/unsubscribe/one-click`.
* `notifications_devices` policy: 20 requests/minute per user on `POST /api/notifications/devices`.
* `shows_import` policy: 30 requests/minute per user on `POST /api/shows/import`.
* `shows_search` policy: 30 requests/minute per user on `GET /api/shows/search`.
* `shows_popular` policy: 60 requests/minute per user on `GET /api/shows/popular`, `GET /api/shows/{id}/recommendations`, and `GET /api/platforms/discover`.
* `global` policy: 300 requests/minute per user (or IP when anonymous).
* 429 responses include `Retry-After`.

### CSRF

The refresh token lives in an `HttpOnly`, `Secure` (outside Development), `SameSite=Strict` cookie named `ea_refresh`, scoped to path `/api/auth`.
Cookie-authenticated endpoints (`/api/auth/refresh`, `/api/auth/logout`, `/api/auth/logout-all`, `DELETE /api/auth/sessions/{familyId}`, `DELETE /api/users/me`) require the header
`X-EpisodeAlert-Client: web`. Browsers cannot attach custom headers cross-site without a CORS preflight, which the API rejects for unknown origins.

---

## Shared DTOs

```ts
type ShowType = "tv" | "anime";
type ReleaseStatus = "scheduled" | "aired_confirmed" | "delayed" | "unknown";
type Confidence = "low" | "medium" | "high";
type Provider = "tvmaze" | "tmdb" | "anilist" | "imdb" | "thetvdb" | "mal" | "dev_seed";
type TrackingStatus = "watching" | "plan_to_watch" | "completed" | "paused" | "dropped";
type AvailabilityType = "flatrate" | "free" | "ads" | "rent" | "buy";
type RecommendationRelationType = "similar" | "sequel" | "prequel" | "side_story" | "spin_off";
type NotificationChannel = "in_app" | "web_push" | "email";
type NotificationType = "upcoming_reminder" | "aired" | "release_changed" | "test";

interface UserDto { id: string; email: string; displayName: string; createdAt: string }

interface AuthResponse { accessToken: string; expiresAt: string; user: UserDto }

interface SessionDto { familyId: string; createdAt: string; expiresAt: string; createdByIp: string | null; userAgent: string | null; isCurrent: boolean }

interface PreferencesDto {
  language: "en" | "tr";
  timeZone: string;               // IANA
  defaultCountryCode: string;     // default calendar region
  theme: "dark" | "light" | "system";
  quietHoursEnabled: boolean;
  quietHoursStart: string;        // "HH:mm"
  quietHoursEnd: string;          // "HH:mm"
}

interface UserRegionDto { countryCode: string; isPrimary: boolean }

interface UserProfileDto extends UserDto { preferences: PreferencesDto; regions: UserRegionDto[] }

interface ShowSummaryDto {
  id: string | null;          // internal id; null when the title has not been imported yet
  sourceKey: string;          // "<provider>:<externalId>", e.g. "tvmaze:169", "anilist:21", "tmdb:1396"
  title: string;
  originalTitle: string | null;
  overview: string | null;    // plain text (HTML stripped server-side)
  posterUrl: string | null;
  backdropUrl: string | null;
  showType: ShowType;
  status: string | null;      // "running" | "ended" | "upcoming" | "in_production" | "canceled" | "unknown"
  firstAirDate: string | null;
  year: number | null;
  genres: string[];
  originCountry: string | null;
  isFollowed: boolean;
  isDemo: boolean;            // true for development seed data
  sources: Provider[];
}

interface PlatformDto { id: string; name: string; logoUrl: string | null; websiteUrl: string | null; tmdbProviderId: number | null }

interface ReleaseDto {
  id: string;
  countryCode: string;        // "WW" = worldwide release
  scheduledAtUtc: string;
  isTimeKnown: boolean;       // false when the provider only supplied a date; then scheduledAtUtc is 12:00Z of that date and only the (UTC) date is meaningful
  status: ReleaseStatus;
  confidence: Confidence;
  source: Provider;
  network: string | null;     // broadcaster / web channel as reported by the source
  platform: PlatformDto | null; // only set when the source explicitly ties the release to a platform
  lastVerifiedAt: string | null;
}

interface CalendarItemDto {
  releaseId: string; episodeId: string; showId: string;
  showTitle: string; showType: ShowType; posterUrl: string | null;
  seasonNumber: number; episodeNumber: number; episodeName: string | null;
  scheduledAtUtc: string; isTimeKnown: boolean;
  countryCode: string;
  isRegionalMatch: boolean;   // true when countryCode == requested country or "WW"
  status: ReleaseStatus; confidence: Confidence; source: Provider;
  network: string | null; platform: PlatformDto | null;
  isFollowed: boolean; isWatched: boolean; lastVerifiedAt: string | null;
  isDemo: boolean;
}

interface ProviderStatusDto { provider: Provider; status: "ok" | "unavailable" | "not_configured"; message: string | null }
```

---

## Authentication

| Method | Path | Body | Response |
|---|---|---|---|
| POST | `/api/auth/register` | `{ email, password, displayName, language?, timeZone?, countryCode? }` | 201 `AuthResponse` + refresh cookie |
| POST | `/api/auth/login` | `{ email, password }` | 200 `AuthResponse` + refresh cookie; 401 `invalid_credentials` |
| POST | `/api/auth/refresh` | — (cookie + `X-EpisodeAlert-Client`) | 200 `AuthResponse` (rotates cookie); 401 `invalid_refresh_token` |
| POST | `/api/auth/logout` | — (cookie + header) | 204, revokes token family & clears cookie |
| GET | `/api/auth/sessions` | — (Bearer + optional cookie) | `SessionDto[]` active non-revoked session families for current user |
| DELETE | `/api/auth/sessions/{familyId}` | — (Bearer + `X-EpisodeAlert-Client`) | 204 (or 404 if missing / owned by another user); clears cookie if revoking current session |
| POST | `/api/auth/logout-all` | — (Bearer + `X-EpisodeAlert-Client`) | 204, revokes all active refresh token families & clears cookie |
| POST | `/api/auth/forgot-password` | `{ email }` | 202 always (no account enumeration) |
| POST | `/api/auth/reset-password` | `{ email, token, newPassword }` | 204; 400 on invalid token (transactional with full session revocation) |
| POST | `/api/auth/verify-email` | `{ userId, token }` | 204 (does not rotate security stamp or invalidate sessions); 400 `invalid_token` on invalid, expired, unknown user, or replay after verification |
| POST | `/api/auth/change-password` | `{ currentPassword, newPassword }` (Bearer + `X-EpisodeAlert-Client`) | 204, rotates security stamp, revokes all existing refresh tokens & rotates caller's refresh cookie |

Password policy: ≥ 8 chars, at least one letter and one digit. Access tokens (`HS256`) live 15 minutes (subject existence, `SecurityStamp`, and active session family checked after rate limiting); refresh tokens 30 days, rotated on every use with reuse detection (reusing a revoked token revokes the whole family). Auth responses include `Cache-Control: no-store`.

## Users, preferences and regions

| Method | Path | Body | Response |
|---|---|---|---|
| GET | `/api/users/me` | — | `UserProfileDto` |
| PUT | `/api/users/me` | `{ displayName }` | `UserProfileDto` |
| DELETE | `/api/users/me` | `{ currentPassword }` (Bearer + `X-EpisodeAlert-Client`) | 204, verifies password, revokes sessions & deletes user with cascade cleanup, clears refresh cookie |
| PUT | `/api/users/me/preferences` | `PreferencesDto` | `UserProfileDto` |
| GET | `/api/regions` | — | `{ code, name }[]` supported countries |
| GET | `/api/users/me/regions` | — | `UserRegionDto[]` |
| PUT | `/api/users/me/regions` | `{ primary: "TR", additional: ["US","GB"] }` (max 10 additional) | `UserRegionDto[]` |
| GET | `/api/users/me/streaming-services` | — | `UserStreamingServicesResponse` (local DB only; zero outbound provider calls; `Cache-Control: no-store`) |
| PUT | `/api/users/me/streaming-services` | `{ platformKeys: string[], countryCode?: string }` (max 30 canonical keys) | `UserStreamingServicesResponse` (idempotent replacement; rate-limited by `user_streaming_services`, default `30`/min) |
| GET | `/api/users/me/recommendations` | Query: `limit=12` (clamped `1..20`) | `PersonalizedRecommendationsResponse` (per-user rate limit `users_recommendations`, default `10`/min; `Cache-Control: no-store`, `Pragma: no-cache`) |
| GET | `/api/users/me/export` | Query: `format=json\|csv` | `UserExportDto` (`schemaVersion: 1`) or streamed RFC 4180 CSV (`Cache-Control: no-store`) |
| POST | `/api/users/me/import` | Query: `dryRun=false\|true`; Body: `UserImportRequest` (≤ 2 MiB, `schemaVersion: 1`) | `UserImportResultDto` (idempotent, non-destructive merge; rate-limited by `user_import` policy, default 10 req/min) |

Personalized recommendations (`GET /api/users/me/recommendations?limit=12`):

* Requires authentication (`401` when unauthenticated). Invalid non-integer `limit` values return `400 validation_failed`. Valid integers are clamped to `1..20` (default `12`).
* Enforces the per-user `users_recommendations` rate-limit policy (`RateLimiting:UsersRecommendationsPermitPerMinute`, default `10`/min), returning `429 rate_limited` with `Retry-After` before database or provider work.
* Responses always carry `Cache-Control: no-store` and `Pragma: no-cache`. No per-user server-side cache is used; only shared non-PII provider caches are reused.
* Excludes all followed shows (including `dropped`) from returned items; `dropped` and `dev_seed` shows never contribute positive taste signals or seed selection.
* Logical provider-call budgets per request (seed calls and genre backfill combined): max `4` total, max `3` TMDB, max `2` AniList, max `12` candidates per seed, with a linked `12s` provider-phase timeout. On a cold process or expired 24-hour genre cache, TMDB `GetGenresAsync` may perform `1` additional HTTP request during genre backfill (or inside TMDB recommendation/discover mapping). Caller cancellation propagates unchanged without returning partial results.
* Fallback semantics:
  * Empty watchlist → `200`, `mode: "empty_watchlist"`, `items: []`, `providers: []` (zero provider calls).
  * All-`dropped` or zero-positive-signal watchlist → `200`, `mode: "personalized"`, `items: []`, `providers: []` (zero provider calls).
  * Providers succeed with zero unfollowed matches → `200`, `mode: "personalized"`, empty `items` or local catalog matches (never `503`).
  * Partial provider outage → `200`, `mode: "personalized"`, surviving recommendations and honest per-provider statuses (`"unavailable"` only when all attempted calls to that provider failed; per-show 404s do not mark a provider unavailable).
  * All relevant providers `not_configured` → `200`, `mode: "fallback_catalog"` when local catalog matches exist, else `mode: "personalized"` with `items: []`.
  * Total provider outage with local catalog candidates → `200`, `mode: "fallback_catalog"`; without catalog candidates → `503 provider_unavailable` Problem Details.

```ts
type PersonalizedRecommendationMode = "personalized" | "empty_watchlist" | "fallback_catalog";
type PersonalizedRecommendationReasonType =
  | "because_you_follow"
  | "related_to_followed"
  | "genre_match"
  | "catalog_popular";

interface PersonalizedRecommendationReasonDto {
  type: PersonalizedRecommendationReasonType;
  sourceShowId: string | null;
  sourceShowTitle: string | null;
  relationType: RecommendationRelationType | null;
  genre: string | null;
}

interface PersonalizedRecommendationItemDto extends ShowSummaryDto {
  reason: PersonalizedRecommendationReasonDto;
}

interface PersonalizedRecommendationsResponse {
  mode: PersonalizedRecommendationMode;
  items: PersonalizedRecommendationItemDto[];
  providers: ProviderStatusDto[];
}

interface UserStreamingServiceDto {
  platformKey: string;              // canonical key: "tmdb:<providerId>" or "local:<platformGuid>"
  streamingPlatformId: string | null; // matched local StreamingPlatform.Id, if any
  tmdbProviderId: number | null;
  displayName: string;              // server-resolved snapshot (live local name when linked)
  logoPath: string | null;          // server-resolved snapshot
  websiteUrl: string | null;        // from linked local StreamingPlatform, if any
  createdAt: string;
}

interface UserStreamingServicesResponse {
  items: UserStreamingServiceDto[];
}

interface UpdateUserStreamingServicesRequest {
  platformKeys: string[];           // max 30 distinct canonical keys; [] clears all saved services
  countryCode?: string | null;      // optional supported ISO 3166-1 alpha-2 region hint for TMDB lookup
}
```

Saved streaming services (`GET`/`PUT /api/users/me/streaming-services`):

* Stores one global list of streaming services per authenticated user (max `30` distinct entries), decoupled from `GET /api/users/me` and `UserExportDto` (`schemaVersion: 1`).
* `GET` reads strictly from the local database with zero outbound provider HTTP calls and returns items sorted deterministically by `displayName` (case-insensitive) then `platformKey` (ordinal).
* `PUT` is an idempotent full replacement guarded by Tier 1 (`users FOR SHARE`) + Tier 2 (`user_streaming_services` advisory lock) transactions. Keys are validated and canonicalized (`tmdb:<positiveInt>` or `local:<nonEmptyGuid>`); malformed, duplicate, null, >30, and unresolvable new keys return `400 validation_failed`.
* Display names and logo paths are resolved server-side (never trusted from clients) via `GET /api/platforms/discover` catalog resolution and local `streaming_platforms`. Already-saved keys retained in the payload keep their snapshot metadata even when out of region, removed from the local catalog (`ON DELETE SET NULL`), or when TMDB is unavailable/unconfigured. Retained entries preserve their original `createdAt`.
* Note: TMDB `/watch/providers/tv` does not classify platforms by monetization type (`flatrate`, `free`, `ads`, `rent`, `buy`); monetization filtering is applied explicitly at Discover time.

Import semantics (`POST /api/users/me/import`):
* Accepts unmodified `GET /api/users/me/export?format=json` (`schemaVersion: 1`) payloads (extra fields such as `exportedAtUtc`, `preferences`, `regions`, and `reminderRules` are ignored).
* Resolves shows by `showId` first, falling back to `(provider, externalId)` against the local catalog (zero live external provider HTTP calls). Resolves episodes by `episodeId` first, falling back to `(resolvedShowId, seasonNumber, episodeNumber)`.
* Non-destructive, idempotent merge: inserts missing watchlist shows, updates `trackingStatus` / `isFavorite` / `notificationsMuted` if changed, marks resolved episodes as watched, and never deletes existing shows or unmarks watched episodes.
* Pass `?dryRun=true` to preview exact counts and up to 20 unmatched show titles without writing to the database.
* Enforces a 2 MiB request body cap (`413 Payload Too Large`), max 2 000 watchlist items, max 20 000 watched episodes, and the per-user `user_import` rate-limit policy (`RateLimiting:UserImportPermitPerMinute`, default `10`/min).

## Shows & discovery

| Method | Path | Query / Body | Response |
|---|---|---|---|
| GET | `/api/shows/search` | `q` (2–100 chars), `type=all\|tv\|anime` | `{ items: ShowSummaryDto[], providers: ProviderStatusDto[] }` |
| GET | `/api/shows/popular` | `type=tv\|anime`, `sort=popular\|trending`, `genre?` (1–64 chars: letters, digits, spaces, `-`, `&`), `country?` (origin country, supported ISO 3166-1 alpha-2), `watchRegion?` (streaming region, supported ISO 3166-1 alpha-2; requires `platforms` or `availability`, defaults to primary region when omitted), `platforms?` (comma-separated canonical keys `tmdb:<positiveInt>` or `local:<guid>`, max 10 distinct), `availability?` (comma-separated `flatrate\|free\|ads\|rent\|buy`, max 5 distinct), `page?` | `{ items, providers, source: Provider \| "catalog" }` |
| GET | `/api/shows/genres` | `type=tv\|anime` | `{ id, name }[]` |
| POST | `/api/shows/import` | `{ sourceKey }` | 200 `{ id }` (idempotent; returns existing show if already imported) |
| GET | `/api/shows/{id}` | — | `ShowDetailDto` |
| GET | `/api/shows/{id}/seasons` | — | `SeasonDto[]` |
| GET | `/api/shows/{id}/episodes` | `season?` | `EpisodeDto[]` |
| GET | `/api/shows/{id}/releases` | `country?`, `upcomingOnly=true` | `ReleaseItem[]` (`CalendarItemDto`) |
| GET | `/api/shows/{id}/availability` | `country?` (defaults to primary region) | `AvailabilityResponse` |
| GET | `/api/shows/{id}/recommendations` | — | `ShowRecommendationsResponse` (max 12 items; rate-limited by `shows_popular`) |

```ts
interface SeasonDto { id: string; seasonNumber: number; name: string | null; overview: string | null; airDate: string | null; episodeCount: number; watchedCount: number }

interface EpisodeDto {
  id: string; seasonNumber: number; episodeNumber: number; name: string | null; overview: string | null;
  runtime: number | null; airDate: string | null; isWatched: boolean; releases: ReleaseDto[];
}

interface ShowDetailDto extends ShowSummaryDto {
  id: string; endDate: string | null; originalLanguage: string | null; network: string | null;
  seasons: SeasonDto[];
  externalIds: { provider: Provider; externalId: string; url: string | null }[];
  tracking: { isFavorite: boolean; trackingStatus: TrackingStatus; addedAt: string; watchedCount: number; totalEpisodes: number; notificationsMuted: boolean } | null;
  nextRelease: CalendarItemDto | null;   // in the caller's primary region (falls back to worldwide/original)
  lastSyncedAt: string | null;
  attribution: string[];                 // provider attribution lines to render
}

interface AvailabilityResponse {
  showId: string; countryCode: string;
  status: "ok" | "no_data" | "not_configured";
  platforms: { platform: PlatformDto; availabilityType: AvailabilityType; lastCheckedAt: string }[];
  attribution: string | null;            // e.g. "Streaming data provided by JustWatch via TMDB"
}

interface ShowRecommendationItemDto extends ShowSummaryDto {
  relationType: RecommendationRelationType;
}

interface ShowRecommendationsResponse {
  showId: string;
  items: ShowRecommendationItemDto[];    // max 12 items; source show and adult titles excluded
  providers: ProviderStatusDto[];
}
```

Popular discovery regional filtering (`GET /api/shows/popular`):

* `country` filters the show's **origin country** (`with_origin_country` / `Show.OriginCountry`). `watchRegion` specifies the **streaming region** in which platform/monetization availability is evaluated; supplying `watchRegion` without `platforms` or `availability` returns `400 validation_failed`. When `platforms` or `availability` is provided and `watchRegion` is omitted, `watchRegion` defaults to the caller's primary region.
* `platforms` accepts up to `10` distinct canonical provider keys separated by commas (`tmdb:<positiveInt>` or `local:<nonEmptyGuid>`, max length `512`). Empty segments, malformed keys, leading zeros, `Guid.Empty`, and duplicates after normalization return `400 validation_failed`. Multiple platforms use **OR** semantics.
* `availability` accepts up to `5` distinct values separated by commas (`flatrate`, `free`, `ads`, `rent`, `buy`, max length `128`). Numeric strings, unknown values, empty segments, and duplicates after normalization return `400 validation_failed`.
* When `platforms` and `availability` are omitted, existing unfiltered behavior (`tv` → TMDB, `anime` → AniList, fallback → local catalog) is preserved unchanged.
* When `platforms` or `availability` is active:
  * Filtered TMDB requests always use `discover/tv` (never `trending/tv/week`, which ignores watch-provider filters), with canonical sorted `|`-delimited `with_watch_providers` / `with_watch_monetization_types` parameters and zero per-show `watch/providers` calls.
  * AniList does not support regional streaming-provider filtering, so filtered `type=anime` requests are never routed to AniList. When TMDB is configured, all keys resolve to TMDB provider IDs, and `genre` is omitted or maps to a TMDB TV genre ID, TMDB `discover/tv` is queried with `with_genres=16` (or `16,<mappedGenreId>`) and `with_origin_country={country ?? "JP"}` (`source: "tmdb"`; note that passing an explicit non-`JP` `country` overrides the `JP` default and non-Japanese animated titles returned by TMDB may report `showType: "tv"`). Otherwise (TMDB unconfigured/unavailable, local-only platform key, or AniList-only genre), the endpoint falls back to local PostgreSQL `PlatformAvailability` (`source: "catalog"`) with an explicit limitation message in `providers`.
  * Local catalog fallback applies `showType`, `genre`, `country` (origin country), `watchRegion`, platform OR matching, and `availability` filtering in SQL before `Skip`/`Take` pagination and performs zero database writes.

## Watchlist

| Method | Path | Body / Query | Response |
|---|---|---|---|
| GET | `/api/users/me/shows` | `q?`, `type?`, `favorite?`, `status?`, `muted=true\|false`, `unwatchedOnly=true\|false` (default omitted/false; filters to shows with ≥ 1 aired unwatched episode evaluated against the user's primary/additional release regions, excluding `unknown` and `delayed` releases; excludes `dropped` shows unless `status=dropped` is explicitly supplied), `platformId?` (GUID), `country?` (ISO 3166-1 alpha-2; affects `platformId`/`myServices` streaming availability filtering only — never release-region resolution; defaults to primary region when `platformId` or `myServices=true` is specified), `myServices=true\|false` (default `false`; matches saved streaming services with `flatrate` availability only in `country`, excluding `free`/`ads`/`rent`/`buy`; zero external provider calls), `sort=title\|next_episode\|added_desc`, `page`, `pageSize` | `Paged<UserShowDto>` |
| POST | `/api/shows/{id}/follow` | — | 200 `UserShowDto` (idempotent) |
| DELETE | `/api/shows/{id}/follow` | — | 204 |
| PUT | `/api/users/me/shows/{showId}` | `{ isFavorite?, trackingStatus?, notificationsMuted? }` | `UserShowDto` |

```ts
interface NextUnwatchedEpisodeDto {
  episodeId: string;
  seasonNumber: number;
  episodeNumber: number;
  episodeName: string | null;
  airDate: string | null;
  scheduledAtUtc: string | null;
  isTimeKnown: boolean;
  countryCode: string | null;
  releaseStatus: ReleaseStatus | null;
}

interface UserShowDto {
  show: ShowSummaryDto; addedAt: string; isFavorite: boolean; trackingStatus: TrackingStatus;
  nextRelease: CalendarItemDto | null; watchedCount: number; totalEpisodes: number; notificationsMuted: boolean;
  airedUnwatchedCount: number; nextUnwatchedEpisode: NextUnwatchedEpisodeDto | null;
}
```

Watchlist aired-unwatched semantics:

* Each episode's effective release is resolved using the user's release regions (`primary` → `WW` → `additional` → earliest original broadcast), never the `country` streaming-availability query parameter.
* An episode counts as aired-unwatched on Watchlist when unwatched and either: its effective release is `aired_confirmed`; its effective release is not `unknown` and not `delayed` and has passed (`scheduledAtUtc <= now` when `isTimeKnown=true`, else UTC release date `< todayUtc`); or it has no release rows and `airDate < todayUtc`.
* `nextUnwatchedEpisode` selects regular episodes (`seasonNumber > 0`) ahead of specials (`seasonNumber == 0`), ordered deterministically by `(seasonNumber == 0 ? MAX : seasonNumber, episodeNumber, episodeId)`, and is `null` when `airedUnwatchedCount` is `0`.
* `GET /api/users/me/up-next` retains its existing `delayed` handling unchanged.

## Episode progress

| Method | Path | Body / Query | Response |
|---|---|---|---|
| GET | `/api/users/me/progress` | `showId?` | `{ episodeId, showId, watchedAt }[]` |
| PUT | `/api/episodes/{id}/progress` | `{ watchedAt? }` | 200 `ProgressDto` (`{ episodeId, showId, watchedAt, previousTrackingStatus, currentTrackingStatus, trackingStatusChanged }`) |
| DELETE | `/api/episodes/{id}/progress` | — | 204 |
| PUT | `/api/shows/{id}/seasons/{seasonNumber}/progress` | `{ watchedAt? }` | 200 `SeasonProgressDto` (`{ showId, seasonNumber, affectedCount, watchedCount, totalCount, previousTrackingStatus, currentTrackingStatus, trackingStatusChanged }`; idempotent; preserves existing `watchedAt`) |
| DELETE | `/api/shows/{id}/seasons/{seasonNumber}/progress` | — | 204 |
| PUT | `/api/shows/{id}/progress/up-to` | `{ episodeId, watchedAt? }` | 200 `ShowProgressUpToDto` (`{ showId, upToEpisodeId, seasonNumber, episodeNumber, affectedCount, watchedCount, totalCount, previousTrackingStatus, currentTrackingStatus, trackingStatusChanged }`; idempotent; regular seasons exclude Season 0 specials; Season 0 targets specials only) |

Automatic tracking status transitions (`TrackingStatusTransitionPolicy`):

* For followed shows, progress writes and status transitions commit atomically inside a single transaction under the canonical lock order (`users FOR SHARE` → `watchlist` → `reminder_reconcile` when suppressing → child-table row locks).
* Unfollowed shows are never auto-followed (`previousTrackingStatus` and `currentTrackingStatus` are `null`, `trackingStatusChanged` is `false`).
* `dropped` shows never transition automatically.
* Season 0 specials (`seasonNumber == 0`) do not trigger status transitions and do not block automatic completion.
* Marking a regular episode (`seasonNumber > 0`) as watched when it was previously unwatched:
  * `plan_to_watch` → `watching` (or directly `completed` if completion conditions below are met).
  * `paused` → `watching` (or directly `completed` if completion conditions below are met).
  * `watching` / `plan_to_watch` / `paused` → `completed` **only** when `show.status` is `"ended"` or `"canceled"`, the show is synced (`dataOrigin == dev_seed` or `lastSyncedAt != null`), at least one regular season exists, every regular season has synced episodes, and all regular episodes are watched.
* Unmarking a watched regular episode on a `completed` show transitions `completed` → `watching` (even if previously marked `completed` manually).
* Repeated/idempotent no-op calls return `trackingStatusChanged: false` and never trigger unnecessary transitions or reminder reconciliation.
* Transitioning away from `watching` suppresses pending scheduled reminders and pending outbox retries in the same transaction; transitioning into `watching` (when unmuted) triggers post-commit reminder reconciliation.

## Calendar

`GET /api/calendar`

| Param | Default | Description |
|---|---|---|
| `country` | user's default calendar region | ISO country |
| `from`, `to` | current month | Local dates (inclusive) in `timeZone`; range ≤ 62 days (`followedOnly=true`) or ≤ 45 days (`followedOnly=false`, bounded to 2 500 release rows) |
| `timeZone` | user's preference | IANA zone used to interpret `from`/`to` |
| `showType` | all | `tv` / `anime` |
| `platform` | all | platform id |
| `status` | all | release status |
| `followedOnly` | `true` | Only followed shows |
| `includeOriginal` | `true` | Include original broadcasts in other countries when no regional release exists |
| `myServices` | `false` | When `true`, filters in SQL by show-level `platform_availability` (`flatrate` only, excluding `free`/`ads`/`rent`/`buy`) matching the user's saved streaming services in `country` (applied before the 2 500-row cap for `followedOnly=false`). Independent and composable with release-level `platform` using AND semantics. Never alters release dates, times, statuses, or `CalendarItemDto.platform`. |

Response: `{ country, timeZone, from, to, items: CalendarItemDto[] }` sorted by `scheduledAtUtc`.

Region resolution per episode: a release in the requested country wins, then a worldwide (`WW`) release, then (when `includeOriginal=true`) the earliest original broadcast, flagged `isRegionalMatch=false`. Only one item per episode is returned.

Other dashboard endpoints:

* `GET /api/calendar/upcoming?limit=10` — next releases of followed shows (primary region).
* `GET /api/calendar/today` — releases today (user timezone, primary region, followed + catalogue).
* `GET /api/calendar/missed?days=14&limit=10` — recently aired, unwatched episodes for followed shows (excluding `dropped`), within the last `days` (`1..30`, default `14`), ordered most recently aired first (`limit` `1..50`, default `10`).

## Platforms

| Method | Path | Query | Response |
|---|---|---|---|
| GET | `/api/platforms` | `country?` | `PlatformDto[]` (local catalog platforms with availability rows) |
| GET | `/api/platforms/discover` | `country?` (supported ISO 3166-1 alpha-2; defaults to primary region) | `DiscoverPlatformsResponse` (read-only; rate limit `shows_popular`; max 50 items; 24h bounded TMDB cache with local catalog fallback) |
| GET | `/api/platforms/availability` | `country?`, `showIds?` (comma separated; defaults to followed shows) | `{ showId, platforms: {platform, availabilityType}[] }[]` |

```ts
interface DiscoverPlatformDto {
  key: string;                  // stable key: "tmdb:<providerId>" or "local:<platformGuid>"
  id: string | null;            // matched local StreamingPlatform.Id, if any
  tmdbProviderId: number | null;
  name: string;
  logoUrl: string | null;
  websiteUrl: string | null;
  displayPriority: number;
}

interface DiscoverPlatformsResponse {
  countryCode: string;
  source: "tmdb" | "catalog";
  items: DiscoverPlatformDto[];
  providers: ProviderStatusDto[];
}
```

`GET /api/platforms/discover` enriches TMDB's regional TV watch-provider catalog (`watch/providers/tv?watch_region=<country>`) with matching local `StreamingPlatform` metadata (`id`, `websiteUrl`, fallback `logoUrl`) by exact `tmdbProviderId` without creating or modifying database rows. When TMDB is unconfigured or unavailable, it falls back read-only to local platforms with `PlatformAvailability` in the requested region (`source: "catalog"` and honest `tmdb` provider status).

## Notifications

| Method | Path | Body | Response |
|---|---|---|---|
| GET | `/api/notifications/preferences` | — | `NotificationPreferencesDto` |
| PUT | `/api/notifications/preferences` | `NotificationPreferencesDto` | `NotificationPreferencesDto` |
| GET | `/api/notifications/rules` | — | `ReminderRuleDto[]` |
| POST | `/api/notifications/rules` | `{ offsetMinutes, isEnabled, channel }` | 201 `ReminderRuleDto`; 409 duplicate |
| PUT | `/api/notifications/rules/{id}` | `{ offsetMinutes, isEnabled, channel }` | `ReminderRuleDto` |
| DELETE | `/api/notifications/rules/{id}` | — | 204 |
| GET | `/api/notifications/devices` | — | `DeviceDto[]` |
| POST | `/api/notifications/devices` | `{ deviceType: "web_push", endpoint, keys: { p256dh, auth }, userAgent? }` (public `https://` endpoint ≤ 2048 UTF-8 bytes; 65-byte `0x04`-prefixed `p256dh` & 16-byte `auth` base64/base64url) | 201 `DeviceDto` (upsert by endpoint; 409 `device_limit_reached` at 20 devices) |
| DELETE | `/api/notifications/devices/{id}` | — | 204 |
| GET | `/api/notifications/push/config` | — | `{ enabled: boolean, publicKey: string \| null }` |
| GET | `/api/notifications/email/config` | — | `EmailConfigDto` (safe readiness, 15s cached breaker status, verification/consent/suppression state; zero SMTP secrets) |
| POST | `/api/notifications/email/test` | — | 202 (enqueues test email); 409 `email_not_verified` / `email_unsubscribed` / `email_delivery_suppressed`; 503 `email_unavailable`; rate-limited (`3`/min/user) |
| POST | `/api/notifications/email/verification/send` | — | 202 `{ status: "sent" }` or 200 `{ status: "already_verified" }`; 503 `email_unavailable`; rate-limited (`3`/15 min/user) |
| POST | `/api/notifications/email/unsubscribe` | `{ token }` (anonymous) | 200 `{ unsubscribed, alreadyUnsubscribed }`; 400 `invalid_token` (idempotent; consent-epoch replay protected; rate-limited `20`/min/IP) |
| POST | `/api/notifications/email/unsubscribe/one-click` | Form `List-Unsubscribe=One-Click` + `?token=...` (anonymous, RFC 8058) | 200 `{ unsubscribed, alreadyUnsubscribed }`; 400 `invalid_one_click_request` / `invalid_token`; GET returns 405 |
| POST | `/api/notifications/email/resubscribe` | — | 200 `EmailConfigDto` (clears unsubscribe and invalidates older unsubscribe tokens; never clears delivery suppression) |
| POST | `/api/notifications/email/suppression/clear` | — | 200 `EmailConfigDto` (clears bounce suppression & resets failure count; never clears unsubscribe) |
| POST | `/api/notifications/test` | — | 202 (enqueues a test notification through the outbox; rate-limited) |
| GET | `/api/notifications/upcoming` | `page`, `pageSize` | `Paged<ScheduledNotificationDto>` |
| GET | `/api/notifications/history` | `type?`, `channel?`, `unreadOnly=false`, `page`, `pageSize` | `Paged<NotificationHistoryDto>` |
| GET | `/api/notifications/unread-count` | — | `{ count }` |
| POST | `/api/notifications/history/{id}/read` | — | 204 |
| POST | `/api/notifications/history/read-all` | — | 204 |

```ts
interface EmailConfigDto {
  enabled: boolean; configured: boolean;
  configurationStatus: "not_configured" | "invalid_configuration" | "configured";
  canDeliver: boolean; availabilityReason: string | null; cooldownUntil: string | null;
  requireVerifiedEmail: boolean; emailConfirmed: boolean;
  unsubscribedAt: string | null; deliverySuppressedAt: string | null; deliverySuppressionReason: string | null;
  failureCount: number; lastDeliveredAt: string | null;
  configFingerprint?: string | null;
  configSource?: string | null;
  effectiveSecurityMode?: string | null;
  credentialMode?: string | null;
  invalidSettingKey?: string | null;
}
interface NotificationPreferencesDto {
  enabled: boolean;
  channels: NotificationChannel[];          // "in_app" is always included
  airedNotificationsEnabled: boolean;
  releaseChangeNotificationsEnabled: boolean;
  quietHoursEnabled: boolean; quietHoursStart: string; quietHoursEnd: string;
}
interface ReminderRuleDto { id: string; offsetMinutes: number; isEnabled: boolean; channel: NotificationChannel; createdAt: string }
interface DeviceDto { id: string; deviceType: "web_push"; isActive: boolean; createdAt: string; lastUsedAt: string | null; userAgent: string | null }
interface ScheduledNotificationDto {
  id: string; type: NotificationType; channel: NotificationChannel; dueAtUtc: string; status: "pending" | "enqueued" | "sent" | "cancelled" | "skipped" | "failed";
  showId: string; showTitle: string; seasonNumber: number; episodeNumber: number; episodeName: string | null;
  releaseAtUtc: string; countryCode: string; offsetMinutes: number | null;
}
interface NotificationHistoryDto {
  id: string; type: NotificationType; channel: NotificationChannel; title: string; body: string; url: string | null;
  showId: string | null; episodeReleaseId: string | null; sentAt: string; deliveryStatus: "delivered" | "failed" | "expired_subscription"; readAt: string | null;
}
```

Rules: `offsetMinutes` 1–43 200 (30 days); max 20 rules per user; `(offsetMinutes, channel)` unique per user. When `RequireVerifiedEmail=true`, enabling `email` in preferences or creating/enabling an `email` reminder rule while unverified returns `409 email_not_verified` (disabling `email` and managing `in_app`/`web_push` remain allowed). Saving `email` preferences/rules is permitted while SMTP is unconfigured.

History semantics: When `channel` is omitted and `unreadOnly=false`, `GET /api/notifications/history` returns entries across all supported channels (`in_app`, `web_push`, `email`), ordered by `sentAt DESC, id DESC`. When `channel` is provided, results are restricted strictly to that channel. Unread state applies exclusively to `in_app`: clients must treat `readAt` as meaningful only for `in_app` (existing worker write paths may set a non-null `readAt` timestamp on `web_push`/`email` delivery rows). `unreadOnly=true` without `channel` returns unread `in_app` entries only; `unreadOnly=true` combined with `channel=web_push` or `channel=email` returns `400 validation_failed`. `POST /api/notifications/history/{id}/read` returns `400 validation_failed` for non-`in_app` entries (`404 not_found` when missing or owned by another user), and `POST /api/notifications/history/read-all` updates only unread `in_app` entries. Internal delivery error strings are never exposed.

## Health

* `GET /health/live` — process liveness.
* `GET /health/ready` — database connectivity.

