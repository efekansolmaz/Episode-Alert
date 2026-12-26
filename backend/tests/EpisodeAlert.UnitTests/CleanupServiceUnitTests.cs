using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class CleanupServiceUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"cleanup-unit-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public async Task CleanupAsync_ExecutesSixStepsInOrder_WithExactRetentionCutoffs()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var order = new List<(string Step, DateTimeOffset Cutoff)>();
        var store = Substitute.For<ICleanupStore>();

        store.DeleteExpiredRefreshTokensAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ci => { order.Add(("refresh_tokens", ci.ArgAt<DateTimeOffset>(0))); return 3; });
        store.DeleteProcessedOutboxAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ci => { order.Add(("notification_outbox", ci.ArgAt<DateTimeOffset>(0))); return 5; });
        store.DeleteTerminalScheduledNotificationsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ci => { order.Add(("scheduled_notifications", ci.ArgAt<DateTimeOffset>(0))); return 7; });
        store.DeleteOldSourceObservationsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ci => { order.Add(("episode_source_observations", ci.ArgAt<DateTimeOffset>(0))); return 11; });
        store.DeleteInactiveDevicesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ci => { order.Add(("notification_devices", ci.ArgAt<DateTimeOffset>(0))); return 2; });
        store.DeleteOldNotificationHistoryAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ci => { order.Add(("notification_history", ci.ArgAt<DateTimeOffset>(0))); return 13; });

        var svc = new CleanupService(store, clock, NullLogger<CleanupService>.Instance);
        var result = await svc.CleanupAsync(CancellationToken.None);

        order.Should().Equal(
            ("refresh_tokens", now.AddDays(-7)),
            ("notification_outbox", now.AddDays(-30)),
            ("scheduled_notifications", now.AddDays(-90)),
            ("episode_source_observations", now.AddDays(-365)),
            ("notification_devices", now.AddDays(-30)),
            ("notification_history", now.AddDays(-180)));

        result.RefreshTokensDeleted.Should().Be(3);
        result.OutboxMessagesDeleted.Should().Be(5);
        result.ScheduledNotificationsDeleted.Should().Be(7);
        result.SourceObservationsDeleted.Should().Be(11);
        result.InactiveDevicesDeleted.Should().Be(2);
        result.NotificationHistoryDeleted.Should().Be(13);
        result.TotalDeleted.Should().Be(41);
        result.FailedSteps.Should().BeEmpty();
    }

    [Fact]
    public async Task CleanupAsync_IsolatesStepFailuresAndTransientTimeouts_AndContinuesRemainingSteps()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var store = Substitute.For<ICleanupStore>();

        store.DeleteExpiredRefreshTokensAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(4);
        store.DeleteProcessedOutboxAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("Simulated outbox error"));
        store.DeleteTerminalScheduledNotificationsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(6);
        store.DeleteOldSourceObservationsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new OperationCanceledException("Simulated DB command timeout"));
        store.DeleteInactiveDevicesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(1);
        store.DeleteOldNotificationHistoryAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(9);

        var svc = new CleanupService(store, clock, NullLogger<CleanupService>.Instance);
        var result = await svc.CleanupAsync(CancellationToken.None);

        result.RefreshTokensDeleted.Should().Be(4);
        result.OutboxMessagesDeleted.Should().Be(0);
        result.ScheduledNotificationsDeleted.Should().Be(6);
        result.SourceObservationsDeleted.Should().Be(0);
        result.InactiveDevicesDeleted.Should().Be(1);
        result.NotificationHistoryDeleted.Should().Be(9);
        result.TotalDeleted.Should().Be(20);
        result.FailedSteps.Should().Equal("notification_outbox", "episode_source_observations");
    }

    [Fact]
    public async Task CleanupAsync_PropagatesCallerShutdownCancellationImmediately()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        using var cts = new CancellationTokenSource();
        var store = Substitute.For<ICleanupStore>();

        store.DeleteExpiredRefreshTokensAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(1);
        store.DeleteProcessedOutboxAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(2);
        store.DeleteTerminalScheduledNotificationsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var svc = new CleanupService(store, clock, NullLogger<CleanupService>.Instance);

        await FluentActions.Awaiting(() => svc.CleanupAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        await store.DidNotReceive().DeleteOldSourceObservationsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().DeleteInactiveDevicesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().DeleteOldNotificationHistoryAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CleanupStore_InMemoryFallback_PreservesBoundaryAndActiveRows()
    {
        await using var db = CreateInMemoryDb();
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var userId = Guid.NewGuid();

        db.RefreshTokens.AddRange(
            new RefreshToken { UserId = userId, TokenHash = "rt-old-exp", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-20), ExpiresAt = now.AddDays(-7).AddSeconds(-1) },
            new RefreshToken { UserId = userId, TokenHash = "rt-old-rev", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-20), ExpiresAt = now.AddDays(7), RevokedAt = now.AddDays(-7).AddSeconds(-1) },
            new RefreshToken { UserId = userId, TokenHash = "rt-fresh-rev", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-2), ExpiresAt = now.AddDays(7), RevokedAt = now.AddDays(-7).AddSeconds(1) },
            new RefreshToken { UserId = userId, TokenHash = "rt-active", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-1), ExpiresAt = now.AddDays(7) });

        db.NotificationOutbox.AddRange(
            new NotificationOutboxMessage { UserId = userId, IdempotencyKey = "ob-old-proc", Status = OutboxStatus.Processed, CreatedAt = now.AddDays(-30).AddSeconds(-1), NextAttemptAt = now },
            new NotificationOutboxMessage { UserId = userId, IdempotencyKey = "ob-old-fail", Status = OutboxStatus.Failed, CreatedAt = now.AddDays(-30).AddSeconds(-1), NextAttemptAt = now },
            new NotificationOutboxMessage { UserId = userId, IdempotencyKey = "ob-old-pend", Status = OutboxStatus.Pending, CreatedAt = now.AddDays(-31), NextAttemptAt = now },
            new NotificationOutboxMessage { UserId = userId, IdempotencyKey = "ob-fresh-proc", Status = OutboxStatus.Processed, CreatedAt = now.AddDays(-30).AddSeconds(1), NextAttemptAt = now });

        db.ScheduledNotifications.AddRange(
            new ScheduledNotification { UserId = userId, EpisodeReleaseId = Guid.NewGuid(), IdempotencyKey = "sn-old-sent", Status = ScheduledNotificationStatus.Sent, UpdatedAt = now.AddDays(-90).AddSeconds(-1), CreatedAt = now.AddDays(-91), DueAtUtc = now, ReleaseScheduledAtUtc = now },
            new ScheduledNotification { UserId = userId, EpisodeReleaseId = Guid.NewGuid(), IdempotencyKey = "sn-old-pend", Status = ScheduledNotificationStatus.Pending, UpdatedAt = now.AddDays(-91), CreatedAt = now.AddDays(-92), DueAtUtc = now, ReleaseScheduledAtUtc = now },
            new ScheduledNotification { UserId = userId, EpisodeReleaseId = Guid.NewGuid(), IdempotencyKey = "sn-old-enq", Status = ScheduledNotificationStatus.Enqueued, UpdatedAt = now.AddDays(-91), CreatedAt = now.AddDays(-92), DueAtUtc = now, ReleaseScheduledAtUtc = now },
            new ScheduledNotification { UserId = userId, EpisodeReleaseId = Guid.NewGuid(), IdempotencyKey = "sn-fresh-canc", Status = ScheduledNotificationStatus.Cancelled, UpdatedAt = now.AddDays(-90).AddSeconds(1), CreatedAt = now.AddDays(-91), DueAtUtc = now, ReleaseScheduledAtUtc = now });

        db.EpisodeSourceObservations.AddRange(
            new EpisodeSourceObservation { EpisodeId = Guid.NewGuid(), Provider = ProviderKind.Tvmaze, ObservedAt = now.AddDays(-365).AddSeconds(-1) },
            new EpisodeSourceObservation { EpisodeId = Guid.NewGuid(), Provider = ProviderKind.Tvmaze, ObservedAt = now.AddDays(-365).AddSeconds(1) });

        db.NotificationDevices.AddRange(
            new NotificationDevice { UserId = userId, PushEndpoint = "https://push.test/old-used", IsActive = false, CreatedAt = now.AddDays(-60), LastUsedAt = now.AddDays(-30).AddSeconds(-1) },
            new NotificationDevice { UserId = userId, PushEndpoint = "https://push.test/old-never", IsActive = false, CreatedAt = now.AddDays(-30).AddSeconds(-1), LastUsedAt = null },
            new NotificationDevice { UserId = userId, PushEndpoint = "https://push.test/active-old", IsActive = true, CreatedAt = now.AddDays(-90), LastUsedAt = now.AddDays(-60) },
            new NotificationDevice { UserId = userId, PushEndpoint = "https://push.test/inact-fresh", IsActive = false, CreatedAt = now.AddDays(-60), LastUsedAt = now.AddDays(-30).AddSeconds(1) });

        db.NotificationHistory.AddRange(
            new NotificationHistoryEntry { UserId = userId, OutboxId = Guid.NewGuid(), Title = "old", Body = "old", SentAt = now.AddDays(-180).AddSeconds(-1), Channel = NotificationChannel.InApp, DeliveryStatus = DeliveryStatus.Delivered },
            new NotificationHistoryEntry { UserId = userId, OutboxId = Guid.NewGuid(), Title = "new", Body = "new", SentAt = now.AddDays(-180).AddSeconds(1), Channel = NotificationChannel.InApp, DeliveryStatus = DeliveryStatus.Delivered });

        await db.SaveChangesAsync();

        var svc = new CleanupService(new CleanupStore(db), clock, NullLogger<CleanupService>.Instance);
        var result = await svc.CleanupAsync(CancellationToken.None);

        result.RefreshTokensDeleted.Should().Be(2);
        result.OutboxMessagesDeleted.Should().Be(2);
        result.ScheduledNotificationsDeleted.Should().Be(1);
        result.SourceObservationsDeleted.Should().Be(1);
        result.InactiveDevicesDeleted.Should().Be(2);
        result.NotificationHistoryDeleted.Should().Be(1);
        result.FailedSteps.Should().BeEmpty();

        (await db.RefreshTokens.Select(x => x.TokenHash).ToListAsync()).Should().BeEquivalentTo(["rt-fresh-rev", "rt-active"]);
        (await db.NotificationOutbox.Select(x => x.IdempotencyKey).ToListAsync()).Should().BeEquivalentTo(["ob-old-pend", "ob-fresh-proc"]);
        (await db.ScheduledNotifications.Select(x => x.IdempotencyKey).ToListAsync()).Should().BeEquivalentTo(["sn-old-pend", "sn-old-enq", "sn-fresh-canc"]);
        (await db.EpisodeSourceObservations.CountAsync()).Should().Be(1);
        (await db.NotificationDevices.Select(x => x.PushEndpoint).ToListAsync()).Should().BeEquivalentTo(["https://push.test/active-old", "https://push.test/inact-fresh"]);
        (await db.NotificationHistory.Select(x => x.Title).ToListAsync()).Should().Equal("new");
    }

    [Fact]
    public async Task ShowCatalogService_SearchAsync_MapsOnlyMatchingProviderAndExternalIdPair()
    {
        await using var db = CreateInMemoryDb();
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();

        var tvMazeShow = new Show { Title = "Shared ID Show (TVMaze)", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        tvMazeShow.AddExternalId(ProviderKind.Tvmaze, "999");
        db.Shows.Add(tvMazeShow);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = tvMazeShow.Id, AddedAt = now });
        await db.SaveChangesAsync();

        var tvMaze = Substitute.For<ITvMazeProvider>();
        tvMaze.Kind.Returns(ProviderKind.Tvmaze);
        tvMaze.IsConfigured.Returns(false);

        var tmdb = Substitute.For<ITmdbProvider>();
        tmdb.Kind.Returns(ProviderKind.Tmdb);
        tmdb.IsConfigured.Returns(true);
        tmdb.SearchAsync("collision", Arg.Any<CancellationToken>())
            .Returns([new ProviderShowSummary(
                ProviderKind.Tmdb, "999", "TMDb Collision Show", null, null, null, null,
                ShowType.Tv, "returning", null, [], "US", 50, new Dictionary<ProviderKind, string>())]);

        var aniList = Substitute.For<IAniListProvider>();
        aniList.Kind.Returns(ProviderKind.Anilist);
        aniList.IsConfigured.Returns(false);

        var currentUser = new StubCurrentUser(userId);
        var svc = new ShowCatalogService(db, currentUser, new ProviderRegistry(tvMaze, tmdb, aniList), NullLogger<ShowCatalogService>.Instance);

        var response = await svc.SearchAsync("collision", "tv", CancellationToken.None);

        response.Items.Should().ContainSingle();
        response.Items[0].Id.Should().BeNull("tmdb:999 must not match tvmaze:999");
        response.Items[0].IsFollowed.Should().BeFalse();
    }

    [Fact]
    public async Task CalendarService_GetTodayAndGetAsync_PreserveRegionalAndFollowedOriginalSemantics()
    {
        await using var db = CreateInMemoryDb();
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var userId = Guid.NewGuid();

        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", TimeZone = "UTC", UpdatedAt = now });

        var followedJpShow = new Show { Title = "Followed JP Only", ShowType = ShowType.Anime, CreatedAt = now, UpdatedAt = now };
        var followedSeason = new Season { ShowId = followedJpShow.Id, SeasonNumber = 1 };
        var followedEp = new Episode { ShowId = followedJpShow.Id, SeasonId = followedSeason.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var followedRel = EpisodeRelease.Create(followedEp.Id, "JP", now.AddHours(2), true, ProviderKind.Anilist, Confidence.High, now);
        followedEp.Releases.Add(followedRel);
        followedJpShow.Seasons.Add(followedSeason);
        followedJpShow.Episodes.Add(followedEp);

        var unfollowedJpShow = new Show { Title = "Unfollowed JP Only", ShowType = ShowType.Anime, CreatedAt = now, UpdatedAt = now };
        var uJpSeason = new Season { ShowId = unfollowedJpShow.Id, SeasonNumber = 1 };
        var uJpEp = new Episode { ShowId = unfollowedJpShow.Id, SeasonId = uJpSeason.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var uJpRel = EpisodeRelease.Create(uJpEp.Id, "JP", now.AddHours(3), true, ProviderKind.Anilist, Confidence.High, now);
        uJpEp.Releases.Add(uJpRel);
        unfollowedJpShow.Seasons.Add(uJpSeason);
        unfollowedJpShow.Episodes.Add(uJpEp);

        var unfollowedUsShow = new Show { Title = "Unfollowed US Regional", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        var uUsSeason = new Season { ShowId = unfollowedUsShow.Id, SeasonNumber = 1 };
        var uUsEp = new Episode { ShowId = unfollowedUsShow.Id, SeasonId = uUsSeason.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var uUsRel = EpisodeRelease.Create(uUsEp.Id, "US", now.AddHours(4), true, ProviderKind.Tvmaze, Confidence.High, now);
        uUsEp.Releases.Add(uUsRel);
        unfollowedUsShow.Seasons.Add(uUsSeason);
        unfollowedUsShow.Episodes.Add(uUsEp);

        db.Shows.AddRange(followedJpShow, unfollowedJpShow, unfollowedUsShow);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = followedJpShow.Id, AddedAt = now });
        await db.SaveChangesAsync();

        var calendar = new CalendarService(db, new StubCurrentUser(userId), new UserContextLoader(db), new ReleaseQueries(db), clock);

        var todayItems = await calendar.GetTodayAsync(CancellationToken.None);
        todayItems.Select(i => i.ShowTitle).Should().BeEquivalentTo(["Followed JP Only", "Unfollowed US Regional"]);

        var todayDate = DateOnly.FromDateTime(now.UtcDateTime);
        var regionalAll = await calendar.GetAsync(
            new CalendarQuery("US", todayDate, todayDate, "UTC", null, null, null, FollowedOnly: false, IncludeOriginal: false),
            CancellationToken.None);
        regionalAll.Items.Select(i => i.ShowTitle).Should().Equal("Unfollowed US Regional");

        var followedWithOriginal = await calendar.GetAsync(
            new CalendarQuery("US", todayDate, todayDate, "UTC", null, null, null, FollowedOnly: true, IncludeOriginal: true),
            CancellationToken.None);
        followedWithOriginal.Items.Select(i => i.ShowTitle).Should().Equal("Followed JP Only");
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }
}
