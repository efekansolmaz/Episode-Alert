# EpisodeAlert — Database

PostgreSQL 17, EF Core 10 (Npgsql) with code-first migrations in `backend/src/EpisodeAlert.Infrastructure/Persistence/Migrations`. Naming is `snake_case`. All instants are `timestamptz` (UTC). Entity configurations live in `backend/src/EpisodeAlert.Infrastructure/Persistence/Configurations/` (`ContentConfigurations.cs` and `UserAndNotificationConfigurations.cs`), with Identity and DataProtection table mappings in `AppDbContext.cs`.

```mermaid
erDiagram
  users ||--|| user_preferences : has
  users ||--o{ user_regions : follows
  users ||--o{ user_shows : tracks
  users ||--o{ user_episode_progress : watched
  users ||--o| user_calendar_feeds : subscribes
  users ||--o{ user_streaming_services : saves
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
  episode_releases ||--o{ release_events : emits
  streaming_platforms ||--o{ episode_releases : "explicit platform"
  streaming_platforms ||--o{ user_streaming_services : "optional link"
  shows ||--o{ platform_availability : available
  streaming_platforms ||--o{ platform_availability : offers
  episode_releases ||--o{ scheduled_notifications : triggers
  reminder_rules ||--o{ scheduled_notifications : produces
```

## Tables

### Identity
* `users` (ASP.NET Identity, `IdentityUser<Guid>`): `id`, `email`, `normalized_email` (unique `EmailIndex`), `email_confirmed`, `password_hash`, `display_name` (max 64, required), `created_at`, `updated_at`, security stamp, etc. Additional Identity tables: `roles`, `user_roles`, `user_claims`, `user_logins`, `user_tokens`, `role_claims`.
* `refresh_tokens`: `id`, `user_id` (FK cascade to `users`), `token_hash` (unique, max 128), `family_id`, `security_stamp` (nullable, max 128), `created_at`, `expires_at`, `revoked_at` (concurrency token), `replaced_by_token_id`, `created_by_ip` (max 64), `user_agent` (max 512). Indexes: `(user_id)`, `(family_id)`, `(expires_at)`, partial `ix_refresh_tokens_active_user_family_expires` `(user_id, family_id, expires_at) WHERE revoked_at IS NULL`, partial `ix_refresh_tokens_revoked_at` `(revoked_at) WHERE revoked_at IS NOT NULL`.

### Preferences, regions, feeds & streaming services
* `user_preferences` (PK = `user_id`, FK cascade to `users`): `language` (`en`/`tr`, max 8), `time_zone` (IANA, max 64), `default_country_code` (char 2), `theme`, `quiet_hours_enabled`, `quiet_hours_start` (`time`), `quiet_hours_end` (`time`), `updated_at`.
* `user_regions`: `id`, `user_id` (FK cascade to `users`), `country_code` (char 2), `is_primary`. Unique `(user_id, country_code)`; partial unique `ix_user_regions_user_id_primary` `(user_id) WHERE is_primary`.
* `user_calendar_feeds`: `id`, `user_id` (unique FK cascade to `users`), `token_hash` (unique, max 128), `created_at`, `last_accessed_at` (nullable).
* `user_streaming_services`: `id`, `user_id` (FK cascade to `users`), `platform_key` (max 64, required; check `char_length(btrim(platform_key)) > 0`), `streaming_platform_id` (nullable FK `ON DELETE SET NULL` to `streaming_platforms`), `tmdb_provider_id` (nullable int), `display_name` (max 200, required; check `char_length(btrim(display_name)) > 0`), `logo_path` (nullable, max 1000), `created_at`. Unique `(user_id, platform_key)`; partial index `ix_user_streaming_services_streaming_platform_id` `(streaming_platform_id) WHERE streaming_platform_id IS NOT NULL`.

### Content
* `shows`: `id`, `title` (max 500, required), `original_title` (max 500), `overview` (max 10,000), `poster_path` (max 1000), `backdrop_path` (max 1000, absolute URLs from providers), `show_type` (`tv`/`anime`), `status` (max 32), `first_air_date` (date), `end_date`, `original_language` (max 16), `origin_country` (max 2), `network` (max 200), `genres` (`text[]`), `popularity`, `data_origin` (`provider` / `dev_seed`), `last_synced_at`, `created_at`, `updated_at`. Indexes: `title` (trigram GIN `gin_trgm_ops`), `(show_type)`, `(last_synced_at)`.
* `show_external_ids`: `id`, `show_id` (FK cascade to `shows`), `provider`, `external_id` (max 64, required). **Unique `(provider, external_id)`**, index `(show_id)`.
* `seasons`: `id`, `show_id` (FK cascade to `shows`), `season_number`, `name` (max 500), `overview` (max 10,000), `air_date`. Unique `(show_id, season_number)`.
* `episodes`: `id`, `show_id` (FK cascade to `shows`), `season_id` (FK cascade to `seasons`), `season_number` (denormalised), `episode_number`, `name` (max 500), `overview` (max 10,000), `runtime`, `air_date`. Unique `(show_id, season_number, episode_number)`, index `(season_id)`.
* `episode_source_observations`: `id`, `episode_id` (FK cascade to `episodes`), `provider`, `source_release_at` (timestamptz, nullable), `source_release_date` (date, nullable), `source_status` (max 64), `raw_data_reference` (max 256, e.g. `tvmaze:episode:12345`), `observed_at`. Indexes: `(episode_id, provider, observed_at DESC)`, `(observed_at)`.

### Regional releases & platforms
* `episode_releases`: `id`, `episode_id` (FK cascade to `episodes`), `country_code` (char 2; check `char_length(country_code) = 2`; `WW` = worldwide), `scheduled_at_utc`, `is_time_known`, `original_scheduled_at_utc`, `status` (`scheduled`/`aired_confirmed`/`delayed`/`unknown`), `source`, `confidence` (`low`/`medium`/`high`), `network` (max 200), `streaming_platform_id` (nullable FK `ON DELETE SET NULL` to `streaming_platforms`), `verification_note` (max 500), `last_verified_at`, `created_at`, `updated_at`. **Unique `(episode_id, country_code, source)`**. Indexes: `(country_code, scheduled_at_utc)`, `(status, scheduled_at_utc)`, `(scheduled_at_utc)`, partial `ix_episode_releases_verifiable_order` `(last_verified_at, scheduled_at_utc) WHERE status IN ('scheduled', 'delayed') AND source <> 'dev_seed'`, `ix_episode_releases_episode_scheduled` `(episode_id, scheduled_at_utc)`.
* `streaming_platforms`: `id`, `name` (max 200, required), `logo_path` (max 1000), `website_url` (max 1000), `tmdb_provider_id` (unique, nullable), `normalized_name` (unique, max 200, required).
* `platform_availability`: `id`, `show_id` (FK cascade to `shows`), `streaming_platform_id` (FK cascade to `streaming_platforms`), `country_code` (char 2), `availability_type`, `last_checked_at`. **Unique `(show_id, streaming_platform_id, country_code, availability_type)`**. Indexes: `(country_code, streaming_platform_id)`, `ix_platform_availability_show_country` `(show_id, country_code)`, `ix_platform_availability_show_last_checked` `(show_id, last_checked_at DESC)`.

### Tracking
* `user_shows`: `id`, `user_id` (FK cascade to `users`), `show_id` (FK cascade to `shows`), `added_at`, `is_favorite`, `tracking_status`, `notifications_muted` (default `false`). **Unique `(user_id, show_id)`**, index `(show_id)`.
* `user_episode_progress`: `id`, `user_id` (FK cascade to `users`), `episode_id` (FK cascade to `episodes`), `watched_at`, `is_watched`. **Unique `(user_id, episode_id)`**, partial index `ix_user_episode_progress_user_watched_at` `(user_id, watched_at DESC) WHERE is_watched`.

### Notifications
* `notification_preferences`: `id`, `user_id` (unique FK cascade to `users`), `enabled`, `preferred_channels` (`text[]`, enum values stored as snake_case strings including `in_app`, `web_push`, `email`), `aired_notifications_enabled`, `release_change_notifications_enabled`, `email_unsubscribed_at` (nullable), `email_consent_updated_at` (nullable), `email_failure_count` (int, default `0`; check `email_failure_count >= 0`), `email_delivery_suppressed_at` (nullable), `email_delivery_suppression_reason` (nullable, max 64), `email_delivery_suppression_cleared_at` (nullable), `email_last_permanent_failure_at` (nullable), `email_last_accepted_message_created_at` (nullable), `email_last_delivered_at` (nullable). Quiet hours live in `user_preferences`.
* `reminder_rules`: `id`, `user_id` (FK cascade to `users`), `offset_minutes` (check `1`–`43200`), `is_enabled`, `notification_channel`, `created_at`, `updated_at`. Unique `(user_id, offset_minutes, notification_channel)`.
* `notification_devices`: `id`, `user_id` (FK cascade to `users`), `device_type`, `push_endpoint` (unique, max 2048), `public_key` (`p256dh`, max 512), `auth_key` (max 256), `user_agent` (max 512), `is_active`, `created_at`, `last_used_at`, `failure_count`. Indexes: `(user_id, is_active)`, partial `ix_notification_devices_inactive_activity` `(last_used_at, created_at) WHERE NOT is_active`.
* `scheduled_notifications`: `id`, `user_id` (FK cascade to `users`), `episode_release_id` (FK cascade to `episode_releases`), `reminder_rule_id` (nullable FK `ON DELETE SET NULL` to `reminder_rules`), `notification_type`, `channel`, `due_at_utc`, `release_scheduled_at_utc` (snapshot), `offset_minutes` (nullable), `status` (`pending`/`enqueued`/`sent`/`cancelled`/`skipped`/`failed`), `idempotency_key` (**unique**, max 200), `cancel_reason` (max 64), `attempt_count` (default `0`), `last_error` (nullable, max 2000), `created_at`, `updated_at`, `processed_at`. Indexes: `(status, due_at_utc)`, `(user_id, status)`, `(reminder_rule_id)`, partial `ix_scheduled_notifications_claimable_due_at` `(due_at_utc) WHERE status IN ('pending', 'enqueued')`, partial `ix_scheduled_notifications_pending_user_due` `(user_id, due_at_utc) WHERE status = 'pending'`, partial `ix_scheduled_notifications_terminal_updated_at` `(updated_at) WHERE status NOT IN ('pending', 'enqueued')`.
* `release_events`: `id`, `episode_release_id` (FK cascade to `episode_releases`), `event_type`, `release_scheduled_at_utc`, `idempotency_key` (**unique**, max 200), `status` (`pending`/`processing`/`processed`/`failed`), `attempt_count` (default `0`), `next_attempt_at`, `last_error` (nullable, max 2000), `created_at`, `updated_at`, `processed_at`. Indexes: `(episode_release_id)`, partial `ix_release_events_active_next_attempt` `(next_attempt_at) WHERE status IN ('pending', 'processing')`, partial `ix_release_events_terminal_created_at` `(created_at) WHERE status IN ('processed', 'failed')`.
* `notification_outbox`: `id`, `user_id` (FK cascade to `users`), `scheduled_notification_id` (nullable), `episode_release_id` (nullable), `show_id` (nullable), `notification_type`, `channel`, `payload` (`jsonb`: title, body, url, tag, locale), `idempotency_key` (**unique**, max 200), `status` (`pending`/`processing`/`processed`/`failed`), `retry_count`, `next_attempt_at`, `last_error` (nullable, max 2000), `created_at`, `processed_at`. Indexes: `(scheduled_notification_id)`, `(user_id)`, `(status, next_attempt_at)`, partial `ix_notification_outbox_active_next_attempt` `(next_attempt_at) WHERE status IN ('pending', 'processing')`, partial `ix_notification_outbox_pending_user_show` `(user_id, show_id) WHERE status = 'pending'`, partial `ix_notification_outbox_terminal_created_at` `(created_at) WHERE status IN ('processed', 'failed')`.
* `notification_history`: `id`, `user_id` (FK cascade to `users`), `outbox_id`, `episode_release_id` (nullable), `show_id` (nullable), `notification_type`, `channel`, `device_id` (nullable), `title` (max 500), `body` (max 2000), `url` (max 1000), `sent_at`, `delivery_status`, `error` (max 2000), `read_at`. **Unique `(outbox_id, channel, device_id)` NULLS NOT DISTINCT**. Indexes: `(user_id, sent_at DESC)`, partial `ix_notification_history_unread_in_app` `(user_id, sent_at DESC) WHERE channel = 'in_app' AND read_at IS NULL`, `ix_notification_history_sent_at` `(sent_at)`.

### System
* `smtp_circuit_breaker_states`: `name` (PK, max 64), `state` (max 16; check `state IN ('closed', 'open', 'half_open')`), `consecutive_failures` (default `0`; check `>= 0`), `opened_at` (nullable), `cooldown_until` (nullable), `last_failure_category` (nullable, max 64), `half_open_probe_owner` (nullable, max 128), `half_open_probe_started_at` (nullable), `reset_epoch` (bigint, default `0`; check `>= 0`), `state_generation` (bigint, default `0`; check `>= 0`), `version` (bigint, default `0`; check `>= 0`), `updated_at`.
* `data_protection_keys`: ASP.NET Core DataProtection shared key ring (`IDataProtectionKeyContext`) persisted for API and Worker.
* `app_secrets`: `key` (PK, max 64), `value` (max 4000, required), `created_at` — auto-generated VAPID keys (private key encrypted via DataProtection) when not configured via environment variables.
* Hangfire tables in schema `hangfire` (created by Hangfire.PostgreSql).

## Migrations

The repository currently contains **12** code-first migrations (`20261118210505_InitialCreate` through `20261229153000_AddEmailSmtpCircuitBreaker`) plus `AppDbContextModelSnapshot.cs`:

1. `20261118210505_InitialCreate`
2. `20261119203323_SecurityAndEmailUniqueness`
3. `20261122120958_AddOutboxScheduledNotificationIndex`
4. `20261122164709_AddUserShowNotificationsMuted`
5. `20261123122547_AddUserCalendarFeeds`
6. `20261203122344_AddRefreshTokenSecurityStamp`
7. `20261207130039_AddHotPathPerformanceIndexes`
8. `20261215102907_AddScheduledNotificationRetryTracking`
9. `20261215185950_AddReleaseEvents`
10. `20261225171406_AddUserStreamingServices`
11. `20261229123000_AddEmailNotificationSupport`
12. `20261229153000_AddEmailSmtpCircuitBreaker`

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

