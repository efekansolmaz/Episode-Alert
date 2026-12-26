using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class Cycle12WorkerOutboxReliabilityIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string DefaultPassword = "Str0ngPass!23";
    private const string ValidP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U";
    private const string ValidAuth = "tBHItJI5svbpez7KI4CCXg";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private static Dictionary<string, string?> HighRateLimitOverrides => new()
    {
        ["RateLimiting:GlobalPermitPerMinute"] = "5000",
        ["RateLimiting:AuthPermitPerMinute"] = "500",
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for Cycle 12 Task 2 reliability & concurrency tests");
    }

    private AppDbContext CreatePostgresDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString, b => b.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(opts);
    }

    private static AuthService CreateAuthService(IServiceProvider rootServices, AppDbContext db, TimeProvider clock)
    {
        using var scope = rootServices.CreateScope();
        var sp = scope.ServiceProvider;
        var userStore = new UserStore<ApplicationUser, IdentityRole<Guid>, AppDbContext, Guid>(db);
        var userManager = new UserManager<ApplicationUser>(
            userStore,
            sp.GetRequiredService<IOptions<IdentityOptions>>(),
            sp.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
            sp.GetServices<IUserValidator<ApplicationUser>>(),
            sp.GetServices<IPasswordValidator<ApplicationUser>>(),
            sp.GetRequiredService<ILookupNormalizer>(),
            sp.GetRequiredService<IdentityErrorDescriber>(),
            rootServices,
            sp.GetRequiredService<ILogger<UserManager<ApplicationUser>>>());

        return new AuthService(
            userManager,
            db,
            sp.GetRequiredService<IOptions<JwtOptions>>(),
            sp.GetRequiredService<IOptions<AppOptions>>(),
            sp.GetRequiredService<IEmailSender>(),
            clock,
            sp.GetRequiredService<ILogger<AuthService>>());
    }

    private static async Task<Guid> RegisterUserAsync(HttpClient client, string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.com";
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, DefaultPassword, "C12Tester", "en", "UTC", "US"),
            Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return auth.User.Id;
    }

    private static async Task AssertNoOrphanedUserDataAsync(EpisodeAlertApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Users.CountAsync(u => u.Id == userId)).Should().Be(0);
        (await db.UserPreferences.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserRegions.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserShows.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserEpisodeProgress.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.RefreshTokens.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserCalendarFeeds.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationPreferences.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.ReminderRules.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.ScheduledNotifications.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationDevices.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationOutbox.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationHistory.CountAsync(x => x.UserId == userId)).Should().Be(0);
    }

    private static void SignalAndWait(CountdownEvent barrier)
    {
        barrier.Signal();
        barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("worker threads should align cleanly on barrier");
    }

    [Fact]
    public async Task C12H3_Postgres17_OutboxCrashRecovery_LeaseExpiration_RetryExhaustion_AndDeadLetter()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 16, 19, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var userId = await RegisterUserAsync(client, "c12h3-pg");

        Guid snId;
        Guid outboxId;
        await using (var seedDb = CreatePostgresDb())
        {
            var show = new Show
            {
                Title = $"C12H3Show-{Guid.NewGuid():N}",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            seedDb.Shows.Add(show);

            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddMinutes(-5),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Enqueued,
                IdempotencyKey = $"c12h3-pg-{Guid.NewGuid():N}",
                CreatedAt = now.AddMinutes(-10),
                UpdatedAt = now,
            };
            var outbox = new NotificationOutboxMessage
            {
                UserId = userId,
                ScheduledNotificationId = sn.Id,
                EpisodeReleaseId = rel.Id,
                ShowId = show.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = sn.IdempotencyKey,
                Status = OutboxStatus.Pending,
                NextAttemptAt = now,
                CreatedAt = now,
            };
            snId = sn.Id;
            outboxId = outbox.Id;
            seedDb.ScheduledNotifications.Add(sn);
            seedDb.NotificationOutbox.Add(outbox);
            await seedDb.SaveChangesAsync();
        }

        var localClock = new FakeTimeProvider(now);
        await using var storeDb = CreatePostgresDb();
        var store = new OutboxStore(storeDb, localClock);

        // 1. Initial claim transitions Pending -> Processing with RetryCount = 0.
        var claim0 = await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
        claim0.Should().Contain(outboxId);
        (await storeDb.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId)).RetryCount.Should().Be(0);

        // 2. Early release returns row to Pending without incrementing RetryCount.
        await store.ReleaseClaimsAsync([outboxId], localClock.GetUtcNow().Add(OutboxDispatcher.Lease).AddSeconds(1), CancellationToken.None);
        var afterRelease = await storeDb.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId);
        afterRelease.Status.Should().Be(OutboxStatus.Pending);
        afterRelease.RetryCount.Should().Be(0);

        // Re-claim from Pending keeps RetryCount = 0.
        (await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None)).Should().Contain(outboxId);
        (await storeDb.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId)).RetryCount.Should().Be(0);

        // 3. Simulate MaxRetries worker crashes while Processing -> each expired reclaim advances RetryCount up to MaxRetries.
        for (var expectedRetry = 1; expectedRetry <= NotificationOutboxMessage.MaxRetries; expectedRetry++)
        {
            localClock.Advance(OutboxDispatcher.Lease + TimeSpan.FromSeconds(1));
            var reclaimed = await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
            reclaimed.Should().Contain(outboxId);
            var row = await storeDb.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId);
            row.Status.Should().Be(OutboxStatus.Processing);
            row.RetryCount.Should().Be(expectedRetry);
        }

        // 4. One final crash at MaxRetries dead-letters both NotificationOutbox and linked ScheduledNotification cleanly.
        localClock.Advance(OutboxDispatcher.Lease + TimeSpan.FromSeconds(1));
        var exhaustedClaim = await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
        exhaustedClaim.Should().NotContain(outboxId);

        var deadOutbox = await storeDb.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId);
        deadOutbox.Status.Should().Be(OutboxStatus.Failed);
        deadOutbox.RetryCount.Should().Be(NotificationOutboxMessage.MaxRetries);
        deadOutbox.ProcessedAt.Should().Be(localClock.GetUtcNow());
        deadOutbox.LastError.Should().NotBeNullOrWhiteSpace();

        var deadSn = await storeDb.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snId);
        deadSn.Status.Should().Be(ScheduledNotificationStatus.Failed);
        deadSn.CancelReason.Should().Be("outbox_failed");

        // 5. Subsequent polls never reclaim the dead-lettered row.
        localClock.Advance(TimeSpan.FromHours(2));
        (await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None)).Should().NotContain(outboxId);
    }

    [Fact]
    public async Task C12H2_Postgres17_DueNotificationProcessor_ConcurrentWith_DeleteAccount_ZeroDeadlocksOrFkErrors()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 16, 19, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        factory.Clock.SetUtcNow(now);

        for (var i = 0; i < 6; i++)
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var userId = await RegisterUserAsync(client, $"c12h2-due-{i}");

            await using (var seedDb = CreatePostgresDb())
            {
                var show = new Show
                {
                    Title = $"DueRaceShow-{i}-{Guid.NewGuid():N}",
                    ShowType = ShowType.Tv,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
                var ep1 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep1" };
                var ep2 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep2" };
                var rel1 = EpisodeRelease.Create(ep1.Id, "US", now.AddMinutes(-15), true, ProviderKind.Tvmaze, Confidence.High, now);
                var rel2 = EpisodeRelease.Create(ep2.Id, "US", now.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, now);
                ep1.Releases.Add(rel1);
                ep2.Releases.Add(rel2);
                show.Seasons.Add(season);
                show.Episodes.Add(ep1);
                show.Episodes.Add(ep2);
                seedDb.Shows.Add(show);
                seedDb.UserShows.Add(new UserShow
                {
                    UserId = userId,
                    ShowId = show.Id,
                    TrackingStatus = TrackingStatus.Watching,
                    AddedAt = now.AddDays(-1),
                });
                seedDb.ScheduledNotifications.AddRange(
                    new ScheduledNotification
                    {
                        UserId = userId,
                        EpisodeReleaseId = rel1.Id,
                        NotificationType = NotificationType.Aired,
                        Channel = NotificationChannel.InApp,
                        DueAtUtc = now.AddMinutes(-10),
                        ReleaseScheduledAtUtc = rel1.ScheduledAtUtc,
                        IdempotencyKey = $"due-race-{i}-1-{Guid.NewGuid():N}",
                        CreatedAt = now.AddMinutes(-20),
                        UpdatedAt = now.AddMinutes(-20),
                    },
                    new ScheduledNotification
                    {
                        UserId = userId,
                        EpisodeReleaseId = rel2.Id,
                        NotificationType = NotificationType.Aired,
                        Channel = NotificationChannel.InApp,
                        DueAtUtc = now.AddMinutes(-5),
                        ReleaseScheduledAtUtc = rel2.ScheduledAtUtc,
                        IdempotencyKey = $"due-race-{i}-2-{Guid.NewGuid():N}",
                        CreatedAt = now.AddMinutes(-20),
                        UpdatedAt = now.AddMinutes(-20),
                    });
                await seedDb.SaveChangesAsync();
            }

            await using var wDb = CreatePostgresDb();
            await using var dDb = CreatePostgresDb();
            var processor = new DueNotificationProcessor(
                wDb,
                new ScheduledNotificationStore(wDb, factory.Clock),
                new UserContextLoader(wDb),
                factory.Clock,
                NullLogger<DueNotificationProcessor>.Instance);
            var auth = CreateAuthService(factory.Services, dDb, factory.Clock);

            using var barrier = new CountdownEvent(2);
            var tDue = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await processor.ProcessAsync(50, CancellationToken.None);
            });
            var tDel = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth.DeleteAccountAsync(userId, DefaultPassword, CancellationToken.None);
            });

            await Task.WhenAll(tDue, tDel).WaitAsync(TimeSpan.FromSeconds(15));
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C12H2_Postgres17_OutboxDispatcherAndWebPush_ConcurrentWith_DeleteAccount_ZeroDeadlocksOrFkErrors()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 16, 19, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        factory.Clock.SetUtcNow(now);

        var vapid = PushKeyProvider.GenerateVapidKeys();
        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("c12-h2-outbox");
        var webPushOpts = Options.Create(new WebPushOptions
        {
            PublicKey = vapid.PublicKey,
            PrivateKey = vapid.PrivateKey,
            PerDeviceTimeoutSeconds = 5,
            PerMessageBudgetSeconds = 15,
        });

        for (var i = 0; i < 6; i++)
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var userId = await RegisterUserAsync(client, $"c12h2-outbox-{i}");

            await using (var seedDb = CreatePostgresDb())
            {
                seedDb.NotificationDevices.Add(new NotificationDevice
                {
                    UserId = userId,
                    DeviceType = DeviceType.WebPush,
                    PushEndpoint = $"https://fcm.googleapis.com/fcm/send/c12h2-{i}-{Guid.NewGuid():N}",
                    PublicKey = ValidP256dh,
                    AuthKey = ValidAuth,
                    IsActive = true,
                    CreatedAt = now.AddDays(-1),
                });
                var outbox = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.WebPush,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"outbox-race-{i}-{Guid.NewGuid():N}",
                    Status = OutboxStatus.Pending,
                    NextAttemptAt = now.AddSeconds(-5),
                    CreatedAt = now.AddSeconds(-5),
                };
                seedDb.NotificationOutbox.Add(outbox);
                await seedDb.SaveChangesAsync();
            }

            await using var wDb = CreatePostgresDb();
            await using var dDb = CreatePostgresDb();
            var txHeldDuringHttp = false;
            var sender = new ObservingWebPushSender(
                () => txHeldDuringHttp |= wDb.Database.CurrentTransaction is not null,
                i % 2 == 0 ? HttpStatusCode.Created : HttpStatusCode.ServiceUnavailable);
            var keyProvider = new PushKeyProvider(wDb, dp, webPushOpts, factory.Clock, NullLogger<PushKeyProvider>.Instance);
            var channels = new INotificationChannel[]
            {
                new InAppNotificationChannel(),
                new WebPushNotificationChannel(wDb, keyProvider, sender, webPushOpts, factory.Clock, NullLogger<WebPushNotificationChannel>.Instance),
            };
            var dispatcher = new OutboxDispatcher(
                wDb,
                new OutboxStore(wDb, factory.Clock),
                channels,
                factory.Clock,
                NullLogger<OutboxDispatcher>.Instance);
            var auth = CreateAuthService(factory.Services, dDb, factory.Clock);

            using var barrier = new CountdownEvent(2);
            var tDispatch = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await dispatcher.DispatchAsync(50, CancellationToken.None);
            });
            var tDel = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth.DeleteAccountAsync(userId, DefaultPassword, CancellationToken.None);
            });

            await Task.WhenAll(tDispatch, tDel).WaitAsync(TimeSpan.FromSeconds(15));
            txHeldDuringHttp.Should().BeFalse("network WebPush HTTP calls must never hold PostgreSQL locks/transactions");
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C12H2_Postgres17_ShowSyncPruning_ConcurrentWith_DeleteAccountAndReminderReconcile_ZeroDeadlocks()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 16, 19, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        factory.Clock.SetUtcNow(now);

        for (var i = 0; i < 6; i++)
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var userId = await RegisterUserAsync(client, $"c12h2-prune-{i}");
            var tvmazeExtId = $"tvmaze-prune-{i}-{Guid.NewGuid():N}";
            var tmdbExtId = $"tmdb-prune-{i}-{Guid.NewGuid():N}";
            Guid showId;

            await using (var seedDb = CreatePostgresDb())
            {
                var show = new Show
                {
                    Title = $"PruneRaceShow-{i}",
                    ShowType = ShowType.Tv,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now.AddDays(-2),
                    UpdatedAt = now.AddDays(-2),
                };
                show.ExternalIds.Add(new ShowExternalId { ShowId = show.Id, Provider = ProviderKind.Tvmaze, ExternalId = tvmazeExtId });
                show.ExternalIds.Add(new ShowExternalId { ShowId = show.Id, Provider = ProviderKind.Tmdb, ExternalId = tmdbExtId });
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep1" };
                var tmdbPlaceholder = EpisodeRelease.Create(ep.Id, "US", now.AddHours(6), true, ProviderKind.Tmdb, Confidence.Low, now);
                ep.Releases.Add(tmdbPlaceholder);
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                seedDb.Shows.Add(show);
                seedDb.UserShows.Add(new UserShow
                {
                    UserId = userId,
                    ShowId = show.Id,
                    TrackingStatus = TrackingStatus.Watching,
                    AddedAt = now.AddDays(-1),
                });
                seedDb.ScheduledNotifications.Add(new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = tmdbPlaceholder.Id,
                    NotificationType = NotificationType.UpcomingReminder,
                    Channel = NotificationChannel.InApp,
                    OffsetMinutes = 30,
                    DueAtUtc = now.AddHours(5.5),
                    ReleaseScheduledAtUtc = tmdbPlaceholder.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Pending,
                    IdempotencyKey = $"prune-rem-{i}-{Guid.NewGuid():N}",
                    CreatedAt = now.AddHours(-1),
                    UpdatedAt = now.AddHours(-1),
                });
                showId = show.Id;
                await seedDb.SaveChangesAsync();
            }

            var tvMazeStub = new SingleShowTvMazeProvider(
                tvmazeExtId,
                new ProviderShowDetails(
                    new ProviderShowSummary(ProviderKind.Tvmaze, tvmazeExtId, $"PruneRaceShow-{i}", null, null, null, null, ShowType.Tv, "running", null, ["Drama"], "US", 10, new Dictionary<ProviderKind, string>()),
                    null,
                    "en",
                    "HBO",
                    [new ProviderSeason(1, "S1", null, null)],
                    [new ProviderEpisode(1, 1, "Ep1", null, 45, null, new ProviderReleaseInfo("US", now.AddHours(6), true, Confidence.High, "HBO", null), "tvmaze:ep1", false)]));

            await using var syncDb = CreatePostgresDb();
            await using var recDb = CreatePostgresDb();
            await using var delDb = CreatePostgresDb();

            var syncReminders = new ReminderScheduler(syncDb, new UserContextLoader(syncDb), factory.Clock, NullLogger<ReminderScheduler>.Instance);
            var syncNotifier = new ReleaseEventNotifier(syncDb, new UserContextLoader(syncDb), factory.Clock, NullLogger<ReleaseEventNotifier>.Instance);
            var showSync = new ShowSyncService(
                syncDb,
                new ProviderRegistry(tvMazeStub, new EmptyTmdbProvider(), new EmptyAniListProvider()),
                syncReminders,
                syncNotifier,
                factory.Clock,
                NullLogger<ShowSyncService>.Instance);

            var recScheduler = new ReminderScheduler(recDb, new UserContextLoader(recDb), factory.Clock, NullLogger<ReminderScheduler>.Instance);
            var auth = CreateAuthService(factory.Services, delDb, factory.Clock);

            using var barrier = new CountdownEvent(3);
            var tSync = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await showSync.SyncShowAsync(showId, CancellationToken.None);
            });
            var tRec = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await recScheduler.ReconcileUserAsync(userId, CancellationToken.None);
            });
            var tDel = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth.DeleteAccountAsync(userId, DefaultPassword, CancellationToken.None);
            });

            await Task.WhenAll(tSync, tRec, tDel).WaitAsync(TimeSpan.FromSeconds(15));
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C12H2_Postgres17_CleanupStore_ConcurrentWith_DeleteAccount_ZeroDeadlocksAndCompletesCleanly()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 16, 19, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        factory.Clock.SetUtcNow(now);

        for (var i = 0; i < 6; i++)
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var deletedUserId = await RegisterUserAsync(client, $"c12h2-cln-del-{i}");
            var survivingUserId = await RegisterUserAsync(client, $"c12h2-cln-keep-{i}");
            var oldDate = now.AddDays(-200);

            var survivingOldOutboxId = Guid.Empty;
            Guid survivingRecentHistoryId;

            await using (var seedDb = CreatePostgresDb())
            {
                var show = new Show
                {
                    Title = $"CleanupRaceShow-{i}-{Guid.NewGuid():N}",
                    ShowType = ShowType.Tv,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = oldDate,
                    UpdatedAt = oldDate,
                };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep1" };
                var rel = EpisodeRelease.Create(ep.Id, "US", oldDate, true, ProviderKind.Tvmaze, Confidence.High, oldDate);
                ep.Releases.Add(rel);
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                seedDb.Shows.Add(show);

                foreach (var uid in new[] { deletedUserId, survivingUserId })
                {
                    seedDb.RefreshTokens.Add(new RefreshToken
                    {
                        UserId = uid,
                        FamilyId = Guid.NewGuid(),
                        TokenHash = $"hash-{uid}-{i}-{Guid.NewGuid():N}",
                        ExpiresAt = oldDate,
                        CreatedAt = oldDate,
                    });
                    seedDb.NotificationDevices.Add(new NotificationDevice
                    {
                        UserId = uid,
                        DeviceType = DeviceType.WebPush,
                        PushEndpoint = $"https://fcm.googleapis.com/fcm/send/inactive-{uid}-{i}",
                        PublicKey = ValidP256dh,
                        AuthKey = ValidAuth,
                        IsActive = false,
                        CreatedAt = oldDate,
                        LastUsedAt = oldDate,
                    });
                    seedDb.ScheduledNotifications.Add(new ScheduledNotification
                    {
                        UserId = uid,
                        EpisodeReleaseId = rel.Id,
                        NotificationType = NotificationType.Aired,
                        Channel = NotificationChannel.InApp,
                        DueAtUtc = oldDate,
                        ReleaseScheduledAtUtc = oldDate,
                        Status = ScheduledNotificationStatus.Sent,
                        IdempotencyKey = $"cln-sn-{uid}-{i}-{Guid.NewGuid():N}",
                        CreatedAt = oldDate,
                        UpdatedAt = oldDate,
                        ProcessedAt = oldDate,
                    });
                    var oldOutbox = new NotificationOutboxMessage
                    {
                        UserId = uid,
                        EpisodeReleaseId = rel.Id,
                        ShowId = show.Id,
                        NotificationType = NotificationType.Aired,
                        Channel = NotificationChannel.InApp,
                        Payload = NotificationComposer.Test("en").Serialize(),
                        IdempotencyKey = $"cln-outbox-{uid}-{i}-{Guid.NewGuid():N}",
                        Status = OutboxStatus.Processed,
                        NextAttemptAt = oldDate,
                        CreatedAt = oldDate,
                        ProcessedAt = oldDate,
                    };
                    seedDb.NotificationOutbox.Add(oldOutbox);
                    if (uid == survivingUserId)
                    {
                        survivingOldOutboxId = oldOutbox.Id;
                    }

                    seedDb.NotificationHistory.Add(new NotificationHistoryEntry
                    {
                        UserId = uid,
                        OutboxId = oldOutbox.Id,
                        EpisodeReleaseId = rel.Id,
                        ShowId = show.Id,
                        NotificationType = NotificationType.Aired,
                        Channel = NotificationChannel.InApp,
                        Title = "Old",
                        Body = "Old",
                        SentAt = oldDate,
                        DeliveryStatus = DeliveryStatus.Delivered,
                    });
                }

                var freshOutbox = new NotificationOutboxMessage
                {
                    UserId = survivingUserId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.InApp,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"cln-fresh-{i}-{Guid.NewGuid():N}",
                    Status = OutboxStatus.Processed,
                    NextAttemptAt = now,
                    CreatedAt = now,
                    ProcessedAt = now,
                };
                seedDb.NotificationOutbox.Add(freshOutbox);
                var freshHistory = new NotificationHistoryEntry
                {
                    UserId = survivingUserId,
                    OutboxId = freshOutbox.Id,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.InApp,
                    Title = "Fresh",
                    Body = "Fresh",
                    SentAt = now,
                    DeliveryStatus = DeliveryStatus.Delivered,
                };
                survivingRecentHistoryId = freshHistory.Id;
                seedDb.NotificationHistory.Add(freshHistory);
                await seedDb.SaveChangesAsync();
            }

            await using var cDb = CreatePostgresDb();
            await using var dDb = CreatePostgresDb();
            var cleanup = new CleanupService(new CleanupStore(cDb), factory.Clock, NullLogger<CleanupService>.Instance);
            var auth = CreateAuthService(factory.Services, dDb, factory.Clock);

            using var barrier = new CountdownEvent(2);
            var tCleanup = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await cleanup.CleanupAsync(CancellationToken.None);
            });
            var tDel = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth.DeleteAccountAsync(deletedUserId, DefaultPassword, CancellationToken.None);
            });

            await Task.WhenAll(tCleanup, tDel).WaitAsync(TimeSpan.FromSeconds(15));
            await AssertNoOrphanedUserDataAsync(factory, deletedUserId);

            await using var verifyDb = CreatePostgresDb();
            (await verifyDb.NotificationDevices.AsNoTracking()
                .CountAsync(d => d.UserId == survivingUserId && !d.IsActive)).Should().Be(0);
            (await verifyDb.ScheduledNotifications.AsNoTracking()
                .CountAsync(s => s.UserId == survivingUserId && s.UpdatedAt < now.AddDays(-90))).Should().Be(0);
            (await verifyDb.NotificationHistory.AsNoTracking()
                .CountAsync(h => h.UserId == survivingUserId && h.SentAt < now.AddDays(-180))).Should().Be(0);
            (await verifyDb.NotificationOutbox.AsNoTracking()
                .AnyAsync(o => o.Id == survivingOldOutboxId)).Should().BeFalse();
            (await verifyDb.NotificationHistory.AsNoTracking()
                .AnyAsync(h => h.Id == survivingRecentHistoryId)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task C12H3_Postgres17_OutboxDispatcher_SlowWorkerCannotOverwriteRowAfterReclaimTransitionsToPending_ScheduleRetryAndReleaseClaims()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var clock = factory.Clock;
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 16, 20, 0, 0, TimeSpan.Zero));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var userId = await RegisterUserAsync(client, "c12h3-pending-guard");

        // Part A: ScheduleRetry path (DispatchOneAsync.finalTx) — Worker B reclaims msgA after lease expiry and schedules retry (Pending).
        Guid snAId, msgAId;
        var nowA = clock.GetUtcNow();
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Pending Guard Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = nowA, UpdatedAt = nowA };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", nowA.AddHours(-1), true, ProviderKind.Tvmaze, Confidence.High, nowA);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = show.Id,
                TrackingStatus = TrackingStatus.Watching,
                AddedAt = nowA,
            });

            var snA = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                DueAtUtc = nowA.AddMinutes(-1),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Enqueued,
                IdempotencyKey = $"c12h3-pg-guard-a-{Guid.NewGuid():N}",
                CreatedAt = nowA.AddMinutes(-1),
                UpdatedAt = nowA,
            };
            db.ScheduledNotifications.Add(snA);
            var msgA = new NotificationOutboxMessage
            {
                UserId = userId,
                ScheduledNotificationId = snA.Id,
                EpisodeReleaseId = rel.Id,
                ShowId = show.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"c12h3-pg-outbox-a-{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = 0,
                NextAttemptAt = nowA,
                CreatedAt = nowA,
            };
            db.NotificationOutbox.Add(msgA);
            await db.SaveChangesAsync();
            snAId = snA.Id;
            msgAId = msgA.Id;
        }

        var partAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partAFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var workerADbA = CreatePostgresDb();
        var workerADispatcherA = new OutboxDispatcher(
            workerADbA,
            new OutboxStore(workerADbA, clock),
            [new BlockingControllableInAppChannel(() => partAStarted.TrySetResult(), () => partAFinish.Task, new ChannelDeliveryResult(null, DeliveryStatus.Delivered, false, null))],
            clock,
            NullLogger<OutboxDispatcher>.Instance);

        var workerATaskA = workerADispatcherA.DispatchAsync(10, CancellationToken.None);
        await partAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Advance past Worker A's 5m lease; Worker B reclaims msgA (RetryCount=1) and hits transient failure -> ScheduleRetry (Pending, RetryCount=2).
        clock.Advance(OutboxDispatcher.Lease + TimeSpan.FromMinutes(1));
        await using (var workerBDbA = CreatePostgresDb())
        {
            var workerBDispatcherA = new OutboxDispatcher(
                workerBDbA,
                new OutboxStore(workerBDbA, clock),
                [new BlockingControllableInAppChannel(null, () => Task.CompletedTask, new ChannelDeliveryResult(null, DeliveryStatus.Failed, true, "worker-b-transient"))],
                clock,
                NullLogger<OutboxDispatcher>.Instance);
            _ = await workerBDispatcherA.DispatchAsync(10, CancellationToken.None);
        }

        // Slow Worker A finishes delivery and attempts finalTx commit: must NOT overwrite Worker B's Pending retry state.
        partAFinish.TrySetResult();
        await workerATaskA.WaitAsync(TimeSpan.FromSeconds(5));

        await using (var verifyDbA = CreatePostgresDb())
        {
            var msgAAfter = await verifyDbA.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == msgAId);
            var snAAfter = await verifyDbA.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snAId);
            msgAAfter.Status.Should().Be(OutboxStatus.Pending);
            msgAAfter.RetryCount.Should().Be(2);
            msgAAfter.LastError.Should().Contain("worker-b-transient");
            msgAAfter.ProcessedAt.Should().BeNull();
            snAAfter.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
        }

        // Part B: ReleaseClaimsAsync within +1s slack edge case (PersistPoisonFailureAsync) —
        // Worker B reclaims msgB and releases its claim back to Pending with NextAttemptAt <= Worker A's maxExpectedLeaseExpiry.
        var nowB = clock.GetUtcNow().AddMinutes(10);
        clock.SetUtcNow(nowB);
        Guid msgBId;
        using (var seedScopeB = factory.Services.CreateScope())
        {
            var db = seedScopeB.ServiceProvider.GetRequiredService<AppDbContext>();
            var msgB = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, nowB);
            db.NotificationOutbox.Add(msgB);
            await db.SaveChangesAsync();
            msgBId = msgB.Id;
        }

        var partBStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partBFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workerADbBOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new FailNotificationHistorySaveInterceptor())
            .Options;
        await using var workerADbB = new AppDbContext(workerADbBOptions);
        var workerADispatcherB = new OutboxDispatcher(
            workerADbB,
            new OutboxStore(workerADbB, clock),
            [new BlockingControllableInAppChannel(() => partBStarted.TrySetResult(), () => partBFinish.Task, new ChannelDeliveryResult(null, DeliveryStatus.Delivered, false, null))],
            clock,
            NullLogger<OutboxDispatcher>.Instance);

        var workerATaskB = workerADispatcherB.DispatchAsync(10, CancellationToken.None);
        await partBStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Advance just 200ms past Worker A's 5m lease so Worker B reclaims msgB (RetryCount=1),
        // then advance 300ms and release msgB back to Pending at nowB + 5m + 500ms (still <= Worker A's +1s maxExpectedLeaseExpiry!).
        clock.Advance(OutboxDispatcher.Lease + TimeSpan.FromMilliseconds(200));
        DateTimeOffset expectedReleasedNextAttempt;
        await using (var workerBDbB = CreatePostgresDb())
        {
            var workerBStore = new OutboxStore(workerBDbB, clock);
            var workerBClaimed = await workerBStore.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
            workerBClaimed.Should().Contain(msgBId);

            clock.Advance(TimeSpan.FromMilliseconds(300));
            expectedReleasedNextAttempt = clock.GetUtcNow();
            var workerBMaxExpectedExpiry = expectedReleasedNextAttempt.Add(OutboxDispatcher.Lease).AddSeconds(1);
            await workerBStore.ReleaseClaimsAsync([msgBId], workerBMaxExpectedExpiry, CancellationToken.None);
        }

        // Slow Worker A finishes delivery, hits history SaveChanges failure, and invokes PersistPoisonFailureAsync:
        // must see Status != Processing and abort without incrementing RetryCount or setting LastError.
        partBFinish.TrySetResult();
        await workerATaskB.WaitAsync(TimeSpan.FromSeconds(5));

        await using var verifyDbB = CreatePostgresDb();
        var msgBAfter = await verifyDbB.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == msgBId);
        msgBAfter.Status.Should().Be(OutboxStatus.Pending);
        msgBAfter.RetryCount.Should().Be(1);
        msgBAfter.LastError.Should().BeNull();
        Math.Abs((msgBAfter.NextAttemptAt - expectedReleasedNextAttempt).TotalMilliseconds).Should().BeLessThan(1.0);
    }

    private sealed class BlockingControllableInAppChannel(
        Action? onStart,
        Func<Task> waitAsync,
        ChannelDeliveryResult result) : INotificationChannel
    {
        public NotificationChannel Channel => NotificationChannel.InApp;

        public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
            NotificationOutboxMessage message,
            NotificationPayload payload,
            IReadOnlySet<Guid> alreadyDeliveredDevices,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            onStart?.Invoke();
            await waitAsync().ConfigureAwait(false);
            yield return result;
        }
    }

    private sealed class FailNotificationHistorySaveInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null &&
                eventData.Context.ChangeTracker.Entries<NotificationHistoryEntry>().Any())
            {
                throw new DbUpdateException("worker-a-history-boom");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ObservingWebPushSender(Action onSend, HttpStatusCode statusCode) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(
            NotificationDevice device,
            string payloadJson,
            string topic,
            VapidAuthentication vapid,
            CancellationToken ct)
        {
            onSend();
            return Task.FromResult(statusCode);
        }
    }

    private sealed class SingleShowTvMazeProvider(string expectedId, ProviderShowDetails details) : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult<ProviderShowDetails?>(string.Equals(externalId, expectedId, StringComparison.Ordinal) ? details : null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class EmptyTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class EmptyAniListProvider : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
