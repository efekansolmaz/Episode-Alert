using System.Data.Common;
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
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class ReleaseVerificationAndOutboxIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task ReleaseVerification_DoesNotStarve_Behind_120_UnconfirmedOrDateOnly_TmdbReleases()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var tvMazeStub = new StubTvMazeProvider();
        var tmdbStub = new StubTmdbProvider();

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        baseFactory.Clock.SetUtcNow(now);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<ITvMazeProvider>();
            services.RemoveAll<ITmdbProvider>();
            services.AddSingleton<ITvMazeProvider>(tvMazeStub);
            services.AddSingleton<ITmdbProvider>(tmdbStub);
        }));

        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"rv-starve-{Guid.NewGuid():N}@example.com");

        Guid targetReleaseId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            // Seed 120 older unconfirmed TMDB releases (60 unfollowed + 60 followed with vote_count == 0 or not yet due)
            for (var i = 0; i < 120; i++)
            {
                var show = new Show
                {
                    Title = $"TMDB Backlog {i}",
                    ShowType = ShowType.Tv,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now.AddDays(-5),
                    UpdatedAt = now.AddDays(-5),
                };
                show.AddExternalId(ProviderKind.Tmdb, (1000 + i).ToString());
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
                // Mix of not-yet-due date-only (6h ago) and recently verified unconfirmed (2 days ago, LastVerifiedAt 10m ago)
                var scheduledAt = i < 60 ? now.AddHours(-6) : now.AddDays(-2);
                var rel = EpisodeRelease.Create(ep.Id, "US", scheduledAt, false, ProviderKind.Tmdb, Confidence.Low, now.AddDays(-3));
                if (i >= 60)
                {
                    rel.MarkVerifiedWithoutChange(now.AddMinutes(-10));
                }
                ep.Releases.Add(rel);
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                db.Shows.Add(show);

                if (i % 2 == 0)
                {
                    db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-3) });
                }

                tmdbStub.Shows[(1000 + i).ToString()] = BuildDetails(
                    ProviderKind.Tmdb,
                    (1000 + i).ToString(),
                    $"TMDB Backlog {i}",
                    new ProviderEpisode(1, 1, "Ep 1", null, 42, DateOnly.FromDateTime(scheduledAt.UtcDateTime),
                        new ProviderReleaseInfo("US", scheduledAt, false, Confidence.Low, null, null),
                        $"tmdb:{1000 + i}:1", HasPostAirEvidence: false));
            }

            // Target followed TVmaze show whose timed episode finished 90m ago (newer than all 120 TMDB rows)
            var targetShow = new Show
            {
                Title = "Target Fresh Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now.AddDays(-1),
            };
            targetShow.AddExternalId(ProviderKind.Tvmaze, "99001");
            var targetSeason = new Season { ShowId = targetShow.Id, SeasonNumber = 1, Name = "S1" };
            var targetEp = new Episode { ShowId = targetShow.Id, SeasonId = targetSeason.Id, SeasonNumber = 1, EpisodeNumber = 4, Name = "Fresh Ep", Runtime = 45 };
            var targetAt = now.AddMinutes(-90);
            var targetRel = EpisodeRelease.Create(targetEp.Id, "US", targetAt, true, ProviderKind.Tvmaze, Confidence.High, now.AddDays(-1));
            targetEp.Releases.Add(targetRel);
            targetShow.Seasons.Add(targetSeason);
            targetShow.Episodes.Add(targetEp);
            db.Shows.Add(targetShow);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = targetShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-1) });
            targetReleaseId = targetRel.Id;

            tvMazeStub.Shows["99001"] = BuildDetails(
                ProviderKind.Tvmaze,
                "99001",
                "Target Fresh Show",
                new ProviderEpisode(1, 4, "Fresh Ep", null, 45, DateOnly.FromDateTime(targetAt.UtcDateTime),
                    new ProviderReleaseInfo("US", targetAt, true, Confidence.High, "ABC", null),
                    "tvmaze:ep:99001", HasPostAirEvidence: false));

            await db.SaveChangesAsync();
        }

        using (var runScope = factory.Services.CreateScope())
        {
            var verifier = runScope.ServiceProvider.GetRequiredService<ReleaseVerificationService>();
            var processed = await verifier.VerifyDueAsync(100, CancellationToken.None);
            processed.Should().BeGreaterThanOrEqualTo(1);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rel = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == targetReleaseId);
            rel.Status.Should().Be(ReleaseStatus.AiredConfirmed);

            var sn = await db.ScheduledNotifications.AsNoTracking()
                .FirstOrDefaultAsync(s => s.EpisodeReleaseId == targetReleaseId && s.NotificationType == NotificationType.Aired);
            sn.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task ReleaseVerification_HybridTvMazeWebChannel_ConfirmsAired_InsteadOfUnknown()
    {
        var now = new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero);
        var airAt = now.AddHours(-2);
        var tvMazeStub = new StubTvMazeProvider();
        tvMazeStub.Shows["88001"] = BuildDetails(
            ProviderKind.Tvmaze,
            "88001",
            "Hybrid Streamer",
            new ProviderEpisode(
                1, 2, "Web Drop", null, 45, DateOnly.FromDateTime(airAt.UtcDateTime),
                new ProviderReleaseInfo("US", airAt, true, Confidence.High, "ABC", null),
                "tvmaze:ep:88001",
                HasPostAirEvidence: false,
                AdditionalReleases: [new ProviderReleaseInfo(RegionCodes.Worldwide, airAt, true, Confidence.High, "Disney+", "Disney+")]));

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        baseFactory.Clock.SetUtcNow(now);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<ITvMazeProvider>();
            services.AddSingleton<ITvMazeProvider>(tvMazeStub);
        }));

        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"rv-hybrid-{Guid.NewGuid():N}@example.com");

        Guid webReleaseId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Hybrid Streamer", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tvmaze, "88001");
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Web Drop", Runtime = 45 };
            var webRelease = EpisodeRelease.Create(ep.Id, RegionCodes.Worldwide, airAt, true, ProviderKind.Tvmaze, Confidence.High, now.AddDays(-1));
            ep.Releases.Add(webRelease);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-1) });
            await db.SaveChangesAsync();
            webReleaseId = webRelease.Id;
        }

        using (var runScope = factory.Services.CreateScope())
        {
            var verifier = runScope.ServiceProvider.GetRequiredService<ReleaseVerificationService>();
            await verifier.VerifyDueAsync(50, CancellationToken.None);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rel = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == webReleaseId);
            rel.Status.Should().Be(ReleaseStatus.AiredConfirmed);
            var sn = await db.ScheduledNotifications.AsNoTracking()
                .FirstOrDefaultAsync(s => s.EpisodeReleaseId == webReleaseId && s.NotificationType == NotificationType.Aired);
            sn.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task ReleaseVerification_NotificationFailure_RollsBack_AiredConfirmed_Atomically()
    {
        var now = new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero);
        var airAt = now.AddHours(-2);
        var tvMazeStub = new StubTvMazeProvider();
        tvMazeStub.Shows["77001"] = BuildDetails(
            ProviderKind.Tvmaze,
            "77001",
            "Atomic Show",
            new ProviderEpisode(1, 1, "Ep 1", null, 40, DateOnly.FromDateTime(airAt.UtcDateTime),
                new ProviderReleaseInfo("US", airAt, true, Confidence.High, "HBO", null),
                "tvmaze:ep:77001", HasPostAirEvidence: false));

        var faultInterceptor = new FailScheduledNotificationInsertInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        baseFactory.Clock.SetUtcNow(now);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<ITvMazeProvider>();
            services.AddSingleton<ITvMazeProvider>(tvMazeStub);
            services.RemoveAll<AppDbContext>();
            foreach (var d in services.Where(s => s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                                                  s.ServiceType == typeof(DbContextOptions) ||
                                                  s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
            {
                services.Remove(d);
            }
            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                    .UseSnakeCaseNamingConvention()
                    .AddInterceptors(faultInterceptor));
        }));

        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"rv-atomic-{Guid.NewGuid():N}@example.com");

        Guid releaseId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Atomic Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tvmaze, "77001");
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = 40 };
            var rel = EpisodeRelease.Create(ep.Id, "US", airAt, true, ProviderKind.Tvmaze, Confidence.High, now.AddDays(-1));
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-1) });
            await db.SaveChangesAsync();
            releaseId = rel.Id;
        }

        // First run: fail during ScheduledNotification insert inside OnReleaseAiredAsync -> entire show tx MUST roll back!
        faultInterceptor.FailNextScheduledInsert = true;
        using (var runScope1 = factory.Services.CreateScope())
        {
            var verifier = runScope1.ServiceProvider.GetRequiredService<ReleaseVerificationService>();
            await verifier.VerifyDueAsync(50, CancellationToken.None);
        }

        using (var checkScope1 = factory.Services.CreateScope())
        {
            var db = checkScope1.ServiceProvider.GetRequiredService<AppDbContext>();
            var rel = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releaseId);
            rel.Status.Should().Be(ReleaseStatus.Scheduled, "a notification persistence failure must roll back AiredConfirmed");
            rel.LastVerifiedAt.Should().BeNull();
            (await db.ScheduledNotifications.CountAsync(s => s.EpisodeReleaseId == releaseId)).Should().Be(0);
        }

        // Second run: fault cleared -> confirms and creates exactly 1 Aired notification.
        using (var runScope2 = factory.Services.CreateScope())
        {
            var verifier = runScope2.ServiceProvider.GetRequiredService<ReleaseVerificationService>();
            await verifier.VerifyDueAsync(50, CancellationToken.None);
        }

        using (var checkScope2 = factory.Services.CreateScope())
        {
            var db = checkScope2.ServiceProvider.GetRequiredService<AppDbContext>();
            var rel = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releaseId);
            rel.Status.Should().Be(ReleaseStatus.AiredConfirmed);
            (await db.ScheduledNotifications.CountAsync(s => s.EpisodeReleaseId == releaseId && s.NotificationType == NotificationType.Aired)).Should().Be(1);
        }
    }

    [Fact]
    public async Task OutboxDispatcher_500CharTitle_DeliversCleanly_And_PoisonPayload_DeadLettersAfterMaxRetries()
    {
        var now = new DateTimeOffset(2026, 12, 3, 18, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        factory.Clock.SetUtcNow(now);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"outbox-poison-{Guid.NewGuid():N}@example.com");

        Guid longTitleMsgId, poisonMsgId, poisonSnId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = new string('Z', 500), ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(-1), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });

            var payload = NotificationComposer.Compose(NotificationType.Aired, "en", show, ep, rel, TimeZoneInfo.Utc, null);
            var longMsg = new NotificationOutboxMessage
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                ShowId = show.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                Payload = payload.Serialize(),
                IdempotencyKey = $"long-title-{Guid.NewGuid():N}",
                NextAttemptAt = now,
                CreatedAt = now,
            };

            var poisonSn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now,
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                IdempotencyKey = $"poison-sn-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            poisonSn.MarkEnqueued(now);
            var poisonMsg = new NotificationOutboxMessage
            {
                UserId = userId,
                ScheduledNotificationId = poisonSn.Id,
                EpisodeReleaseId = rel.Id,
                ShowId = show.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                Payload = "[1, 2, 3]",
                IdempotencyKey = poisonSn.IdempotencyKey,
                NextAttemptAt = now,
                CreatedAt = now,
            };

            db.ScheduledNotifications.Add(poisonSn);
            db.NotificationOutbox.AddRange(longMsg, poisonMsg);
            await db.SaveChangesAsync();

            longTitleMsgId = longMsg.Id;
            poisonMsgId = poisonMsg.Id;
            poisonSnId = poisonSn.Id;
        }

        // First run: 500-char title delivers cleanly; poison message gets RetryCount=1 and exponential NextAttemptAt.
        using (var scope = factory.Services.CreateScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await disp.DispatchAsync(50, CancellationToken.None);
        }

        using (var check1 = factory.Services.CreateScope())
        {
            var db = check1.ServiceProvider.GetRequiredService<AppDbContext>();
            var longRow = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == longTitleMsgId);
            longRow.Status.Should().Be(OutboxStatus.Processed);
            var longHist = await db.NotificationHistory.AsNoTracking().SingleAsync(h => h.OutboxId == longTitleMsgId);
            longHist.Title.Length.Should().Be(500);
            longHist.Title.Should().EndWith(" — S01E01");

            var poisonRow = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == poisonMsgId);
            poisonRow.Status.Should().Be(OutboxStatus.Pending);
            poisonRow.RetryCount.Should().Be(1);
            poisonRow.NextAttemptAt.Should().BeAfter(now);
        }

        // Exhaust remaining retries by advancing past NextAttemptAt each round.
        for (var attempt = 2; attempt <= NotificationOutboxMessage.MaxRetries + 1; attempt++)
        {
            using var readScope = factory.Services.CreateScope();
            var rDb = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cur = await rDb.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == poisonMsgId);
            factory.Clock.SetUtcNow(cur.NextAttemptAt.AddSeconds(1));

            using var dispScope = factory.Services.CreateScope();
            var disp = dispScope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await disp.DispatchAsync(50, CancellationToken.None);
        }

        using (var finalCheck = factory.Services.CreateScope())
        {
            var db = finalCheck.ServiceProvider.GetRequiredService<AppDbContext>();
            var poisonRow = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == poisonMsgId);
            poisonRow.Status.Should().Be(OutboxStatus.Failed);
            poisonRow.RetryCount.Should().Be(NotificationOutboxMessage.MaxRetries + 1);

            var snRow = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == poisonSnId);
            snRow.Status.Should().Be(ScheduledNotificationStatus.Failed);

            // Subsequent store claim must return 0 (no infinite loop).
            var store = finalCheck.ServiceProvider.GetRequiredService<IOutboxStore>();
            var claimed = await store.ClaimBatchAsync(50, OutboxDispatcher.Lease, CancellationToken.None);
            claimed.Should().NotContain(poisonMsgId);
        }
    }

    [Fact]
    public async Task OutboxDispatcher_PermanentDeviceFailure_IsSkippedOnRetry_WhileTransientDeviceSucceeds()
    {
        var now = new DateTimeOffset(2026, 12, 3, 19, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        factory.Clock.SetUtcNow(now);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"outbox-multidev-{Guid.NewGuid():N}@example.com");

        Guid devAId, devBId, outboxId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var devA = new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = "https://push.example.test/dev-a",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now,
            };
            var devB = new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = "https://push.example.test/dev-b",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now.AddSeconds(1),
            };
            db.NotificationDevices.AddRange(devA, devB);

            var outbox = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, now);
            db.NotificationOutbox.Add(outbox);
            await db.SaveChangesAsync();
            devAId = devA.Id;
            devBId = devB.Id;
            outboxId = outbox.Id;
        }

        var scriptedSender = new ScriptedDevicePushSender();
        scriptedSender.Responses["https://push.example.test/dev-a"] = new Queue<HttpStatusCode>([HttpStatusCode.BadRequest]);
        scriptedSender.Responses["https://push.example.test/dev-b"] = new Queue<HttpStatusCode>([HttpStatusCode.ServiceUnavailable, HttpStatusCode.Created]);

        await using var senderFactory = baseFactoryForCustomSender(postgres.ConnectionString, now, scriptedSender);
        // Attempt 1: InApp Delivered, DevA 400 (permanent -> FailureCount=1, history Failed), DevB 503 (transient -> retry scheduled).
        using (var scope1 = senderFactory.Services.CreateScope())
        {
            await scope1.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(50, CancellationToken.None);
        }

        using (var check1 = senderFactory.Services.CreateScope())
        {
            var db = check1.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Pending);
            msg.RetryCount.Should().Be(1);
            senderFactory.Clock.SetUtcNow(msg.NextAttemptAt.AddSeconds(1));
        }

        // Attempt 2: DevA MUST be skipped (called only once total!), DevB succeeds with 201 -> outbox Processed!
        using (var scope2 = senderFactory.Services.CreateScope())
        {
            await scope2.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(50, CancellationToken.None);
        }

        scriptedSender.CallCounts["https://push.example.test/dev-a"].Should().Be(1);
        scriptedSender.CallCounts["https://push.example.test/dev-b"].Should().Be(2);

        using (var finalCheck = senderFactory.Services.CreateScope())
        {
            var db = finalCheck.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Processed);

            var devA = await db.NotificationDevices.AsNoTracking().FirstAsync(d => d.Id == devAId);
            devA.FailureCount.Should().Be(1);
            devA.IsActive.Should().BeTrue();

            var devB = await db.NotificationDevices.AsNoTracking().FirstAsync(d => d.Id == devBId);
            devB.FailureCount.Should().Be(0);
            devB.IsActive.Should().BeTrue();

            var histories = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == outboxId).ToListAsync();
            histories.Should().ContainSingle(h => h.DeviceId == devAId && h.DeliveryStatus == DeliveryStatus.Failed);
            histories.Should().ContainSingle(h => h.DeviceId == devBId && h.DeliveryStatus == DeliveryStatus.Delivered);
        }

        static CustomSenderFactoryWrapper baseFactoryForCustomSender(string connStr, DateTimeOffset clockNow, IWebPushSender sender)
        {
            var root = new EpisodeAlertApiFactory(connStr);
            root.Clock.SetUtcNow(clockNow);
            var host = root.WithWebHostBuilder(b => b.ConfigureServices(s =>
            {
                s.RemoveAll<IWebPushSender>();
                s.AddSingleton(sender);
            }));
            return new CustomSenderFactoryWrapper(root, host, root.Clock);
        }
    }

    [Fact]
    public async Task OutboxDispatcher_InAppDbSaveFailure_AbortsBeforeWebPushDelivery_And_SchedulesRetryCleanly()
    {
        var now = new DateTimeOffset(2026, 12, 3, 19, 30, 0, TimeSpan.Zero);
        var sender = new ScriptedDevicePushSender();
        sender.Responses["https://push.example.test/dev-abort"] = new Queue<HttpStatusCode>([HttpStatusCode.Created]);
        var failInAppInterceptor = new FailFirstHistorySaveInterceptor();

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        baseFactory.Clock.SetUtcNow(now);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<IWebPushSender>();
            services.AddSingleton<IWebPushSender>(sender);
            services.RemoveAll<AppDbContext>();
            foreach (var d in services.Where(s => s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                                                  s.ServiceType == typeof(DbContextOptions) ||
                                                  s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
            {
                services.Remove(d);
            }
            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                    .UseSnakeCaseNamingConvention()
                    .AddInterceptors(failInAppInterceptor));
        }));

        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"outbox-abort-{Guid.NewGuid():N}@example.com");

        Guid outboxId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.NotificationDevices.Add(new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = "https://push.example.test/dev-abort",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now,
            });
            var outbox = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, now);
            db.NotificationOutbox.Add(outbox);
            await db.SaveChangesAsync();
            outboxId = outbox.Id;
        }

        // First attempt: fail InApp NotificationHistory SaveChangesAsync -> MUST abort before calling WebPush sender!
        failInAppInterceptor.FailNext = true;
        using (var run1 = factory.Services.CreateScope())
        {
            var processed = await run1.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(50, CancellationToken.None);
            processed.Should().Be(0);
        }

        sender.CallCounts.GetValueOrDefault("https://push.example.test/dev-abort").Should().Be(0,
            "a DB failure saving InApp history must abort before sending live WebPush requests");

        using (var check1 = factory.Services.CreateScope())
        {
            var db = check1.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Pending);
            msg.RetryCount.Should().Be(1);
            baseFactory.Clock.SetUtcNow(msg.NextAttemptAt.AddSeconds(1));
        }

        // Second attempt: both InApp and WebPush deliver cleanly once.
        using (var run2 = factory.Services.CreateScope())
        {
            var processed = await run2.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(50, CancellationToken.None);
            processed.Should().Be(1);
        }
        sender.CallCounts["https://push.example.test/dev-abort"].Should().Be(1);
    }

    [Fact]
    public async Task OutboxDispatcher_UniqueHistoryConflict_RecoversIdempotently_WithoutChangeTrackerPoisoning()
    {
        var now = new DateTimeOffset(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        factory.Clock.SetUtcNow(now);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"outbox-23505-{Guid.NewGuid():N}@example.com");

        Guid outboxId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var outbox = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
            db.NotificationOutbox.Add(outbox);
            await db.SaveChangesAsync();
            outboxId = outbox.Id;
        }

        // Inject a concurrent winner NotificationHistory row right before OutboxDispatcher's history SaveChanges runs.
        var raceInterceptor = new ConcurrentHistoryInsertInterceptor(postgres.ConnectionString, userId, outboxId, now);
        var dbOpts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(raceInterceptor)
            .Options;

        await using (var raceDb = new AppDbContext(dbOpts))
        {
            var dispatcher = new OutboxDispatcher(
                raceDb,
                new FixedOutboxStore([outboxId]),
                [new InAppNotificationChannel()],
                factory.Clock,
                NullLogger<OutboxDispatcher>.Instance);

            var processed = await dispatcher.DispatchAsync(10, CancellationToken.None);
            processed.Should().Be(1);
        }

        using (var checkScope = factory.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(m => m.Id == outboxId);
            msg.Status.Should().Be(OutboxStatus.Processed);
            (await db.NotificationHistory.CountAsync(h => h.OutboxId == outboxId)).Should().Be(1);
        }
    }

    [Fact]
    public async Task DueNotificationProcessor_DstFallBackQuietHours_DefersToFutureInstant_NotImmediateReclaim()
    {
        // 2027-11-07 06:15 UTC = 01:15 EST (second 01:xx occurrence in America/New_York fall-back).
        // Quiet hours 22:00 - 01:30 must defer to 06:30 UTC (NOT 05:30 UTC in the past).
        var now = new DateTimeOffset(2027, 11, 7, 6, 15, 0, TimeSpan.Zero);
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        factory.Clock.SetUtcNow(now);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"dst-fallback-{Guid.NewGuid():N}@example.com");

        Guid snId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var prefs = await db.UserPreferences.FirstAsync(p => p.UserId == userId);
            prefs.TimeZone = "America/New_York";
            prefs.QuietHoursEnabled = true;
            prefs.QuietHoursStart = new TimeOnly(22, 0);
            prefs.QuietHoursEnd = new TimeOnly(1, 30);

            var show = new Show { Title = "DST Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, now.AddDays(-1));
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-1) });

            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddMinutes(-1),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                IdempotencyKey = $"dst-aired-{Guid.NewGuid():N}",
                CreatedAt = now.AddMinutes(-1),
                UpdatedAt = now.AddMinutes(-1),
            };
            db.ScheduledNotifications.Add(sn);
            await db.SaveChangesAsync();
            snId = sn.Id;
        }

        using (var scope1 = factory.Services.CreateScope())
        {
            var due = scope1.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            await due.ProcessAsync(50, CancellationToken.None);
        }

        using (var checkScope = factory.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sn = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snId);
            sn.Status.Should().Be(ScheduledNotificationStatus.Pending);
            sn.DueAtUtc.Should().Be(new DateTimeOffset(2027, 11, 7, 6, 30, 0, TimeSpan.Zero));
            sn.DueAtUtc.Should().BeAfter(now);

            // Next poll 5 seconds later must claim 0 rows (no spin loop).
            factory.Clock.SetUtcNow(now.AddSeconds(5));
            var store = checkScope.ServiceProvider.GetRequiredService<IScheduledNotificationStore>();
            var claimed = await store.ClaimDueBatchAsync(50, CancellationToken.None);
            claimed.Should().NotContain(snId);
        }
    }

    private sealed class CustomSenderFactoryWrapper(
        EpisodeAlertApiFactory root,
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<EpisodeAlert.API.Controllers.AuthController> host,
        Microsoft.Extensions.Time.Testing.FakeTimeProvider clock) : IAsyncDisposable
    {
        public IServiceProvider Services => host.Services;
        public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock => clock;

        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            await root.DisposeAsync();
        }
    }

    private sealed class FailFirstHistorySaveInterceptor : SaveChangesInterceptor
    {
        public bool FailNext { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FailNext &&
                eventData.Context?.ChangeTracker.Entries<NotificationHistoryEntry>().Any(e => e.State == EntityState.Added) == true)
            {
                FailNext = false;
                throw new DbUpdateException("Simulated non-unique DB failure saving InApp history");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static ProviderShowDetails BuildDetails(ProviderKind kind, string extId, string title, params ProviderEpisode[] episodes)
    {
        var summary = new ProviderShowSummary(
            kind, extId, title, null, null, null, null, ShowType.Tv, "running", null, [], "US", 10, new Dictionary<ProviderKind, string>());
        return new ProviderShowDetails(summary, null, "en", "Network", [new ProviderSeason(1, "S1", null, null)], episodes);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Pipeline Tester", "en", "UTC", "US"),
            Json);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return auth.User.Id;
    }

    private static async Task ResetTablesAsync(IServiceProvider sp)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            TRUNCATE TABLE
                notification_history,
                notification_outbox,
                scheduled_notifications,
                notification_devices,
                reminder_rules,
                notification_preferences,
                user_episode_progress,
                user_shows,
                user_regions,
                user_preferences,
                user_calendar_feeds,
                refresh_tokens,
                episode_source_observations,
                episode_releases,
                episodes,
                seasons,
                platform_availability,
                show_external_ids,
                shows,
                users
            RESTART IDENTITY CASCADE;
            """);
    }

    private sealed class FixedOutboxStore(IReadOnlyList<Guid> ids) : IOutboxStore
    {
        public Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct) =>
            Task.FromResult(ids);
    }

    private sealed class StubTvMazeProvider : ITvMazeProvider
    {
        public Dictionary<string, ProviderShowDetails> Shows { get; } = [];
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult(Shows.GetValueOrDefault(externalId));
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTmdbProvider : ITmdbProvider
    {
        public Dictionary<string, ProviderShowDetails> Shows { get; } = [];
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult(Shows.GetValueOrDefault(externalId));
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
            string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class ScriptedDevicePushSender : IWebPushSender
    {
        public Dictionary<string, Queue<HttpStatusCode>> Responses { get; } = [];
        public Dictionary<string, int> CallCounts { get; } = [];

        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct)
        {
            CallCounts[device.PushEndpoint] = CallCounts.GetValueOrDefault(device.PushEndpoint) + 1;
            var q = Responses[device.PushEndpoint];
            var status = q.Count > 1 ? q.Dequeue() : q.Peek();
            return Task.FromResult(status);
        }
    }

    private sealed class FailScheduledNotificationInsertInterceptor : DbCommandInterceptor
    {
        public bool FailNextScheduledInsert { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfMatched(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfMatched(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void ThrowIfMatched(DbCommand command)
        {
            if (FailNextScheduledInsert &&
                (command.CommandText.Contains("INSERT INTO release_events", StringComparison.OrdinalIgnoreCase) ||
                 command.CommandText.Contains("INSERT INTO scheduled_notifications", StringComparison.OrdinalIgnoreCase)))
            {
                FailNextScheduledInsert = false;
                throw new DbUpdateException("Simulated failure inserting ReleaseEvent or ScheduledNotification");
            }
        }
    }

    private sealed class ConcurrentHistoryInsertInterceptor(
        string connectionString,
        Guid userId,
        Guid outboxId,
        DateTimeOffset now) : SaveChangesInterceptor
    {
        private bool _injected;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_injected &&
                eventData.Context?.ChangeTracker.Entries<NotificationHistoryEntry>().Any(e => e.State == EntityState.Added && e.Entity.OutboxId == outboxId) == true)
            {
                _injected = true;
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync(cancellationToken);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO notification_history
                        (id, user_id, outbox_id, notification_type, channel, device_id, title, body, sent_at, delivery_status)
                    VALUES
                        (@id, @uid, @oid, 'test', 'in_app', NULL, 'Concurrent Winner', 'Body', @now, 'delivered');
                    """;
                cmd.Parameters.AddWithValue("id", Guid.NewGuid());
                cmd.Parameters.AddWithValue("uid", userId);
                cmd.Parameters.AddWithValue("oid", outboxId);
                cmd.Parameters.AddWithValue("now", now);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
