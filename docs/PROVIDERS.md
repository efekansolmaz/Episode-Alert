# EpisodeAlert — External Data Providers

EpisodeAlert never scrapes websites. All data comes from documented public APIs and is subject to each provider's terms.

| Provider | Used for | Auth | Limits honoured |
|---|---|---|---|
| [TVmaze](https://www.tvmaze.com/api) | TV metadata, episodes with UTC `airstamp`, regional schedules (`/schedule?country=`), web-channel schedules (`/schedule/web`) | none | ≥ 20 req / 10 s per IP → client throttled to 2 req/s, 429 backoff, responses cached |
| [TMDB](https://developer.themoviedb.org/) | Popular / trending / discover, posters & backdrops, seasons & episodes, **regional watch providers** (JustWatch data) | `TMDB__ApiReadAccessToken` (v4 bearer) or `TMDB__ApiKey` | ~40 req/s soft limit → client throttled to 20 req/s |
| [AniList](https://docs.anilist.co/) | Anime metadata, popularity/trending, seasons, `airingSchedule` (`airingAt` UNIX timestamps) | none | 90 req/min (currently 30 in degraded mode) → client throttled to 0.5 req/s, honours `Retry-After` |

## Adapters

Located in `backend/src/EpisodeAlert.Infrastructure/Providers/{TvMaze,Tmdb,AniList}`. Each adapter:

* uses a named `HttpClient` with `AddStandardResilienceHandler` (timeouts, retry with exponential backoff + jitter, circuit breaker, `Retry-After` support) and a per-provider token-bucket `RateLimitingHandler`;
* caches responses in `IMemoryCache` (search 10 min, popular/trending 1 h, show detail 6 h, watch providers 12 h);
* maps responses to normalised records in `EpisodeAlert.Application.Providers` and never exposes provider DTOs;
* throws `ProviderUnavailableException` on exhausted retries; callers isolate failures per provider.

## Normalisation & identity

* `show_external_ids (provider, external_id)` is unique; a show can have many external ids (`tvmaze`, `tmdb`, `anilist`, `imdb`, `thetvdb`, `mal`).
* On import the adapter returns cross-references (TVmaze `externals.imdb/thetvdb`, TMDB `external_ids`, AniList `idMal`). The importer looks up existing shows by **any** matching external id before creating a new one, and attaches newly discovered ids (e.g. a TMDB import resolves the TVmaze show via `/lookup/shows?imdb=`).
* Episodes are identified by `(show_id, season_number, episode_number)`. AniList media are single-season entries (season 1).
* Every provider read of an episode's release creates an `episode_source_observations` row **only when the observed value changed**, preserving provenance.

## Release information

| Source | Country assignment | Time precision | Confidence |
|---|---|---|---|
| TVmaze network episode | network country (e.g. `US`, `TR`) | `airstamp` (exact) or date only | high (exact) / medium (date) |
| TVmaze web channel without country | `WW` | `airstamp` | high |
| TVmaze web channel with country | that country | `airstamp` | high |
| AniList `airingSchedule` | `countryOfOrigin` (`JP`, `KR`, `CN`) — the original broadcast | exact | high |
| TMDB episode `air_date` | first `origin_country` | date only | low (only used when no TVmaze/AniList data exists) |

Streaming availability (`platform_availability`) is **never** used to invent a release date or time. A release is linked to a `streaming_platform` only when the source explicitly states it (TVmaze `webChannel`).

## Regional availability

TMDB `/tv/{id}/watch/providers` returns per-country `flatrate`, `free`, `ads`, `rent`, `buy` lists. These are stored in `platform_availability` and shown as "Where to watch in {country}" with the required JustWatch attribution.

## Attribution requirements (rendered in UI footer and show pages)

* TMDB: logo/text "This product uses the TMDB API but is not endorsed or certified by TMDB." Watch provider data: "Streaming availability data provided by JustWatch."
* TVmaze: data licensed under CC BY-SA 4.0 — link back to tvmaze.com.
* AniList: link to the AniList entry.

## Testing real integrations

* Automated tests use deterministic fixtures (`Providers__Mode=Fixtures`, only allowed outside Production; logged at startup with a warning).
* Real integrations: `dotnet test --filter Category=LiveProviders` with `EA_LIVE_PROVIDER_TESTS=1` (and `TMDB__ApiReadAccessToken` for TMDB) runs smoke tests against the real APIs.

## Obtaining credentials

* **TMDB**: create an account → Settings → API → request a developer key → copy the *API Read Access Token* into `TMDB__ApiReadAccessToken`.
* TVmaze and AniList public endpoints need no credentials.

