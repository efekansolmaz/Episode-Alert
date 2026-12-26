using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EpisodeAlert.IntegrationTests;

public sealed class WatchlistFollowConcurrencyIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task ConcurrentFollow_HttpRequests_AllReturnOk_CreateSingleUserShow_AndReconcileReminders()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"follow-race-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithUpcomingReleaseAsync(factory, userId, now, "Concurrent Follow Show");

        const int concurrency = 8;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task;
            using var res = await client.PostAsync($"/api/shows/{showId}/follow", content: null);
            UserShowDto? dto = null;
            if (res.StatusCode == HttpStatusCode.OK)
            {
                dto = await res.Content.ReadFromJsonAsync<UserShowDto>(Json);
            }
            return (res.StatusCode, Dto: dto);
        })).ToArray();

        ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("all concurrent tasks should reach the barrier");
        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        results.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK,
            "every concurrent follow request must succeed idempotently without 500 errors");
        results.Should().OnlyContain(r => r.Dto != null && r.Dto.Show.Id == showId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var userShows = await db.UserShows
            .AsNoTracking()
            .Where(us => us.UserId == userId && us.ShowId == showId)
            .ToListAsync();
        userShows.Should().ContainSingle("exactly one UserShow row must exist in PostgreSQL");

        var scheduled = await db.ScheduledNotifications
            .AsNoTracking()
            .Where(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)
            .ToListAsync();
        scheduled.Should().NotBeEmpty("reminder reconciliation must persist scheduled notifications");
        scheduled.Select(s => s.IdempotencyKey).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task FollowAsync_RealPostgresUniqueViolation_DetachesFailedEntity_AndReconcilesRemindersOnSameContext()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var (userId, _) = await RegisterAsync(setupClient, $"follow-23505-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithUpcomingReleaseAsync(factory, userId, now, "Direct 23505 Show");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var concurrentAddedAt = now.AddSeconds(-3);

        var racingDb = new RacingInsertDbContext(db, async () =>
        {
            // Insert the conflicting UserShow on a separate connection right before SaveChangesAsync
            // so the real PostgreSQL server throws SQLSTATE 23505 on the primary AppDbContext.
            using var otherScope = factory.Services.CreateScope();
            var otherDb = otherScope.ServiceProvider.GetRequiredService<AppDbContext>();
            otherDb.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = showId,
                AddedAt = concurrentAddedAt,
                TrackingStatus = TrackingStatus.Watching,
            });
            await otherDb.SaveChangesAsync();
        });

        var service = CreateWatchlistService(racingDb, scope.ServiceProvider, userId, factory.Clock);

        var dto = await service.FollowAsync(showId, CancellationToken.None);

        dto.Show.Id.Should().Be(showId);
        dto.AddedAt.Should().BeCloseTo(concurrentAddedAt, TimeSpan.FromMilliseconds(1));
        db.ChangeTracker.Entries<UserShow>()
            .Should()
            .NotContain(e => e.State == EntityState.Added,
                "the failed Added UserShow must be detached after catching 23505");

        var scheduled = await db.ScheduledNotifications
            .AsNoTracking()
            .Where(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)
            .ToListAsync();
        scheduled.Should().NotBeEmpty("ReconcileUserAsync must succeed on the same AppDbContext after detaching the failed UserShow");
    }

    [Fact]
    public async Task FollowAsync_RealPostgresUniqueViolation_InsideOuterTransaction_RollsBackSavepointAndRemainsUsable()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var (userId, _) = await RegisterAsync(setupClient, $"follow-tx-23505-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithUpcomingReleaseAsync(factory, userId, now, "Outer Tx 23505 Show");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var concurrentAddedAt = now.AddSeconds(-5);

        await using var tx = await db.Database.BeginTransactionAsync();

        var racingDb = new RacingInsertDbContext(db, async () =>
        {
            using var otherScope = factory.Services.CreateScope();
            var otherDb = otherScope.ServiceProvider.GetRequiredService<AppDbContext>();
            otherDb.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = showId,
                AddedAt = concurrentAddedAt,
                TrackingStatus = TrackingStatus.Watching,
            });
            await otherDb.SaveChangesAsync();
        });

        var service = CreateWatchlistService(racingDb, scope.ServiceProvider, userId, factory.Clock);

        // Must NOT throw PostgreSQL 25P02 (in_failed_sql_transaction) when reconciling reminders or committing.
        var dto = await service.FollowAsync(showId, CancellationToken.None);
        await tx.CommitAsync();

        dto.Show.Id.Should().Be(showId);
        var scheduled = await db.ScheduledNotifications
            .AsNoTracking()
            .Where(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)
            .ToListAsync();
        scheduled.Should().NotBeEmpty();
    }

    private static WatchlistService CreateWatchlistService(
        IAppDbContext db,
        IServiceProvider sp,
        Guid userId,
        TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var releases = new ReleaseQueries(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var registry = sp.GetRequiredService<ProviderRegistry>();
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        return new WatchlistService(
            db,
            new FixedCurrentUser(userId),
            contexts,
            releases,
            sync,
            reminders,
            clock,
            NullLogger<WatchlistService>.Instance);
    }

    private static async Task<(Guid UserId, string AccessToken)> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Follow Race User", "en", "UTC", "US"), Json);
        reg.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return (auth.User.Id, auth.AccessToken);
    }

    private static async Task<Guid> SeedShowWithUpcomingReleaseAsync(
        EpisodeAlertApiFactory factory,
        Guid userId,
        DateTimeOffset now,
        string title)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var hasEnabledRule = await db.ReminderRules.AnyAsync(r => r.UserId == userId && r.IsEnabled);
        if (!hasEnabledRule)
        {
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
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "S01E01" };
        var release = EpisodeRelease.Create(ep.Id, "US", now.AddDays(2), isTimeKnown: true, ProviderKind.Tvmaze, Confidence.High, now);
        ep.Releases.Add(release);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        await db.SaveChangesAsync();
        return show.Id;
    }

    private sealed class FixedCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class RacingInsertDbContext(AppDbContext inner, Func<Task> beforeFirstSave) : IAppDbContext
    {
        private bool _triggered;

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
            if (!_triggered)
            {
                _triggered = true;
                await beforeFirstSave();
            }

            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);

        public void ClearChangeTracker() => inner.ClearChangeTracker();

        public bool IsUniqueConstraintViolation(DbUpdateException exception) =>
            inner.IsUniqueConstraintViolation(exception);

        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }
}
