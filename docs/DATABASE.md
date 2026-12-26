# EpisodeAlert — Database

PostgreSQL 17, EF Core 10 (Npgsql) with code-first migrations in `backend/src/EpisodeAlert.Infrastructure/Persistence/Migrations`. Naming is `snake_case`. All instants are `timestamptz` (UTC). Entity configurations live in `Persistence/Configurations/*Configuration.cs` (one per entity).

```mermaid
erDiagram
  users ||--|| user_preferences : has
  users ||--o{ user_regions : follows
  users ||--o{ user_shows : tracks
  users ||--o{ user_episode_progress : watched
  users ||--|| notification_preferences : has
  users ||--o{ reminder_rules : configures
  users ||--o{ notification_devices : registers
  users ||--o{ scheduled_notifications : receives
  users ||--o{ notification_outbox : receives
  users ||--o{ notification_history : receives
  users ||--o{ refresh_tokens : owns
  shows ||--o{ show_external_ids : identified_by
  shows ||--o{ seasons : has
  shows ||--o{ episodes : has
  seasons ||--o{ episodes : contains
  episodes ||--o{ episode_source_observations : observed
  episodes ||--o{ episode_releases : released_as
  streaming_platforms ||--o{ episode_releases : "explicit platform"
  shows ||--o{ platform_availability : available
  streaming_platforms ||--o{ platform_availability : offers
  episode_releases ||--o{ scheduled_notifications : triggers
  reminder_rules ||--o{ scheduled_notifications : produces
```

## Tables

### Identity
* `users` (ASP.NET Identity, `IdentityUser<Guid>`): `id`, `email`, `normalized_email` (unique), `password_hash`, `display_name`, `created_at`, `updated_at`, security stamp etc. Identity role/claim/token tables are included for future use.
* `refresh_tokens`: `id`, `user_id` FK, `token_hash` (unique), `family_id`, `created_at`, `expires_at`, `revoked_at`, `replaced_by_token_id`, `created_by_ip`, `user_agent`. Index `(user_id)`, `(expires_at)`.

### Preferences & regions
* `user_preferences` (PK = `user_id`): `language` (`en`/`tr`), `time_zone` (IANA), `default_country_code` (char 2), `theme`, `quiet_hours_enabled`, `quiet_hours_start` (`time`), `quiet_hours_end` (`time`), `updated_at`.
* `user_regions`: `id`, `user_id`, `country_code`, `is_primary`. Unique `(user_id, country_code)`; partial unique `(user_id) WHERE is_primary`.

### Content
* `shows`: `id`, `title`, `original_title`, `overview`, `poster_path`, `backdrop_path` (absolute URLs from providers), `show_type` (`tv`/`anime`), `status`, `first_air_date` (date), `end_date`, `original_language`, `origin_country`, `network`, `genres` (`text[]`), `popularity`, `data_origin` (`provider` / `dev_seed`), `last_synced_at`, `created_at`, `updated_at`. Indexes: `title` (trigram GIN for search), `show_type`, `last_synced_at`.
* `show_external_ids`: `id`, `show_id` FK cascade, `provider`, `external_id`. **Unique `(provider, external_id)`**, index `(show_id)`.
* `seasons`: `id`, `show_id`, `season_number`, `name`, `overview`, `air_date`. Unique `(show_id, season_number)`.
* `episodes`: `id`, `show_id`, `season_id`, `season_number` (denormalised), `episode_number`, `name`, `overview`, `runtime`, `air_date`. Unique `(show_id, season_number, episode_number)`.
* `episode_source_observations`: `id`, `episode_id`, `provider`, `source_release_at` (timestamptz, nullable), `source_release_date` (date, nullable), `source_status`, `raw_data_reference` (e.g. `tvmaze:episode:12345`), `observed_at`. Index `(episode_id, provider, observed_at desc)`.

### Regional releases & platforms
* `episode_releases`: `id`, `episode_id`, `country_code` (`WW` = worldwide), `scheduled_at_utc`, `is_time_known`, `original_scheduled_at_utc`, `status` (`scheduled`/`aired_confirmed`/`delayed`/`unknown`), `source`, `confidence` (`low`/`medium`/`high`), `network`, `streaming_platform_id` (nullable FK), `verification_note`, `last_verified_at`, `created_at`, `updated_at`. **Unique `(episode_id, country_code, source)`**. Indexes `(country_code, scheduled_at_utc)`, `(status, scheduled_at_utc)`.
* `streaming_platforms`: `id`, `name`, `logo_path`, `website_url`, `tmdb_provider_id` (unique, nullable), `normalized_name` (unique).
* `platform_availability`: `id`, `show_id`, `streaming_platform_id`, `country_code`, `availability_type`, `last_checked_at`. **Unique `(show_id, streaming_platform_id, country_code, availability_type)`**. Index `(country_code, streaming_platform_id)`.

### Tracking
* `user_shows`: `id`, `user_id`, `show_id`, `added_at`, `is_favorite`, `tracking_status`. **Unique `(user_id, show_id)`**.
* `user_episode_progress`: `id`, `user_id`, `episode_id`, `watched_at`, `is_watched`. **Unique `(user_id, episode_id)`**.

### Notifications
* `notification_preferences`: `id`, `user_id` (unique), `enabled`, `preferred_channels` (`text[]`), `aired_notifications_enabled`, `release_change_notifications_enabled`. Quiet hours live in `user_preferences`.
* `reminder_rules`: `id`, `user_id`, `offset_minutes` (check 1–43200), `is_enabled`, `notification_channel`, `created_at`, `updated_at`. Unique `(user_id, offset_minutes, notification_channel)`.
* `notification_devices`: `id`, `user_id`, `device_type`, `push_endpoint` (unique), `public_key` (p256dh), `auth_key`, `user_agent`, `is_active`, `created_at`, `last_used_at`, `failure_count`.
* `scheduled_notifications`: `id`, `user_id`, `episode_release_id`, `reminder_rule_id` (nullable, set null on delete), `notification_type`, `channel`, `due_at_utc`, `release_scheduled_at_utc` (snapshot), `status` (`pending`/`enqueued`/`sent`/`cancelled`/`skipped`/`failed`), `idempotency_key` (**unique**), `cancel_reason`, `created_at`, `updated_at`, `processed_at`. Index `(status, due_at_utc)`, `(user_id, status)`.
* `notification_outbox`: `id`, `user_id`, `scheduled_notification_id` (nullable), `episode_release_id` (nullable), `notification_type`, `channel`, `payload` (`jsonb`: title, body, url, tag, locale), `idempotency_key` (**unique**), `status` (`pending`/`processing`/`processed`/`failed`), `retry_count`, `next_attempt_at`, `last_error`, `created_at`, `processed_at`. Index `(status, next_attempt_at)`.
* `notification_history`: `id`, `user_id`, `outbox_id`, `episode_release_id`, `show_id`, `notification_type`, `channel`, `device_id` (nullable), `title`, `body`, `url`, `sent_at`, `delivery_status`, `error`, `read_at`. **Unique `(outbox_id, channel, device_id)` NULLS NOT DISTINCT**. Index `(user_id, sent_at desc)`.

### System
* `app_secrets`: `key` (PK), `value`, `created_at` — auto-generated VAPID keys when not configured.
* Hangfire tables in schema `hangfire` (created by Hangfire.PostgreSql).

## Migrations

```bash
# create a migration (from repo root)
dotnet ef migrations add <Name> -p backend/src/EpisodeAlert.Infrastructure -s backend/src/EpisodeAlert.API -o Persistence/Migrations
# apply
dotnet ef database update -p backend/src/EpisodeAlert.Infrastructure -s backend/src/EpisodeAlert.API
```

The API applies pending migrations at startup when `Database__MigrateOnStartup=true` (default in Docker Compose). The Worker waits for the schema to exist.

## Seed data

* Static reference data (streaming platforms commonly referenced by TVmaze web channels) is seeded by `ReferenceDataSeeder`.
* Optional **development seed data** (`Seed__DevData=true`, refused in Production): demo shows with `data_origin = dev_seed`, external ids with provider `dev_seed`, and releases in the coming days in `TR`, `US`, `WW`, `JP`. The UI marks them with a "Demo data" badge. Remove with `Seed__DevData=false` + `POST`-free cleanup job or by deleting rows where `data_origin = 'dev_seed'`.

