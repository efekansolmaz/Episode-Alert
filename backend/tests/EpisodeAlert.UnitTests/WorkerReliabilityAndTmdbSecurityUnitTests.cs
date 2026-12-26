using System.Collections.Concurrent;
using System.Net;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class WorkerReliabilityAndTmdbSecurityUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"td020-worker-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public async Task FollowedShowsSyncService_IsolatesNonShutdownTimeout_AndPropagatesShutdownCancellation()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var s1 = new Show { Title = "Timeout Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        s1.AddExternalId(ProviderKind.Tvmaze, "t-1");
        var s2 = new Show { Title = "Healthy Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        s2.AddExternalId(ProviderKind.Tvmaze, "h-2");
        db.Shows.AddRange(s1, s2);
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = s1.Id, AddedAt = now },
            new UserShow { UserId = userId, ShowId = s2.Id, AddedAt = now });
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        var cancelOnCall = false;
        var tvMaze = Substitute.For<ITvMazeProvider>();
        tvMaze.Kind.Returns(ProviderKind.Tvmaze);
        tvMaze.IsConfigured.Returns(true);
        tvMaze.GetShowDetailsAsync("t-1", Arg.Any<CancellationToken>())
            .Returns<ProviderShowDetails?>(_ =>
            {
                if (cancelOnCall)
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
                throw new TaskCanceledException("Simulated transient HTTP timeout");
            });
        tvMaze.GetShowDetailsAsync("h-2", Arg.Any<CancellationToken>())
            .Returns(new ProviderShowDetails(
                new ProviderShowSummary(ProviderKind.Tvmaze, "h-2", "Healthy Show", null, null, null, null, ShowType.Tv, "running", null, [], "US", 10, new Dictionary<ProviderKind, string>()),
                null, "en", null, [], []));

        var registry = new ProviderRegistry(tvMaze, Substitute.For<ITmdbProvider>(), Substitute.For<IAniListProvider>());
        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var showSync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        var followedSync = new FollowedShowsSyncService(db, showSync, clock, NullLogger<FollowedShowsSyncService>.Instance);

        var synced = await followedSync.SyncStaleAsync(TimeSpan.FromHours(1), 10, CancellationToken.None);
        synced.Should().Be(1);
        (await db.Shows.AsNoTracking().FirstAsync(x => x.Id == s2.Id)).LastSyncedAt.Should().NotBeNull();

        // Reset show 1 sync eligibility and cancel inside the loop -> must propagate immediately without syncing s2 again.
        cancelOnCall = true;
        await FluentActions.Awaiting(() => followedSync.SyncStaleAsync(TimeSpan.FromHours(1), 10, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await tvMaze.Received(1).GetShowDetailsAsync("h-2", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScheduleSyncService_IsolatesNonShutdownTimeouts_AndPropagatesShutdownCancellation()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var date = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

        var tvMaze = Substitute.For<ITvMazeProvider>();
        tvMaze.Kind.Returns(ProviderKind.Tvmaze);
        tvMaze.IsConfigured.Returns(true);
        tvMaze.GetWebScheduleAsync(date, null, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<ProviderScheduleEntry>>(_ => throw new TaskCanceledException("Simulated web schedule timeout"));
        tvMaze.GetScheduleAsync("US", date, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<ProviderScheduleEntry>>(_ => throw new TaskCanceledException("Simulated US timeout"));
        tvMaze.GetScheduleAsync("GB", date, Arg.Any<CancellationToken>())
            .Returns([
                new ProviderScheduleEntry(
                    new ProviderShowSummary(ProviderKind.Tvmaze, "gb-1", "GB Entry", null, null, null, null, ShowType.Tv, "running", null, [], "GB", 20, new Dictionary<ProviderKind, string>()),
                    new ProviderEpisode(1, 1, "Ep 1", null, 30, date, new ProviderReleaseInfo("GB", clock.GetUtcNow().AddHours(2), true, Confidence.High, "BBC", null), "tvmaze:ep:gb1", false, "Running"))
            ]);

        var registry = new ProviderRegistry(tvMaze, Substitute.For<ITmdbProvider>(), Substitute.For<IAniListProvider>());
        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var showSync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        var schedSvc = new ScheduleSyncService(db, registry, showSync, clock, NullLogger<ScheduleSyncService>.Instance);

        var total = await schedSvc.SyncAsync(1, ["US", "GB"], CancellationToken.None);
        total.Should().Be(1);

        using var cts = new CancellationTokenSource();
        tvMaze.GetWebScheduleAsync(date, null, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<ProviderScheduleEntry>>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        await FluentActions.Awaiting(() => schedSvc.SyncAsync(1, ["US", "GB"], cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReleaseVerificationService_PrefetchIsolatesUnexpectedErrorsAndTimeouts_AndPropagatesShutdownCancellation()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        Show SeedFollowedDueShow(string extId, string title)
        {
            var s = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            s.AddExternalId(ProviderKind.Tvmaze, extId);
            var season = new Season { ShowId = s.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = s.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = 30 };
            ep.Releases.Add(EpisodeRelease.Create(ep.Id, "US", now.AddHours(-3), true, ProviderKind.Tvmaze, Confidence.High, now.AddHours(-4)));
            s.Seasons.Add(season);
            s.Episodes.Add(ep);
            db.Shows.Add(s);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = s.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            return s;
        }

        _ = SeedFollowedDueShow("err-1", "Error Prefetch Show");
        _ = SeedFollowedDueShow("to-2", "Timeout Prefetch Show");
        var okShow = SeedFollowedDueShow("ok-3", "Healthy Prefetch Show");
        await db.SaveChangesAsync();

        var tvMaze = Substitute.For<ITvMazeProvider>();
        tvMaze.Kind.Returns(ProviderKind.Tvmaze);
        tvMaze.IsConfigured.Returns(true);
        tvMaze.GetShowDetailsAsync("err-1", Arg.Any<CancellationToken>())
            .Returns<ProviderShowDetails?>(_ => throw new InvalidOperationException("Unexpected parser failure"));
        tvMaze.GetShowDetailsAsync("to-2", Arg.Any<CancellationToken>())
            .Returns<ProviderShowDetails?>(_ => throw new TaskCanceledException("Simulated HTTP timeout"));
        tvMaze.GetShowDetailsAsync("ok-3", Arg.Any<CancellationToken>())
            .Returns(new ProviderShowDetails(
                new ProviderShowSummary(ProviderKind.Tvmaze, "ok-3", "Healthy Prefetch Show", null, null, null, null, ShowType.Tv, "running", null, [], "US", 10, new Dictionary<ProviderKind, string>()),
                null, "en", null, [],
                [
                    new ProviderEpisode(
                        1, 1, "Ep 1", null, 30, DateOnly.FromDateTime(now.AddHours(-3).UtcDateTime),
                        new ProviderReleaseInfo("US", now.AddHours(-3), true, Confidence.High, "HBO", null),
                        "tvmaze:ep:ok3", true, "Ended"),
                ]));

        var registry = new ProviderRegistry(tvMaze, Substitute.For<ITmdbProvider>(), Substitute.For<IAniListProvider>());
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var verifier = new ReleaseVerificationService(db, registry, notifier, clock, NullLogger<ReleaseVerificationService>.Instance, reminders);

        var processed = await verifier.VerifyDueAsync(100, CancellationToken.None);
        processed.Should().Be(1);
        var okRel = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Episode!.ShowId == okShow.Id);
        okRel.Status.Should().Be(ReleaseStatus.AiredConfirmed);

        // Caller shutdown cancellation during prefetch must propagate immediately.
        using var cts = new CancellationTokenSource();
        tvMaze.GetShowDetailsAsync("err-1", Arg.Any<CancellationToken>())
            .Returns<ProviderShowDetails?>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        await FluentActions.Awaiting(() => verifier.VerifyDueAsync(100, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReminderAndDueFallback_IsolateNonShutdownTimeouts_AndPropagateShutdownCancellation()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var user1 = Guid.NewGuid();
        var user2 = Guid.NewGuid();

        var show = new Show { Title = "Due Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
        var ep = new Episode { ShowId = show.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(2), true, ProviderKind.Tvmaze, Confidence.High, now);
        ep.Releases.Add(rel);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        db.UserShows.AddRange(
            new UserShow { UserId = user1, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
            new UserShow { UserId = user2, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        var sn1 = new ScheduledNotification
        {
            UserId = user1,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"sn1-{Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var sn2 = new ScheduledNotification
        {
            UserId = user2,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"sn2-{Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ScheduledNotifications.AddRange(sn1, sn2);
        await db.SaveChangesAsync();
        db.ClearChangeTracker();

        // 1. DueNotificationProcessor batch fails -> fallback item 1 throws non-shutdown TaskCanceledException -> item 2 still enqueues.
        var wrappedDb = new FailSnContext(db, sn1.Id, () => new TaskCanceledException("Simulated Npgsql timeout"));
        var dueStore = Substitute.For<IScheduledNotificationStore>();
        dueStore.ClaimDueBatchAsync(10, Arg.Any<CancellationToken>()).Returns([sn1.Id, sn2.Id]);
        var dueProcessor = new DueNotificationProcessor(wrappedDb, dueStore, new UserContextLoader(wrappedDb), clock, NullLogger<DueNotificationProcessor>.Instance);

        var enqueued = await dueProcessor.ProcessAsync(10, CancellationToken.None);
        enqueued.Should().Be(1);
        (await db.NotificationOutbox.CountAsync(o => o.ScheduledNotificationId == sn2.Id)).Should().Be(1);

        // 2. Caller shutdown cancellation during fallback propagates immediately.
        using var cts = new CancellationTokenSource();
        var wrappedCancelDb = new FailSnContext(db, sn1.Id, () =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });
        dueStore.ClaimDueBatchAsync(10, Arg.Any<CancellationToken>()).Returns([sn1.Id]);
        var cancelDue = new DueNotificationProcessor(wrappedCancelDb, dueStore, new UserContextLoader(wrappedCancelDb), clock, NullLogger<DueNotificationProcessor>.Instance);
        await FluentActions.Awaiting(() => cancelDue.ProcessAsync(10, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        // 3. ReminderScheduler.ReconcileEpisodesAsync isolates non-shutdown timeouts across followers and propagates shutdown ct.
        var rules = new[]
        {
            new ReminderRule { UserId = user1, OffsetMinutes = 60, NotificationChannel = NotificationChannel.InApp, IsEnabled = true },
            new ReminderRule { UserId = user2, OffsetMinutes = 60, NotificationChannel = NotificationChannel.InApp, IsEnabled = true },
        };
        db.ReminderRules.AddRange(rules);
        await db.SaveChangesAsync();
        db.ClearChangeTracker();

        var failReconcileDb = new FailFirstUserReconcileContext(db, user1, () => new TaskCanceledException("Simulated follower timeout"));
        var sched = new ReminderScheduler(failReconcileDb, new UserContextLoader(failReconcileDb), clock, NullLogger<ReminderScheduler>.Instance);
        await sched.ReconcileEpisodesAsync([show.Id], CancellationToken.None);
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == user2)).Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ShowCatalogService_GetGenresAsync_FallsBackOnNonShutdownTimeout_AndPropagatesShutdownCancellation()
    {
        await using var db = CreateInMemoryDb();
        var tmdb = Substitute.For<ITmdbProvider>();
        tmdb.IsConfigured.Returns(true);
        tmdb.GetGenresAsync(Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<ProviderGenre>>(_ => throw new TaskCanceledException("Simulated timeout"));

        var svc = new ShowCatalogService(
            db,
            Substitute.For<ICurrentUser>(),
            new ProviderRegistry(Substitute.For<ITvMazeProvider>(), tmdb, Substitute.For<IAniListProvider>()),
            NullLogger<ShowCatalogService>.Instance);

        var fallback = await svc.GetGenresAsync(ShowType.Tv, CancellationToken.None);
        fallback.Should().Contain(g => g.Id == "Drama");

        using var cts = new CancellationTokenSource();
        tmdb.GetGenresAsync(Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<ProviderGenre>>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        await FluentActions.Awaiting(() => svc.GetGenresAsync(ShowType.Tv, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task TmdbProvider_V3ApiKeyFallback_UrlEncodesParams_AndRedactsKeyFromAllLogsAndExceptions()
    {
        const string secretKey = "secret-v3/key+123";
        const string language = "en US";
        var logs = new ConcurrentQueue<string>();
        Uri? capturedUri = null;
        var returnError = false;

        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:tmdb_sec_test",
                ["Providers:Mode"] = "Live",
                ["TMDB:ApiKey"] = secretKey,
                ["TMDB:Language"] = language,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(new CapturingLoggerProvider(logs)));
        services.AddInfrastructure(cfg, new StubHostEnvironment("Testing"));
        services.ConfigureAll<HttpClientFactoryOptions>(opt =>
            opt.HttpMessageHandlerBuilderActions.Add(builder =>
                builder.PrimaryHandler = new StubTmdbHttpHandler(req =>
                {
                    capturedUri = req.RequestUri;
                    if (returnError)
                        throw new HttpRequestException($"Request to {req.RequestUri} failed upstream");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"id":42,"name":"Test Show","genres":[]}""", System.Text.Encoding.UTF8, "application/json"),
                    };
                })));

        await using var sp = services.BuildServiceProvider();
        var tmdb = sp.GetRequiredService<ITmdbProvider>();

        var ok = await tmdb.GetShowDetailsAsync("42", CancellationToken.None);
        ok.Should().NotBeNull();
        capturedUri.Should().NotBeNull();
        capturedUri!.AbsoluteUri.Should().Contain("language=en%20US");
        capturedUri.AbsoluteUri.Should().Contain("api_key=secret-v3%2Fkey%2B123");

        returnError = true;
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => tmdb.GetShowDetailsAsync("99", CancellationToken.None));
        ex.Message.Should().NotContain(secretKey);
        ex.Message.Should().NotContain(Uri.EscapeDataString(secretKey));
        ex.ToString().Should().NotContain(secretKey);
        ex.ToString().Should().NotContain(Uri.EscapeDataString(secretKey));

        logs.Should().OnlyContain(entry =>
            !entry.Contains(secretKey, StringComparison.Ordinal) &&
            !entry.Contains(Uri.EscapeDataString(secretKey), StringComparison.Ordinal) &&
            !entry.Contains("secret-v3", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, logs);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Enqueue($"[{category}] {formatter(state, exception)} {exception}");
        }
    }

    private sealed class StubTmdbHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubHostEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "EpisodeAlert.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private abstract class DelegatingAppDbContext(AppDbContext inner) : IAppDbContext
    {
        protected AppDbContext Inner => inner;
        public DbSet<UserPreferences> UserPreferences => inner.UserPreferences;
        public DbSet<UserRegion> UserRegions => inner.UserRegions;
        public DbSet<Show> Shows => inner.Shows;
        public DbSet<ShowExternalId> ShowExternalIds => inner.ShowExternalIds;
        public DbSet<Season> Seasons => inner.Seasons;
        public DbSet<Episode> Episodes => inner.Episodes;
        public DbSet<EpisodeRelease> EpisodeReleases => inner.EpisodeReleases;
        public DbSet<EpisodeSourceObservation> EpisodeSourceObservations => inner.EpisodeSourceObservations;
        public DbSet<StreamingPlatform> StreamingPlatforms => inner.StreamingPlatforms;
        public DbSet<PlatformAvailability> PlatformAvailability => inner.PlatformAvailability;
        public DbSet<UserShow> UserShows => inner.UserShows;
        public DbSet<UserEpisodeProgress> UserEpisodeProgress => inner.UserEpisodeProgress;
        public DbSet<ReminderRule> ReminderRules => inner.ReminderRules;
        public DbSet<NotificationPreferences> NotificationPreferences => inner.NotificationPreferences;
        public DbSet<NotificationDevice> NotificationDevices => inner.NotificationDevices;
        public DbSet<ScheduledNotification> ScheduledNotifications => inner.ScheduledNotifications;
        public DbSet<NotificationOutboxMessage> NotificationOutbox => inner.NotificationOutbox;
        public DbSet<NotificationHistoryEntry> NotificationHistory => inner.NotificationHistory;
        public DbSet<RefreshToken> RefreshTokens => inner.RefreshTokens;
        public DbSet<UserCalendarFeed> UserCalendarFeeds => inner.UserCalendarFeeds;
        public Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public void Detach(object entity) => inner.Detach(entity);
        public bool IsUniqueConstraintViolation(DbUpdateException ex) => inner.IsUniqueConstraintViolation(ex);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
        public abstract Task<int> SaveChangesAsync(CancellationToken ct = default);
    }

    private sealed class FailSnContext(AppDbContext inner, Guid targetSnId, Func<Exception> exceptionFactory)
        : DelegatingAppDbContext(inner)
    {
        public override Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            var addedOutbox = Inner.ChangeTracker.Entries<NotificationOutboxMessage>()
                .Where(e => e.State == EntityState.Added)
                .ToList();
            if (addedOutbox.Count > 1)
            {
                throw new DbUpdateException("Simulated batch failure to enter individual fallback");
            }
            if (addedOutbox.Any(e => e.Entity.ScheduledNotificationId == targetSnId))
            {
                throw exceptionFactory();
            }
            return Inner.SaveChangesAsync(ct);
        }
    }

    private sealed class FailFirstUserReconcileContext(AppDbContext inner, Guid targetUserId, Func<Exception> exceptionFactory)
        : DelegatingAppDbContext(inner)
    {
        public override Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            if (Inner.ChangeTracker.Entries<ScheduledNotification>()
                .Any(e => e.State == EntityState.Added && e.Entity.UserId == targetUserId))
            {
                throw exceptionFactory();
            }
            return Inner.SaveChangesAsync(ct);
        }
    }
}
