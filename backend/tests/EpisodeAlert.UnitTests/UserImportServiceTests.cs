using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class UserImportServiceTests
{
    [Fact]
    public void Validator_RejectsUnsupportedSchemaVersion_OversizedCollections_AndInvalidStatus()
    {
        var validator = new UserImportRequestValidator();

        var badVersion = new UserImportRequest(2, [], []);
        validator.Validate(badVersion).IsValid.Should().BeFalse();

        var oversizedWatchlist = new UserImportRequest(
            1,
            Enumerable.Range(0, UserImportRequestValidator.MaxWatchlistItems + 1)
                .Select(_ => new ImportShowItemDto(Guid.NewGuid(), "Show", TrackingStatus.Watching, false, false, null, null))
                .ToList(),
            []);
        validator.Validate(oversizedWatchlist).IsValid.Should().BeFalse();

        var oversizedEpisodes = new UserImportRequest(
            1,
            [],
            Enumerable.Range(0, UserImportRequestValidator.MaxWatchedEpisodes + 1)
                .Select(_ => new ImportWatchedEpisodeDto(Guid.NewGuid(), null, 1, 1, null))
                .ToList());
        validator.Validate(oversizedEpisodes).IsValid.Should().BeFalse();

        var invalidStatus = new UserImportRequest(
            1,
            [new ImportShowItemDto(Guid.NewGuid(), "Show", (TrackingStatus)999, false, false, null, null)],
            []);
        validator.Validate(invalidStatus).IsValid.Should().BeFalse();

        var missingIdentifiers = new UserImportRequest(
            1,
            [new ImportShowItemDto(null, "No IDs", TrackingStatus.Watching, false, false, null, [])],
            []);
        validator.Validate(missingIdentifiers).IsValid.Should().BeFalse();

        var valid = new UserImportRequest(
            1,
            [new ImportShowItemDto(null, "By Ext", TrackingStatus.PlanToWatch, true, false, null, [new ExternalIdDto("tvmaze", "42", null)])],
            [new ImportWatchedEpisodeDto(null, Guid.NewGuid(), 1, 2, null)]);
        validator.Validate(valid).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Validator_RejectsNullElementsInCollections_WithoutThrowing()
    {
        var validator = new UserImportRequestValidator();

        var nullWatchlistItem = new UserImportRequest(1, [null!], []);
        validator.Validate(nullWatchlistItem).IsValid.Should().BeFalse();

        var nullEpisodeItem = new UserImportRequest(1, [], [null!]);
        validator.Validate(nullEpisodeItem).IsValid.Should().BeFalse();

        var nullExternalIdWithShowId = new UserImportRequest(
            1,
            [new ImportShowItemDto(Guid.NewGuid(), "Show", TrackingStatus.Watching, false, false, null, [null!])],
            []);
        validator.Validate(nullExternalIdWithShowId).IsValid.Should().BeFalse();

        var nullExternalIdWithoutShowId = new UserImportRequest(
            1,
            [new ImportShowItemDto(null, "Show", TrackingStatus.Watching, false, false, null, [null!])],
            []);
        validator.Validate(nullExternalIdWithoutShowId).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task ImportAsync_ResolvesByShowIdAndExternalIdFallback_AndEpisodeIdAndSeasonNumberFallback()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var (showA, epA1, epA2, showB, epB1) = SeedCatalog(db, now);

        var foreignShowBId = Guid.NewGuid();
        var foreignEpB1Id = Guid.NewGuid();
        var request = new UserImportRequest(
            SchemaVersion: 1,
            Watchlist:
            [
                // Match Show A by direct ShowId
                new ImportShowItemDto(showA.Id, showA.Title, TrackingStatus.Watching, true, false, now.AddDays(-5), null),
                // Match Show B via ExternalId fallback (different internal GUID from another environment)
                new ImportShowItemDto(foreignShowBId, showB.Title, TrackingStatus.Completed, false, true, now.AddDays(-3),
                    [new ExternalIdDto("tvmaze", "9991", null)]),
                // Unmatched show
                new ImportShowItemDto(Guid.NewGuid(), "Missing Show", TrackingStatus.PlanToWatch, false, false, null,
                    [new ExternalIdDto("tmdb", "does-not-exist", null)]),
            ],
            WatchedEpisodes:
            [
                // Match Ep A1 by EpisodeId
                new ImportWatchedEpisodeDto(epA1.Id, showA.Id, 1, 1, now.AddDays(-2)),
                // Match Ep A2 by (ShowId, Season, Episode) fallback
                new ImportWatchedEpisodeDto(Guid.NewGuid(), showA.Id, 1, 2, now.AddDays(-1)),
                // Match Ep B1 by mapped foreignShowBId -> resolved showB.Id + (Season, Episode)
                new ImportWatchedEpisodeDto(foreignEpB1Id, foreignShowBId, 1, 1, now.AddDays(-1)),
                // Unmatched episode
                new ImportWatchedEpisodeDto(Guid.NewGuid(), Guid.NewGuid(), 9, 9, now.AddDays(-1)),
            ]);

        var service = CreateService(db, userId, now);

        // 1. Dry-run performs zero DB writes
        var dryRun = await service.ImportAsync(request, dryRun: true, CancellationToken.None);
        dryRun.DryRun.Should().BeTrue();
        dryRun.WatchlistAdded.Should().Be(2);
        dryRun.WatchlistUpdated.Should().Be(0);
        dryRun.WatchlistUnchanged.Should().Be(0);
        dryRun.WatchlistSkipped.Should().Be(1);
        dryRun.EpisodesImported.Should().Be(3);
        dryRun.EpisodesAlreadyWatched.Should().Be(0);
        dryRun.EpisodesSkipped.Should().Be(1);
        dryRun.UnmatchedShows.Should().ContainSingle(u => u.Title == "Missing Show");

        (await db.UserShows.CountAsync(us => us.UserId == userId)).Should().Be(0);
        (await db.UserEpisodeProgress.CountAsync(p => p.UserId == userId)).Should().Be(0);

        // 2. Real import commits changes
        var committed = await service.ImportAsync(request, dryRun: false, CancellationToken.None);
        committed.DryRun.Should().BeFalse();
        committed.WatchlistAdded.Should().Be(2);
        committed.WatchlistSkipped.Should().Be(1);
        committed.EpisodesImported.Should().Be(3);
        committed.EpisodesSkipped.Should().Be(1);

        var userShows = await db.UserShows.Where(us => us.UserId == userId).ToDictionaryAsync(us => us.ShowId);
        userShows.Should().ContainKey(showA.Id);
        userShows[showA.Id].IsFavorite.Should().BeTrue();
        userShows[showA.Id].TrackingStatus.Should().Be(TrackingStatus.Watching);
        userShows.Should().ContainKey(showB.Id);
        userShows[showB.Id].NotificationsMuted.Should().BeTrue();
        userShows[showB.Id].TrackingStatus.Should().Be(TrackingStatus.Completed);

        var watchedIds = await db.UserEpisodeProgress
            .Where(p => p.UserId == userId && p.IsWatched)
            .Select(p => p.EpisodeId)
            .ToListAsync();
        watchedIds.Should().BeEquivalentTo([epA1.Id, epA2.Id, epB1.Id]);

        // 3. Idempotent re-import produces zero duplicates and reports unchanged / already watched
        var repeat = await service.ImportAsync(request, dryRun: false, CancellationToken.None);
        repeat.WatchlistAdded.Should().Be(0);
        repeat.WatchlistUpdated.Should().Be(0);
        repeat.WatchlistUnchanged.Should().Be(2);
        repeat.WatchlistSkipped.Should().Be(1);
        repeat.EpisodesImported.Should().Be(0);
        repeat.EpisodesAlreadyWatched.Should().Be(3);
        repeat.EpisodesSkipped.Should().Be(1);
    }

    [Fact]
    public async Task ImportAsync_DeduplicatesPayloadEntries_AndPreservesUnmentionedShows()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var (showA, epA1, _, showB, _) = SeedCatalog(db, now);

        // User already tracks Show B (not in import payload) and has epA1 as IsWatched=false.
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = showB.Id, TrackingStatus = TrackingStatus.Paused, AddedAt = now.AddDays(-10) });
        db.UserEpisodeProgress.Add(new UserEpisodeProgress { UserId = userId, EpisodeId = epA1.Id, IsWatched = false, WatchedAt = now.AddDays(-10) });
        await db.SaveChangesAsync();

        var request = new UserImportRequest(
            SchemaVersion: 1,
            Watchlist:
            [
                new ImportShowItemDto(showA.Id, showA.Title, TrackingStatus.Watching, true, false, now.AddDays(-1), null),
                new ImportShowItemDto(showA.Id, showA.Title, TrackingStatus.Dropped, false, true, now.AddDays(-1), null),
            ],
            WatchedEpisodes:
            [
                new ImportWatchedEpisodeDto(epA1.Id, showA.Id, 1, 1, now.AddDays(-1)),
                new ImportWatchedEpisodeDto(epA1.Id, showA.Id, 1, 1, now.AddDays(-1)),
            ]);

        var service = CreateService(db, userId, now);
        var result = await service.ImportAsync(request, dryRun: false, CancellationToken.None);

        result.WatchlistAdded.Should().Be(1);
        result.EpisodesImported.Should().Be(1);
        (await db.UserShows.CountAsync(us => us.UserId == userId)).Should().Be(2);
        (await db.UserShows.AnyAsync(us => us.UserId == userId && us.ShowId == showB.Id)).Should().BeTrue();
        (await db.UserEpisodeProgress.SingleAsync(p => p.UserId == userId && p.EpisodeId == epA1.Id)).IsWatched.Should().BeTrue();
    }

    [Fact]
    public async Task ImportAsync_OnUniqueConstraintRetry_DetachesMutatedExistingEntitiesAndPersistsUpdates()
    {
        var dbName = $"import-retry-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        Show showA, showB;
        Episode epA1, epB1;
        await using (var seedDb = CreateDb(dbName))
        {
            (showA, epA1, _, showB, epB1) = SeedCatalog(seedDb, now);
            seedDb.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = showA.Id,
                TrackingStatus = TrackingStatus.PlanToWatch,
                IsFavorite = false,
                NotificationsMuted = false,
                AddedAt = now.AddDays(-10),
            });
            seedDb.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userId,
                EpisodeId = epA1.Id,
                IsWatched = false,
                WatchedAt = now.AddDays(-10),
            });
            await seedDb.SaveChangesAsync();
        }

        var request = new UserImportRequest(
            SchemaVersion: 1,
            Watchlist:
            [
                // Update to existing row
                new ImportShowItemDto(showA.Id, showA.Title, TrackingStatus.Watching, true, false, now.AddDays(-1), null),
                // New row that will collide with a concurrent write on attempt 0
                new ImportShowItemDto(showB.Id, showB.Title, TrackingStatus.Watching, false, false, now.AddDays(-1), null),
            ],
            WatchedEpisodes:
            [
                // Update to existing row (IsWatched: false -> true)
                new ImportWatchedEpisodeDto(epA1.Id, showA.Id, 1, 1, now.AddDays(-1)),
                // New row that will collide with a concurrent write on attempt 0
                new ImportWatchedEpisodeDto(epB1.Id, showB.Id, 1, 1, now.AddDays(-1)),
            ]);

        await using var attemptDb = CreateDb(dbName);
        var clock = new FakeTimeProvider(now);
        var simulatingDb = new RetrySimulatingDbContext(attemptDb, async () =>
        {
            // Simulate concurrent transaction inserting showB & epB1 before attempt 0 commits.
            await using var concurrentDb = CreateDb(dbName);
            concurrentDb.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = showB.Id,
                TrackingStatus = TrackingStatus.Watching,
                IsFavorite = false,
                NotificationsMuted = false,
                AddedAt = now.AddDays(-1),
            });
            concurrentDb.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userId,
                EpisodeId = epB1.Id,
                IsWatched = true,
                WatchedAt = now.AddDays(-1),
            });
            await concurrentDb.SaveChangesAsync();
        });
        var reminders = new ReminderScheduler(simulatingDb, new UserContextLoader(simulatingDb), clock, NullLogger<ReminderScheduler>.Instance);
        var service = new UserImportService(simulatingDb, new TestCurrentUser(userId), reminders, clock);

        var result = await service.ImportAsync(request, dryRun: false, CancellationToken.None);

        result.WatchlistAdded.Should().Be(0);
        result.WatchlistUpdated.Should().Be(1);
        result.WatchlistUnchanged.Should().Be(1);
        result.EpisodesImported.Should().Be(1);
        result.EpisodesAlreadyWatched.Should().Be(1);

        // Verify persisted state in a fresh context (ensures updates to existing rows were not silently dropped).
        await using var verifyDb = CreateDb(dbName);
        var updatedShowA = await verifyDb.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showA.Id);
        updatedShowA.TrackingStatus.Should().Be(TrackingStatus.Watching);
        updatedShowA.IsFavorite.Should().BeTrue();

        var updatedEpA1 = await verifyDb.UserEpisodeProgress.SingleAsync(p => p.UserId == userId && p.EpisodeId == epA1.Id);
        updatedEpA1.IsWatched.Should().BeTrue();
    }

    private static AppDbContext CreateDb(string? dbName = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName ?? $"import-unit-{Guid.NewGuid():N}").Options);

    private static UserImportService CreateService(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        return new UserImportService(db, new TestCurrentUser(userId), reminders, clock);
    }

    private static (Show ShowA, Episode EpA1, Episode EpA2, Show ShowB, Episode EpB1) SeedCatalog(AppDbContext db, DateTimeOffset now)
    {
        var showA = new Show { Title = "Alpha Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
        var seasonA = new Season { ShowId = showA.Id, SeasonNumber = 1, Name = "Season 1" };
        var epA1 = new Episode { ShowId = showA.Id, SeasonId = seasonA.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
        var epA2 = new Episode { ShowId = showA.Id, SeasonId = seasonA.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Second" };
        showA.Seasons.Add(seasonA);
        showA.Episodes.AddRange([epA1, epA2]);

        var showB = new Show { Title = "Beta Anime", ShowType = ShowType.Anime, OriginCountry = "JP", CreatedAt = now, UpdatedAt = now };
        showB.AddExternalId(ProviderKind.Tvmaze, "9991");
        var seasonB = new Season { ShowId = showB.Id, SeasonNumber = 1, Name = "Season 1" };
        var epB1 = new Episode { ShowId = showB.Id, SeasonId = seasonB.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Opening" };
        showB.Seasons.Add(seasonB);
        showB.Episodes.Add(epB1);

        db.Shows.AddRange([showA, showB]);
        db.SaveChanges();
        return (showA, epA1, epA2, showB, epB1);
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class RetrySimulatingDbContext(AppDbContext inner, Func<Task> onFirstSaveFailure) : IAppDbContext
    {
        private bool _failedOnce;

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
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!_failedOnce)
            {
                _failedOnce = true;
                await onFirstSaveFailure();
                throw new DbUpdateException("Simulated unique constraint violation.");
            }

            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);

        public void ClearChangeTracker() => inner.ClearChangeTracker();

        public bool IsUniqueConstraintViolation(DbUpdateException exception) =>
            exception.Message.Contains("Simulated unique constraint violation", StringComparison.Ordinal) ||
            inner.IsUniqueConstraintViolation(exception);

        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }
}
