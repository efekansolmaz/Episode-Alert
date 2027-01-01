# EpisodeAlert — Product Requirements Document

## 1. Vision

**Never miss an episode again.** EpisodeAlert is a global TV-series and anime release tracker that behaves like a personal release assistant: it knows what you follow, where you live, when episodes actually release in your region, where you can watch them, and it reminds you on your terms.

## 2. Target users

* TV enthusiasts and anime fans following many ongoing titles.
* Viewers using several streaming services.
* International users whose release dates/platforms differ from the US-centric defaults of most trackers.

## 3. Principles

1. Global, not single-country. Release schedules are region-specific.
2. Streaming availability ≠ release schedule. They are separate concepts and data sets.
3. Never fabricate release dates, times, platforms or availability. Unknown is shown as unknown.
4. Reminders are user-defined (any number of offsets).
5. "Upcoming reminder" and "aired" notifications are distinct; aired notifications require verification evidence.
6. Web first (responsive PWA); native mobile (React Native + Expo) later using the same API.

## 4. Scope

> For current milestone status and post-Phase-2 priorities, see [PRODUCT_ROADMAP.md](PRODUCT_ROADMAP.md).

### Historical Web MVP Scope

| Area | Requirements |
|---|---|
| Accounts | Email registration, login, logout, password reset, change password, profile (display name) |
| Preferences | Language (en/tr), IANA timezone (auto-detected, editable), theme (dark/light/system), primary country + additional countries, default calendar region, quiet hours |
| Discover | Search (TVmaze, TMDB, AniList), popular & trending TV / anime, genre/country/type filters |
| Show detail | Backdrop, poster, titles, overview, genres, dates, status, seasons, episodes, regional platforms, upcoming releases, follow/unfollow, tracking state |
| Watchlist | Follow/unfollow, favourites, tracking status, search, sort (A–Z, next episode, recently added), filter TV/anime |
| Progress | Mark/unmark episodes watched |
| Calendar | Month / week / agenda views; filters: country, type, platform, followed only, status; timezone-aware |
| Notifications | Reminder rules CRUD, aired notifications, release-change notifications, quiet hours, history, upcoming reminders, Web Push devices, test notification |
| Dashboard | Greeting, upcoming episodes (with countdown), today's releases, recently added, quick actions |
| PWA | Installable, offline app shell, push notifications |
| i18n | Turkish and English; locale-aware dates |

*Historical note:* Email notifications were excluded from the original MVP (with the channel abstraction prepared) and have since shipped post-MVP.

### Current Product Capabilities (Post-MVP Shipped)

| Area | Shipped Capabilities |
|---|---|
| Account lifecycle | Active sessions list, per-session revocation, sign-out all devices, self-service account deletion |
| Regional platform discovery | `GET /api/platforms/discover` catalog, Discover watch-region/platform/monetization filters, local catalog fallback |
| My Streaming Services | Personal global list (up to 30 services) in Settings plus My Services filtering/matching across Discover, My Shows, Calendar, and Show Detail |
| Recommendations | Show-level related/similar recommendations and personalized recommendations on Dashboard and Discover |
| Smart Watchlist & progress | URL-persisted filters, unwatched-only discovery, per-show notification mute, batch season progress, mark watched up to episode, quick-watch actions, automatic tracking status transitions |
| Calendar & feeds | URL filter state, watched indicators, personal iCalendar (`.ics`) subscription feeds with rotation/revocation |
| Statistics & portability | User viewing statistics, JSON/CSV export, non-destructive JSON backup import with dry-run preview |
| Email notifications & lifecycle | SMTP email notification channel via dedicated outbox worker & PostgreSQL circuit breaker, email verification, RFC 8058 one-click unsubscribe, resubscribe, bounce suppression recovery, configuration drift diagnostics |

**Currently out of scope / not implemented:** native mobile apps (`apps/mobile` is a reserved placeholder directory only), social features, user-generated content, payments.

## 5. User journeys (acceptance)

* **A — Discover & follow:** register → search "Frieren" or "Severance" → open details → follow.
* **B — Regional releases:** choose Türkiye (or any country) → calendar shows releases for that region, with worldwide drops and clearly labelled original broadcasts.
* **C — Reminders:** create 24 h and 2 h rules (or any custom offset), edit, disable, delete.
* **D — Delivery:** reminders are generated, persisted, and delivered (in-app + Web Push) exactly once.
* **E — Aired:** a scheduled episode becomes `aired_confirmed` only with source evidence; then an aired notification is sent.
* **F — Mobile web:** layouts work on phones (bottom navigation) and desktop (sidebar); app installable.

## 6. Release states

`scheduled` → (`delayed` | `aired_confirmed` | `unknown`). `delayed` → `scheduled`/`aired_confirmed`/`unknown`. `aired_confirmed` is terminal unless a provider retracts the episode (then `unknown`). See [NOTIFICATIONS.md](NOTIFICATIONS.md).

## 7. Non-functional requirements

* Security: hashed passwords, rotating HttpOnly refresh cookies, per-user authorization, rate limiting, validation, CSRF defence, no secrets in git.
* Reliability: provider failure isolation, retries with backoff, transactional outbox, idempotent delivery, PostgreSQL as source of truth.
* Performance: p95 API < 300 ms for DB-backed endpoints; provider responses cached.
* Accessibility: WCAG AA contrast, keyboard navigation, focus states, semantic markup.
* Operability: `docker compose up --build` starts everything; structured logs; health checks.

## 8. Success metrics (post-launch)

Weekly active users, followed shows per user, reminder rules per user, push opt-in rate, notification delivery success rate, false "aired" notification rate (target: 0).

