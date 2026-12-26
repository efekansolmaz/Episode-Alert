using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.IntegrationTests;

public sealed class Prod019SmartStatusTransitionsIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task AllFiveProgressEndpoints_ApplyConsistentTransitions_WithSyncSafety_Season0_Dropped_AndUnfollowed()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-all-{Guid.NewGuid():N}@example.com");

        Guid endedShowId, endedS0E1, endedS1E1, endedS1E2, endedS2E1;
        Guid canceledShowId, canceledS1E1, canceledS1E2;
        Guid incompleteShowId, incS1E1;
        Guid unfollowedShowId, unfS1E1;
        Guid droppedShowId, dropS1E1;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var ended = CreateShow(db, "Ended Show", "ended", now.AddDays(-1), [0, 1, 2]);
            endedS0E1 = AddEp(db, ended, 0, 1, "Special 1").Id;
            endedS1E1 = AddEp(db, ended, 1, 1, "S1E1").Id;
            endedS1E2 = AddEp(db, ended, 1, 2, "S1E2").Id;
            endedS2E1 = AddEp(db, ended, 2, 1, "S2E1").Id;
            endedShowId = ended.Id;

            var canceled = CreateShow(db, "Canceled Show", "canceled", now.AddDays(-1), [1]);
            canceledS1E1 = AddEp(db, canceled, 1, 1, "C1").Id;
            canceledS1E2 = AddEp(db, canceled, 1, 2, "C2").Id;
            canceledShowId = canceled.Id;

            var incomplete = CreateShow(db, "Incomplete Show", "ended", now.AddDays(-1), [1, 2]);
            incS1E1 = AddEp(db, incomplete, 1, 1, "Only S1").Id;
            incompleteShowId = incomplete.Id;

            var unfollowed = CreateShow(db, "Unfollowed Show", "ended", now.AddDays(-1), [1]);
            unfS1E1 = AddEp(db, unfollowed, 1, 1, "Unf1").Id;
            unfollowedShowId = unfollowed.Id;

            var dropped = CreateShow(db, "Dropped Show", "ended", now.AddDays(-1), [1]);
            dropS1E1 = AddEp(db, dropped, 1, 1, "Drop1").Id;
            droppedShowId = dropped.Id;

            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = ended.Id, TrackingStatus = TrackingStatus.PlanToWatch, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userId, ShowId = canceled.Id, TrackingStatus = TrackingStatus.Paused, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userId, ShowId = incomplete.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userId, ShowId = dropped.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now.AddDays(-5) });
            await db.SaveChangesAsync();
        }

        // 1. Season 0 mark does not transition PlanToWatch.
        var spResp = await (await client.PutAsJsonAsync($"/api/episodes/{endedS0E1}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        spResp!.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        spResp.CurrentTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        spResp.TrackingStatusChanged.Should().BeFalse();

        // 2. PUT /api/episodes/{id}/progress moves PlanToWatch -> Watching.
        var mark1 = await (await client.PutAsJsonAsync($"/api/episodes/{endedS1E1}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        mark1!.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        mark1.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        mark1.TrackingStatusChanged.Should().BeTrue();

        // Idempotent repeat returns trackingStatusChanged = false.
        var mark1Repeat = await (await client.PutAsJsonAsync($"/api/episodes/{endedS1E1}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        mark1Repeat!.TrackingStatusChanged.Should().BeFalse();
        mark1Repeat.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);

        // 3. PUT /api/shows/{id}/progress/up-to up to S2E1 completes ended show.
        var upTo = await (await client.PutAsJsonAsync($"/api/shows/{endedShowId}/progress/up-to", new MarkWatchedUpToRequest(endedS2E1), Json))
            .Content.ReadFromJsonAsync<ShowProgressUpToDto>(Json);
        upTo!.PreviousTrackingStatus.Should().Be(TrackingStatus.Watching);
        upTo.CurrentTrackingStatus.Should().Be(TrackingStatus.Completed);
        upTo.TrackingStatusChanged.Should().BeTrue();

        // 4. DELETE /api/episodes/{id}/progress on Season 0 keeps Completed.
        (await client.DeleteAsync($"/api/episodes/{endedS0E1}/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetStatusAsync(factory, userId, endedShowId)).Should().Be(TrackingStatus.Completed);

        // 5. DELETE /api/episodes/{id}/progress on regular episode reopens Completed -> Watching.
        (await client.DeleteAsync($"/api/episodes/{endedS1E2}/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetStatusAsync(factory, userId, endedShowId)).Should().Be(TrackingStatus.Watching);

        // 6. PUT /api/shows/{id}/seasons/{season}/progress finishes ended show -> Completed.
        var seasonMark = await (await client.PutAsJsonAsync($"/api/shows/{endedShowId}/seasons/1/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<SeasonProgressDto>(Json);
        seasonMark!.PreviousTrackingStatus.Should().Be(TrackingStatus.Watching);
        seasonMark.CurrentTrackingStatus.Should().Be(TrackingStatus.Completed);
        seasonMark.TrackingStatusChanged.Should().BeTrue();

        // 7. DELETE /api/shows/{id}/seasons/{season}/progress reopens Completed -> Watching.
        (await client.DeleteAsync($"/api/shows/{endedShowId}/seasons/2/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetStatusAsync(factory, userId, endedShowId)).Should().Be(TrackingStatus.Watching);

        // 8. Canceled show on Paused -> marking full season completes straight to Completed.
        var canceledMark = await (await client.PutAsJsonAsync($"/api/shows/{canceledShowId}/seasons/1/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<SeasonProgressDto>(Json);
        canceledMark!.PreviousTrackingStatus.Should().Be(TrackingStatus.Paused);
        canceledMark.CurrentTrackingStatus.Should().Be(TrackingStatus.Completed);
        canceledMark.TrackingStatusChanged.Should().BeTrue();

        // 9. Incomplete season sync (Season 2 has 0 episodes) prevents completion.
        var incMark = await (await client.PutAsJsonAsync($"/api/episodes/{incS1E1}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        incMark!.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        incMark.TrackingStatusChanged.Should().BeFalse();

        // 10. Unfollowed show never auto-follows.
        var unfMark = await (await client.PutAsJsonAsync($"/api/episodes/{unfS1E1}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        unfMark!.PreviousTrackingStatus.Should().BeNull();
        unfMark.CurrentTrackingStatus.Should().BeNull();
        unfMark.TrackingStatusChanged.Should().BeFalse();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserShows.AnyAsync(us => us.UserId == userId && us.ShowId == unfollowedShowId)).Should().BeFalse();
        }

        // 11. Dropped show stays Dropped.
        var dropMark = await (await client.PutAsJsonAsync($"/api/episodes/{dropS1E1}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        dropMark!.CurrentTrackingStatus.Should().Be(TrackingStatus.Dropped);
        dropMark.TrackingStatusChanged.Should().BeFalse();
        _ = canceledS1E1;
        _ = canceledS1E2;
    }

    [Fact]
    public async Task ReminderSuppressionAndReconciliation_WorkCorrectly_AndRespectNotificationsMuted()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-rem-{Guid.NewGuid():N}@example.com");

        // Registration seeds a default 60-minute enabled InApp reminder rule; verify it is present.
        var existingRules = (await client.GetFromJsonAsync<List<ReminderRuleDto>>("/api/notifications/rules", Json))!;
        existingRules.Should().Contain(r => r.OffsetMinutes == 60 && r.Channel == NotificationChannel.InApp && r.IsEnabled);

        Guid suppressShowId, suppressEp1Id, suppressRelId, suppressOutboxId;
        Guid resumeShowId, resumeEp1Id, resumeEp2Id;
        Guid mutedShowId, mutedEp1Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            // Show A: Watching -> Completed must cancel pending ScheduledNotification & suppress pending outbox.
            var suppressShow = CreateShow(db, "Suppress Ended Show", "ended", now.AddDays(-1), [1]);
            var supEp1 = AddEp(db, suppressShow, 1, 1, "Only Ep");
            var supRel = EpisodeRelease.Create(supEp1.Id, "US", now.AddDays(3), true, ProviderKind.Tvmaze, Confidence.High, now);
            supEp1.Releases.Add(supRel);

            var rule = await db.ReminderRules.FirstAsync(r => r.UserId == userId);
            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = supRel.Id,
                ReminderRuleId = rule.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddDays(3).AddMinutes(-60),
                ReleaseScheduledAtUtc = supRel.ScheduledAtUtc,
                OffsetMinutes = 60,
                IdempotencyKey = $"test-sn-{Guid.NewGuid():N}",
                Status = ScheduledNotificationStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var outbox = new NotificationOutboxMessage
            {
                UserId = userId,
                ShowId = suppressShow.Id,
                ScheduledNotificationId = sn.Id,
                Channel = NotificationChannel.InApp,
                Payload = "{}",
                IdempotencyKey = $"test-outbox-{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                NextAttemptAt = now.AddMinutes(5),
                CreatedAt = now,
            };

            // Show B: PlanToWatch with upcoming Ep2 -> marking Ep1 moves to Watching and schedules reminder post-commit.
            var resumeShow = CreateShow(db, "Resume Show", "running", now.AddDays(-1), [1]);
            var resEp1 = AddEp(db, resumeShow, 1, 1, "Past Ep");
            var resEp2 = AddEp(db, resumeShow, 1, 2, "Upcoming Ep");
            resEp1.Releases.Add(EpisodeRelease.Create(resEp1.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now));
            resEp2.Releases.Add(EpisodeRelease.Create(resEp2.Id, "US", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now));

            // Show C: PlanToWatch + NotificationsMuted = true -> moves to Watching but schedules ZERO reminders.
            var mutedShow = CreateShow(db, "Muted Resume Show", "running", now.AddDays(-1), [1]);
            var mutEp1 = AddEp(db, mutedShow, 1, 1, "Past Muted Ep");
            var mutEp2 = AddEp(db, mutedShow, 1, 2, "Upcoming Muted Ep");
            mutEp2.Releases.Add(EpisodeRelease.Create(mutEp2.Id, "US", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now));

            db.ScheduledNotifications.Add(sn);
            db.NotificationOutbox.Add(outbox);
            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = suppressShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userId, ShowId = resumeShow.Id, TrackingStatus = TrackingStatus.PlanToWatch, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userId, ShowId = mutedShow.Id, TrackingStatus = TrackingStatus.PlanToWatch, NotificationsMuted = true, AddedAt = now.AddDays(-5) });
            await db.SaveChangesAsync();

            suppressShowId = suppressShow.Id;
            suppressEp1Id = supEp1.Id;
            suppressRelId = supRel.Id;
            suppressOutboxId = outbox.Id;
            resumeShowId = resumeShow.Id;
            resumeEp1Id = resEp1.Id;
            resumeEp2Id = resEp2.Id;
            mutedShowId = mutedShow.Id;
            mutedEp1Id = mutEp1.Id;
        }

        // Complete Show A -> cancels pending SN & suppresses pending outbox atomically.
        var supResp = await (await client.PutAsJsonAsync($"/api/episodes/{suppressEp1Id}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        supResp!.CurrentTrackingStatus.Should().Be(TrackingStatus.Completed);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sn = await db.ScheduledNotifications.FirstAsync(s => s.EpisodeReleaseId == suppressRelId);
            sn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            sn.CancelReason.Should().Be(ShowNotificationPolicy.ReasonTrackingStatusExcluded);

            var outbox = await db.NotificationOutbox.FirstAsync(o => o.Id == suppressOutboxId);
            outbox.Status.Should().Be(OutboxStatus.Processed);
            outbox.LastError.Should().Contain(ShowNotificationPolicy.ReasonTrackingStatusExcluded);
        }

        // Mark Show B Ep1 -> PlanToWatch -> Watching -> post-commit reconciliation schedules 1 reminder for Ep2.
        var resResp = await (await client.PutAsJsonAsync($"/api/episodes/{resumeEp1Id}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        resResp!.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        resResp.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        resResp.TrackingStatusChanged.Should().BeTrue();

        // Repeat call must NOT duplicate reminders.
        (await client.PutAsJsonAsync($"/api/episodes/{resumeEp1Id}/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Mark Show C Ep1 (muted) -> PlanToWatch -> Watching, zero reminders created.
        var mutResp = await (await client.PutAsJsonAsync($"/api/episodes/{mutedEp1Id}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        mutResp!.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        mutResp.TrackingStatusChanged.Should().BeTrue();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var resumeReminders = await db.ScheduledNotifications
                .Where(s => s.UserId == userId && s.EpisodeRelease!.EpisodeId == resumeEp2Id && s.Status == ScheduledNotificationStatus.Pending)
                .ToListAsync();
            resumeReminders.Should().ContainSingle();

            var mutedReminders = await db.ScheduledNotifications
                .Where(s => s.UserId == userId && s.EpisodeRelease!.Episode!.ShowId == mutedShowId)
                .ToListAsync();
            mutedReminders.Should().BeEmpty();
        }
        _ = suppressShowId;
        _ = resumeShowId;
    }

    [Fact]
    public async Task MarkWatched_RollsBackProgressAndStatusAtomically_WhenStatusSaveFails()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-rollback-{Guid.NewGuid():N}@example.com");

        Guid showId, epId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = CreateShow(db, "Rollback Show", "ended", now.AddDays(-1), [1]);
            epId = AddEp(db, show, 1, 1, "Only Ep").Id;
            showId = show.Id;
            db.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = showId,
                TrackingStatus = TrackingStatus.Watching,
                AddedAt = now.AddDays(-2),
            });
            await db.SaveChangesAsync();
        }

        // Build an AppDbContext against real PostgreSQL 17 with an interceptor that fails when saving UserShow.
        var interceptor = new FailUserShowUpdateInterceptor();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptor)
            .Options;

        await using (var failingDb = new AppDbContext(options))
        {
            var service = new ProgressService(
                failingDb,
                new TestCurrentUser(userId),
                new UserContextLoader(failingDb),
                new FakeTimeProvider(now));

            await FluentActions.Awaiting(() => service.MarkWatchedAsync(epId, new UpdateProgressRequest(null), CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Simulated UserShow persistence failure*");
        }

        interceptor.Triggered.Should().BeTrue();

        // Verify PostgreSQL rolled back BOTH UserEpisodeProgress AND UserShow.TrackingStatus!
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.AnyAsync(p => p.UserId == userId && p.EpisodeId == epId)).Should().BeFalse();
            (await db.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showId))
                .TrackingStatus.Should().Be(TrackingStatus.Watching);
        }
    }

    [Fact]
    public async Task ConcurrentProgressAndWatchlistUpdates_AreDeadlockFree_AndConvergeDeterministically()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-conc-{Guid.NewGuid():N}@example.com");

        // Part A: Concurrent MarkWatched calls for different episodes of the same ended show -> must reach Completed with 0 deadlocks.
        Guid endedShowId, ep1Id, ep2Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = CreateShow(db, "Concurrent Ended Show", "ended", now.AddDays(-1), [1]);
            ep1Id = AddEp(db, show, 1, 1, "Ep 1").Id;
            ep2Id = AddEp(db, show, 1, 2, "Ep 2").Id;
            endedShowId = show.Id;
            db.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = endedShowId,
                TrackingStatus = TrackingStatus.PlanToWatch,
                AddedAt = now.AddDays(-5),
            });
            await db.SaveChangesAsync();
        }

        using (var barrier = new CountdownEvent(2))
        {
            var token = client.DefaultRequestHeaders.Authorization!.Parameter!;
            var t1 = Task.Run(async () =>
            {
                using var c = factory.CreateClient();
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                barrier.Signal();
                barrier.Wait();
                return await c.PutAsJsonAsync($"/api/episodes/{ep1Id}/progress", new UpdateProgressRequest(null), Json);
            });
            var t2 = Task.Run(async () =>
            {
                using var c = factory.CreateClient();
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                barrier.Signal();
                barrier.Wait();
                return await c.PutAsJsonAsync($"/api/episodes/{ep2Id}/progress", new UpdateProgressRequest(null), Json);
            });

            var responses = await Task.WhenAll(t1, t2);
            responses.Should().AllSatisfy(r => r.StatusCode.Should().Be(HttpStatusCode.OK));
            foreach (var r in responses) r.Dispose();
        }

        (await GetStatusAsync(factory, userId, endedShowId)).Should().Be(TrackingStatus.Completed);

        // Part B: Concurrent MarkWatched + PUT /api/users/me/shows/{id} across 5 iterations -> 0 deadlocks/500s.
        for (var i = 0; i < 5; i++)
        {
            Guid raceShowId, raceEpId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = CreateShow(db, $"Race Show {i}", "running", now.AddDays(-1), [1]);
                raceEpId = AddEp(db, show, 1, 1, "Race Ep 1").Id;
                raceShowId = show.Id;
                db.UserShows.Add(new UserShow
                {
                    UserId = userId,
                    ShowId = raceShowId,
                    TrackingStatus = TrackingStatus.PlanToWatch,
                    AddedAt = now.AddDays(-5),
                });
                await db.SaveChangesAsync();
            }

            using var barrier = new CountdownEvent(2);
            var token = client.DefaultRequestHeaders.Authorization!.Parameter!;
            var markTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient();
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                barrier.Signal();
                barrier.Wait();
                return await c.PutAsJsonAsync($"/api/episodes/{raceEpId}/progress", new UpdateProgressRequest(null), Json);
            });
            var statusTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient();
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                barrier.Signal();
                barrier.Wait();
                return await c.PutAsJsonAsync(
                    $"/api/users/me/shows/{raceShowId}",
                    new UpdateUserShowRequest(null, TrackingStatus.Paused, null),
                    Json);
            });

            var results = await Task.WhenAll(markTask, statusTask);
            results.Should().AllSatisfy(r => r.StatusCode.Should().Be(HttpStatusCode.OK));
            foreach (var r in results) r.Dispose();

            var finalStatus = await GetStatusAsync(factory, userId, raceShowId);
            finalStatus.Should().BeOneOf(TrackingStatus.Watching, TrackingStatus.Paused);
        }
    }

    [Fact]
    public async Task MarkWatched_ToctouRace_PreTxWatchlistSetToPlanToWatch_EscalatesAtomicallyAndReconcilesReminders()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-toctou-pre-{Guid.NewGuid():N}@example.com");

        var (showId, ep1Id, ep2Id) = await SeedRunningShowWithUpcomingEpAsync(factory, userId, now, TrackingStatus.Watching);

        // Initial reconcile creates 1 pending reminder for upcoming Ep2.
        await ReconcileAsync(factory, userId);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);

        var pausedAtGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var eventsLock = new object();

        var interceptor = new SqlGateAndObserverInterceptor(
            predicate: cmd => cmd.Transaction is null && cmd.CommandText.Contains("user_shows", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => pausedAtGate.TrySetResult(),
            gate: releaseGate.Task,
            onCommand: cmd => RecordLockOrderEvent(cmd, events, eventsLock));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptor)
            .Options;

        await using var progressDb = new AppDbContext(options);
        var progressService = new ProgressService(
            progressDb,
            new TestCurrentUser(userId),
            new UserContextLoader(progressDb),
            new FakeTimeProvider(now),
            new ReminderScheduler(progressDb, new UserContextLoader(progressDb), new FakeTimeProvider(now), NullLogger<ReminderScheduler>.Instance));

        var markTask = Task.Run(() => progressService.MarkWatchedAsync(ep1Id, new UpdateProgressRequest(null), CancellationToken.None));

        // Wait deterministically until BuildProgressLockPlanAsync has read Watching pre-transaction.
        await pausedAtGate.Task.WaitAsync(TimeSpan.FromSeconds(15));

        lock (eventsLock)
        {
            events.Should().NotContain(e => e.StartsWith("advisory:watchlist", StringComparison.Ordinal));
        }

        // Concurrent PUT /api/users/me/shows/{id} changes Watching -> PlanToWatch before TX1 starts.
        var putResp = await client.PutAsJsonAsync(
            $"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, TrackingStatus.PlanToWatch, null),
            Json);
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetStatusAsync(factory, userId, showId)).Should().Be(TrackingStatus.PlanToWatch);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(0);

        releaseGate.TrySetResult();
        var dto = await markTask.WaitAsync(TimeSpan.FromSeconds(15));

        dto.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        dto.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        dto.TrackingStatusChanged.Should().BeTrue();

        // Confirm escalated attempt acquired Tier 2 watchlist lock before Tier 3 progress write.
        lock (eventsLock)
        {
            var escalatedWatchlistIdx = events.FindIndex(e => e == "advisory:watchlist");
            escalatedWatchlistIdx.Should().BeGreaterThan(0);
            var progressWriteAfterLockIdx = events.FindIndex(escalatedWatchlistIdx, e => e == "write:progress");
            progressWriteAfterLockIdx.Should().BeGreaterThan(escalatedWatchlistIdx);
            events[escalatedWatchlistIdx - 1].Should().Be("user_for_share");
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.AnyAsync(p => p.UserId == userId && p.EpisodeId == ep1Id && p.IsWatched)).Should().BeTrue();
            (await db.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showId)).TrackingStatus.Should().Be(TrackingStatus.Watching);
        }

        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);

        // Repeat call is idempotent and does not duplicate reminders.
        var repeat = await (await client.PutAsJsonAsync($"/api/episodes/{ep1Id}/progress", new UpdateProgressRequest(null), Json))
            .Content.ReadFromJsonAsync<ProgressDto>(Json);
        repeat!.TrackingStatusChanged.Should().BeFalse();
        repeat.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);
    }

    [Fact]
    public async Task MarkWatched_ToctouRace_MidTxWatchlistSetToPlanToWatchBeforeUserShowRead_RollsBackEscalatesWithoutDeadlock()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-toctou-mid-{Guid.NewGuid():N}@example.com");

        var (showId, ep1Id, ep2Id) = await SeedRunningShowWithUpcomingEpAsync(factory, userId, now, TrackingStatus.Watching);
        await ReconcileAsync(factory, userId);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);

        var pausedAfterInsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var eventsLock = new object();

        var interceptor = new SqlGateAndObserverInterceptor(
            predicate: cmd =>
                cmd.Transaction is not null &&
                cmd.CommandText.Contains("user_episode_progress", StringComparison.OrdinalIgnoreCase) &&
                cmd.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => pausedAfterInsert.TrySetResult(),
            gate: releaseGate.Task,
            onCommand: cmd => RecordLockOrderEvent(cmd, events, eventsLock));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptor)
            .Options;

        await using var progressDb = new AppDbContext(options);
        var progressService = new ProgressService(
            progressDb,
            new TestCurrentUser(userId),
            new UserContextLoader(progressDb),
            new FakeTimeProvider(now),
            new ReminderScheduler(progressDb, new UserContextLoader(progressDb), new FakeTimeProvider(now), NullLogger<ReminderScheduler>.Instance));

        var markTask = Task.Run(() => progressService.MarkWatchedAsync(ep1Id, new UpdateProgressRequest(null), CancellationToken.None));

        // TX1 now holds Tier 3 user_episode_progress lock without holding Tier 2 watchlist lock.
        await pausedAfterInsert.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Concurrent PUT /api/users/me/shows/{id} must commit immediately without blocking/deadlocking.
        var putResp = await client.PutAsJsonAsync(
            $"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, TrackingStatus.PlanToWatch, null),
            Json);
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetStatusAsync(factory, userId, showId)).Should().Be(TrackingStatus.PlanToWatch);

        // Release TX1: it reads PlanToWatch, rolls back its Tier 3 insert, escalates to LockWatchlist=true, and commits cleanly.
        releaseGate.TrySetResult();
        var dto = await markTask.WaitAsync(TimeSpan.FromSeconds(15));

        dto.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        dto.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        dto.TrackingStatusChanged.Should().BeTrue();

        lock (eventsLock)
        {
            events.Should().Contain("advisory:watchlist");
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.AnyAsync(p => p.UserId == userId && p.EpisodeId == ep1Id && p.IsWatched)).Should().BeTrue();
            (await db.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showId)).TrackingStatus.Should().Be(TrackingStatus.Watching);
        }

        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);
    }

    [Fact]
    public async Task MarkWatched_ToctouRace_ReverseOrdering_ProgressCommitsBeforeWatchlistPlanToWatch()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-toctou-rev-{Guid.NewGuid():N}@example.com");

        var (showId, ep1Id, ep2Id) = await SeedRunningShowWithUpcomingEpAsync(factory, userId, now, TrackingStatus.Watching);
        await ReconcileAsync(factory, userId);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);

        var progressCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var markTask = Task.Run(async () =>
        {
            var resp = await client.PutAsJsonAsync($"/api/episodes/{ep1Id}/progress", new UpdateProgressRequest(null), Json);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = (await resp.Content.ReadFromJsonAsync<ProgressDto>(Json))!;
            progressCommitted.TrySetResult();
            return body;
        });

        var updateTask = Task.Run(async () =>
        {
            // Deterministically wait for MarkWatched to commit before running the manual Watchlist update.
            await progressCommitted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var resp = await client.PutAsJsonAsync(
                $"/api/users/me/shows/{showId}",
                new UpdateUserShowRequest(null, TrackingStatus.PlanToWatch, null),
                Json);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        });

        await Task.WhenAll(markTask, updateTask);
        var markDto = await markTask;
        markDto.PreviousTrackingStatus.Should().Be(TrackingStatus.Watching);
        markDto.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        markDto.TrackingStatusChanged.Should().BeFalse();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.AnyAsync(p => p.UserId == userId && p.EpisodeId == ep1Id && p.IsWatched)).Should().BeTrue();
            (await db.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showId)).TrackingStatus.Should().Be(TrackingStatus.PlanToWatch);

            var sn = await db.ScheduledNotifications
                .SingleAsync(s => s.UserId == userId && s.EpisodeRelease!.EpisodeId == ep2Id);
            sn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            sn.CancelReason.Should().Be(ShowNotificationPolicy.ReasonTrackingStatusExcluded);
        }
    }

    [Fact]
    public async Task UnmarkWatched_ToctouRace_WatchlistSetToCompletedBeforeTx_EscalatesAndReopensAtomically()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-t2-toctou-unmark-{Guid.NewGuid():N}@example.com");

        var (showId, ep1Id, ep2Id) = await SeedRunningShowWithUpcomingEpAsync(factory, userId, now, TrackingStatus.Watching);

        // Seed Ep1 as already watched.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userId,
                EpisodeId = ep1Id,
                IsWatched = true,
                WatchedAt = now.AddDays(-1),
            });
            await db.SaveChangesAsync();
        }
        await ReconcileAsync(factory, userId);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);

        var pausedAtGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var eventsLock = new object();

        var interceptor = new SqlGateAndObserverInterceptor(
            predicate: cmd => cmd.Transaction is null && cmd.CommandText.Contains("user_shows", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => pausedAtGate.TrySetResult(),
            gate: releaseGate.Task,
            onCommand: cmd => RecordLockOrderEvent(cmd, events, eventsLock));

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptor)
            .Options;

        await using var progressDb = new AppDbContext(options);
        var progressService = new ProgressService(
            progressDb,
            new TestCurrentUser(userId),
            new UserContextLoader(progressDb),
            new FakeTimeProvider(now),
            new ReminderScheduler(progressDb, new UserContextLoader(progressDb), new FakeTimeProvider(now), NullLogger<ReminderScheduler>.Instance));

        var unmarkTask = Task.Run(() => progressService.UnmarkAsync(ep1Id, CancellationToken.None));

        await pausedAtGate.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Concurrent PUT /api/users/me/shows/{id} marks show Completed before UnmarkAsync TX1 starts.
        var putResp = await client.PutAsJsonAsync(
            $"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(null, TrackingStatus.Completed, null),
            Json);
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetStatusAsync(factory, userId, showId)).Should().Be(TrackingStatus.Completed);
        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(0);

        releaseGate.TrySetResult();
        await unmarkTask.WaitAsync(TimeSpan.FromSeconds(15));

        lock (eventsLock)
        {
            events.Should().Contain("advisory:watchlist");
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.AnyAsync(p => p.UserId == userId && p.EpisodeId == ep1Id)).Should().BeFalse();
            (await db.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showId)).TrackingStatus.Should().Be(TrackingStatus.Watching);
        }

        (await GetPendingReminderCountAsync(factory, userId, ep2Id)).Should().Be(1);
    }

    private static void RecordLockOrderEvent(DbCommand cmd, List<string> events, object eventsLock)
    {
        var sql = cmd.CommandText;
        string? ev = null;
        if (sql.Contains("FOR SHARE", StringComparison.OrdinalIgnoreCase) &&
            sql.Contains("users", StringComparison.OrdinalIgnoreCase))
        {
            ev = "user_for_share";
        }
        else if (sql.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase))
        {
            foreach (DbParameter p in cmd.Parameters)
            {
                if (p.Value is string s)
                {
                    if (s.StartsWith("watchlist:", StringComparison.Ordinal))
                    {
                        ev = "advisory:watchlist";
                        break;
                    }
                    if (s.StartsWith("reminder_reconcile:", StringComparison.Ordinal))
                    {
                        ev = "advisory:reminder_reconcile";
                        break;
                    }
                }
            }
        }
        else if (cmd.Transaction is not null &&
                 sql.Contains("user_episode_progress", StringComparison.OrdinalIgnoreCase) &&
                 sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase))
        {
            ev = "write:progress";
        }

        if (ev is not null)
        {
            lock (eventsLock)
            {
                events.Add(ev);
            }
        }
    }

    private static async Task<(Guid ShowId, Guid Ep1Id, Guid Ep2Id)> SeedRunningShowWithUpcomingEpAsync(
        EpisodeAlertApiFactory factory,
        Guid userId,
        DateTimeOffset now,
        TrackingStatus initialStatus)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var show = CreateShow(db, $"Toctou Show {Guid.NewGuid():N}", "running", now.AddDays(-1), [1]);
        var ep1 = AddEp(db, show, 1, 1, "Past Ep");
        var ep2 = AddEp(db, show, 1, 2, "Upcoming Ep");
        ep1.Releases.Add(EpisodeRelease.Create(ep1.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now));
        ep2.Releases.Add(EpisodeRelease.Create(ep2.Id, "US", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now));
        db.UserShows.Add(new UserShow
        {
            UserId = userId,
            ShowId = show.Id,
            TrackingStatus = initialStatus,
            AddedAt = now.AddDays(-5),
        });
        await db.SaveChangesAsync();
        return (show.Id, ep1.Id, ep2.Id);
    }

    private static async Task ReconcileAsync(EpisodeAlertApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var scheduler = scope.ServiceProvider.GetRequiredService<ReminderScheduler>();
        await scheduler.ReconcileUserAsync(userId, CancellationToken.None);
    }

    private static async Task<int> GetPendingReminderCountAsync(EpisodeAlertApiFactory factory, Guid userId, Guid episodeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ScheduledNotifications
            .CountAsync(s => s.UserId == userId &&
                             s.EpisodeRelease!.EpisodeId == episodeId &&
                             s.Status == ScheduledNotificationStatus.Pending);
    }

    private sealed class SqlGateAndObserverInterceptor(
        Func<DbCommand, bool> predicate,
        bool pauseAfterExecution,
        Action onHit,
        Task gate,
        Action<DbCommand> onCommand) : DbCommandInterceptor
    {
        private int _triggered;

        private async ValueTask MaybeGateBeforeAsync(DbCommand command)
        {
            if (!pauseAfterExecution && predicate(command) && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                onHit();
                await gate.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        private async ValueTask MaybeGateAfterAsync(DbCommand command)
        {
            if (pauseAfterExecution && predicate(command) && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                onHit();
                await gate.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            onCommand(command);
            await MaybeGateBeforeAsync(command);
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            onCommand(command);
            await MaybeGateBeforeAsync(command);
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FailUserShowUpdateInterceptor : SaveChangesInterceptor
    {
        public bool Triggered { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Triggered &&
                eventData.Context is not null &&
                eventData.Context.ChangeTracker.Entries<UserShow>().Any(e => e.State == EntityState.Modified))
            {
                Triggered = true;
                throw new InvalidOperationException("Simulated UserShow persistence failure.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static async Task<TrackingStatus> GetStatusAsync(EpisodeAlertApiFactory factory, Guid userId, Guid showId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.UserShows.AsNoTracking().SingleAsync(us => us.UserId == userId && us.ShowId == showId)).TrackingStatus;
    }

    private static Show CreateShow(AppDbContext db, string title, string? status, DateTimeOffset? lastSyncedAt, int[] seasonNumbers)
    {
        var show = new Show
        {
            Title = title,
            ShowType = ShowType.Tv,
            Status = status,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = lastSyncedAt,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        foreach (var sn in seasonNumbers)
        {
            show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = sn, Name = $"Season {sn}" });
        }
        db.Shows.Add(show);
        return show;
    }

    private static Episode AddEp(AppDbContext db, Show show, int seasonNumber, int episodeNumber, string name)
    {
        var season = show.Seasons.First(s => s.SeasonNumber == seasonNumber);
        var ep = new Episode
        {
            ShowId = show.Id,
            SeasonId = season.Id,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            Name = name,
        };
        db.Episodes.Add(ep);
        return ep;
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Prod019T2User", "en", "UTC", "US"),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }
}
