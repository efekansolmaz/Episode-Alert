using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class NotificationCorrectnessUnitTests
{
    [Fact]
    public async Task EditingEnabledReminderRule_UpdatesUpcomingReminder_AndDoesNotDuplicateOrReactivateSent()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var clock = new FakeTimeProvider(now);
        await using var db = CreateDb();
        SeedUser(db, userId, now);

        var (show, _, epUpcoming, relUpcoming) = SeedShow(db, "Edit Rule Show", now.AddHours(8), ReleaseStatus.Scheduled, now);
        var (_, _, _, relSent) = SeedShow(db, "Sent Rule Show", now.AddHours(10), ReleaseStatus.Scheduled, now);
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
            new UserShow { UserId = userId, ShowId = relSent.Episode!.ShowId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();

        var settings = CreateSettings(db, userId, clock);
        var rule = await settings.CreateRuleAsync(new ReminderRuleRequest(120, true, NotificationChannel.InApp), CancellationToken.None);

        var pending = await db.ScheduledNotifications
            .SingleAsync(s => s.UserId == userId && s.ReminderRuleId == rule.Id && s.EpisodeReleaseId == relUpcoming.Id);
        pending.Status.Should().Be(ScheduledNotificationStatus.Pending);
        pending.DueAtUtc.Should().Be(now.AddHours(6));
        pending.Channel.Should().Be(NotificationChannel.InApp);
        pending.OffsetMinutes.Should().Be(120);

        // Simulate the second release's reminder already having entered outbox and finished Sent.
        var sentSn = await db.ScheduledNotifications
            .SingleAsync(s => s.UserId == userId && s.ReminderRuleId == rule.Id && s.EpisodeReleaseId == relSent.Id);
        sentSn.Status = ScheduledNotificationStatus.Sent;
        sentSn.ProcessedAt = now;
        db.NotificationOutbox.Add(new NotificationOutboxMessage
        {
            UserId = userId,
            ScheduledNotificationId = sentSn.Id,
            EpisodeReleaseId = relSent.Id,
            ShowId = relSent.Episode!.ShowId,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            Payload = "{}",
            IdempotencyKey = sentSn.IdempotencyKey,
            Status = OutboxStatus.Processed,
            NextAttemptAt = now,
            CreatedAt = now,
        });
        await db.SaveChangesAsync();

        // Edit offset 120m -> 30m and channel InApp -> WebPush.
        await settings.UpdateRuleAsync(rule.Id, new ReminderRuleRequest(30, true, NotificationChannel.WebPush), CancellationToken.None);

        var allRows = await db.ScheduledNotifications.Where(s => s.UserId == userId && s.ReminderRuleId == rule.Id).ToListAsync();
        allRows.Should().HaveCount(2);

        var updatedUpcoming = allRows.Single(s => s.EpisodeReleaseId == relUpcoming.Id);
        updatedUpcoming.Id.Should().Be(pending.Id);
        updatedUpcoming.Status.Should().Be(ScheduledNotificationStatus.Pending);
        updatedUpcoming.CancelReason.Should().BeNull();
        updatedUpcoming.Channel.Should().Be(NotificationChannel.WebPush);
        updatedUpcoming.OffsetMinutes.Should().Be(30);
        updatedUpcoming.DueAtUtc.Should().Be(now.AddHours(8).AddMinutes(-30));

        var unchangedSent = allRows.Single(s => s.EpisodeReleaseId == relSent.Id);
        unchangedSent.Status.Should().Be(ScheduledNotificationStatus.Sent);
        unchangedSent.Channel.Should().Be(NotificationChannel.InApp);

        // Editing offset so due time is now in the past (10 hours before +8h = -2h) cancels rather than scheduling.
        await settings.UpdateRuleAsync(rule.Id, new ReminderRuleRequest(600, true, NotificationChannel.InApp), CancellationToken.None);
        var afterPastEdit = await db.ScheduledNotifications.SingleAsync(s => s.Id == pending.Id);
        afterPastEdit.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
        afterPastEdit.CancelReason.Should().Be(ShowNotificationPolicy.ReasonRuleChanged);

        // Editing back to a valid future offset restores Pending.
        await settings.UpdateRuleAsync(rule.Id, new ReminderRuleRequest(45, true, NotificationChannel.InApp), CancellationToken.None);
        var restored = await db.ScheduledNotifications.SingleAsync(s => s.Id == pending.Id);
        restored.Status.Should().Be(ScheduledNotificationStatus.Pending);
        restored.DueAtUtc.Should().Be(now.AddHours(8).AddMinutes(-45));
        restored.OffsetMinutes.Should().Be(45);
        _ = epUpcoming;
    }

    [Fact]
    public async Task DisableAndReEnableRule_CancelsWithRuleDisabled_AndRestoresEligibleReminders()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var clock = new FakeTimeProvider(now);
        await using var db = CreateDb();
        SeedUser(db, userId, now);

        var (show, _, _, relUpcoming) = SeedShow(db, "Toggle Rule Show", now.AddHours(6), ReleaseStatus.Scheduled, now);
        var (_, _, _, relPast) = SeedShow(db, "Past Show", now.AddHours(-2), ReleaseStatus.AiredConfirmed, now);
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
            new UserShow { UserId = userId, ShowId = relPast.Episode!.ShowId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();

        var settings = CreateSettings(db, userId, clock);
        var rule = await settings.CreateRuleAsync(new ReminderRuleRequest(60, true, NotificationChannel.InApp), CancellationToken.None);

        var active = await db.ScheduledNotifications.SingleAsync(s => s.UserId == userId && s.ReminderRuleId == rule.Id);
        active.EpisodeReleaseId.Should().Be(relUpcoming.Id);
        active.Status.Should().Be(ScheduledNotificationStatus.Pending);

        await settings.UpdateRuleAsync(rule.Id, new ReminderRuleRequest(60, false, NotificationChannel.InApp), CancellationToken.None);
        var disabledSn = await db.ScheduledNotifications.SingleAsync(s => s.Id == active.Id);
        disabledSn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
        disabledSn.CancelReason.Should().Be(ShowNotificationPolicy.ReasonRuleDisabled);

        await settings.UpdateRuleAsync(rule.Id, new ReminderRuleRequest(60, true, NotificationChannel.InApp), CancellationToken.None);
        var rows = await db.ScheduledNotifications.Where(s => s.UserId == userId && s.ReminderRuleId == rule.Id).ToListAsync();
        rows.Should().ContainSingle();
        rows[0].Id.Should().Be(active.Id);
        rows[0].Status.Should().Be(ScheduledNotificationStatus.Pending);
        rows[0].DueAtUtc.Should().Be(now.AddHours(5));
    }

    [Fact]
    public async Task UnfollowAndRefollowShow_RestoresEligibleReminders_AndExcludesPastReleases()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var clock = new FakeTimeProvider(now);
        await using var db = CreateDb();
        SeedUser(db, userId, now);

        var (show, season, _, relUpcoming) = SeedShow(db, "Refollow Show", now.AddDays(2), ReleaseStatus.Scheduled, now);
        var pastEp = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 0, Name = "Already Aired" };
        var pastRel = EpisodeRelease.Create(pastEp.Id, "US", now.AddHours(-3), true, ProviderKind.Tvmaze, Confidence.High, now);
        pastRel.ForceStatus(ReleaseStatus.AiredConfirmed);
        pastEp.Releases.Add(pastRel);
        show.Episodes.Add(pastEp);

        var rule = new ReminderRule
        {
            UserId = userId,
            OffsetMinutes = 60,
            IsEnabled = true,
            NotificationChannel = NotificationChannel.InApp,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ReminderRules.Add(rule);
        await db.SaveChangesAsync();

        var watchlist = CreateWatchlist(db, userId, clock);
        await watchlist.FollowAsync(show.Id, CancellationToken.None);

        var initial = await db.ScheduledNotifications.Where(s => s.UserId == userId).ToListAsync();
        initial.Should().ContainSingle();
        initial[0].EpisodeReleaseId.Should().Be(relUpcoming.Id);
        initial[0].Status.Should().Be(ScheduledNotificationStatus.Pending);

        await watchlist.UnfollowAsync(show.Id, CancellationToken.None);
        var cancelled = await db.ScheduledNotifications.SingleAsync(s => s.Id == initial[0].Id);
        cancelled.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
        cancelled.CancelReason.Should().Be(ShowNotificationPolicy.ReasonUnfollowed);

        await watchlist.FollowAsync(show.Id, CancellationToken.None);
        var afterRefollow = await db.ScheduledNotifications.Where(s => s.UserId == userId).ToListAsync();
        afterRefollow.Should().ContainSingle();
        afterRefollow[0].Id.Should().Be(initial[0].Id);
        afterRefollow[0].Status.Should().Be(ScheduledNotificationStatus.Pending);
        afterRefollow[0].CancelReason.Should().BeNull();
    }

    [Fact]
    public async Task MarkUpcomingWatchedAndUnwatched_SuppressesAndRestoresReminder_AndRepeatedReconcileIsIdempotent()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var clock = new FakeTimeProvider(now);
        await using var db = CreateDb();
        SeedUser(db, userId, now);

        var (show, _, epUpcoming, relUpcoming) = SeedShow(db, "Watch Unwatch Show", now.AddHours(6), ReleaseStatus.Scheduled, now);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        var rule = new ReminderRule
        {
            UserId = userId,
            OffsetMinutes = 60,
            IsEnabled = true,
            NotificationChannel = NotificationChannel.InApp,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ReminderRules.Add(rule);
        await db.SaveChangesAsync();

        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var progress = new ProgressService(db, new FakeUser(userId), new UserContextLoader(db), clock, scheduler);

        (await scheduler.ReconcileUserAsync(userId, CancellationToken.None)).Should().Be(1);
        (await scheduler.ReconcileUserAsync(userId, CancellationToken.None)).Should().Be(0);

        await progress.MarkWatchedAsync(epUpcoming.Id, new UpdateProgressRequest(null), CancellationToken.None);
        var skipped = await db.ScheduledNotifications.SingleAsync(s => s.UserId == userId && s.EpisodeReleaseId == relUpcoming.Id);
        skipped.Status.Should().Be(ScheduledNotificationStatus.Skipped);
        skipped.CancelReason.Should().Be(ShowNotificationPolicy.ReasonAlreadyWatched);

        await progress.UnmarkAsync(epUpcoming.Id, CancellationToken.None);
        var restored = await db.ScheduledNotifications.Where(s => s.UserId == userId && s.EpisodeReleaseId == relUpcoming.Id).ToListAsync();
        restored.Should().ContainSingle();
        restored[0].Id.Should().Be(skipped.Id);
        restored[0].Status.Should().Be(ScheduledNotificationStatus.Pending);
        restored[0].CancelReason.Should().BeNull();
        restored[0].DueAtUtc.Should().Be(now.AddHours(5));

        // Repeated reconciliation produces zero duplicates and zero changes.
        (await scheduler.ReconcileUserAsync(userId, CancellationToken.None)).Should().Be(0);
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == userId)).Should().Be(1);
    }

    [Fact]
    public async Task DeleteRule_RemainsNonReversible_AndMarkWatchedUpTo_SuppressesUpcomingReminder()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var clock = new FakeTimeProvider(now);
        await using var db = CreateDb();
        SeedUser(db, userId, now);

        var (show, season, ep1, rel1) = SeedShow(db, "Delete And UpTo Show", now.AddHours(6), ReleaseStatus.Scheduled, now);
        var ep2 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2" };
        var rel2 = EpisodeRelease.Create(ep2.Id, "US", now.AddHours(10), true, ProviderKind.Tvmaze, Confidence.High, now);
        ep2.Releases.Add(rel2);
        show.Episodes.Add(ep2);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();

        var settings = CreateSettings(db, userId, clock);
        var rule = await settings.CreateRuleAsync(new ReminderRuleRequest(60, true, NotificationChannel.InApp), CancellationToken.None);
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)).Should().Be(2);

        // MarkWatchedUpToAsync up to ep1 suppresses ep1's reminder while preserving ep2's reminder.
        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var progress = new ProgressService(db, new FakeUser(userId), new UserContextLoader(db), clock, scheduler);
        await progress.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(ep1.Id), CancellationToken.None);

        var sn1 = await db.ScheduledNotifications.SingleAsync(s => s.UserId == userId && s.EpisodeReleaseId == rel1.Id);
        var sn2 = await db.ScheduledNotifications.SingleAsync(s => s.UserId == userId && s.EpisodeReleaseId == rel2.Id);
        sn1.Status.Should().Be(ScheduledNotificationStatus.Skipped);
        sn1.CancelReason.Should().Be(ShowNotificationPolicy.ReasonAlreadyWatched);
        sn2.Status.Should().Be(ScheduledNotificationStatus.Pending);

        // Deleting the rule permanently cancels ep2's reminder with ReasonRuleRemoved.
        await settings.DeleteRuleAsync(rule.Id, CancellationToken.None);
        var deletedSn2 = await db.ScheduledNotifications.SingleAsync(s => s.Id == sn2.Id);
        deletedSn2.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
        deletedSn2.CancelReason.Should().Be(ShowNotificationPolicy.ReasonRuleRemoved);

        // Reconciling again cannot reactivate a rule_removed record.
        (await scheduler.ReconcileUserAsync(userId, CancellationToken.None)).Should().Be(0);
        deletedSn2.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
    }

    [Fact]
    public async Task ReleaseEventNotifier_PartialUniqueCollision_RecoversUnrelatedFollowers_EvenWithSecondaryCollision()
    {
        var dbName = $"fanout-partial-{Guid.NewGuid():N}";
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userA = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var userB = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var userC = Guid.Parse("00000000-0000-0000-0000-000000000003");

        Guid releaseId;
        Guid episodeId;
        await using (var seedDb = CreateDb(dbName))
        {
            foreach (var uid in new[] { userA, userB, userC })
            {
                SeedUser(seedDb, uid, now);
            }

            var (show, _, ep, rel) = SeedShow(seedDb, "Fanout Collision Show", now.AddMinutes(-10), ReleaseStatus.AiredConfirmed, now);
            episodeId = ep.Id;
            releaseId = rel.Id;
            foreach (var uid in new[] { userA, userB, userC })
            {
                seedDb.UserShows.Add(new UserShow
                {
                    UserId = uid,
                    ShowId = show.Id,
                    TrackingStatus = TrackingStatus.Watching,
                    AddedAt = now,
                });
            }
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        var saveCount = 0;
        var simDb = new CollisionSimulatingDbContext(innerDb, async () =>
        {
            saveCount++;
            if (saveCount == 1)
            {
                // Race #1: userA's key inserted concurrently before batch SaveChangesAsync.
                await using var concurrentDb = CreateDb(dbName);
                concurrentDb.ScheduledNotifications.Add(new ScheduledNotification
                {
                    UserId = userA,
                    EpisodeReleaseId = releaseId,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.InApp,
                    DueAtUtc = now,
                    ReleaseScheduledAtUtc = now.AddMinutes(-10),
                    IdempotencyKey = NotificationKeys.Aired(userA, episodeId),
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                await concurrentDb.SaveChangesAsync();
                return (true, false);
            }
            if (saveCount == 2)
            {
                // Race #2: userB's key inserted concurrently right during fallback save for userB!
                await using var concurrentDb = CreateDb(dbName);
                concurrentDb.ScheduledNotifications.Add(new ScheduledNotification
                {
                    UserId = userB,
                    EpisodeReleaseId = releaseId,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.InApp,
                    DueAtUtc = now,
                    ReleaseScheduledAtUtc = now.AddMinutes(-10),
                    IdempotencyKey = NotificationKeys.Aired(userB, episodeId),
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                await concurrentDb.SaveChangesAsync();
                return (true, false);
            }
            return (false, false);
        });

        var notifier = new ReleaseEventNotifier(simDb, new UserContextLoader(simDb), new FakeTimeProvider(now), NullLogger<ReleaseEventNotifier>.Instance);
        var release = await innerDb.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releaseId);

        var inserted = await notifier.OnReleaseAiredAsync(release, CancellationToken.None);

        inserted.Should().Be(1, "only userC was inserted by the primary notifier after userA and userB collided concurrently");
        await using var verifyDb = CreateDb(dbName);
        var rows = await verifyDb.ScheduledNotifications.AsNoTracking().Where(s => s.EpisodeReleaseId == releaseId).ToListAsync();
        rows.Select(r => r.UserId).Should().BeEquivalentTo([userA, userB, userC]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReleaseEventNotifier_NonUniqueDbUpdateException_PropagatesOnBatchOrFallback(int failOnSaveAttempt)
    {
        var dbName = $"fanout-nonunique-{Guid.NewGuid():N}";
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var userA = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var userB = Guid.Parse("00000000-0000-0000-0000-000000000002");

        Guid releaseId;
        await using (var seedDb = CreateDb(dbName))
        {
            SeedUser(seedDb, userA, now);
            SeedUser(seedDb, userB, now);
            var (show, _, _, rel) = SeedShow(seedDb, "Fanout NonUnique Show", now.AddMinutes(-10), ReleaseStatus.AiredConfirmed, now);
            releaseId = rel.Id;
            seedDb.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userB, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        var saveAttempt = 0;
        var simDb = new CollisionSimulatingDbContext(innerDb, () =>
        {
            saveAttempt++;
            if (failOnSaveAttempt == 1 && saveAttempt == 1)
            {
                return Task.FromResult((false, true));
            }
            if (failOnSaveAttempt == 2)
            {
                if (saveAttempt == 1) return Task.FromResult((true, false));
                if (saveAttempt == 2) return Task.FromResult((false, true));
            }
            return Task.FromResult((false, false));
        });

        var notifier = new ReleaseEventNotifier(simDb, new UserContextLoader(simDb), new FakeTimeProvider(now), NullLogger<ReleaseEventNotifier>.Instance);
        var release = await innerDb.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releaseId);

        await FluentActions.Invoking(() => notifier.OnReleaseAiredAsync(release, CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>()
            .WithMessage("*non-unique*");
    }

    [Fact]
    public async Task ReleaseEventNotifier_CancelledToken_PropagatesOperationCanceledException()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), new FakeTimeProvider(now), NullLogger<ReleaseEventNotifier>.Instance);
        var release = EpisodeRelease.Create(Guid.NewGuid(), "US", now.AddMinutes(-5), true, ProviderKind.Tvmaze, Confidence.High, now);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await FluentActions.Invoking(() => notifier.OnReleaseAiredAsync(release, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static AppDbContext CreateDb(string? name = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name ?? Guid.NewGuid().ToString()).Options);

    private static NotificationSettingsService CreateSettings(AppDbContext db, Guid userId, FakeTimeProvider clock)
    {
        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        return new NotificationSettingsService(db, new FakeUser(userId), clock, scheduler, new StubPushConfig());
    }

    private static WatchlistService CreateWatchlist(AppDbContext db, Guid userId, FakeTimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var releases = new ReleaseQueries(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var registry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(), new StubAniList());
        var sync = new ShowSyncService(db, registry, scheduler, notifier, clock, NullLogger<ShowSyncService>.Instance);
        return new WatchlistService(db, new FakeUser(userId), contexts, releases, sync, scheduler, clock, NullLogger<WatchlistService>.Instance);
    }

    private static void SeedUser(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = "UTC",
            DefaultCountryCode = "US",
            UpdatedAt = now,
        });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = true });
        db.NotificationPreferences.Add(new NotificationPreferences
        {
            UserId = userId,
            Enabled = true,
            AiredNotificationsEnabled = true,
            ReleaseChangeNotificationsEnabled = true,
            PreferredChannels = [NotificationChannel.InApp],
        });
    }

    private static (Show Show, Season Season, Episode Episode, EpisodeRelease Release) SeedShow(
        AppDbContext db, string title, DateTimeOffset scheduledAtUtc, ReleaseStatus status, DateTimeOffset now)
    {
        var show = new Show
        {
            Title = title,
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var rel = EpisodeRelease.Create(ep.Id, "US", scheduledAtUtc, true, ProviderKind.Tvmaze, Confidence.High, now);
        rel.ForceStatus(status);
        ep.Releases.Add(rel);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        return (show, season, ep, rel);
    }

    private sealed class FakeUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class StubPushConfig : IPushConfiguration
    {
        public Task<string?> GetPublicKeyAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<(string PublicKey, string PrivateKey)?> GetKeysAsync(CancellationToken ct = default) => Task.FromResult<(string, string)?>(null);
    }

    private sealed class StubTvMaze : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTmdb : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
            string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class StubAniList : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }

    private sealed class CollisionSimulatingDbContext(
        AppDbContext inner,
        Func<Task<(bool UniqueViolation, bool NonUniqueFailure)>> onSave) : IAppDbContext
    {
        private readonly HashSet<DbUpdateException> _uniqueExceptions = [];

        public DbSet<UserPreferences> UserPreferences => inner.UserPreferences;
        public DbSet<UserRegion> UserRegions => inner.UserRegions;
        public DbSet<Show> Shows => inner.Shows;
        public DbSet<ShowExternalId> ShowExternalIds => inner.ShowExternalIds;
        public DbSet<Season> Seasons => inner.Seasons;
        public DbSet<Episode> Episodes => inner.Episodes;
        public DbSet<EpisodeSourceObservation> EpisodeSourceObservations => inner.EpisodeSourceObservations;
        public DbSet<EpisodeRelease> EpisodeReleases => inner.EpisodeReleases;
        public DbSet<StreamingPlatform> StreamingPlatforms => inner.StreamingPlatforms;
        public DbSet<PlatformAvailability> PlatformAvailability => inner.PlatformAvailability;
        public DbSet<UserShow> UserShows => inner.UserShows;
        public DbSet<UserEpisodeProgress> UserEpisodeProgress => inner.UserEpisodeProgress;
        public DbSet<NotificationPreferences> NotificationPreferences => inner.NotificationPreferences;
        public DbSet<ReminderRule> ReminderRules => inner.ReminderRules;
        public DbSet<NotificationDevice> NotificationDevices => inner.NotificationDevices;
        public DbSet<ScheduledNotification> ScheduledNotifications => inner.ScheduledNotifications;
        public DbSet<NotificationOutboxMessage> NotificationOutbox => inner.NotificationOutbox;
        public DbSet<NotificationHistoryEntry> NotificationHistory => inner.NotificationHistory;
        public DbSet<RefreshToken> RefreshTokens => inner.RefreshTokens;
        public DbSet<UserCalendarFeed> UserCalendarFeeds => inner.UserCalendarFeeds;
        public DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var (unique, nonUnique) = await onSave();
            if (unique)
            {
                var ex = new DbUpdateException("Simulated unique violation 23505");
                _uniqueExceptions.Add(ex);
                throw ex;
            }
            if (nonUnique)
            {
                throw new DbUpdateException("Simulated non-unique failure");
            }
            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => _uniqueExceptions.Contains(exception);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) => inner.FilterUserShowsByTitle(query, searchTerm);
    }
}
