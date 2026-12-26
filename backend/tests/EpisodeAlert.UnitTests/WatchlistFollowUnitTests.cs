using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class WatchlistFollowUnitTests
{
    [Fact]
    public async Task FollowAsync_OnUniqueConstraintViolation_DetachesFailedEntity_ReconcilesReminders_AndReturnsExistingDto()
    {
        var dbName = $"follow-unique-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var concurrentAddedAt = now.AddSeconds(-2);

        Guid showId;
        await using (var seedDb = CreateDb(dbName))
        {
            SeedUserContext(seedDb, userId, now);
            var show = SeedShowWithUpcomingRelease(seedDb, "Concurrent Show", now);
            showId = show.Id;
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        UserShow? trackedAddedUserShow = null;
        var simulatingDb = new FollowSimulatingDbContext(
            innerDb,
            isUniqueViolation: true,
            onFirstSaveFailure: async () =>
            {
                trackedAddedUserShow = innerDb.ChangeTracker.Entries<UserShow>()
                    .Single(e => e.State == EntityState.Added)
                    .Entity;

                await using var concurrentDb = CreateDb(dbName);
                concurrentDb.UserShows.Add(new UserShow
                {
                    UserId = userId,
                    ShowId = showId,
                    AddedAt = concurrentAddedAt,
                    TrackingStatus = TrackingStatus.Watching,
                });
                await concurrentDb.SaveChangesAsync();
            });

        var clock = new FakeTimeProvider(now);
        var tvMaze = new TrackingTvMazeProvider();
        var service = CreateWatchlistService(simulatingDb, userId, clock, tvMaze);

        var dto = await service.FollowAsync(showId, CancellationToken.None);

        dto.Show.Id.Should().Be(showId);
        dto.AddedAt.Should().Be(concurrentAddedAt);
        trackedAddedUserShow.Should().NotBeNull();
        innerDb.Entry(trackedAddedUserShow!).State.Should().Be(EntityState.Detached);
        simulatingDb.DetachedEntities.Should().Contain(trackedAddedUserShow!);

        // ReconcileUserAsync must have succeeded on the same DbContext and persisted the scheduled reminder.
        simulatingDb.SaveChangesCalls.Should().BeGreaterThan(1);
        await using var verifyDb = CreateDb(dbName);
        var userShows = await verifyDb.UserShows.Where(us => us.UserId == userId && us.ShowId == showId).ToListAsync();
        userShows.Should().HaveCount(1);

        var scheduled = await verifyDb.ScheduledNotifications
            .Where(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)
            .ToListAsync();
        scheduled.Should().ContainSingle();
    }

    [Fact]
    public async Task FollowAsync_OnNonUniqueDbUpdateException_PropagatesException_AndSkipsSyncAndReminders()
    {
        var dbName = $"follow-nonunique-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        Guid showId;
        await using (var seedDb = CreateDb(dbName))
        {
            SeedUserContext(seedDb, userId, now);
            var show = new Show
            {
                Title = "Unsynced Provider Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                LastSyncedAt = null,
                CreatedAt = now,
                UpdatedAt = now,
            };
            show.AddExternalId(ProviderKind.Tvmaze, "55123");
            seedDb.Shows.Add(show);
            showId = show.Id;
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        var simulatingDb = new FollowSimulatingDbContext(
            innerDb,
            isUniqueViolation: false,
            onFirstSaveFailure: () => Task.CompletedTask);

        var clock = new FakeTimeProvider(now);
        var tvMaze = new TrackingTvMazeProvider { Configured = true };
        var service = CreateWatchlistService(simulatingDb, userId, clock, tvMaze);

        await FluentActions.Invoking(() => service.FollowAsync(showId, CancellationToken.None))
            .Should()
            .ThrowAsync<DbUpdateException>()
            .WithMessage("*non-unique*");

        tvMaze.GetShowDetailsCalls.Should().Be(0, "SyncShowAsync must not run after a non-unique SaveChanges failure");
        simulatingDb.SaveChangesCalls.Should().Be(1, "ReconcileUserAsync must not run after a non-unique SaveChanges failure");
        simulatingDb.DetachedEntities.Should().BeEmpty();
    }

    private static AppDbContext CreateDb(string dbName) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

    private static WatchlistService CreateWatchlistService(
        IAppDbContext db,
        Guid userId,
        FakeTimeProvider clock,
        TrackingTvMazeProvider tvMaze)
    {
        var contexts = new UserContextLoader(db);
        var releases = new ReleaseQueries(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var registry = new ProviderRegistry(tvMaze, new StubTmdbProvider(), new StubAniListProvider());
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        return new WatchlistService(
            db,
            new TestCurrentUser(userId),
            contexts,
            releases,
            sync,
            reminders,
            clock,
            NullLogger<WatchlistService>.Instance);
    }

    private static void SeedUserContext(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = "UTC",
            DefaultCountryCode = "US",
            UpdatedAt = now,
        });
        db.UserRegions.Add(new UserRegion
        {
            UserId = userId,
            CountryCode = "US",
            IsPrimary = true,
        });
        db.NotificationPreferences.Add(new NotificationPreferences
        {
            UserId = userId,
            Enabled = true,
            PreferredChannels = [NotificationChannel.InApp],
        });
        db.ReminderRules.Add(new ReminderRule
        {
            UserId = userId,
            OffsetMinutes = 60,
            IsEnabled = true,
            NotificationChannel = NotificationChannel.InApp,
            CreatedAt = now,
            UpdatedAt = now,
        });
    }

    private static Show SeedShowWithUpcomingRelease(AppDbContext db, string title, DateTimeOffset now)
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
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
        var release = EpisodeRelease.Create(ep.Id, "US", now.AddDays(2), isTimeKnown: true, ProviderKind.Tvmaze, Confidence.High, now);
        ep.Releases.Add(release);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        return show;
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class FollowSimulatingDbContext(
        AppDbContext inner,
        bool isUniqueViolation,
        Func<Task> onFirstSaveFailure) : IAppDbContext
    {
        private bool _failedOnce;
        public int SaveChangesCalls { get; private set; }
        public List<object> DetachedEntities { get; } = [];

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
            SaveChangesCalls++;
            if (!_failedOnce)
            {
                _failedOnce = true;
                await onFirstSaveFailure();
                throw new DbUpdateException(isUniqueViolation
                    ? "Simulated unique constraint violation."
                    : "Simulated non-unique database error.");
            }

            // Guard against ChangeTracker poisoning: a failed Added UserShow must not remain tracked.
            if (inner.ChangeTracker.Entries<UserShow>().Any(e => e.State == EntityState.Added))
            {
                throw new DbUpdateException("Poisoned ChangeTracker still contains an Added UserShow.");
            }

            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity)
        {
            DetachedEntities.Add(entity);
            inner.Detach(entity);
        }

        public void ClearChangeTracker() => inner.ClearChangeTracker();

        public bool IsUniqueConstraintViolation(DbUpdateException exception) =>
            (isUniqueViolation && exception.Message.Contains("Simulated unique constraint violation", StringComparison.Ordinal)) ||
            inner.IsUniqueConstraintViolation(exception);

        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }

    private sealed class TrackingTvMazeProvider : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool Configured { get; set; }
        public bool IsConfigured => Configured;
        public int GetShowDetailsCalls { get; private set; }

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);

        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
        {
            GetShowDetailsCalls++;
            return Task.FromResult<ProviderShowDetails?>(null);
        }

        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);

        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);

        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }

    private sealed class StubTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);

        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult<ProviderShowDetails?>(null);

        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);

        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderGenre>>([]);

        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);

        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
            string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class StubAniListProvider : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);

        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult<ProviderShowDetails?>(null);

        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
