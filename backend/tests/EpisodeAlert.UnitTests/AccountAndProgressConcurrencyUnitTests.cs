using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EpisodeAlert.UnitTests;

public sealed class AccountAndProgressConcurrencyUnitTests
{
    [Theory]
    [InlineData("EmailIndex", new[] { "EmailIndex", "UserNameIndex" }, true)]
    [InlineData("UserNameIndex", new[] { "EmailIndex", "UserNameIndex" }, true)]
    [InlineData("ix_user_episode_progress_user_id_episode_id", new[] { "ix_user_episode_progress_user_id_episode_id" }, true)]
    [InlineData("ix_user_shows_user_id_show_id", new[] { "EmailIndex", "UserNameIndex" }, false)]
    [InlineData("emailindex", new[] { "EmailIndex", "UserNameIndex" }, false)]
    [InlineData("", new[] { "EmailIndex", "UserNameIndex" }, false)]
    [InlineData(null, new[] { "EmailIndex", "UserNameIndex" }, false)]
    public void IsUniqueConstraintViolation_WithConstraintNames_MatchesExactUniqueConstraintOnly(
        string? actualConstraintName,
        string[] expectedNames,
        bool expectedMatch)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"uniq-name-{Guid.NewGuid():N}")
            .Options;
        using var db = new AppDbContext(options);

        var pgEx = new PostgresException(
            "duplicate key value violates unique constraint",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.UniqueViolation,
            constraintName: actualConstraintName);
        var ex = new DbUpdateException("Save failed", pgEx);

        var actual = db.IsUniqueConstraintViolation(ex, expectedNames[0], expectedNames.Skip(1).ToArray());
        actual.Should().Be(expectedMatch);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    public void IsUniqueConstraintViolation_WithConstraintNames_ReturnsFalseForNonUniqueSqlStates(string sqlState)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"non-23505-{Guid.NewGuid():N}")
            .Options;
        using var db = new AppDbContext(options);

        var pgEx = new PostgresException(
            "database error",
            "ERROR",
            "ERROR",
            sqlState,
            constraintName: "EmailIndex");
        var ex = new DbUpdateException("Save failed", pgEx);

        db.IsUniqueConstraintViolation(ex, "EmailIndex", "UserNameIndex").Should().BeFalse();
        db.IsUniqueConstraintViolation(ex).Should().BeFalse();
    }

    [Fact]
    public void IsUniqueConstraintViolation_WithConstraintNames_ReturnsFalseWhenInnerIsNotPostgresException()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"non-pg-{Guid.NewGuid():N}")
            .Options;
        using var db = new AppDbContext(options);

        var ex = new DbUpdateException("Save failed", new InvalidOperationException("inner"));

        db.IsUniqueConstraintViolation(ex, "EmailIndex").Should().BeFalse();
    }

    [Fact]
    public async Task MarkSeasonWatchedAsync_OnUnrelatedUniqueConstraint_PropagatesExceptionAndDoesNotRetry()
    {
        var dbName = $"season-unrelated-uniq-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        var (showId, _, ep2Id) = await SeedSeasonAsync(dbName, userId, now);

        await using var innerDb = CreateDb(dbName);
        var saveCalls = 0;
        var failingDb = new ConstraintFailingDbContext(
            innerDb,
            () =>
            {
                saveCalls++;
                var pgEx = new PostgresException(
                    "duplicate key",
                    "ERROR",
                    "ERROR",
                    PostgresErrorCodes.UniqueViolation,
                    constraintName: "ix_scheduled_notifications_idempotency_key");
                throw new DbUpdateException("Unrelated unique violation", pgEx);
            });

        var sut = new ProgressService(failingDb, new FixedCurrentUser(userId), new UserContextLoader(failingDb), new FakeTimeProvider(now));

        var act = () => sut.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(null), CancellationToken.None);
        await act.Should().ThrowAsync<DbUpdateException>();

        saveCalls.Should().Be(1, "unrelated constraint violations must not be retried");
        (await innerDb.UserEpisodeProgress.AnyAsync(p => p.UserId == userId && p.EpisodeId == ep2Id)).Should().BeFalse();
    }

    [Fact]
    public async Task MarkSeasonWatchedAsync_OnProgressUniqueConstraint_DetachesFailedEntriesAndRetriesIdempotently()
    {
        var dbName = $"season-progress-uniq-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        var (showId, ep1Id, ep2Id) = await SeedSeasonAsync(dbName, userId, now);

        await using var innerDb = CreateDb(dbName);
        var saveCalls = 0;
        var racingDb = new ConstraintFailingDbContext(
            innerDb,
            async () =>
            {
                saveCalls++;
                if (saveCalls == 1)
                {
                    await using var concurrentDb = CreateDb(dbName);
                    concurrentDb.UserEpisodeProgress.Add(new UserEpisodeProgress
                    {
                        UserId = userId,
                        EpisodeId = ep2Id,
                        IsWatched = true,
                        WatchedAt = now.AddMinutes(-5),
                    });
                    await concurrentDb.SaveChangesAsync();

                    var pgEx = new PostgresException(
                        "duplicate key",
                        "ERROR",
                        "ERROR",
                        PostgresErrorCodes.UniqueViolation,
                        constraintName: "ix_user_episode_progress_user_id_episode_id");
                    throw new DbUpdateException("Progress unique violation", pgEx);
                }
            });

        var sut = new ProgressService(racingDb, new FixedCurrentUser(userId), new UserContextLoader(racingDb), new FakeTimeProvider(now));

        var dto = await sut.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(null), CancellationToken.None);

        dto.ShowId.Should().Be(showId);
        dto.SeasonNumber.Should().Be(1);
        dto.AffectedCount.Should().Be(0);
        dto.WatchedCount.Should().Be(2);
        dto.TotalCount.Should().Be(2);
        saveCalls.Should().Be(1);

        innerDb.ChangeTracker.Entries<UserEpisodeProgress>()
            .Should().NotContain(e => e.State == EntityState.Added);
        (await innerDb.UserEpisodeProgress.CountAsync(p => p.UserId == userId && (p.EpisodeId == ep1Id || p.EpisodeId == ep2Id)))
            .Should().Be(2);
    }

    private static async Task<(Guid ShowId, Guid Ep1Id, Guid Ep2Id)> SeedSeasonAsync(
        string dbName,
        Guid userId,
        DateTimeOffset now)
    {
        await using var seedDb = CreateDb(dbName);
        seedDb.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = "UTC",
            DefaultCountryCode = "US",
            UpdatedAt = now,
        });
        seedDb.UserRegions.Add(new UserRegion
        {
            UserId = userId,
            CountryCode = "US",
            IsPrimary = true,
        });

        var show = new Show
        {
            Title = "Progress Concurrency Unit Show",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var ep1 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
        var ep2 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "E2" };
        show.Seasons.Add(season);
        show.Episodes.AddRange([ep1, ep2]);
        seedDb.Shows.Add(show);

        seedDb.UserEpisodeProgress.Add(new UserEpisodeProgress
        {
            UserId = userId,
            EpisodeId = ep1.Id,
            IsWatched = true,
            WatchedAt = now.AddHours(-1),
        });
        await seedDb.SaveChangesAsync();
        return (show.Id, ep1.Id, ep2.Id);
    }

    private static AppDbContext CreateDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new AppDbContext(options);
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class ConstraintFailingDbContext(AppDbContext inner, Func<Task> onSave) : IAppDbContext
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
        public DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            await onSave();
            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);

        public void ClearChangeTracker() => inner.ClearChangeTracker();

        public bool IsUniqueConstraintViolation(DbUpdateException exception) =>
            inner.IsUniqueConstraintViolation(exception);

        public bool IsUniqueConstraintViolation(
            DbUpdateException exception,
            string constraintName,
            params string[] additionalConstraintNames) =>
            inner.IsUniqueConstraintViolation(exception, constraintName, additionalConstraintNames);

        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }
}
