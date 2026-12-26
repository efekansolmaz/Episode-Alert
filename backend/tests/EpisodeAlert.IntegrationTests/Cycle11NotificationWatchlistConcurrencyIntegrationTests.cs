using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class Cycle11NotificationWatchlistConcurrencyIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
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
        ["RateLimiting:UserImportPermitPerMinute"] = "500",
        ["RateLimiting:NotificationsDevicesPermitPerMinute"] = "500",
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for Cycle 11 Task 3.2 concurrency verification");
    }

    [Fact]
    public async Task A1_ReminderScheduler_ConcurrentReconcile_SerializedByTier2Lock_NeverOverwritesNewerState()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (userId, _, _) = await RegisterWithSessionAsync(client, $"rem-race-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithUpcomingEpisodesAsync(factory, userId, now, episodeCount: 3);

        // Deterministic gate: Reconcile #1 holds Tier 2 ("reminder_reconcile") advisory lock inside its transaction
        // while notification_preferences is updated by another request to Enabled = false, then Reconcile #2 waits on Tier 2.
        // Because #2 executes AFTER #1 commits (reading fresh DB state under Tier 2), final DB state reflects Enabled = false (0 pending).
        var lockAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("LockPending", StringComparison.OrdinalIgnoreCase) ||
                   cmd.CommandText.Contains("scheduled_notifications", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => lockAcquired.TrySetResult(),
            gate: releaseFirst.Task);

        await using var db1 = CreatePostgresDb(staleGate);
        await using var db2 = CreatePostgresDb();
        var sched1 = new ReminderScheduler(db1, new UserContextLoader(db1), factory.Clock, NullLogger<ReminderScheduler>.Instance);
        var sched2 = new ReminderScheduler(db2, new UserContextLoader(db2), factory.Clock, NullLogger<ReminderScheduler>.Instance);

        var t1 = Task.Run(async () =>
        {
            try
            {
                return await sched1.ReconcileUserAsync(userId, CancellationToken.None);
            }
            finally
            {
                lockAcquired.TrySetResult();
            }
        });

        await lockAcquired.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Update NotificationPreferences to disabled outside #1 before #2 runs.
        using (var prefScope = factory.Services.CreateScope())
        {
            var prefDb = prefScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await prefDb.NotificationPreferences.Where(p => p.UserId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        }

        var t2 = Task.Run(() => sched2.ReconcileUserAsync(userId, CancellationToken.None));
        await WaitUntilPostgresAdvisoryWaitAsync(postgres.ConnectionString, TimeSpan.FromSeconds(10));
        t2.IsCompleted.Should().BeFalse("second reconciler must serialize behind Tier 2 reminder_reconcile advisory lock");

        releaseFirst.TrySetResult();
        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(15));

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.ScheduledNotifications.AsNoTracking()
                .CountAsync(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending))
            .Should().Be(0, "newer Enabled=false state must win and stale #1 must never overwrite newer DB state");
    }

    [Fact]
    public async Task A1_ReminderScheduler_Vs_DeleteAccount_AndClaimDueBatch_ZeroDeadlocksAndNeverClobbersEnqueued()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        // Part A: ReconcileUserAsync vs DeleteAccountAsync (Tier 1 FOR SHARE vs FOR UPDATE -> zero 40P01, zero 23503, zero orphans)
        for (var i = 0; i < 4; i++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, _, _) = await RegisterWithSessionAsync(setup, $"rem-del-{i}-{Guid.NewGuid():N}@example.com");
            await SeedShowWithUpcomingEpisodesAsync(factory, userId, now, episodeCount: 2);

            await using var rDb = CreatePostgresDb();
            await using var dDb = CreatePostgresDb();
            var sched = new ReminderScheduler(rDb, new UserContextLoader(rDb), factory.Clock, NullLogger<ReminderScheduler>.Instance);
            var auth = CreateAuthService(factory.Services, dDb, factory.Clock);

            using var barrier = new CountdownEvent(2);
            var tRec = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await sched.ReconcileUserAsync(userId, CancellationToken.None);
            });
            var tDel = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth.DeleteAccountAsync(userId, DefaultPassword, CancellationToken.None);
            });

            await Task.WhenAll(tRec, tDel).WaitAsync(TimeSpan.FromSeconds(15));
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }

        // Part B: ClaimDueBatchAsync concurrent with ReminderScheduler cancelling a reminder must never overwrite Enqueued -> Cancelled
        using var setup2 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (u2, _, _) = await RegisterWithSessionAsync(setup2, $"rem-claim-{Guid.NewGuid():N}@example.com");
        _ = await SeedShowWithUpcomingEpisodesAsync(factory, u2, now, episodeCount: 1, releaseOffsetMinutes: 90);

        using (var initialScope = factory.Services.CreateScope())
        {
            await initialScope.ServiceProvider.GetRequiredService<ReminderScheduler>().ReconcileUserAsync(u2, CancellationToken.None);
        }

        var snId = await GetSinglePendingReminderIdAsync(factory, u2);
        // Advance clock past the reminder's DueAtUtc (now + 30m) so ClaimDueBatchAsync considers it due,
        // then flip preference to disabled so a concurrent ReconcileUserAsync wants to cancel it.
        factory.Clock.Advance(TimeSpan.FromMinutes(35));
        using (var prefScope = factory.Services.CreateScope())
        {
            var pdb = prefScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await pdb.NotificationPreferences.Where(p => p.UserId == u2).ExecuteUpdateAsync(s => s.SetProperty(p => p.Enabled, false));
        }

        await using var claimDb = CreatePostgresDb();
        await using var recDb = CreatePostgresDb();
        var store = new ScheduledNotificationStore(claimDb, factory.Clock);
        var rec = new ReminderScheduler(recDb, new UserContextLoader(recDb), factory.Clock, NullLogger<ReminderScheduler>.Instance);

        using var claimBarrier = new CountdownEvent(2);
        var claimTask = Task.Run(async () =>
        {
            SignalAndWait(claimBarrier);
            return await store.ClaimDueBatchAsync(50, CancellationToken.None);
        });
        var recTask = Task.Run(async () =>
        {
            SignalAndWait(claimBarrier);
            return await rec.ReconcileUserAsync(u2, CancellationToken.None);
        });

        var claimedIds = await claimTask.WaitAsync(TimeSpan.FromSeconds(15));
        await recTask.WaitAsync(TimeSpan.FromSeconds(15));

        using var checkScope = factory.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finalSn = await checkDb.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == snId);
        if (claimedIds.Contains(snId))
        {
            finalSn.Status.Should().Be(ScheduledNotificationStatus.Enqueued,
                "once ClaimDueBatchAsync claimed the row, ReminderScheduler must never overwrite it to Cancelled");
        }
        else
        {
            finalSn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
        }
    }

    [Fact]
    public async Task A2_DueNotificationProcessor_Postgres17_MixedEvaluationFailureAndHealthyBatch_IsolatesPoisonAndEnqueuesHealthy()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (u1, _, _) = await RegisterWithSessionAsync(setup, $"due-iso-1-{Guid.NewGuid():N}@example.com");
        var (u2, _, _) = await RegisterWithSessionAsync(setup, $"due-iso-2-{Guid.NewGuid():N}@example.com");
        var (u3, _, _) = await RegisterWithSessionAsync(setup, $"due-iso-3-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithUpcomingEpisodesAsync(factory, u1, now, episodeCount: 1, releaseOffsetMinutes: 30);

        Guid relId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.UserShows.AddRange(
                new UserShow { UserId = u2, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = u3, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            relId = await db.EpisodeReleases.Where(r => r.Episode!.ShowId == showId).Select(r => r.Id).SingleAsync();

            db.ScheduledNotifications.AddRange(
                new ScheduledNotification
                {
                    UserId = u1,
                    EpisodeReleaseId = relId,
                    NotificationType = NotificationType.UpcomingReminder,
                    Channel = NotificationChannel.InApp,
                    DueAtUtc = now.AddMinutes(-3),
                    ReleaseScheduledAtUtc = now.AddMinutes(30),
                    IdempotencyKey = $"pg-perm-{Guid.NewGuid():N}",
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                new ScheduledNotification
                {
                    UserId = u2,
                    EpisodeReleaseId = relId,
                    NotificationType = NotificationType.UpcomingReminder,
                    Channel = NotificationChannel.InApp,
                    DueAtUtc = now.AddMinutes(-2),
                    ReleaseScheduledAtUtc = now.AddMinutes(30),
                    IdempotencyKey = $"pg-trans-{Guid.NewGuid():N}",
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                new ScheduledNotification
                {
                    UserId = u3,
                    EpisodeReleaseId = relId,
                    NotificationType = NotificationType.UpcomingReminder,
                    Channel = NotificationChannel.InApp,
                    DueAtUtc = now.AddMinutes(-1),
                    ReleaseScheduledAtUtc = now.AddMinutes(30),
                    IdempotencyKey = $"pg-ok-{Guid.NewGuid():N}",
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        using var scope = factory.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
        processor.BeforeEvaluateItem = sn =>
        {
            if (sn.UserId == u1) throw new FormatException("Malformed payload metadata");
            if (sn.UserId == u2) throw new InvalidOperationException("Transient evaluation fault");
        };

        var enqueued = await processor.ProcessAsync(50, CancellationToken.None);
        enqueued.Should().Be(1);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var u1Sn = await verifyDb.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.UserId == u1);
        var u2Sn = await verifyDb.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.UserId == u2);
        var u3Sn = await verifyDb.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.UserId == u3);

        u1Sn.Status.Should().Be(ScheduledNotificationStatus.Failed);
        u1Sn.CancelReason.Should().Be("permanent_data_error");

        u2Sn.Status.Should().Be(ScheduledNotificationStatus.Enqueued, "transient evaluation failure preserves claim/attempt count for lease recovery");
        u2Sn.AttemptCount.Should().Be(1);

        u3Sn.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
        (await verifyDb.NotificationOutbox.CountAsync(o => o.UserId == u3 && o.ScheduledNotificationId == u3Sn.Id)).Should().Be(1);
    }

    [Fact]
    public async Task B1_WatchlistService_ConcurrentFollowUnfollowUpdateAndDeleteAccount_ProducesZeroDeadlocksOrDuplicates()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        for (var round = 0; round < 4; round++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(setup, $"wl-race-{round}-{Guid.NewGuid():N}@example.com");
            var showId = await SeedUnfollowedShowWithReleaseAsync(factory, now);

            using var barrier = new CountdownEvent(4);
            var followTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest<object?>(HttpMethod.Put, $"/api/users/me/shows/{showId}", null, accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var muteTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Patch, $"/api/users/me/shows/{showId}",
                    new UpdateUserShowRequest(IsFavorite: true, TrackingStatus: TrackingStatus.Paused, NotificationsMuted: true),
                    accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var unfollowTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest<object?>(HttpMethod.Delete, $"/api/users/me/shows/{showId}", null, accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var reconcileTask = Task.Run(async () =>
            {
                await using var db = CreatePostgresDb();
                var rec = new ReminderScheduler(db, new UserContextLoader(db), factory.Clock, NullLogger<ReminderScheduler>.Instance);
                SignalAndWait(barrier);
                await rec.ReconcileUserAsync(userId, CancellationToken.None);
            });

            var httpResults = await Task.WhenAll(followTask, muteTask, unfollowTask).WaitAsync(TimeSpan.FromSeconds(15));
            await reconcileTask.WaitAsync(TimeSpan.FromSeconds(15));

            foreach (var r in httpResults)
            {
                ((int)r.StatusCode).Should().BeLessThan(500, "watchlist concurrency must never surface 500 or 40P01");
            }

            // Verify invariants: at most one UserShow row, and if absent or muted/paused then 0 pending reminders.
            using var checkScope = factory.Services.CreateScope();
            var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userShows = await checkDb.UserShows.AsNoTracking().Where(us => us.UserId == userId && us.ShowId == showId).ToListAsync();
            userShows.Count.Should().BeLessThanOrEqualTo(1);
            var isNotifying = userShows.Count == 1 && ShowNotificationPolicy.ShouldNotify(userShows[0].TrackingStatus, userShows[0].NotificationsMuted);
            if (!isNotifying)
            {
                (await checkDb.ScheduledNotifications.AsNoTracking()
                        .CountAsync(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending))
                    .Should().Be(0);
            }
        }

        // Part B: Watchlist Follow/Update/Unfollow concurrent with DeleteAccountAsync -> zero 40P01, zero 500, zero orphans
        for (var round = 0; round < 4; round++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(setup, $"wl-del-{round}-{Guid.NewGuid():N}@example.com");
            var showId = await SeedShowWithUpcomingEpisodesAsync(factory, userId, now, episodeCount: 1, releaseOffsetMinutes: 120);

            using var delBarrier = new CountdownEvent(4);
            var followTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest<object?>(HttpMethod.Put, $"/api/users/me/shows/{showId}", null, accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(delBarrier);
                return await hc.SendAsync(req);
            });
            var updateTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Patch, $"/api/users/me/shows/{showId}",
                    new UpdateUserShowRequest(true, TrackingStatus.Paused, true),
                    accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(delBarrier);
                return await hc.SendAsync(req);
            });
            var unfollowTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest<object?>(HttpMethod.Delete, $"/api/users/me/shows/{showId}", null, accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(delBarrier);
                return await hc.SendAsync(req);
            });
            var deleteAccountTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Delete, "/api/users/me", new DeleteAccountRequest(DefaultPassword), accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(delBarrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(followTask, updateTask, unfollowTask, deleteAccountTask).WaitAsync(TimeSpan.FromSeconds(15));
            results.Should().OnlyContain(r => (int)r.StatusCode < 500);
            results[3].StatusCode.Should().Be(HttpStatusCode.NoContent);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task A1_NotificationSettings_UpdateAndDeleteRule_Vs_ReminderScheduler_UsesDagLocksAndZeroDeadlocks()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        for (var round = 0; round < 4; round++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(setup, $"rule-dag-{round}-{Guid.NewGuid():N}@example.com");
            await SeedShowWithUpcomingEpisodesAsync(factory, userId, now, episodeCount: 2, releaseOffsetMinutes: 180);

            Guid ruleId;
            using (var scope = factory.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<ReminderScheduler>().ReconcileUserAsync(userId, CancellationToken.None);
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                ruleId = await db.ReminderRules.AsNoTracking().Where(r => r.UserId == userId).Select(r => r.Id).SingleAsync();
            }

            using var barrier = new CountdownEvent(3);
            var updateRuleTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Put, $"/api/notifications/rules/{ruleId}",
                    new ReminderRuleRequest(30, false, NotificationChannel.InApp), accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var deleteRuleTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest<object?>(HttpMethod.Delete, $"/api/notifications/rules/{ruleId}",
                    null, accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var reconcileTask = Task.Run(async () =>
            {
                await using var db = CreatePostgresDb();
                var rec = new ReminderScheduler(db, new UserContextLoader(db), factory.Clock, NullLogger<ReminderScheduler>.Instance);
                SignalAndWait(barrier);
                return await rec.ReconcileUserAsync(userId, CancellationToken.None);
            });

            var httpResults = await Task.WhenAll(updateRuleTask, deleteRuleTask).WaitAsync(TimeSpan.FromSeconds(15));
            await reconcileTask.WaitAsync(TimeSpan.FromSeconds(15));
            httpResults.Should().OnlyContain(r => (int)r.StatusCode < 500);

            using var verifyScope = factory.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await verifyDb.ScheduledNotifications.AsNoTracking()
                    .CountAsync(s => s.UserId == userId && s.ReminderRuleId == ruleId && s.Status == ScheduledNotificationStatus.Pending))
                .Should().Be(0, "disabled or deleted rule must leave zero pending reminders after DAG-ordered reconciliation");
        }
    }

    [Fact]
    public async Task B2_MarkWatchedUpTo_Vs_MarkSeasonWatched_Vs_UserImport_ReversedOrderInputs_ZeroDeadlocksAndExactCounts()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        for (var round = 0; round < 3; round++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, _, _) = await RegisterWithSessionAsync(setup, $"b2-order-{round}-{Guid.NewGuid():N}@example.com");
            var showId = await SeedShowWithUpcomingEpisodesAsync(factory, userId, now, episodeCount: 8);

            List<(Guid Id, int EpisodeNumber)> episodes;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                episodes = await db.Episodes.AsNoTracking()
                    .Where(e => e.ShowId == showId)
                    .OrderByDescending(e => e.Id) // deliberately reversed input order
                    .Select(e => new { e.Id, e.EpisodeNumber })
                    .ToListAsync()
                    .ContinueWith(t => t.Result.Select(x => (x.Id, x.EpisodeNumber)).ToList());
            }

            var targetEp = episodes.First(e => e.EpisodeNumber == 8).Id;
            var importReq = new UserImportRequest(
                1,
                [new ImportShowItemDto(showId, null, TrackingStatus.Watching, true, false, now, null)],
                episodes.Select(e => new ImportWatchedEpisodeDto(e.Id, showId, 1, e.EpisodeNumber, now)).ToList());

            await using var db1 = CreatePostgresDb();
            await using var db2 = CreatePostgresDb();
            await using var db3 = CreatePostgresDb();
            var prog1 = CreateProgressService(db1, userId, factory.Clock);
            var prog2 = CreateProgressService(db2, userId, factory.Clock);
            var imp3 = CreateUserImportService(db3, userId, factory.Clock);

            using var barrier = new CountdownEvent(3);
            var tUpTo = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await prog1.MarkWatchedUpToAsync(showId, new MarkWatchedUpToRequest(targetEp, now), CancellationToken.None);
            });
            var tSeason = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await prog2.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(now), CancellationToken.None);
            });
            var tImport = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await imp3.ImportAsync(importReq, dryRun: false, CancellationToken.None);
            });

            await Task.WhenAll(tUpTo, tSeason, tImport).WaitAsync(TimeSpan.FromSeconds(15));

            using var verifyScope = factory.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await verifyDb.UserEpisodeProgress.AsNoTracking()
                    .CountAsync(p => p.UserId == userId && p.IsWatched))
                .Should().Be(8);
        }
    }

    [Fact]
    public async Task B3_DeleteDevice_Vs_RegisterDevice_AndInFlightWebPushDelivery_ZeroConcurrencyErrorsAndZeroResurrection()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        // Part A: Cross-user RegisterDevice race on same endpoint + DeleteDeviceAsync
        for (var i = 0; i < 4; i++)
        {
            using var c1 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var c2 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (u1, t1, rc1) = await RegisterWithSessionAsync(c1, $"dev-a-{i}-{Guid.NewGuid():N}@example.com");
            var (_, t2, rc2) = await RegisterWithSessionAsync(c2, $"dev-b-{i}-{Guid.NewGuid():N}@example.com");
            var endpoint = $"https://push.example.test/b3-xfer/{i}/{Guid.NewGuid():N}";
            var regBody = new RegisterDeviceRequest(DeviceType.WebPush, endpoint, new PushKeysDto(ValidP256dh, ValidAuth), "Xfer/1.0");

            var initReq = CreateAuthedJsonRequest(HttpMethod.Post, "/api/notifications/devices", regBody, t1, rc1, includeCsrf: true);
            var initRes = await c1.SendAsync(initReq);
            initRes.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
            var created = (await initRes.Content.ReadFromJsonAsync<DeviceDto>(Json))!;

            using var barrier = new CountdownEvent(3);
            var delA = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest<object?>(HttpMethod.Delete, $"/api/notifications/devices/{created.Id}", null, t1, rc1, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var regA = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Post, "/api/notifications/devices", regBody, t1, rc1, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var regB = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Post, "/api/notifications/devices", regBody, t2, rc2, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delA, regA, regB).WaitAsync(TimeSpan.FromSeconds(15));
            results.Should().OnlyContain(r => (int)r.StatusCode < 500);

            // Also race two users registering a BRAND-NEW endpoint simultaneously (exercises isNewDevice 23505 savepoint/rollback retry cleanly)
            var brandNewEp = $"https://push.example.test/b3-new/{i}/{Guid.NewGuid():N}";
            var newRegBody = new RegisterDeviceRequest(DeviceType.WebPush, brandNewEp, new PushKeysDto(ValidP256dh, ValidAuth), "NewRace/1.0");
            using var newBarrier = new CountdownEvent(2);
            var newA = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Post, "/api/notifications/devices", newRegBody, t1, rc1, includeCsrf: true);
                SignalAndWait(newBarrier);
                return await hc.SendAsync(req);
            });
            var newB = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Post, "/api/notifications/devices", newRegBody, t2, rc2, includeCsrf: true);
                SignalAndWait(newBarrier);
                return await hc.SendAsync(req);
            });
            var newResults = await Task.WhenAll(newA, newB).WaitAsync(TimeSpan.FromSeconds(15));
            newResults.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.Created);
        }

        // Part B: Pause Web Push HTTP send mid-delivery (both 503 transient and 201 delivered) while DeleteDeviceAsync deletes the device
        // -> OutboxDispatcher completes with zero DbUpdateConcurrencyException, zero resurrection, and OutboxStatus.Processed.
        using var pushSetup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (pushUser, pushTok, pushCookie) = await RegisterWithSessionAsync(pushSetup, $"push-del-{Guid.NewGuid():N}@example.com");

        foreach (var simulatedStatus in new[] { HttpStatusCode.ServiceUnavailable, HttpStatusCode.Created })
        {
            var pushEp = $"https://push.example.test/b3-live/{simulatedStatus}/{Guid.NewGuid():N}";
            var pushInitRes = await pushSetup.SendAsync(CreateAuthedJsonRequest(
                HttpMethod.Post,
                "/api/notifications/devices",
                new RegisterDeviceRequest(DeviceType.WebPush, pushEp, new PushKeysDto(ValidP256dh, ValidAuth), "LiveGate/1.0"),
                pushTok,
                pushCookie,
                includeCsrf: true));
            pushInitRes.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
            var pushDev = (await pushInitRes.Content.ReadFromJsonAsync<DeviceDto>(Json))!;

            var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gatedSender = new GatedWebPushSender(async _ =>
            {
                sendEntered.TrySetResult();
                await releaseSend.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return simulatedStatus;
            });

            await using var pushFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            {
                services.RemoveAll<IWebPushSender>();
                services.AddSingleton<IWebPushSender>(gatedSender);
            }));

            Guid outboxId;
            using (var seedScope = pushFactory.Services.CreateScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var msg = DueNotificationProcessor.CreateTest(pushUser, "en", NotificationChannel.WebPush, now);
                db.NotificationOutbox.Add(msg);
                await db.SaveChangesAsync();
                outboxId = msg.Id;
            }

            var dispatchTask = Task.Run(async () =>
            {
                using var scope = pushFactory.Services.CreateScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                return await dispatcher.DispatchAsync(50, CancellationToken.None);
            });

            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var delResp = await pushSetup.SendAsync(CreateAuthedJsonRequest<object?>(
                HttpMethod.Delete, $"/api/notifications/devices/{pushDev.Id}", null, pushTok, pushCookie, includeCsrf: true));
            delResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

            releaseSend.TrySetResult();
            var dispatched = await dispatchTask.WaitAsync(TimeSpan.FromSeconds(15));
            dispatched.Should().BeGreaterThanOrEqualTo(1);

            using var postCheck = pushFactory.Services.CreateScope();
            var postDb = postCheck.ServiceProvider.GetRequiredService<AppDbContext>();
            (await postDb.NotificationDevices.AsNoTracking().CountAsync(d => d.Id == pushDev.Id))
                .Should().Be(0, "in-flight WebPush delivery must never resurrect a deleted device");
            (await postDb.NotificationOutbox.AsNoTracking().SingleAsync(o => o.Id == outboxId))
                .Status.Should().Be(OutboxStatus.Processed, "InApp succeeded and deleted WebPush device must never stall or loop");
        }
    }

    [Fact]
    public async Task C_ReleaseVerificationAndShowSync_RunFanOutOutsideTransaction_RecoverFailedEvent_AndHandleDeleteAccountRace()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var airAt = now.AddMinutes(-90);
        var txOpenDuringFanOut = false;

        var fanOutMonitor = new FanOutTransactionObserverInterceptor(hasOpenTx =>
        {
            if (hasOpenTx) txOpenDuringFanOut = true;
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        baseFactory.Clock.SetUtcNow(now);

        var tvMazeStub = new DynamicTvMazeProvider();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITvMazeProvider>();
                services.AddSingleton<ITvMazeProvider>(tvMazeStub);
                foreach (var d in services.Where(s =>
                             s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                             s.ServiceType == typeof(DbContextOptions) ||
                             s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
                {
                    services.Remove(d);
                }
                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention()
                           .AddInterceptors(fanOutMonitor));
            }));

        using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (u1, _, _) = await RegisterWithSessionAsync(setup, $"c-fan-1-{Guid.NewGuid():N}@example.com");
        var (u2, _, _) = await RegisterWithSessionAsync(setup, $"c-fan-2-{Guid.NewGuid():N}@example.com");

        Guid showId, relId;
        var extId = $"c11-tvm-{Guid.NewGuid():N}";
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Post-Commit FanOut Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now.AddDays(-1), UpdatedAt = now.AddDays(-1) };
            show.AddExternalId(ProviderKind.Tvmaze, extId);
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot", Runtime = 45 };
            var rel = EpisodeRelease.Create(ep.Id, "US", airAt, true, ProviderKind.Tvmaze, Confidence.High, now.AddDays(-1));
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.AddRange(
                new UserShow { UserId = u1, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = u2, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
            showId = show.Id;
            relId = rel.Id;
        }

        tvMazeStub.Details[extId] = new ProviderShowDetails(
            new ProviderShowSummary(ProviderKind.Tvmaze, extId, "Post-Commit FanOut Show", null, null, null, null, ShowType.Tv, "running", null, [], "US", 20, new Dictionary<ProviderKind, string>()),
            null, "en", "HBO", [],
            [
                new ProviderEpisode(1, 1, "Pilot", null, 45, DateOnly.FromDateTime(airAt.UtcDateTime),
                    new ProviderReleaseInfo("US", airAt, true, Confidence.High, "HBO", null), $"tvm:{extId}:1:1", false, "Ended"),
            ]);

        // Part A: Inject transient fault on notification_preferences read during post-commit fan-out.
        // EpisodeRelease confirmation + durable ReleaseEvent MUST still commit!
        fanOutMonitor.InjectOneFanOutFailure = true;
        using (var runScope = factory.Services.CreateScope())
        {
            var verifier = runScope.ServiceProvider.GetRequiredService<ReleaseVerificationService>();
            var count = await verifier.VerifyDueAsync(50, CancellationToken.None);
            count.Should().Be(1);
        }

        txOpenDuringFanOut.Should().BeFalse("ReleaseEventNotifier follower lookups must never execute inside an open transaction");

        using (var checkScope = factory.Services.CreateScope())
        {
            var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await checkDb.EpisodeReleases.AsNoTracking().SingleAsync(r => r.Id == relId))
                .Status.Should().Be(ReleaseStatus.AiredConfirmed, "source release transition must stay committed even when post-commit fan-out fails");
            var stagedEvent = await checkDb.ReleaseEvents.AsNoTracking().SingleAsync(e => e.EpisodeReleaseId == relId);
            stagedEvent.Status.Should().Be(ReleaseEventStatus.Pending);
            stagedEvent.AttemptCount.Should().Be(1);
        }

        // Part B: Recovery poll executes after backoff, while concurrent DeleteAccount races one of the followers (u2).
        baseFactory.Clock.Advance(TimeSpan.FromSeconds(45));
        await using var delDb = CreatePostgresDb();
        using var recScope = factory.Services.CreateScope();
        var notifier = recScope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
        var auth = CreateAuthService(factory.Services, delDb, baseFactory.Clock);

        using var recDelBarrier = new CountdownEvent(2);
        var recoveryTask = Task.Run(async () =>
        {
            SignalAndWait(recDelBarrier);
            return await notifier.ProcessPendingEventsAsync(50, CancellationToken.None);
        });
        var delTask = Task.Run(async () =>
        {
            SignalAndWait(recDelBarrier);
            await auth.DeleteAccountAsync(u2, DefaultPassword, CancellationToken.None);
        });

        await Task.WhenAll(recoveryTask, delTask).WaitAsync(TimeSpan.FromSeconds(15));

        using (var finalScope = factory.Services.CreateScope())
        {
            var finalDb = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await finalDb.ReleaseEvents.AsNoTracking().SingleAsync(e => e.EpisodeReleaseId == relId))
                .Status.Should().Be(ReleaseEventStatus.Processed);
            (await finalDb.ScheduledNotifications.AsNoTracking()
                    .CountAsync(s => s.UserId == u1 && s.EpisodeReleaseId == relId && s.NotificationType == NotificationType.Aired))
                .Should().Be(1);
            await AssertNoOrphanedUserDataAsync(baseFactory, u2);
        }
    }

    [Fact]
    public async Task C_ShowSyncScheduleReschedule_DuplicateEventRecovery_ExhaustedDeadLetter_AndCleanupOnPostgres17()
    {
        RequireRealPostgres();
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var originalAir = now.AddHours(6);
        var shiftedAir = now.AddHours(10);
        var txOpenDuringFanOut = false;

        var fanOutMonitor = new FanOutTransactionObserverInterceptor(hasOpenTx =>
        {
            if (hasOpenTx) txOpenDuringFanOut = true;
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        baseFactory.Clock.SetUtcNow(now);

        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(s =>
                             s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                             s.ServiceType == typeof(DbContextOptions) ||
                             s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
                {
                    services.Remove(d);
                }
                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention()
                           .AddInterceptors(fanOutMonitor));
            }));

        using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (u1, _, _) = await RegisterWithSessionAsync(setup, $"c-sync-1-{Guid.NewGuid():N}@example.com");

        Guid showId, relId;
        var extId = $"c11-sync-{Guid.NewGuid():N}";
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Sync Reschedule FanOut", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tvmaze, extId);
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = 45 };
            var rel = EpisodeRelease.Create(ep.Id, "US", originalAir, true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = u1, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
            showId = show.Id;
            relId = rel.Id;
        }

        // Inject one transient failure during post-commit fan-out triggered by ApplyScheduleEntriesAsync reschedule
        fanOutMonitor.InjectOneFanOutFailure = true;
        using (var syncScope = factory.Services.CreateScope())
        {
            var sync = syncScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var entry = new ProviderScheduleEntry(
                new ProviderShowSummary(ProviderKind.Tvmaze, extId, "Sync Reschedule FanOut", null, null, null, null, ShowType.Tv, "running", null, [], "US", 20, new Dictionary<ProviderKind, string>()),
                new ProviderEpisode(1, 1, "Ep 1", null, 45, DateOnly.FromDateTime(shiftedAir.UtcDateTime),
                    new ProviderReleaseInfo("US", shiftedAir, true, Confidence.High, "HBO", null), $"tvm:{extId}:1:1", false, "Running"));

            var processed = await sync.ApplyScheduleEntriesAsync([entry], CancellationToken.None);
            processed.Should().Be(1);
        }

        txOpenDuringFanOut.Should().BeFalse("ShowSyncService post-commit fan-out must never hold an open transaction");

        Guid stagedId;
        using (var checkScope = factory.Services.CreateScope())
        {
            var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await checkDb.EpisodeReleases.AsNoTracking().SingleAsync(r => r.Id == relId))
                .ScheduledAtUtc.Should().Be(EpisodeRelease.Normalize(shiftedAir, true));
            var ev = await checkDb.ReleaseEvents.AsNoTracking().SingleAsync(e => e.EpisodeReleaseId == relId);
            ev.Status.Should().Be(ReleaseEventStatus.Pending);
            ev.AttemptCount.Should().Be(1);
            stagedId = ev.Id;
        }

        // Duplicate concurrent ProcessPendingEventsAsync calls after backoff: only one wins claim, yielding exactly 1 notification
        baseFactory.Clock.Advance(TimeSpan.FromSeconds(45));
        using var r1Scope = factory.Services.CreateScope();
        using var r2Scope = factory.Services.CreateScope();
        var n1 = r1Scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
        var n2 = r2Scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();

        using var barrier = new CountdownEvent(2);
        var p1 = Task.Run(async () => { SignalAndWait(barrier); return await n1.ProcessPendingEventsAsync(50, CancellationToken.None); });
        var p2 = Task.Run(async () => { SignalAndWait(barrier); return await n2.ProcessPendingEventsAsync(50, CancellationToken.None); });
        var counts = await Task.WhenAll(p1, p2).WaitAsync(TimeSpan.FromSeconds(15));
        counts.Sum().Should().Be(1);

        // Exhausted retries dead-letter to Failed, and CleanupService removes >30d terminal events while retaining active Pending events
        var exhaustedId = Guid.NewGuid();
        var retainedPendingId = Guid.NewGuid();
        using (var cleanupSeedScope = factory.Services.CreateScope())
        {
            var db = cleanupSeedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var exhaustedEv = new ReleaseEvent
            {
                EpisodeReleaseId = relId,
                EventType = NotificationType.Aired,
                ReleaseScheduledAtUtc = shiftedAir,
                IdempotencyKey = $"exhaust-{Guid.NewGuid():N}",
                Status = ReleaseEventStatus.Pending,
                AttemptCount = ReleaseEvent.MaxAttempts,
                NextAttemptAt = baseFactory.Clock.GetUtcNow(),
                CreatedAt = now.AddDays(-40),
                UpdatedAt = now.AddDays(-40),
            };
            var retainedPendingEv = new ReleaseEvent
            {
                EpisodeReleaseId = relId,
                EventType = NotificationType.Aired,
                ReleaseScheduledAtUtc = shiftedAir.AddHours(1),
                IdempotencyKey = $"retain-pending-{Guid.NewGuid():N}",
                Status = ReleaseEventStatus.Pending,
                AttemptCount = 0,
                NextAttemptAt = baseFactory.Clock.GetUtcNow().AddHours(1),
                CreatedAt = now.AddDays(-40),
                UpdatedAt = now.AddDays(-40),
            };
            db.ReleaseEvents.AddRange(exhaustedEv, retainedPendingEv);
            await db.SaveChangesAsync();
            exhaustedId = exhaustedEv.Id;
            retainedPendingId = retainedPendingEv.Id;

            var eventStore = cleanupSeedScope.ServiceProvider.GetRequiredService<IReleaseEventStore>();
            var (retryScheduled, finalStatus) = await eventStore.RecordFailureAsync(exhaustedId, "final PG17 exhaustion", baseFactory.Clock.GetUtcNow(), CancellationToken.None);
            retryScheduled.Should().BeFalse();
            finalStatus.Should().Be(ReleaseEventStatus.Failed);

            await db.ReleaseEvents.Where(e => e.Id == stagedId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, now.AddDays(-40)));
        }

        using (var cleanScope = factory.Services.CreateScope())
        {
            var cleanup = cleanScope.ServiceProvider.GetRequiredService<CleanupService>();
            var cleanupRes = await cleanup.CleanupAsync(CancellationToken.None);
            cleanupRes.ReleaseEventsDeleted.Should().BeGreaterThanOrEqualTo(2);
        }

        using (var postCleanScope = factory.Services.CreateScope())
        {
            var db = postCleanScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReleaseEvents.AsNoTracking().CountAsync(e => e.Id == stagedId)).Should().Be(0);
            (await db.ReleaseEvents.AsNoTracking().CountAsync(e => e.Id == exhaustedId)).Should().Be(0);
            (await db.ReleaseEvents.AsNoTracking().CountAsync(e => e.Id == retainedPendingId)).Should().Be(1);
        }
    }

    private static async Task<Guid> GetSinglePendingReminderIdAsync(EpisodeAlertApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ScheduledNotifications.AsNoTracking()
            .Where(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)
            .Select(s => s.Id)
            .SingleAsync();
    }

    private static async Task<Guid> SeedShowWithUpcomingEpisodesAsync(
        EpisodeAlertApiFactory factory,
        Guid userId,
        DateTimeOffset now,
        int episodeCount,
        int releaseOffsetMinutes = 90)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var show = new Show
        {
            Title = $"C11-T32-{Guid.NewGuid():N}",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        show.Seasons.Add(s1);
        for (var i = 1; i <= episodeCount; i++)
        {
            var ep = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = i, Name = $"Ep {i}" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddMinutes(releaseOffsetMinutes), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Episodes.Add(ep);
        }
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();
        return show.Id;
    }

    private static async Task<Guid> SeedUnfollowedShowWithReleaseAsync(EpisodeAlertApiFactory factory, DateTimeOffset now)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var show = new Show
        {
            Title = $"C11-Unfollowed-{Guid.NewGuid():N}",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var ep = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        ep.Releases.Add(EpisodeRelease.Create(ep.Id, "US", now.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, now));
        show.Seasons.Add(s1);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        await db.SaveChangesAsync();
        return show.Id;
    }

    private AppDbContext CreatePostgresDb(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention();
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }
        return new AppDbContext(builder.Options);
    }

    private static AuthService CreateAuthService(IServiceProvider rootServices, AppDbContext db, TimeProvider clock)
    {
        using var scope = rootServices.CreateScope();
        var sp = scope.ServiceProvider;
        var store = new UserStore<ApplicationUser, IdentityRole<Guid>, AppDbContext, Guid>(db);
        var userManager = new UserManager<ApplicationUser>(
            store,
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

    private static ProgressService CreateProgressService(IAppDbContext db, Guid userId, TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        return new ProgressService(db, new FixedCurrentUser(userId), contexts, clock, scheduler);
    }

    private static UserImportService CreateUserImportService(IAppDbContext db, Guid userId, TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        return new UserImportService(db, new FixedCurrentUser(userId), scheduler, clock);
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

    private static async Task<(Guid UserId, string AccessToken, string RefreshCookie)> RegisterWithSessionAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, DefaultPassword, "Task32Tester", "en", "UTC", "US"),
            Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        var cookie = TryExtractRefreshCookie(res);
        cookie.Should().NotBeNullOrWhiteSpace();
        return (auth.User.Id, auth.AccessToken, cookie!);
    }

    private static HttpRequestMessage CreateAuthedJsonRequest<T>(
        HttpMethod method,
        string url,
        T body,
        string accessToken,
        string refreshCookie,
        bool includeCsrf)
    {
        var req = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body, options: Json);
        }
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
        if (includeCsrf)
        {
            req.Headers.Add(AuthController.ClientHeader, "web");
        }
        return req;
    }

    private static string? TryExtractRefreshCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return null;

        var prefix = $"{AuthController.RefreshCookieName}=";
        var match = setCookies.FirstOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal));
        if (match is null) return null;

        var start = prefix.Length;
        var end = match.IndexOf(';', start);
        var value = end >= 0 ? match[start..end] : match[start..];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static void SignalAndWait(CountdownEvent barrier)
    {
        barrier.Signal();
        barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("worker threads should align cleanly on barrier");
    }

    private static async Task WaitUntilPostgresAdvisoryWaitAsync(string connectionString, TimeSpan timeout)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*)
                FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND state = 'active'
                  AND wait_event = 'advisory'
                """;
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0)
            {
                return;
            }
            await Task.Delay(15);
        }

        throw new TimeoutException($"Timed out after {timeout} waiting for PostgreSQL advisory lock wait.");
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class GatedWebPushSender(Func<CancellationToken, Task<HttpStatusCode>> handler) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, Lib.Net.Http.WebPush.Authentication.VapidAuthentication vapid, CancellationToken ct) =>
            handler(ct);
    }

    private sealed class DynamicTvMazeProvider : ITvMazeProvider
    {
        public Dictionary<string, ProviderShowDetails> Details { get; } = new();
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult(Details.GetValueOrDefault(externalId));
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class FanOutTransactionObserverInterceptor(Action<bool> onFollowerLookup) : DbCommandInterceptor
    {
        public bool InjectOneFanOutFailure { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM user_shows", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("notifications_muted", StringComparison.OrdinalIgnoreCase) &&
                !command.CommandText.Contains("episode_releases", StringComparison.OrdinalIgnoreCase))
            {
                onFollowerLookup(command.Transaction is not null);
                if (InjectOneFanOutFailure)
                {
                    InjectOneFanOutFailure = false;
                    throw new InvalidOperationException("Simulated transient fan-out query failure after release commit");
                }
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class SqlGateInterceptor(
        Func<DbCommand, bool> predicate,
        bool pauseAfterExecution,
        Action onHit,
        Task gate) : DbCommandInterceptor
    {
        private int _triggered;

        private async ValueTask MaybeGateAfterAsync(DbCommand command)
        {
            if (pauseAfterExecution && predicate(command) && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                onHit();
                await gate.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }
}
