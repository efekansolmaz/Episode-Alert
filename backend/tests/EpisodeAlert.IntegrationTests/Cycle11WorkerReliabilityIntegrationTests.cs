using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class Cycle11WorkerReliabilityIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private static async Task<Guid> RegisterUserAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<EpisodeAlert.API.Controllers.AuthController> factory,
        string prefix)
    {
        using var client = factory.CreateClient();
        var email = $"{prefix}-{Guid.NewGuid():N}@example.com";
        var resp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "C11Tester", "en", "UTC", "US"),
            Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return auth.User.Id;
    }

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for Cycle 11 Task 2 reliability tests");
    }

    [Fact]
    public async Task C10NewH7_Migration_HasNoPendingModelChanges_AndRollsBackAndReappliesCleanlyOnIsolatedDatabase()
    {
        RequireRealPostgres();

        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.HasPendingModelChanges().Should().BeFalse();
        }

        // Verify Up -> Down -> Up on a dedicated temporary DB so shared PostgresFixture tables remain intact.
        var tempDbName = $"c11_mig_{Guid.NewGuid():N}";
        var adminCsb = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        var tempCsb = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = tempDbName };

        await using (var adminConn = new NpgsqlConnection(adminCsb.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{tempDbName}\"", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var opts = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(tempCsb.ConnectionString, b => b.MigrationsHistoryTable("__ef_migrations_history"))
                .UseSnakeCaseNamingConvention()
                .Options;
            await using var tempDb = new AppDbContext(opts);
            await tempDb.Database.MigrateAsync();
            tempDb.Database.HasPendingModelChanges().Should().BeFalse();

            var migrator = tempDb.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync("20261207130039_AddHotPathPerformanceIndexes");
            await migrator.MigrateAsync("20261215102907_AddScheduledNotificationRetryTracking");
            var applied = (await tempDb.Database.GetAppliedMigrationsAsync()).ToList();
            applied.Should().Contain("20261215102907_AddScheduledNotificationRetryTracking");
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var adminConn = new NpgsqlConnection(adminCsb.ConnectionString);
            await adminConn.OpenAsync();
            await using var terminateCmd = new NpgsqlCommand(
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{tempDbName}' AND pid <> pg_backend_pid()",
                adminConn);
            await terminateCmd.ExecuteNonQueryAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{tempDbName}\"", adminConn);
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task C10NewH7_Sanitization_PermanentErrorDeadLetter_AttemptExhaustion_AndCleanup_WorkEndToEndOnPostgres17()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 15, 11, 0, 0, TimeSpan.Zero);

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        baseFactory.Clock.SetUtcNow(now);

        var userId = await RegisterUserAsync(baseFactory, "c11h7");

        Guid sanitizedSnId;
        Guid orphanRecoverSnId;
        Guid orphanExhaustedSnId;
        Guid oldFailedSnId;

        using (var scope = baseFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            // 1. Show + outbox payload sanitization verification against PostgreSQL 17 jsonb (22P05 prevention)
            var show = new Show
            {
                Title = "SanitizedShow🎉",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddMinutes(50), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = show.Id,
                TrackingStatus = TrackingStatus.Watching,
                AddedAt = now.AddDays(-1),
            });

            // Persist a NotificationOutboxMessage built from raw null-byte/unpaired-surrogate inputs directly into PG17 jsonb
            var dirtyTitle = NotificationComposer.FormatEpisodeTitle("Bad\0Title\uD800Show🎉", "S01E01");
            var sanitizedOutbox = new NotificationOutboxMessage
            {
                UserId = userId,
                ShowId = show.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                Payload = new NotificationPayload(dirtyTitle, "Body\0\uDC00Ok🎉", "/shows/1\0", "ep-c11\0", "en\0").Serialize(),
                IdempotencyKey = $"c11-dirty-jsonb-{Guid.NewGuid():N}",
                Status = OutboxStatus.Processed,
                NextAttemptAt = now,
                CreatedAt = now,
                ProcessedAt = now,
            };
            db.NotificationOutbox.Add(sanitizedOutbox);

            var sanitizedSn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddMinutes(-2),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Pending,
                IdempotencyKey = $"c11-sanitized-{Guid.NewGuid():N}",
                CreatedAt = now.AddMinutes(-10),
                UpdatedAt = now.AddMinutes(-10),
            };
            // Crash-recovery case A: orphaned Enqueued row with AttemptCount = 2 < 5 after lease expiry -> recovers
            var orphanRecoverSn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                OffsetMinutes = 60,
                DueAtUtc = now.AddMinutes(-10),
                ReleaseScheduledAtUtc = now.AddMinutes(50),
                Status = ScheduledNotificationStatus.Enqueued,
                AttemptCount = 2,
                IdempotencyKey = $"c11-recover-{Guid.NewGuid():N}",
                CreatedAt = now.AddMinutes(-15),
                UpdatedAt = now.AddMinutes(-6), // > 5m ClaimLease
            };
            // Crash-recovery case B: orphaned Enqueued row with AttemptCount = 5 after lease expiry -> dead-lettered cleanly
            var orphanExhaustedSn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                OffsetMinutes = 30,
                DueAtUtc = now.AddMinutes(-10),
                ReleaseScheduledAtUtc = now.AddMinutes(20),
                Status = ScheduledNotificationStatus.Enqueued,
                AttemptCount = ScheduledNotification.MaxProcessingAttempts,
                IdempotencyKey = $"c11-exhausted-{Guid.NewGuid():N}",
                CreatedAt = now.AddMinutes(-15),
                UpdatedAt = now.AddMinutes(-6),
            };
            // Cleanup eligibility: terminal Failed row older than 90 days
            var oldFailedSn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                OffsetMinutes = 15,
                DueAtUtc = now.AddDays(-120),
                ReleaseScheduledAtUtc = now.AddDays(-120),
                Status = ScheduledNotificationStatus.Failed,
                CancelReason = "max_attempts_exceeded",
                LastError = "old error",
                AttemptCount = 5,
                IdempotencyKey = $"c11-old-failed-{Guid.NewGuid():N}",
                CreatedAt = now.AddDays(-120),
                UpdatedAt = now.AddDays(-100),
                ProcessedAt = now.AddDays(-100),
            };

            sanitizedSnId = sanitizedSn.Id;
            orphanRecoverSnId = orphanRecoverSn.Id;
            orphanExhaustedSnId = orphanExhaustedSn.Id;
            oldFailedSnId = oldFailedSn.Id;

            db.ScheduledNotifications.AddRange(sanitizedSn, orphanRecoverSn, orphanExhaustedSn, oldFailedSn);

            await db.SaveChangesAsync();
        }

        // Run DueNotificationProcessor on real PG17:
        // - ClaimDueBatchAsync dead-letters orphanExhaustedSnId, recovers orphanRecoverSnId (AttemptCount=3), claims sanitizedSnId (AttemptCount=1)
        // - Payload for Bad\0Title\uD800Show🎉 persists safely to jsonb notification_outbox without 22P05 error!
        using (var scope = baseFactory.Services.CreateScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var enqueued = await processor.ProcessAsync(50, CancellationToken.None);
            enqueued.Should().BeGreaterThanOrEqualTo(2);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var exhausted = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == orphanExhaustedSnId);
            exhausted.Status.Should().Be(ScheduledNotificationStatus.Failed);
            exhausted.CancelReason.Should().Be("max_attempts_exceeded");

            var recovered = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == orphanRecoverSnId);
            recovered.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
            recovered.AttemptCount.Should().Be(3);

            var outboxRow = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.IdempotencyKey.StartsWith("c11-dirty-jsonb-"));
            outboxRow.Payload.Should().Contain("BadTitleShow");
            outboxRow.Payload.Should().NotContain("\\u0000");
            (await db.NotificationOutbox.AsNoTracking().AnyAsync(o => o.ScheduledNotificationId == sanitizedSnId)).Should().BeTrue();
            (await db.NotificationOutbox.AsNoTracking().AnyAsync(o => o.ScheduledNotificationId == orphanRecoverSnId)).Should().BeTrue();

            // Verify PostgresException classification: 22P05/22001/23502 are permanent data errors, whereas 23505 unique violations are not.
            db.IsPermanentDataException(new Npgsql.PostgresException("bad jsonb", "ERROR", "ERROR", "22P05")).Should().BeTrue();
            db.IsPermanentDataException(new Npgsql.PostgresException("dup key", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.UniqueViolation)).Should().BeFalse();

            // Cleanup purges old Failed row past 90-day cutoff while keeping recent Failed row
            var cleanup = scope.ServiceProvider.GetRequiredService<CleanupService>();
            await cleanup.CleanupAsync(CancellationToken.None);
            (await db.ScheduledNotifications.AnyAsync(s => s.Id == oldFailedSnId)).Should().BeFalse();
            (await db.ScheduledNotifications.AnyAsync(s => s.Id == orphanExhaustedSnId)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task C10NewH3_OutboxReleaseClaims_AndWebPushFailurePersistence_WorkOnPostgres17()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        var nextPushStatus = HttpStatusCode.TooManyRequests;
        var stubSender = new DelegateWebPushSender((_, _) => Task.FromResult(nextPushStatus));

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["WebPush:MaxConsecutiveTransientFailures"] = "2",
        });
        baseFactory.Clock.SetUtcNow(now);

        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<IWebPushSender>();
            services.AddSingleton<IWebPushSender>(stubSender);
        }));

        var userId = await RegisterUserAsync(factory, "c11h3");

        Guid deviceId;
        Guid outboxId1;
        Guid outboxId2Superseded;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var device = new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = "https://fcm.googleapis.com/fcm/send/pg-test-device",
                PublicKey = "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now,
            };
            db.NotificationDevices.Add(device);
            deviceId = device.Id;

            var m1 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, now);
            var m2 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
            outboxId1 = m1.Id;
            outboxId2Superseded = m2.Id;
            db.NotificationOutbox.AddRange(m1, m2);
            await db.SaveChangesAsync();

            // 1. Verify OutboxStore.ReleaseClaimsAsync only releases rows within expectedLeaseExpiry
            var outboxStore = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
            var claimed = await outboxStore.ClaimBatchAsync(10, TimeSpan.FromMinutes(5), CancellationToken.None);
            claimed.Should().Contain(outboxId1);
            claimed.Should().Contain(outboxId2Superseded);

            var expectedMaxExpiry = now.AddMinutes(5).AddSeconds(1);
            // Simulate another worker reclaiming m2 with a later NextAttemptAt
            await db.NotificationOutbox
                .Where(o => o.Id == outboxId2Superseded)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, now.AddMinutes(12)));

            await outboxStore.ReleaseClaimsAsync([outboxId1, outboxId2Superseded], expectedMaxExpiry, CancellationToken.None);

            var m1After = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId1);
            var m2After = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == outboxId2Superseded);
            m1After.Status.Should().Be(OutboxStatus.Pending);
            m1After.NextAttemptAt.Should().Be(now);
            m2After.Status.Should().Be(OutboxStatus.Processing, "superseded lease must NOT be reset to pending");
            m2After.NextAttemptAt.Should().Be(now.AddMinutes(12));

            // 2. Dispatch m1 -> first attempt 429 increments FailureCount=1 and schedules retry
            var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await dispatcher.DispatchAsync(10, CancellationToken.None);
            var devAfter429 = await db.NotificationDevices.AsNoTracking().FirstAsync(d => d.Id == deviceId);
            devAfter429.FailureCount.Should().Be(1);
            devAfter429.IsActive.Should().BeTrue();
        }

        // Advance past retry backoff (30s) and deliver 201 Created -> FailureCount resets to 0
        baseFactory.Clock.Advance(TimeSpan.FromSeconds(45));
        nextPushStatus = HttpStatusCode.Created;
        using (var scope = factory.Services.CreateScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await dispatcher.DispatchAsync(10, CancellationToken.None);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var devAfterOk = await db.NotificationDevices.AsNoTracking().FirstAsync(d => d.Id == deviceId);
            devAfterOk.FailureCount.Should().Be(0);
            devAfterOk.IsActive.Should().BeTrue();

            // 3. New message hits 2 consecutive 503s -> FailureCount hits threshold (2) and deactivates device in Postgres
            nextPushStatus = HttpStatusCode.ServiceUnavailable;
            var m3 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, baseFactory.Clock.GetUtcNow());
            db.NotificationOutbox.Add(m3);
            await db.SaveChangesAsync();

            await dispatcher.DispatchAsync(10, CancellationToken.None);
            baseFactory.Clock.Advance(TimeSpan.FromSeconds(45));
            await dispatcher.DispatchAsync(10, CancellationToken.None);

            var devDeactivated = await db.NotificationDevices.AsNoTracking().FirstAsync(d => d.Id == deviceId);
            devDeactivated.FailureCount.Should().Be(2);
            devDeactivated.IsActive.Should().BeFalse();
        }
    }

    private sealed class DelegateWebPushSender(Func<NotificationDevice, CancellationToken, Task<HttpStatusCode>> fn) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string payloadJson, string topic, VapidAuthentication vapid, CancellationToken ct) =>
            fn(device, ct);
    }
}
