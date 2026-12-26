using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EpisodeAlert.UnitTests;

public sealed class ProfileNotificationCalendarConcurrencyUnitTests
{
    [Fact]
    public async Task EnsurePreferencesAsync_OnPkUserPreferencesUniqueViolation_DetachesAndReturnsConcurrentRow()
    {
        var dbName = $"ensure-prefs-23505-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        await using (var seedDb = CreateDb(dbName))
        {
            seedDb.Users.Add(new ApplicationUser
            {
                Id = userId,
                Email = "prefs@example.com",
                UserName = "prefs@example.com",
                DisplayName = "Prefs User",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        var racingDb = new InterceptingSaveDbContext(innerDb, async () =>
        {
            await using var concurrentDb = CreateDb(dbName);
            concurrentDb.UserPreferences.Add(new UserPreferences
            {
                UserId = userId,
                Language = "tr",
                TimeZone = "Europe/Istanbul",
                DefaultCountryCode = "TR",
                UpdatedAt = now.AddSeconds(-5),
            });
            await concurrentDb.SaveChangesAsync();

            throw CreateUniqueDbUpdateException("pk_user_preferences");
        });

        var sut = CreateProfileService(racingDb, userId, now);
        var profile = await sut.GetAsync(CancellationToken.None);

        profile.Preferences.Language.Should().Be("tr");
        profile.Preferences.DefaultCountryCode.Should().Be("TR");
        innerDb.ChangeTracker.Entries<UserPreferences>().Should().NotContain(e => e.State == EntityState.Added);
    }

    [Fact]
    public async Task EnsurePreferencesAsync_OnUnrelatedUniqueViolation_PropagatesException()
    {
        var dbName = $"ensure-prefs-other-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        await using (var seedDb = CreateDb(dbName))
        {
            seedDb.Users.Add(new ApplicationUser
            {
                Id = userId,
                Email = "prefs2@example.com",
                UserName = "prefs2@example.com",
                DisplayName = "Prefs User 2",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        var failingDb = new InterceptingSaveDbContext(
            innerDb,
            () => throw CreateUniqueDbUpdateException("ix_unrelated_index"));

        var sut = CreateProfileService(failingDb, userId, now);
        var act = () => sut.GetAsync(CancellationToken.None);
        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task CreateRuleAsync_OnReminderRuleUniqueViolation_MapsToConflict_AndPropagatesUnrelatedErrors()
    {
        var dbName = $"rule-create-23505-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        await using var innerDb = CreateDb(dbName);
        var conflictDb = new InterceptingSaveDbContext(
            innerDb,
            () => throw CreateUniqueDbUpdateException("ix_reminder_rules_user_id_offset_minutes_notification_channel"));

        var conflictSut = CreateNotificationSettingsService(conflictDb, userId, now);
        var conflictAct = () => conflictSut.CreateRuleAsync(new ReminderRuleRequest(60, true, NotificationChannel.InApp), CancellationToken.None);
        var conflict = (await conflictAct.Should().ThrowAsync<ConflictException>()).Which;
        conflict.Code.Should().Be("duplicate_rule");
        innerDb.ChangeTracker.Entries<ReminderRule>().Should().NotContain(e => e.State == EntityState.Added);

        var unrelatedDb = new InterceptingSaveDbContext(
            innerDb,
            () => throw CreateUniqueDbUpdateException("ix_some_other_table_key"));
        var unrelatedSut = CreateNotificationSettingsService(unrelatedDb, userId, now);
        var unrelatedAct = () => unrelatedSut.CreateRuleAsync(new ReminderRuleRequest(120, true, NotificationChannel.InApp), CancellationToken.None);
        await unrelatedAct.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task UpdateRuleAsync_OnUniqueViolationOrConcurrencyDelete_MapsDeterministically()
    {
        var dbName = $"rule-update-23505-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        Guid ruleId;
        await using (var seedDb = CreateDb(dbName))
        {
            var rule = new ReminderRule
            {
                UserId = userId,
                OffsetMinutes = 30,
                IsEnabled = true,
                NotificationChannel = NotificationChannel.InApp,
                CreatedAt = now,
                UpdatedAt = now,
            };
            seedDb.ReminderRules.Add(rule);
            await seedDb.SaveChangesAsync();
            ruleId = rule.Id;
        }

        await using (var dupInner = CreateDb(dbName))
        {
            var dupDb = new InterceptingSaveDbContext(
                dupInner,
                () => throw CreateUniqueDbUpdateException("ix_reminder_rules_user_id_offset_minutes_notification_channel"));
            var sut = CreateNotificationSettingsService(dupDb, userId, now);

            var act = () => sut.UpdateRuleAsync(ruleId, new ReminderRuleRequest(60, true, NotificationChannel.InApp), CancellationToken.None);
            var conflict = (await act.Should().ThrowAsync<ConflictException>()).Which;
            conflict.Code.Should().Be("duplicate_rule");
        }

        await using (var concInner = CreateDb(dbName))
        {
            var concDb = new InterceptingSaveDbContext(concInner, async () =>
            {
                await using var deleter = CreateDb(dbName);
                var target = await deleter.ReminderRules.SingleAsync(r => r.Id == ruleId);
                deleter.ReminderRules.Remove(target);
                await deleter.SaveChangesAsync();
            });
            var sut = CreateNotificationSettingsService(concDb, userId, now);

            var act = () => sut.UpdateRuleAsync(ruleId, new ReminderRuleRequest(90, true, NotificationChannel.InApp), CancellationToken.None);
            await act.Should().ThrowAsync<NotFoundException>();
        }
    }

    [Fact]
    public async Task RenderFeedByTokenAsync_InMemory_WhenTokenDeletedBeforeLastAccessedSave_ReturnsNullWithoutThrowing()
    {
        var dbName = $"feed-inmemory-conc-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var rawToken = CalendarFeedService.GenerateToken();
        var hash = CalendarFeedService.HashToken(rawToken);

        await using (var seedDb = CreateDb(dbName))
        {
            seedDb.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", UpdatedAt = now });
            seedDb.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = true });
            seedDb.UserCalendarFeeds.Add(new UserCalendarFeed
            {
                UserId = userId,
                TokenHash = hash,
                CreatedAt = now.AddHours(-1),
                LastAccessedAt = null,
            });
            await seedDb.SaveChangesAsync();
        }

        await using var innerDb = CreateDb(dbName);
        var raceDb = new InterceptingSaveDbContext(innerDb, async () =>
        {
            await using var revoker = CreateDb(dbName);
            var target = await revoker.UserCalendarFeeds.SingleAsync(f => f.UserId == userId);
            revoker.UserCalendarFeeds.Remove(target);
            await revoker.SaveChangesAsync();
        });

        var sut = new CalendarFeedService(
            raceDb,
            new FixedUser(userId),
            new UserContextLoader(raceDb),
            new ReleaseQueries(raceDb),
            new FakeTimeProvider(now));

        var ics = await sut.RenderFeedByTokenAsync(rawToken, CancellationToken.None);
        ics.Should().BeNull();
        innerDb.ChangeTracker.Entries<UserCalendarFeed>().Should().NotContain(e => e.State == EntityState.Modified);
    }

    [Theory]
    [InlineData("us", true, "US")]
    [InlineData(" tr ", true, "TR")]
    [InlineData("GB", true, "GB")]
    [InlineData("WW", false, "")]
    [InlineData("XX", false, "")]
    [InlineData("", false, "")]
    [InlineData("   ", false, "")]
    [InlineData(null, false, "")]
    public void Countries_TryNormalize_NormalizesSupportedAndRejectsUnsupported(string? input, bool expectedValid, string expectedNormalized)
    {
        var ok = Countries.TryNormalize(input, out var normalized);
        ok.Should().Be(expectedValid);
        normalized.Should().Be(expectedNormalized);
    }

    private static DbUpdateException CreateUniqueDbUpdateException(string constraintName) =>
        new(
            "Unique constraint violation",
            new PostgresException(
                "duplicate key",
                "ERROR",
                "ERROR",
                PostgresErrorCodes.UniqueViolation,
                constraintName: constraintName));

    private static AppDbContext CreateDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new AppDbContext(options);
    }

    private static UserProfileService CreateProfileService(IAppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        return new UserProfileService(db, new FixedUser(userId), clock, scheduler);
    }

    private static NotificationSettingsService CreateNotificationSettingsService(IAppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        return new NotificationSettingsService(db, new FixedUser(userId), clock, scheduler, new StubPushConfiguration());
    }

    private sealed class FixedUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class StubPushConfiguration : IPushConfiguration
    {
        public Task<string?> GetPublicKeyAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<(string PublicKey, string PrivateKey)?> GetKeysAsync(CancellationToken ct = default) => Task.FromResult<(string, string)?>(null);
    }

    private sealed class InterceptingSaveDbContext(AppDbContext inner, Func<Task> onSave) : IAppDbContext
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
