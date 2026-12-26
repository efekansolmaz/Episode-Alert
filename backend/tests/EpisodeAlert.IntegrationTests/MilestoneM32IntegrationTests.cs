using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.IntegrationTests;

public sealed class MilestoneM32IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task Mute_Unmute_CancelsPending_SuppressesEvents_PreservesOmittedFields_AndReactivatesFutureReminder()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m32-mute-{Guid.NewGuid():N}@example.com", "US");

        // Create a 2-hour-before reminder rule.
        (await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(120, true, NotificationChannel.InApp), Json))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        Guid showId, relId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Mute Lifecycle Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Upcoming Ep" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(6), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = show.Id,
                IsFavorite = true,
                TrackingStatus = TrackingStatus.Watching,
                NotificationsMuted = false,
                AddedAt = now,
            });
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<ReminderScheduler>().ReconcileUserAsync(userId, CancellationToken.None);
            showId = show.Id;
            relId = rel.Id;
        }

        // Verify pending reminders exist for showId (default rule + 120m rule).
        var upcomingBefore = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        var initialCount = upcomingBefore.Items.Count;
        initialCount.Should().BeGreaterThan(0);
        upcomingBefore.Items.Should().OnlyContain(x => x.ShowId == showId);

        // Mute show while omitting IsFavorite & TrackingStatus -> omitted fields must NOT reset.
        var muteResp = await client.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, null, true), Json);
        muteResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var mutedDto = (await muteResp.Content.ReadFromJsonAsync<UserShowDto>(Json))!;
        mutedDto.NotificationsMuted.Should().BeTrue();
        mutedDto.IsFavorite.Should().BeTrue();
        mutedDto.TrackingStatus.Should().Be(TrackingStatus.Watching);

        // Pending reminders are immediately cancelled with show_muted.
        var upcomingMuted = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        upcomingMuted.Items.Should().BeEmpty();

        // Aired & ReleaseChanged events while muted must be suppressed.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
            var rel = await db.EpisodeReleases.FirstAsync(r => r.Id == relId);
            (await notifier.OnReleaseChangedAsync(rel, CancellationToken.None)).Should().Be(0);
            (await notifier.OnReleaseAiredAsync(rel, CancellationToken.None)).Should().Be(0);

            var rows = await db.ScheduledNotifications.Where(s => s.UserId == userId && s.EpisodeReleaseId == relId).ToListAsync();
            rows.Should().HaveCount(initialCount);
            rows.Should().OnlyContain(sn => sn.Status == ScheduledNotificationStatus.Cancelled && sn.CancelReason == ShowNotificationPolicy.ReasonShowMuted);
        }

        // Unmute -> future reminders are reactivated cleanly (same IdempotencyKeys, zero duplicates).
        var unmuteResp = await client.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, null, false), Json);
        unmuteResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var unmutedDto = (await unmuteResp.Content.ReadFromJsonAsync<UserShowDto>(Json))!;
        unmutedDto.NotificationsMuted.Should().BeFalse();

        var upcomingAfter = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        upcomingAfter.Items.Should().HaveCount(initialCount);
        upcomingAfter.Items.Should().OnlyContain(x => x.ShowId == showId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ScheduledNotifications.CountAsync(s => s.UserId == userId && s.EpisodeReleaseId == relId)).Should().Be(initialCount);
        }
    }

    [Fact]
    public async Task TrackingStatus_ExcludesNonWatching_CancelsOnTransition_AndReschedulesOnWatching_WithQuietHours()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        // Set clock to 2026-11-22T20:00:00Z; user in America/New_York (EST UTC-5 -> 15:00 local).
        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 11, 22, 20, 0, 0, TimeSpan.Zero));
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m32-status-{Guid.NewGuid():N}@example.com", "US", "America/New_York");

        // Enable quiet hours 22:00-08:00 local and add 2-hour reminder rule.
        (await client.PutAsJsonAsync("/api/notifications/preferences",
            new NotificationPreferencesDto(true, [NotificationChannel.InApp], true, true, true, "22:00", "08:00"), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(120, true, NotificationChannel.InApp), Json))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        Guid watchingShowId, pausedShowId;
        var nonWatchingRelIds = new List<Guid>();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            (Show Show, EpisodeRelease Rel) AddUpcomingShow(string title, TrackingStatus status)
            {
                var show = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
                // Release at 2026-11-23T06:00:00Z (01:00 EST -> 2h before is 23:00 EST inside quiet hours, pushed/shifted).
                var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(10), true, ProviderKind.Tvmaze, Confidence.High, now);
                ep.Releases.Add(rel);
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                db.Shows.Add(show);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = status, AddedAt = now });
                return (show, rel);
            }

            var (sW, _) = AddUpcomingShow("Status Watching", TrackingStatus.Watching);
            var (sPlan, rPlan) = AddUpcomingShow("Status Plan", TrackingStatus.PlanToWatch);
            var (sComp, rComp) = AddUpcomingShow("Status Completed", TrackingStatus.Completed);
            var (sPause, rPause) = AddUpcomingShow("Status Paused", TrackingStatus.Paused);
            var (sDrop, rDrop) = AddUpcomingShow("Status Dropped", TrackingStatus.Dropped);
            await db.SaveChangesAsync();

            await scope.ServiceProvider.GetRequiredService<ReminderScheduler>().ReconcileUserAsync(userId, CancellationToken.None);

            // Event notifications for non-watching statuses must be suppressed.
            var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
            foreach (var r in new[] { rPlan, rComp, rPause, rDrop })
            {
                (await notifier.OnReleaseAiredAsync(r, CancellationToken.None)).Should().Be(0);
                (await notifier.OnReleaseChangedAsync(r, CancellationToken.None)).Should().Be(0);
                nonWatchingRelIds.Add(r.Id);
            }

            watchingShowId = sW.Id;
            pausedShowId = sPause.Id;
        }

        // Only Watching show has scheduled reminders.
        var upcoming = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        upcoming.Items.Should().NotBeEmpty().And.OnlyContain(x => x.ShowId == watchingShowId);

        // Transition Watching -> Dropped -> cancels pending reminders.
        (await client.PutAsJsonAsync($"/api/users/me/shows/{watchingShowId}",
            new UpdateUserShowRequest(null, TrackingStatus.Dropped, null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var afterDrop = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        afterDrop.Items.Should().BeEmpty();

        // Transition Paused -> Watching -> schedules reminders respecting quiet hours (DueAtUtc shifted outside 22:00-08:00 America/New_York).
        (await client.PutAsJsonAsync($"/api/users/me/shows/{pausedShowId}",
            new UpdateUserShowRequest(null, TrackingStatus.Watching, null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var afterResume = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        afterResume.Items.Should().NotBeEmpty().And.OnlyContain(x => x.ShowId == pausedShowId);

        var nyTz = TimeZones.FindOrUtc("America/New_York");
        var quietHours = new QuietHours(new TimeOnly(22, 0), new TimeOnly(8, 0));
        var resumed120 = afterResume.Items.Should().ContainSingle(x => x.OffsetMinutes == 120).Subject;
        var localDue = TimeOnly.FromDateTime(TimeZones.ToLocal(resumed120.DueAtUtc, nyTz));
        quietHours.Contains(localDue).Should().BeFalse("resumed reminder DueAtUtc must be shifted outside quiet hours 22:00-08:00 local");
    }

    [Fact]
    public async Task ReactivatedReminder_RefreshesChannelAndOffsetMinutes_WhenRuleEditedWhileMuted()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m32-reactivate-{Guid.NewGuid():N}@example.com", "US");

        var createRuleResp = await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(120, true, NotificationChannel.InApp), Json);
        createRuleResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var rule = (await createRuleResp.Content.ReadFromJsonAsync<ReminderRuleDto>(Json))!;

        Guid showId, relId, originalSnId;
        DateTimeOffset releaseAt;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            releaseAt = now.AddHours(6);
            var show = new Show { Title = "Rule Edit While Muted", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", releaseAt, true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<ReminderScheduler>().ReconcileUserAsync(userId, CancellationToken.None);

            var sn = await db.ScheduledNotifications.AsNoTracking()
                .SingleAsync(s => s.UserId == userId && s.ReminderRuleId == rule.Id && s.EpisodeReleaseId == rel.Id);
            showId = show.Id;
            relId = rel.Id;
            originalSnId = sn.Id;
        }

        // 1. Mute show -> cancels reminder with show_muted.
        (await client.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, null, true), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Edit the reminder rule while muted: 120m InApp -> 45m WebPush.
        (await client.PutAsJsonAsync($"/api/notifications/rules/{rule.Id}",
            new ReminderRuleRequest(45, true, NotificationChannel.WebPush), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Unmute -> reactivates the SAME idempotency record with refreshed DueAtUtc, Channel, and OffsetMinutes.
        (await client.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, null, false), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.ScheduledNotifications.AsNoTracking()
                .Where(s => s.UserId == userId && s.ReminderRuleId == rule.Id && s.EpisodeReleaseId == relId)
                .ToListAsync();
            rows.Should().ContainSingle();
            var reactivated = rows[0];
            reactivated.Id.Should().Be(originalSnId);
            reactivated.Status.Should().Be(ScheduledNotificationStatus.Pending);
            reactivated.Channel.Should().Be(NotificationChannel.WebPush);
            reactivated.OffsetMinutes.Should().Be(45);
            reactivated.DueAtUtc.Should().Be(releaseAt.AddMinutes(-45));
        }
    }

    [Theory]
    [InlineData("mute_unmute", ShowNotificationPolicy.ReasonShowMuted)]
    [InlineData("pause_resume", ShowNotificationPolicy.ReasonTrackingStatusExcluded)]
    [InlineData("unfollow_refollow", ShowNotificationPolicy.ReasonUnfollowed)]
    public async Task OutboxDispatcher_PendingRetry_IsNotRevived_WhenShowBecomesEligibleAgainBeforeRetry(
        string scenario, string expectedReason)
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m32-norevive-{Guid.NewGuid():N}@example.com", "US");

        var (showId, outboxId, snId) = await SeedPartialRetryFixtureAsync(factory, userId);

        // Dispatch #1: InApp succeeds, WebPush fails transiently (503) -> outbox enters retry backoff (Pending, RetryCount = 1).
        var stubSender = new CountingWebPushSender(HttpStatusCode.ServiceUnavailable);
        using (var scope = factory.Services.CreateScope())
        {
            await CreateDispatcher(scope.ServiceProvider, stubSender, factory.Clock).DispatchAsync(10, CancellationToken.None);
        }
        stubSender.Calls.Should().Be(1);

        // Transition into non-notifying state, then IMMEDIATELY transition back to eligible BEFORE retry backoff elapses.
        if (scenario == "mute_unmute")
        {
            (await client.PutAsJsonAsync($"/api/users/me/shows/{showId}", new UpdateUserShowRequest(null, null, true), Json))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PutAsJsonAsync($"/api/users/me/shows/{showId}", new UpdateUserShowRequest(null, null, false), Json))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
        else if (scenario == "pause_resume")
        {
            (await client.PutAsJsonAsync($"/api/users/me/shows/{showId}", new UpdateUserShowRequest(null, TrackingStatus.Paused, null), Json))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PutAsJsonAsync($"/api/users/me/shows/{showId}", new UpdateUserShowRequest(null, TrackingStatus.Watching, null), Json))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
        else
        {
            (await client.DeleteAsync($"/api/shows/{showId}/follow")).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await client.PostAsync($"/api/shows/{showId}/follow", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Advance clock past retry backoff and dispatch -> old WebPush MUST NOT be revived or delivered!
        factory.Clock.Advance(TimeSpan.FromMinutes(2));
        stubSender.StatusToReturn = HttpStatusCode.Created;
        using (var scope = factory.Services.CreateScope())
        {
            await CreateDispatcher(scope.ServiceProvider, stubSender, factory.Clock).DispatchAsync(10, CancellationToken.None);
        }

        stubSender.Calls.Should().Be(1);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Processed);
            msg.LastError.Should().Contain(expectedReason);

            var sn = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snId);
            sn.Status.Should().Be(ScheduledNotificationStatus.Sent);
            sn.CancelReason.Should().Be(expectedReason);

            var hist = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == outboxId).ToListAsync();
            hist.Should().ContainSingle(h => h.Channel == NotificationChannel.InApp && h.DeliveryStatus == DeliveryStatus.Delivered);
        }
    }

    [Fact]
    public async Task OutboxDispatcher_Suppresses_Unfollow_GlobalDisable_ZeroHistory_WatchedAfterEnqueue_And_AllowsTestWhileMuted()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m32-outbox-all-{Guid.NewGuid():N}@example.com", "US");

        // 1. Unfollow during retry -> WebPush suppressed.
        var (showUnfollow, outboxUnfollow, _) = await SeedPartialRetryFixtureAsync(factory, userId);
        var sender = new CountingWebPushSender(HttpStatusCode.ServiceUnavailable);
        using (var scope = factory.Services.CreateScope())
            await CreateDispatcher(scope.ServiceProvider, sender, factory.Clock).DispatchAsync(10, CancellationToken.None);
        sender.Calls.Should().Be(1);

        (await client.DeleteAsync($"/api/shows/{showUnfollow}/follow")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        factory.Clock.Advance(TimeSpan.FromMinutes(2));
        sender.StatusToReturn = HttpStatusCode.Created;
        using (var scope = factory.Services.CreateScope())
            await CreateDispatcher(scope.ServiceProvider, sender, factory.Clock).DispatchAsync(10, CancellationToken.None);
        sender.Calls.Should().Be(1);

        // 2. Global notifications disabled during retry -> WebPush suppressed.
        var (_, outboxGlobalOff, _) = await SeedPartialRetryFixtureAsync(factory, userId);
        sender.StatusToReturn = HttpStatusCode.ServiceUnavailable;
        using (var scope = factory.Services.CreateScope())
            await CreateDispatcher(scope.ServiceProvider, sender, factory.Clock).DispatchAsync(10, CancellationToken.None);
        sender.Calls.Should().Be(2);

        (await client.PutAsJsonAsync("/api/notifications/preferences",
            new NotificationPreferencesDto(false, [NotificationChannel.InApp, NotificationChannel.WebPush], true, true, false, "22:00", "08:00"), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        factory.Clock.Advance(TimeSpan.FromMinutes(2));
        sender.StatusToReturn = HttpStatusCode.Created;
        using (var scope = factory.Services.CreateScope())
            await CreateDispatcher(scope.ServiceProvider, sender, factory.Clock).DispatchAsync(10, CancellationToken.None);
        sender.Calls.Should().Be(2);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxGlobalOff);
            msg.Status.Should().Be(OutboxStatus.Processed);
            msg.LastError.Should().Contain(ShowNotificationPolicy.ReasonNotificationsDisabled);
        }

        // Re-enable global notifications for scenarios 3, 4, 5.
        (await client.PutAsJsonAsync("/api/notifications/preferences",
            new NotificationPreferencesDto(true, [NotificationChannel.InApp, NotificationChannel.WebPush], true, true, false, "22:00", "08:00"), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Zero-history outbox suppression (show muted before any channel delivered) -> SN must be Cancelled (NOT Sent), 0 history rows.
        var (showZeroHist, outboxZeroHist, snZeroHist) = await SeedPartialRetryFixtureAsync(factory, userId);
        (await client.PutAsJsonAsync($"/api/users/me/shows/{showZeroHist}", new UpdateUserShowRequest(null, null, true), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sn = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snZeroHist);
            sn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            sn.CancelReason.Should().Be(ShowNotificationPolicy.ReasonShowMuted);
            (await db.NotificationHistory.CountAsync(h => h.OutboxId == outboxZeroHist)).Should().Be(0);
        }

        // 4. Episode marked watched AFTER outbox enqueue but BEFORE dispatch -> suppressed (already_watched), SN = Skipped, 0 history rows.
        var (_, outboxWatched, snWatched, epWatched) = await SeedOutboxWithEpisodeAsync(factory, userId);
        (await client.PutAsJsonAsync($"/api/episodes/{epWatched}/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = factory.Services.CreateScope())
        {
            await CreateDispatcher(scope.ServiceProvider, sender, factory.Clock).DispatchAsync(10, CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxWatched);
            msg.Status.Should().Be(OutboxStatus.Processed);
            msg.LastError.Should().Contain(ShowNotificationPolicy.ReasonAlreadyWatched);
            var sn = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snWatched);
            sn.Status.Should().Be(ScheduledNotificationStatus.Skipped);
            sn.CancelReason.Should().Be(ShowNotificationPolicy.ReasonAlreadyWatched);
            (await db.NotificationHistory.CountAsync(h => h.OutboxId == outboxWatched)).Should().Be(0);
        }

        // 5. NotificationType.Test (ShowId == null) continues delivering even while shows are muted.
        (await client.PostAsync("/api/notifications/test", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        using (var scope = factory.Services.CreateScope())
        {
            await CreateDispatcher(scope.ServiceProvider, sender, factory.Clock).DispatchAsync(10, CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.NotificationHistory.AnyAsync(h => h.UserId == userId && h.NotificationType == NotificationType.Test && h.Channel == NotificationChannel.InApp && h.DeliveryStatus == DeliveryStatus.Delivered))
                .Should().BeTrue();
        }
    }

    private static async Task<(Guid ShowId, Guid OutboxId, Guid SnId)> SeedPartialRetryFixtureAsync(
        EpisodeAlertApiFactory factory, Guid userId)
    {
        var (showId, outboxId, snId, _) = await SeedOutboxWithEpisodeAsync(factory, userId);
        return (showId, outboxId, snId);
    }

    private static async Task<(Guid ShowId, Guid OutboxId, Guid SnId, Guid EpisodeId)> SeedOutboxWithEpisodeAsync(
        EpisodeAlertApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = factory.Clock.GetUtcNow();

        var show = new Show { Title = $"Outbox Show {Guid.NewGuid():N}", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
        var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(1), true, ProviderKind.Tvmaze, Confidence.High, now);
        ep.Releases.Add(rel);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, NotificationsMuted = false, AddedAt = now });
        if (!await db.NotificationDevices.AnyAsync(d => d.UserId == userId && d.IsActive))
        {
            db.NotificationDevices.Add(new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now,
            });
        }
        var sn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.WebPush,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            Status = ScheduledNotificationStatus.Enqueued,
            IdempotencyKey = $"rem:seed:{Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ScheduledNotifications.Add(sn);
        var outbox = new NotificationOutboxMessage
        {
            UserId = userId,
            ScheduledNotificationId = sn.Id,
            EpisodeReleaseId = rel.Id,
            ShowId = show.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.WebPush,
            Payload = new NotificationPayload("Title", "Body", "/shows/" + show.Id, "tag-1", "upcoming_reminder").Serialize(),
            IdempotencyKey = sn.IdempotencyKey,
            Status = OutboxStatus.Pending,
            NextAttemptAt = now.AddSeconds(-5),
            CreatedAt = now,
        };
        db.NotificationOutbox.Add(outbox);
        await db.SaveChangesAsync();
        return (show.Id, outbox.Id, sn.Id, ep.Id);
    }

    [Theory]
    [InlineData(true, null, ShowNotificationPolicy.ReasonShowMuted)]
    [InlineData(false, TrackingStatus.Paused, ShowNotificationPolicy.ReasonTrackingStatusExcluded)]
    public async Task OutboxDispatcher_PartialDelivery_InAppDelivered_WebPushRetryPending_SuppressesWebPush_OnMuteOrStatusChange(
        bool muteShow, TrackingStatus? nextStatus, string expectedReason)
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m32-partial-{Guid.NewGuid():N}@example.com", "US");

        Guid showId, outboxId, snId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var show = new Show { Title = "Partial Retry Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(1), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, NotificationsMuted = false, AddedAt = now });
            db.NotificationDevices.Add(new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now,
            });
            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.WebPush,
                DueAtUtc = now.AddMinutes(-1),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Enqueued,
                IdempotencyKey = $"rem:partial:{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.ScheduledNotifications.Add(sn);
            var outbox = new NotificationOutboxMessage
            {
                UserId = userId,
                ScheduledNotificationId = sn.Id,
                EpisodeReleaseId = rel.Id,
                ShowId = show.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.WebPush,
                Payload = new NotificationPayload("Title", "Body", "/shows/" + show.Id, "tag-1", "upcoming_reminder").Serialize(),
                IdempotencyKey = sn.IdempotencyKey,
                Status = OutboxStatus.Pending,
                NextAttemptAt = now.AddSeconds(-5),
                CreatedAt = now,
            };
            db.NotificationOutbox.Add(outbox);
            await db.SaveChangesAsync();

            showId = show.Id;
            outboxId = outbox.Id;
            snId = sn.Id;
        }

        // Dispatch #1: InApp succeeds, WebPush returns transient 503 -> outbox enters retry (Pending, RetryCount = 1).
        var stubSender = new CountingWebPushSender(HttpStatusCode.ServiceUnavailable);
        using (var scope = factory.Services.CreateScope())
        {
            var dispatcher = CreateDispatcher(scope.ServiceProvider, stubSender, factory.Clock);
            await dispatcher.DispatchAsync(10, CancellationToken.None);
        }

        stubSender.Calls.Should().Be(1);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Pending);
            msg.RetryCount.Should().Be(1);

            var hist = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == outboxId).ToListAsync();
            hist.Should().ContainSingle(h => h.Channel == NotificationChannel.InApp && h.DeliveryStatus == DeliveryStatus.Delivered);
        }

        // User mutes show OR transitions status to Paused before WebPush retry fires.
        var updateResp = await client.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, nextStatus, muteShow ? true : null), Json);
        updateResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Advance clock past retry backoff (30s) and run Dispatch #2 with a sender that would succeed (201).
        factory.Clock.Advance(TimeSpan.FromMinutes(2));
        stubSender.StatusToReturn = HttpStatusCode.Created;
        using (var scope = factory.Services.CreateScope())
        {
            var dispatcher = CreateDispatcher(scope.ServiceProvider, stubSender, factory.Clock);
            await dispatcher.DispatchAsync(10, CancellationToken.None);
        }

        // WebPush MUST NOT have been called on retry; existing InApp history preserved; outbox terminally Processed/Suppressed.
        stubSender.Calls.Should().Be(1);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Processed);
            msg.LastError.Should().Contain(expectedReason);

            var sn = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snId);
            sn.Status.Should().Be(ScheduledNotificationStatus.Sent);
            sn.CancelReason.Should().Be(expectedReason);

            var hist = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == outboxId).ToListAsync();
            hist.Should().ContainSingle(h => h.Channel == NotificationChannel.InApp && h.DeliveryStatus == DeliveryStatus.Delivered);
        }
    }

    [Fact]
    public async Task WatchedEpisode_SuppressesNotifications_And_UserIsolation_And_ConcurrentMuteDispatch_AreSafe()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        var userA = await RegisterAsync(clientA, $"m32-iso-a-{Guid.NewGuid():N}@example.com", "US");
        var userB = await RegisterAsync(clientB, $"m32-iso-b-{Guid.NewGuid():N}@example.com", "US");

        foreach (var c in new[] { clientA, clientB })
        {
            (await c.PostAsJsonAsync("/api/notifications/rules",
                new ReminderRuleRequest(20, true, NotificationChannel.InApp), Json))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        }

        Guid showId, epId, relId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Shared Isolation Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddMinutes(25), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userB, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();

            var scheduler = scope.ServiceProvider.GetRequiredService<ReminderScheduler>();
            await scheduler.ReconcileUserAsync(userA, CancellationToken.None);
            await scheduler.ReconcileUserAsync(userB, CancellationToken.None);

            showId = show.Id;
            epId = ep.Id;
            relId = rel.Id;
        }

        // User A marks episode watched -> DueNotificationProcessor skips User A's reminder (already_watched),
        // while User B's reminder still enqueues and delivers cleanly.
        (await clientA.PutAsJsonAsync($"/api/episodes/{epId}/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Advance clock by 8 minutes (within JWT lifetime; 20m-before reminder at +5m is now due).
        factory.Clock.Advance(TimeSpan.FromMinutes(8));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var processor = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await processor.ProcessAsync(50, CancellationToken.None);
            await dispatcher.DispatchAsync(50, CancellationToken.None);

            var snA = await db.ScheduledNotifications.AsNoTracking()
                .Where(s => s.UserId == userA && s.EpisodeReleaseId == relId && s.OffsetMinutes == 20)
                .SingleAsync();
            snA.Status.Should().Be(ScheduledNotificationStatus.Skipped);
            snA.CancelReason.Should().Be(ShowNotificationPolicy.ReasonAlreadyWatched);

            var snB = await db.ScheduledNotifications.AsNoTracking()
                .Where(s => s.UserId == userB && s.EpisodeReleaseId == relId && s.OffsetMinutes == 20)
                .SingleAsync();
            snB.Status.Should().Be(ScheduledNotificationStatus.Sent);

            // Aired event must also skip User A (already watched) and notify User B.
            var rel = await db.EpisodeReleases.FirstAsync(r => r.Id == relId);
            var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
            (await notifier.OnReleaseAiredAsync(rel, CancellationToken.None)).Should().Be(1);
        }

        // Concurrent mute by User B + outbox dispatch must not throw or create duplicate history rows.
        var muteTask = clientB.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, null, true), Json);
        var dispatchTask = Task.Run(async () =>
        {
            using var scope = factory.Services.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await processor.ProcessAsync(50, CancellationToken.None);
            await dispatcher.DispatchAsync(50, CancellationToken.None);
        });

        await Task.WhenAll(muteTask, dispatchTask);
        (await muteTask).StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var airedHistoryCount = await db.NotificationHistory.CountAsync(h => h.UserId == userB && h.NotificationType == NotificationType.Aired);
            airedHistoryCount.Should().BeLessThanOrEqualTo(1);
        }
    }

    [Fact]
    public async Task Watchlist_FiltersByMuted_AndCombinesWithOtherFiltersAndPagination()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        var userA = await RegisterAsync(clientA, $"m32-wl-a-{Guid.NewGuid():N}@example.com", "US");
        var userB = await RegisterAsync(clientB, $"m32-wl-b-{Guid.NewGuid():N}@example.com", "US");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            Show CreateShow(string title, ShowType type)
            {
                var show = new Show
                {
                    Title = title,
                    ShowType = type,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.Shows.Add(show);
                return show;
            }

            var alphaMutedFav = CreateShow("Alpha Muted Fav", ShowType.Tv);
            var bravoMutedPaused = CreateShow("Bravo Muted Paused", ShowType.Anime);
            var charlieActive = CreateShow("Charlie Active", ShowType.Tv);
            var deltaPaused = CreateShow("Delta Paused", ShowType.Tv);
            var otherUserMuted = CreateShow("Zeta Other User Muted", ShowType.Tv);

            db.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = alphaMutedFav.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = true, AddedAt = now },
                new UserShow { UserId = userA, ShowId = bravoMutedPaused.Id, TrackingStatus = TrackingStatus.Paused, IsFavorite = false, NotificationsMuted = true, AddedAt = now.AddMinutes(1) },
                new UserShow { UserId = userA, ShowId = charlieActive.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = false, AddedAt = now.AddMinutes(2) },
                new UserShow { UserId = userA, ShowId = deltaPaused.Id, TrackingStatus = TrackingStatus.Paused, IsFavorite = false, NotificationsMuted = false, AddedAt = now.AddMinutes(3) },
                new UserShow { UserId = userB, ShowId = otherUserMuted.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = false, NotificationsMuted = true, AddedAt = now });
            await db.SaveChangesAsync();
        }

        // Omitted muted param returns all 4 shows for User A (and none from User B).
        var all = (await (await clientA.GetAsync("/api/users/me/shows?sort=title"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        all.TotalCount.Should().Be(4);
        all.Items.Select(x => x.Show.Title).Should().Equal("Alpha Muted Fav", "Bravo Muted Paused", "Charlie Active", "Delta Paused");

        // muted=true returns only User A's muted shows.
        var mutedOnly = (await (await clientA.GetAsync("/api/users/me/shows?muted=true&sort=title"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        mutedOnly.TotalCount.Should().Be(2);
        mutedOnly.Items.Should().OnlyContain(x => x.NotificationsMuted);
        mutedOnly.Items.Select(x => x.Show.Title).Should().Equal("Alpha Muted Fav", "Bravo Muted Paused");

        // muted=false returns only User A's unmuted shows.
        var unmutedOnly = (await (await clientA.GetAsync("/api/users/me/shows?muted=false&sort=title"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        unmutedOnly.TotalCount.Should().Be(2);
        unmutedOnly.Items.Should().OnlyContain(x => !x.NotificationsMuted);
        unmutedOnly.Items.Select(x => x.Show.Title).Should().Equal("Charlie Active", "Delta Paused");

        // SQL pagination with muted=true.
        var page1 = (await (await clientA.GetAsync("/api/users/me/shows?muted=true&sort=title&page=1&pageSize=1"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        page1.TotalCount.Should().Be(2);
        page1.TotalPages.Should().Be(2);
        page1.Items.Should().ContainSingle(x => x.Show.Title == "Alpha Muted Fav");

        var page2 = (await (await clientA.GetAsync("/api/users/me/shows?muted=true&sort=title&page=2&pageSize=1"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        page2.TotalCount.Should().Be(2);
        page2.Items.Should().ContainSingle(x => x.Show.Title == "Bravo Muted Paused");

        // Combined filters: muted=true + status=watching + favorite=true.
        var combined = (await (await clientA.GetAsync("/api/users/me/shows?muted=true&status=watching&favorite=true"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        combined.TotalCount.Should().Be(1);
        combined.Items.Should().ContainSingle(x => x.Show.Title == "Alpha Muted Fav");
    }

    private static OutboxDispatcher CreateDispatcher(IServiceProvider sp, IWebPushSender sender, TimeProvider clock)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var store = sp.GetRequiredService<IOutboxStore>();
        var keys = sp.GetRequiredService<PushKeyProvider>();
        var webPushOptions = sp.GetRequiredService<IOptions<WebPushOptions>>();
        INotificationChannel[] channels =
        [
            new InAppNotificationChannel(),
            new WebPushNotificationChannel(db, keys, sender, webPushOptions, clock, NullLogger<WebPushNotificationChannel>.Instance),
        ];
        return new OutboxDispatcher(db, store, channels, clock, NullLogger<OutboxDispatcher>.Instance);
    }

    private sealed class CountingWebPushSender(HttpStatusCode initialStatus) : IWebPushSender
    {
        public HttpStatusCode StatusToReturn { get; set; } = initialStatus;
        public int Calls { get; private set; }

        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(StatusToReturn);
        }
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string country, string timeZone = "UTC")
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M32User", "en", timeZone, country), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
