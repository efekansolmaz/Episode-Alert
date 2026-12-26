using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class WorkerBatchIsolationUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"worker-isolation-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public async Task OutboxDispatcher_WithoutScopeFactory_ClearsChangeTrackerAfterItemFailure()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();
        var msg1 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
        var msg2 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
        db.NotificationOutbox.AddRange(msg1, msg2);
        await db.SaveChangesAsync();
        db.ClearChangeTracker();

        // Fail inside SaveChangesAsync when saving msg1's history row so DispatchOneAsync throws with a dirty ChangeTracker;
        // fallback ClearChangeTracker() in DispatchAsync must prevent msg1's tracked entities from poisoning msg2.
        var wrappedDb = new FailFirstOutboxSaveContext(db, msg1.Id);
        var dispatcher = new OutboxDispatcher(
            wrappedDb,
            new FixedOutboxStore([msg1.Id, msg2.Id]),
            [new EpisodeAlert.Infrastructure.Notifications.InAppNotificationChannel()],
            clock,
            NullLogger<OutboxDispatcher>.Instance);

        var processed = await dispatcher.DispatchAsync(10, CancellationToken.None);
        processed.Should().Be(1);
        db.ChangeTracker.Entries().Should().OnlyContain(e => e.State == EntityState.Unchanged);
        (await db.NotificationHistory.CountAsync(h => h.OutboxId == msg1.Id)).Should().Be(0);
        (await db.NotificationHistory.CountAsync(h => h.OutboxId == msg2.Id)).Should().Be(1);
        (await db.NotificationOutbox.AsNoTracking().FirstAsync(x => x.Id == msg2.Id)).Status.Should().Be(OutboxStatus.Processed);
    }

    [Fact]
    public async Task ReminderScheduler_ReconcileUserAsync_DoesNotClearCallerTrackedEntities()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();
        var show = new Show { Title = "Caller Tracked", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
        db.Shows.Add(show);
        await db.SaveChangesAsync();

        // Simulate caller having an unrelated Added entity tracked in the same DbContext before ReconcileUserAsync.
        var unrelated = new StreamingPlatform { Name = "CallerPlatform", NormalizedName = "callerplatform" };
        db.StreamingPlatforms.Add(unrelated);

        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        await scheduler.ReconcileUserAsync(userId, CancellationToken.None);

        db.Entry(unrelated).State.Should().Be(EntityState.Added);
    }

    [Fact]
    public async Task ReminderScheduler_ReconcileAllAsync_WithoutScopeFactory_ClearsChangeTrackerWhenUser1Fails()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var user1 = Guid.NewGuid();
        var user2 = Guid.NewGuid();

        var show = new Show { Title = "Unit Rem Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var rel = EpisodeRelease.Create(ep.Id, "US", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now);
        ep.Releases.Add(rel);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        db.UserPreferences.AddRange(new UserPreferences { UserId = user1 }, new UserPreferences { UserId = user2 });
        db.UserRegions.AddRange(new UserRegion { UserId = user1, CountryCode = "US", IsPrimary = true }, new UserRegion { UserId = user2, CountryCode = "US", IsPrimary = true });
        db.UserShows.AddRange(
            new UserShow { UserId = user1, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
            new UserShow { UserId = user2, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        db.ReminderRules.AddRange(
            new ReminderRule { UserId = user1, OffsetMinutes = 60, NotificationChannel = NotificationChannel.InApp, IsEnabled = true, CreatedAt = now, UpdatedAt = now },
            new ReminderRule { UserId = user2, OffsetMinutes = 60, NotificationChannel = NotificationChannel.InApp, IsEnabled = true, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        db.ClearChangeTracker();

        // Fail save for user1; verify user2's reminder still commits cleanly without poisoning ChangeTracker.
        var interceptorDb = new FailFirstUserSaveContext(db, user1);
        var scheduler = new ReminderScheduler(interceptorDb, new UserContextLoader(interceptorDb), clock, NullLogger<ReminderScheduler>.Instance);

        var total = await scheduler.ReconcileAllAsync(CancellationToken.None);
        total.Should().Be(1);
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == user1)).Should().Be(0);
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == user2)).Should().Be(1);
    }

    [Fact]
    public async Task FollowedShowsSyncService_WithoutScopeFactory_ClearsChangeTrackerOnFailureAndReturnsSuccessCount()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();
        var show1 = new Show { Title = "S1", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, LastSyncedAt = now.AddDays(-2), CreatedAt = now, UpdatedAt = now };
        show1.ExternalIds.Add(new ShowExternalId { ShowId = show1.Id, Provider = ProviderKind.Tvmaze, ExternalId = "fail-1" });
        var show2 = new Show { Title = "S2", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, LastSyncedAt = now.AddDays(-1), CreatedAt = now, UpdatedAt = now };
        show2.ExternalIds.Add(new ShowExternalId { ShowId = show2.Id, Provider = ProviderKind.Tvmaze, ExternalId = "ok-2" });
        db.Shows.AddRange(show1, show2);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show1.Id, AddedAt = now });
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show2.Id, AddedAt = now });
        await db.SaveChangesAsync();
        db.ClearChangeTracker();

        var tv = new StubTvProvider();
        var tmdb = new DisabledTmdbProvider();
        var ani = new DisabledAniListProvider();
        var registry = new ProviderRegistry(tv, tmdb, ani);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var showSync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        var followedSync = new FollowedShowsSyncService(db, showSync, clock, NullLogger<FollowedShowsSyncService>.Instance);

        var succeeded = await followedSync.SyncStaleAsync(TimeSpan.FromHours(12), 10, CancellationToken.None);
        succeeded.Should().Be(1);
        (await db.Shows.AsNoTracking().FirstAsync(s => s.Id == show2.Id)).LastSyncedAt.Should().Be(now);
    }

    private sealed class FixedOutboxStore(IReadOnlyList<Guid> ids) : IOutboxStore
    {
        public Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct) => Task.FromResult(ids);
    }

    private sealed class FailFirstOutboxSaveContext(AppDbContext inner, Guid failOutboxId) : EpisodeAlert.Application.Abstractions.IAppDbContext
    {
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
        public Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database => inner.Database;
        public IQueryable<EpisodeAlert.Application.Abstractions.UserInfo> UserInfos => inner.UserInfos;

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (inner.ChangeTracker.Entries<NotificationHistoryEntry>().Any(e => e.Entity.OutboxId == failOutboxId))
            {
                throw new DbUpdateException("Simulated SaveChanges failure for outbox item 1");
            }
            return inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) => inner.FilterUserShowsByTitle(query, searchTerm);
    }

    private sealed class FailFirstUserSaveContext(AppDbContext inner, Guid failUserId) : EpisodeAlert.Application.Abstractions.IAppDbContext
    {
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
        public Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database => inner.Database;
        public IQueryable<EpisodeAlert.Application.Abstractions.UserInfo> UserInfos => inner.UserInfos;

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (inner.ChangeTracker.Entries<ScheduledNotification>().Any(e => e.Entity.UserId == failUserId))
            {
                throw new DbUpdateException("Simulated failure for user 1");
            }
            return inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) => inner.FilterUserShowsByTitle(query, searchTerm);
    }

    private sealed class StubTvProvider : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
        {
            if (externalId == "fail-1")
            {
                throw new InvalidOperationException("Unexpected provider deserialization crash");
            }
            var summary = new ProviderShowSummary(ProviderKind.Tvmaze, externalId, "Show 2", null, null, null, null, ShowType.Tv, "running", null, [], "US", 1, new Dictionary<ProviderKind, string>());
            return Task.FromResult<ProviderShowDetails?>(new ProviderShowDetails(summary, null, "en", null, [], []));
        }
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class DisabledTmdbProvider : ITmdbProvider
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

    private sealed class DisabledAniListProvider : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
