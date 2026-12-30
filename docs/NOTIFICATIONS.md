# EpisodeAlert — Notification Engine

## Notification types

| Type | Trigger | Idempotency key |
|---|---|---|
| `upcoming_reminder` | A reminder rule offset before the user's effective release | `rem:{userId}:{releaseId}:{ruleId}:{scheduledAtUtcTicks}` |
| `aired` | Release verified as `aired_confirmed` | `aired:{userId}:{episodeId}` |
| `release_changed` | Scheduled time of a followed release changed (or delayed) | `chg:{userId}:{releaseId}:{newScheduledAtUtcTicks}` |
| `test` | User pressed "send test" | `test:{userId}:{guid}` |

Including the scheduled instant in the reminder key means: if the release moves, the old pending record is cancelled and a **new** key is produced, so a user does receive a reminder for the new time, but never two reminders for the same (user, release, rule, time). The aired key is per episode so confirmations from several regions never double-notify.

## Data flow

```mermaid
sequenceDiagram
  participant Sync as Sync / API
  participant SN as scheduled_notifications
  participant Due as due-notifications job
  participant OB as notification_outbox
  participant Disp as outbox dispatcher
  participant Ch as Channels (in-app, web push)
  participant H as notification_history
  Sync->>SN: reconcile (insert / cancel) in one transaction
  Due->>SN: SELECT pending WHERE due_at <= now
  Due->>OB: INSERT outbox row (unique idempotency_key) + mark SN enqueued (same tx)
  Disp->>OB: claim rows FOR UPDATE SKIP LOCKED
  Disp->>Ch: deliver
  Disp->>H: record per-channel result
  Disp->>OB: mark processed / schedule retry
```

## Effective release (region selection)

A user follows a show, not a release. For each episode the engine picks **one** effective release (`ReleaseRegionResolver`):

1. Release in the user's primary country.
2. Worldwide (`WW`) release (e.g. global streaming drop reported by TVmaze web channel).
3. Release in one of the user's additional countries (earliest).
4. Earliest original broadcast anywhere (e.g. AniList JP broadcast).

## Reminder calculation (`ReminderPlanner`)

Input: release instant (UTC), whether time is known, user rules, user timezone, quiet hours, `now`.

* Offsets that are whole days (multiples of 1440 min) are applied in **local wall-clock time** (same local time N days earlier). DST gaps resolve forward, ambiguous times resolve to the earlier offset. Other offsets are absolute durations.
* Releases without a known time (`isTimeKnown=false`) are treated as local midnight-start of the date; only whole-day rules apply, sub-day rules are skipped (we refuse to pretend a precise time).
* A reminder whose due time ≤ `now` or whose release instant ≤ `now` is never created.
* **Quiet hours** (local `HH:mm` window, may cross midnight): a due time inside quiet hours is moved to one minute before the window starts if that is still in the future; otherwise to the window end if that is before the release; otherwise the reminder is skipped with reason `quiet_hours`.
* Aired and release-change notifications falling into quiet hours are deferred to the end of the window.

## Reconciliation (`reminder-scheduler`, every 5 min, plus immediate triggers)

Triggers: user follows/unfollows, rule CRUD, preference change, region change, release time/status change during sync.

For every (user, followed show) the job computes the desired set of reminder keys for effective releases within the horizon (now … now + 31 days) and:

* inserts missing records (`ON CONFLICT (idempotency_key) DO NOTHING`),
* cancels pending records whose key is no longer desired (`cancel_reason`: `rule_removed`, `release_changed`, `unfollowed`, `notifications_disabled`, `region_changed`).

## Delivery (`due-notifications` + dispatcher)

* `due-notifications` re-validates each pending record at send time (release still scheduled, still in future, user still following, notifications enabled) and atomically inserts the outbox row and marks the record `enqueued`.
* Dispatcher claims up to 50 outbox rows (`status = pending AND next_attempt_at <= now`) with `FOR UPDATE SKIP LOCKED`, so multiple workers are safe.
* **In-app** channel: writes a `notification_history` row (always).
* **Web Push** channel: sends to every active device using VAPID. `404`/`410` deactivate the device (`expired_subscription`); `429`/`5xx`/network errors are transient.
* Transient failure → `retry_count++`, `next_attempt_at = now + 2^retry × 30s` (max 6 retries) → `failed`.
* `notification_history` has a unique index on `(outbox_id, channel, device_id)` — a crash between delivery and commit can at worst cause one retry, which the unique index absorbs for history; push services see the same `Topic` header (collapses duplicates on the device).

## Release verification (aired)

Source-specific rules (`ReleaseVerificationPolicy`):

| Source | Evidence for `aired_confirmed` | Delay handling |
|---|---|---|
| AniList | `airingAt` ≤ now **and** media `nextAiringEpisode.episode` > this episode (or media `FINISHED`) | `airingAt` moved later → `delayed`, time updated |
| TVmaze | Re-fetched episode still has the same `airstamp`, now ≥ airstamp + runtime + 30 min grace | airstamp moved later → `delayed`; episode removed → `unknown` |
| TMDB | Episode has `vote_count > 0` after its air date (date-only source, `low` confidence) | Date passed without evidence → `unknown` |
| Dev seed | Never auto-confirmed | — |

Only `aired_confirmed` triggers aired notifications. Releases older than 14 days that remain unverified become `unknown`.

## Web Push setup

VAPID keys come from `WebPush__PublicKey` / `WebPush__PrivateKey`. When unset, the API/Worker generate a P-256 key pair once and persist it in the `app_secrets` table so local Docker setups work with zero configuration. Production deployments should set explicit keys (`dotnet run --project backend/src/EpisodeAlert.API -- generate-vapid-keys`).

## Email channel

* **Transport & isolation:** Uses MailKit via `MailKitNotificationEmailTransport` and an isolated `EmailOutboxWorkerService` / `EmailOutboxDispatcher` backed by the shared PostgreSQL SMTP circuit breaker (`smtp_circuit_breaker_states`). Existing password-reset emails (`EmailSender.cs` / `Auth.SmtpOptions`) remain completely separate.
* **Delivery guarantee:** **At-least-once** SMTP acceptance (not exactly-once external inbox delivery). PostgreSQL unique history index `(outbox_id, channel, device_id)` guarantees database-level terminal-history idempotency.
* **Verification:** Dedicated 24-hour `EmailVerification` DataProtection token provider (`POST /api/notifications/email/verification/send` → `POST /api/auth/verify-email`). Replay after verification returns `400 invalid_token` without rotating `SecurityStamp`. When `RequireVerifiedEmail=true` (default in Production), unverified users cannot enable `email` preferences or `email` reminder rules (`409 email_not_verified`).
* **Unsubscribe & RFC 8058:** Every notification email mints a purpose-isolated DataProtection unsubscribe token (`EpisodeAlert.Notifications.EmailUnsubscribe.v1`, 30-day default lifetime) used in both the rendered footer link and RFC 8058 `List-Unsubscribe` / `List-Unsubscribe-Post: List-Unsubscribe=One-Click` headers. Only `POST` mutates state (`GET` returns `405`). Resubscribing advances `EmailConsentUpdatedAt`, immediately invalidating older unsubscribe tokens while keeping `EmailDeliverySuppressedAt` independent.
* **Consent vs. delivery suppression:** Clearing bounce suppression (`POST /api/notifications/email/suppression/clear`) resets `EmailFailureCount` and never clears `EmailUnsubscribedAt`. Resubscribing (`POST /api/notifications/email/resubscribe`) clears `EmailUnsubscribedAt` and never clears `EmailDeliverySuppressedAt`.
* **SMTP unavailable:** Preferences and reminder rules are preserved safely; eligible email outbox rows remain deferred until SMTP is configured and the breaker is closed (bounded by `MaxUnavailableDeferralHours`, default `24`).
* **Compose parity, secrets & local Mailpit:** Both `docker-compose.yml` and `docker-compose.prod.yml` share a single `x-email-env` anchor across `api` and `worker` (including `App__PublicUrl`, `Notifications__Email__*`, and legacy `Smtp__*`). Optional file-backed passwords (`SMTP_PASSWORD_FILE` / `NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE`) are supported via `docker-compose.secrets.yml`. Local development supports an opt-in `--profile mailpit` capture service bound exclusively to `127.0.0.1:1025` / `127.0.0.1:8025` (never used in Production). See [DEPLOYMENT.md](DEPLOYMENT.md#notification-email-smtp-configuration--operational-runbook).
* **Pre-send failure classification & requeue:** `EmailPreSendFailureClassifier` separates explicitly recognized transient pre-SMTP infrastructure errors (`pre_send_transient:db_transient`, `pre_send_transient:db_timeout`, `pre_send_transient:network_error` — eligible for idempotent `email-requeue-failed` recovery) from permanent/poison payload defects (`pre_send_error:invalid_payload_json`, `pre_send_error:invalid_payload_fields`, `pre_send_error:invalid_message_data`), unknown errors (`pre_send_error:unknown`), and historical `pre_send_error:*` entries (all fail-closed and non-requeueable). Permanent, poison, ambiguous, or unknown markers in either the outbox row or terminal history always take precedence over transient markers.
* **Configuration drift diagnostics & metrics:** API and Worker share a sanitized diagnostics schema and `v1:<32 hex>` SHA-256 fingerprint (available via `GET /api/notifications/email/config`, `dotnet EpisodeAlert.API.dll email-diagnostics`, and read-only `dotnet EpisodeAlert.Worker.dll email-config-check`) plus startup/reload change logging. `EmailOutboxWorkerService` records poll latency on `episodealert.email.worker.poll.duration_ms` with bounded `outcome` tags (`ok`, `error`, `cancelled`). See [DEPLOYMENT.md](DEPLOYMENT.md#configuration-drift-diagnostics--fingerprinting).

