using System.Globalization;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.IntegrationTests;

public sealed class EmailNotificationPr2IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string PreviousMigrationId = "20261229123000_AddEmailNotificationSupport";
    private const string CurrentMigrationId = "20261229153000_AddEmailSmtpCircuitBreaker";
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for PR 2 email notification integration tests.");
    }

    [Fact]
    public async Task Migration_UpEnforcesFiveCheckConstraints_ConcurrentInitIsIdempotent_AndDownRevertsCleanly()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await using var db = CreateDbContext(isolatedCs);
            var migrator = db.Database.GetInfrastructure().GetRequiredService<IMigrator>();

            await migrator.MigrateAsync(PreviousMigrationId);
            await migrator.MigrateAsync(CurrentMigrationId);
            db.Database.HasPendingModelChanges().Should().BeFalse();

            var constraints = await QueryCheckConstraintsAsync(isolatedCs, "smtp_circuit_breaker_states");
            constraints.Should().BeEquivalentTo(
            [
                "ck_smtp_circuit_breaker_states_consecutive_failures",
                "ck_smtp_circuit_breaker_states_reset_epoch",
                "ck_smtp_circuit_breaker_states_state",
                "ck_smtp_circuit_breaker_states_state_generation",
                "ck_smtp_circuit_breaker_states_version",
            ]);

            // Concurrent lazy singleton init from 2 independent ServiceProviders creates exactly 1 row.
            var clock = new FakeTimeProvider(BaseNow);
            await using var h1 = CreateBreakerProvider(isolatedCs, clock, out _);
            await using var h2 = CreateBreakerProvider(isolatedCs, clock, out _);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var t1 = Task.Run(async () =>
            {
                await gate.Task;
                return await h1.Breaker.GetLiveStateAsync(CancellationToken.None);
            });
            var t2 = Task.Run(async () =>
            {
                await gate.Task;
                return await h2.Breaker.GetLiveStateAsync(CancellationToken.None);
            });
            gate.TrySetResult();
            var results = await Task.WhenAll(t1, t2);
            results.Should().AllSatisfy(r => r.State.Should().Be(SmtpCircuitBreakerStateKind.Closed));

            (await db.SmtpCircuitBreakerStates.CountAsync()).Should().Be(1);

            // Check constraints reject invalid state and negative counters.
            await using (var conn = new NpgsqlConnection(isolatedCs))
            {
                await conn.OpenAsync();
                foreach (var (sql, expectedConstraint) in new[]
                {
                    ("UPDATE smtp_circuit_breaker_states SET state = 'bogus'", "ck_smtp_circuit_breaker_states_state"),
                    ("UPDATE smtp_circuit_breaker_states SET consecutive_failures = -1", "ck_smtp_circuit_breaker_states_consecutive_failures"),
                    ("UPDATE smtp_circuit_breaker_states SET reset_epoch = -1", "ck_smtp_circuit_breaker_states_reset_epoch"),
                    ("UPDATE smtp_circuit_breaker_states SET state_generation = -1", "ck_smtp_circuit_breaker_states_state_generation"),
                    ("UPDATE smtp_circuit_breaker_states SET version = -1", "ck_smtp_circuit_breaker_states_version"),
                })
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    var act = async () => await cmd.ExecuteNonQueryAsync();
                    (await act.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be(expectedConstraint);
                }
            }

            // Down drops only smtp_circuit_breaker_states; Up re-applies cleanly.
            await migrator.MigrateAsync(PreviousMigrationId);
            (await TableExistsAsync(isolatedCs, "smtp_circuit_breaker_states")).Should().BeFalse();

            await migrator.MigrateAsync(CurrentMigrationId);
            (await TableExistsAsync(isolatedCs, "smtp_circuit_breaker_states")).Should().BeTrue();
            db.Database.HasPendingModelChanges().Should().BeFalse();
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task Breaker_Pg17_T1_T2_StaleClosedFailureAfterOpenHalfOpenClosed_IsRejected()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            foreach (var isOperational in new[] { true, false })
            {
                var clock = new FakeTimeProvider(BaseNow);
                await using var h = CreateBreakerProvider(isolatedCs, clock, out _);
                var initial = await h.Breaker.ResetAsync("test_init", CancellationToken.None);
                var staleOpA = initial.CreateClosedAdmission();

                var opened = await h.Breaker.RecordClosedOperationalFailureAsync(
                    (await h.Breaker.GetLiveStateAsync(CancellationToken.None)).CreateClosedAdmission(),
                    "smtp_535_auth_failed",
                    CancellationToken.None);
                opened.TransitionedToOpen.Should().BeTrue();

                clock.Advance(TimeSpan.FromMinutes(6));
                var openSnap = await h.Breaker.GetLiveStateAsync(CancellationToken.None);
                var probe = (await h.Breaker.TryAcquireHalfOpenProbeAsync("probe-pg", openSnap.ResetEpoch, openSnap.StateGeneration, CancellationToken.None))!;
                var closed = await h.Breaker.RecordProbeSuccessAsync(probe, CancellationToken.None);
                closed.TransitionedToClosed.Should().BeTrue();
                closed.Snapshot!.ResetEpoch.Should().Be(initial.ResetEpoch);
                closed.Snapshot.StateGeneration.Should().Be(initial.StateGeneration + 3);

                var staleRes = isOperational
                    ? await h.Breaker.RecordClosedOperationalFailureAsync(staleOpA, "smtp_535_auth_failed", CancellationToken.None)
                    : await h.Breaker.RecordClosedTransientFailureAsync(staleOpA, "smtp_timeout", CancellationToken.None);

                staleRes.Applied.Should().BeFalse();
                var after = await h.Breaker.GetLiveStateAsync(CancellationToken.None);
                after.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
                after.ConsecutiveFailures.Should().Be(0);
                after.StateGeneration.Should().Be(closed.Snapshot.StateGeneration);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task Breaker_Pg17_T3_And_T4_ConcurrentFailuresAccumulate_AndThresholdOpensOnceAt5()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var h1 = CreateBreakerProvider(isolatedCs, clock, out _, threshold: 5);
            await using var h2 = CreateBreakerProvider(isolatedCs, clock, out _, threshold: 5);

            // T3: 2 concurrent failures in same Closed generation are both counted.
            var s0 = await h1.Breaker.GetLiveStateAsync(CancellationToken.None);
            var a1 = s0.CreateClosedAdmission();
            var a2 = (await h2.Breaker.GetLiveStateAsync(CancellationToken.None)).CreateClosedAdmission();
            var barrier3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var t3a = Task.Run(async () => { await barrier3.Task; return await h1.Breaker.RecordClosedTransientFailureAsync(a1, "smtp_421", CancellationToken.None); });
            var t3b = Task.Run(async () => { await barrier3.Task; return await h2.Breaker.RecordClosedTransientFailureAsync(a2, "smtp_421", CancellationToken.None); });
            barrier3.TrySetResult();
            var r3 = await Task.WhenAll(t3a, t3b);
            r3.Should().AllSatisfy(x => x.Applied.Should().BeTrue());
            (await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).ConsecutiveFailures.Should().Be(2);

            // Advance to cf = 4/5.
            await h1.Breaker.RecordClosedTransientFailureAsync((await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).CreateClosedAdmission(), "smtp_421", CancellationToken.None);
            await h1.Breaker.RecordClosedTransientFailureAsync((await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).CreateClosedAdmission(), "smtp_421", CancellationToken.None);
            var atFour = await h1.Breaker.GetLiveStateAsync(CancellationToken.None);
            atFour.ConsecutiveFailures.Should().Be(4);

            // T4: 3 concurrent failures (2 transient + 1 operational) race at cf=4/5 -> exactly 1 opens breaker at cf=5.
            var bA = atFour.CreateClosedAdmission();
            var bB = atFour.CreateClosedAdmission();
            var bC = atFour.CreateClosedAdmission();
            var barrier4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var t4 = Task.WhenAll(
                Task.Run(async () => { await barrier4.Task; return await h1.Breaker.RecordClosedTransientFailureAsync(bA, "smtp_421", CancellationToken.None); }),
                Task.Run(async () => { await barrier4.Task; return await h2.Breaker.RecordClosedTransientFailureAsync(bB, "smtp_421", CancellationToken.None); }),
                Task.Run(async () => { await barrier4.Task; return await h1.Breaker.RecordClosedOperationalFailureAsync(bC, "smtp_535_auth_failed", CancellationToken.None); }));
            barrier4.TrySetResult();
            var r4 = await t4;
            r4.Count(x => x.Applied && x.TransitionedToOpen).Should().Be(1);
            r4.Count(x => !x.Applied).Should().Be(2);

            var finalSnap = await h1.Breaker.GetLiveStateAsync(CancellationToken.None);
            finalSnap.State.Should().Be(SmtpCircuitBreakerStateKind.Open);
            finalSnap.ConsecutiveFailures.Should().Be(5);
            finalSnap.StateGeneration.Should().Be(atFour.StateGeneration + 1);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task Breaker_Pg17_T5_T6_T7_T8_T9_T10_T11e_FullFencingAndCacheEviction()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var h1 = CreateBreakerProvider(isolatedCs, clock, out _);
            await using var h2 = CreateBreakerProvider(isolatedCs, clock, out _);

            // T5 + T6: stale success rejected; success before failure preserves failure.
            var s0 = await h1.Breaker.GetLiveStateAsync(CancellationToken.None);
            var fail1 = await h1.Breaker.RecordClosedTransientFailureAsync(s0.CreateClosedAdmission(), "smtp_421", CancellationToken.None);
            var opD = fail1.Snapshot!.CreateClosedAdmission();
            var opC = fail1.Snapshot.CreateClosedAdmission();
            var fail2 = await h1.Breaker.RecordClosedTransientFailureAsync(opC, "smtp_421", CancellationToken.None);
            (await h1.Breaker.RecordClosedSuccessAsync(opD, CancellationToken.None)).Applied.Should().BeFalse();
            (await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).ConsecutiveFailures.Should().Be(2);

            var opD2 = fail2.Snapshot!.CreateClosedAdmission();
            var opC2 = fail2.Snapshot.CreateClosedAdmission();
            (await h1.Breaker.RecordClosedSuccessAsync(opD2, CancellationToken.None)).Applied.Should().BeTrue();
            (await h1.Breaker.RecordClosedTransientFailureAsync(opC2, "smtp_421", CancellationToken.None)).Applied.Should().BeTrue();
            (await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).ConsecutiveFailures.Should().Be(1);

            // T11e: h2 holds stale cached Closed; h1 opens breaker; h2 gets 0-row fenced miss -> evicts cache and sees Open.
            var h2Stale = await h2.Breaker.GetCachedStateAsync(CancellationToken.None);
            h2Stale.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
            var openSnap = (await h1.Breaker.RecordClosedOperationalFailureAsync(
                (await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).CreateClosedAdmission(),
                "smtp_535_auth_failed",
                CancellationToken.None)).Snapshot!;
            var miss = await h2.Breaker.RecordClosedOperationalFailureAsync(h2Stale.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
            miss.Applied.Should().BeFalse();
            (await h2.Breaker.GetCachedStateAsync(CancellationToken.None)).State.Should().Be(SmtpCircuitBreakerStateKind.Open);

            // T7a: two independent ServiceProviders race Open -> HalfOpen after cooldown -> exactly 1 wins.
            clock.Advance(TimeSpan.FromMinutes(6));
            var gate7 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var p1Task = Task.Run(async () => { await gate7.Task; return await h1.Breaker.TryAcquireHalfOpenProbeAsync("p1", openSnap.ResetEpoch, openSnap.StateGeneration, CancellationToken.None); });
            var p2Task = Task.Run(async () => { await gate7.Task; return await h2.Breaker.TryAcquireHalfOpenProbeAsync("p2", openSnap.ResetEpoch, openSnap.StateGeneration, CancellationToken.None); });
            gate7.TrySetResult();
            var leases = await Task.WhenAll(p1Task, p2Task);
            leases.Count(l => l is not null).Should().Be(1);
            var winner = leases.Single(l => l is not null)!;

            // T7b: expire lease > 60s; takeover fences old owner.
            clock.Advance(TimeSpan.FromSeconds(61));
            var takeover = (await h2.Breaker.TryAcquireHalfOpenProbeAsync("p-takeover", winner.ResetEpoch, winner.StateGeneration, CancellationToken.None))!;
            (await h1.Breaker.RecordProbeSuccessAsync(winner, CancellationToken.None)).Applied.Should().BeFalse();
            (await h1.Breaker.RecordProbeFailureAsync(winner, "smtp_535_auth_failed", true, CancellationToken.None)).Applied.Should().BeFalse();

            // T8: clean release returns to Open immediately; T9: next probe closes breaker cleanly.
            var rel = await h2.Breaker.ReleaseHalfOpenProbeAsync(takeover, CancellationToken.None);
            rel.Applied.Should().BeTrue();
            rel.Snapshot!.State.Should().Be(SmtpCircuitBreakerStateKind.Open);
            var p3 = (await h1.Breaker.TryAcquireHalfOpenProbeAsync("p3", rel.Snapshot.ResetEpoch, rel.Snapshot.StateGeneration, CancellationToken.None))!;
            var recovered = await h1.Breaker.RecordProbeSuccessAsync(p3, CancellationToken.None);
            recovered.TransitionedToClosed.Should().BeTrue();

            // T10: config reload / reset fences old Closed admission.
            var preReset = recovered.Snapshot!.CreateClosedAdmission();
            var resetSnap = await h1.Breaker.ResetAsync("admin_reset", CancellationToken.None);
            resetSnap.ResetEpoch.Should().Be(preReset.ResetEpoch + 1);
            (await h1.Breaker.RecordClosedOperationalFailureAsync(preReset, "smtp_535_auth_failed", CancellationToken.None)).Applied.Should().BeFalse();

            // T11a: post-commit cancellation still publishes snapshot to local cache on PG 17.
            using (var postCommitCts = new CancellationTokenSource())
            {
                h1.Breaker.AfterDatabaseMutationCommitted = _ => postCommitCts.Cancel();
                var openAfterCancel = await h1.Breaker.RecordClosedOperationalFailureAsync(
                    resetSnap.CreateClosedAdmission(),
                    "smtp_535_auth_failed",
                    postCommitCts.Token);
                h1.Breaker.AfterDatabaseMutationCommitted = null;
                openAfterCancel.Applied.Should().BeTrue();
                (await h1.Breaker.GetCachedStateAsync(CancellationToken.None)).State.Should().Be(SmtpCircuitBreakerStateKind.Open);
            }

            // T11b: throwing IMemoryCache does not fail committed DB mutation and evicts safely.
            var throwingCache = new ThrowingMemoryCache();
            await using (var hThrow = CreateBreakerProvider(isolatedCs, clock, out _, cache: throwingCache))
            {
                var rReset = await hThrow.Breaker.ResetAsync("throw_cache_test", CancellationToken.None);
                rReset.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
                throwingCache.RemoveCount.Should().BeGreaterThan(0);
            }

            // T11c: stale read racing with OnChange/config reload is discarded and reset executes against PG 17.
            var enteredRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRead = true;
            var epochBeforeReload = (await h1.Breaker.GetLiveStateAsync(CancellationToken.None)).ResetEpoch;
            h1.Breaker.BeforeDatabaseReadAsync = async () =>
            {
                if (firstRead)
                {
                    firstRead = false;
                    enteredRead.TrySetResult();
                    await releaseRead.Task;
                }
            };
            var readTask = h1.Breaker.GetLiveStateAsync(CancellationToken.None);
            await enteredRead.Task;
            h1.ReloadConfig("smtp.reloaded.pg.example.com");
            releaseRead.TrySetResult();
            var reloadedSnap = await readTask;
            h1.Breaker.BeforeDatabaseReadAsync = null;
            reloadedSnap.ResetEpoch.Should().Be(epochBeforeReload + 1);

            // T11d: out-of-order local publish cannot regress (ResetEpoch, StateGeneration, Version).
            var currentGen = h1.Breaker.CurrentConfigGeneration;
            var newer = reloadedSnap with { Version = reloadedSnap.Version + 5, ConsecutiveFailures = 2 };
            var older = reloadedSnap with { Version = reloadedSnap.Version + 4, ConsecutiveFailures = 1 };
            h1.Breaker.TryPublishSnapshot(currentGen, newer, isConfigResetApplied: false);
            h1.Breaker.TryPublishSnapshot(currentGen, older, isConfigResetApplied: false);
            var afterOop = await h1.Breaker.GetCachedStateAsync(CancellationToken.None);
            afterOop.Version.Should().Be(newer.Version);
            afterOop.ConsecutiveFailures.Should().Be(2);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task NotificationPreferences_Pg17_ConcurrentFinalizations_SerializeWithoutLostUpdatesOrWatermarkRegression()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow.AddMinutes(10));
            await using var h1 = CreateBreakerProvider(isolatedCs, clock, out var t1, batchSize: 1);
            await using var h2 = CreateBreakerProvider(isolatedCs, clock, out var t2, batchSize: 1);

            // Part A: Two concurrent permanent bounces when notification_preferences does NOT initially exist.
            var userA = Guid.CreateVersion7();
            Guid bounce1Id, bounce2Id;
            await using (var scope = h1.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Users.Add(new ApplicationUser { Id = userA, UserName = "h1a@example.com", Email = "h1a@example.com", EmailConfirmed = true, DisplayName = "H1A", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                var m1 = new NotificationOutboxMessage { UserId = userA, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h1a1:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow, CreatedAt = BaseNow.AddMinutes(1) };
                var m2 = new NotificationOutboxMessage { UserId = userA, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h1a2:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(1), CreatedAt = BaseNow.AddMinutes(2) };
                db.NotificationOutbox.AddRange(m1, m2);
                await db.SaveChangesAsync();
                bounce1Id = m1.Id;
                bounce2Id = m2.Id;
            }

            t1.NextResult = new SmtpSendResult(false, SmtpFailureKind.RecipientPermanentFailure, "smtp_recipient_permanent_550_5_1_1", "smtp_recipient_permanent_550_5_1_1");
            t2.NextResult = new SmtpSendResult(false, SmtpFailureKind.RecipientPermanentFailure, "smtp_recipient_permanent_550_5_1_1", "smtp_recipient_permanent_550_5_1_1");

            var bothBeforePrefs = new CountdownEvent(2);
            var releasePrefs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var taskA1 = Task.Run(async () =>
            {
                await using var scope = h1.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.BeforeLockPreferencesAsync = async _ => { bothBeforePrefs.Signal(); await releasePrefs.Task; };
                return await disp.DispatchOnceAsync(CancellationToken.None);
            });
            var taskA2 = Task.Run(async () =>
            {
                await using var scope = h2.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.BeforeLockPreferencesAsync = async _ => { bothBeforePrefs.Signal(); await releasePrefs.Task; };
                return await disp.DispatchOnceAsync(CancellationToken.None);
            });
            bothBeforePrefs.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            releasePrefs.TrySetResult();
            await Task.WhenAll(taskA1, taskA2);

            await using (var db = CreateDbContext(isolatedCs))
            {
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userA);
                prefs.EmailFailureCount.Should().Be(2);
                prefs.EmailLastPermanentFailureAt.Should().Be(BaseNow.AddMinutes(2));
                (await db.NotificationHistory.CountAsync(x => x.OutboxId == bounce1Id || x.OutboxId == bounce2Id)).Should().Be(2);
            }

            // Part B: Newer permanent bounce (10:05) racing with older acceptance (10:00) preserves failure count & watermarks.
            var userB = Guid.CreateVersion7();
            var tOlderAccept = BaseNow;
            var tNewerBounce = BaseNow.AddMinutes(5);
            Guid oldAcceptOutboxId, newBounceOutboxId;
            await using (var scope = h1.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.Users.Add(new ApplicationUser { Id = userB, UserName = "h1b@example.com", Email = "h1b@example.com", EmailConfirmed = true, DisplayName = "H1B", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.NotificationPreferences.Add(new NotificationPreferences { UserId = userB, Enabled = true, PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email] });
                var oldOb = new NotificationOutboxMessage { UserId = userB, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h1b_old:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow, CreatedAt = tOlderAccept };
                var newOb = new NotificationOutboxMessage { UserId = userB, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h1b_new:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(1), CreatedAt = tNewerBounce };
                db.NotificationOutbox.AddRange(oldOb, newOb);
                await db.SaveChangesAsync();
                oldAcceptOutboxId = oldOb.Id;
                newBounceOutboxId = newOb.Id;
            }

            // Deterministically route outcomes by MessageId regardless of which worker claims which row via SKIP LOCKED.
            Task<SmtpSendResult> RouteByMessageId(EmailMessageRequest req) =>
                req.MessageId.Contains(newBounceOutboxId.ToString("N"), StringComparison.OrdinalIgnoreCase)
                    ? Task.FromResult(new SmtpSendResult(false, SmtpFailureKind.RecipientPermanentFailure, "smtp_recipient_permanent_550_5_1_1", "smtp_recipient_permanent_550_5_1_1"))
                    : Task.FromResult(SmtpSendResult.Ok);
            t1.OnSendAsync = RouteByMessageId;
            t2.OnSendAsync = RouteByMessageId;
            var bothB = new CountdownEvent(2);
            var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tB1 = Task.Run(async () =>
            {
                await using var scope = h1.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.BeforeLockPreferencesAsync = async _ => { bothB.Signal(); await releaseB.Task; };
                return await disp.DispatchOnceAsync(CancellationToken.None);
            });
            var tB2 = Task.Run(async () =>
            {
                await using var scope = h2.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.BeforeLockPreferencesAsync = async _ => { bothB.Signal(); await releaseB.Task; };
                return await disp.DispatchOnceAsync(CancellationToken.None);
            });
            bothB.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            releaseB.TrySetResult();
            await Task.WhenAll(tB1, tB2);

            await using (var db = CreateDbContext(isolatedCs))
            {
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userB);
                // Older acceptance (10:00) MUST NOT clear failure recorded by newer bounce (10:05).
                prefs.EmailFailureCount.Should().Be(1);
                prefs.EmailLastPermanentFailureAt.Should().Be(tNewerBounce);
                prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(tOlderAccept);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == oldAcceptOutboxId)).Status.Should().Be(OutboxStatus.Processed);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == newBounceOutboxId)).Status.Should().Be(OutboxStatus.Failed);
            }

            // Part C: Requeuing an already-finalized permanent-bounce outbox row skips SMTP and never double-increments EmailFailureCount.
            await using (var db = CreateDbContext(isolatedCs))
            {
                var row = await db.NotificationOutbox.SingleAsync(o => o.Id == newBounceOutboxId);
                row.Status = OutboxStatus.Pending;
                row.NextAttemptAt = clock.GetUtcNow().AddSeconds(-1);
                await db.SaveChangesAsync();
            }

            t1.OnSendAsync = _ => throw new InvalidOperationException("SMTP must not be called for already-finalized outbox row.");
            await using (var scope = h1.Provider.CreateAsyncScope())
            {
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                await disp.DispatchOnceAsync(CancellationToken.None);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userB);
                prefs.EmailFailureCount.Should().Be(1);
                (await db.NotificationHistory.CountAsync(x => x.OutboxId == newBounceOutboxId)).Should().Be(1);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == newBounceOutboxId)).Status.Should().Be(OutboxStatus.Failed);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task EmailFinalization_DeadLetterSweep_Race_ConvergesWithoutDeadlock_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var hDisp = CreateBreakerProvider(isolatedCs, clock, out var transport);
            await using var hSweep = CreateBreakerProvider(isolatedCs, clock, out _);

            var userId = Guid.CreateVersion7();
            Guid outboxId;
            Guid snId;
            await using (var scope = hDisp.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = new Show { Title = "Foundation", ShowType = ShowType.Tv };
                var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                var rel = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
                rel.Episode = ep;
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "race@example.com", Email = "race@example.com", EmailConfirmed = true, DisplayName = "Race", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", Language = "en", TimeZone = "UTC", UpdatedAt = BaseNow });
                db.Shows.Add(show);
                db.Seasons.Add(season);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(rel);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = BaseNow });
                db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true, AiredNotificationsEnabled = true, PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email] });
                var sn = new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = rel.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DueAtUtc = BaseNow.AddMinutes(-5),
                    ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Enqueued,
                    IdempotencyKey = $"dlrace:{Guid.NewGuid():N}",
                    CreatedAt = BaseNow.AddMinutes(-5),
                    UpdatedAt = BaseNow.AddMinutes(-5),
                };
                db.ScheduledNotifications.Add(sn);
                // Seed Pending at RetryCount = 6 so real EmailOutboxDispatcher claims it (Attempt #7) and pauses inside SMTP.
                var outbox = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = sn.Id,
                    EpisodeReleaseId = rel.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = sn.IdempotencyKey,
                    Status = OutboxStatus.Pending,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    NextAttemptAt = BaseNow.AddMinutes(-1),
                    CreatedAt = BaseNow.AddMinutes(-5),
                };
                db.NotificationOutbox.Add(outbox);
                await db.SaveChangesAsync();
                outboxId = outbox.Id;
                snId = sn.Id;
            }

            var finalizerHoldingTier3a = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFinalizer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalizerEntered = 0;

            transport.OnSendAsync = _ =>
            {
                // Advance clock past the 5-minute processing lease while the row is claimed at RetryCount = MaxRetries.
                clock.Advance(TimeSpan.FromMinutes(6));
                return Task.FromResult(SmtpSendResult.Ok);
            };

            var tDispatcher = Task.Run(async () =>
            {
                await using var scope = hDisp.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.OnFinalizeTerminalEntered = id =>
                {
                    if (id == outboxId) Interlocked.Exchange(ref finalizerEntered, 1);
                };
                disp.AfterOutboxLockedInFinalizeAsync = async id =>
                {
                    if (id == outboxId)
                    {
                        finalizerHoldingTier3a.TrySetResult();
                        await releaseFinalizer.Task;
                    }
                };
                await disp.DispatchOnceAsync(CancellationToken.None);
            });

            await finalizerHoldingTier3a.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Prove on an independent connection that the row matches DeadLetterExhaustedEmailRowsAsync's candidate predicate
            // right while FinalizeTerminalAsync holds the Tier 3a FOR UPDATE lock in PostgreSQL 17.
            await using (var verifyDb = CreateDbContext(isolatedCs))
            {
                var midRow = await verifyDb.NotificationOutbox.AsNoTracking().SingleAsync(o => o.Id == outboxId);
                midRow.Status.Should().Be(OutboxStatus.Processing);
                midRow.RetryCount.Should().Be(NotificationOutboxMessage.MaxRetries);
                midRow.NextAttemptAt.Should().BeOnOrBefore(clock.GetUtcNow());
            }

            // Scenario A: Dead-letter sweep executes against the locked expired row and skips via FOR UPDATE SKIP LOCKED.
            int sweptWhileLocked;
            await using (var scope = hSweep.Provider.CreateAsyncScope())
            {
                var store = (OutboxStore)scope.ServiceProvider.GetRequiredService<IEmailOutboxStore>();
                sweptWhileLocked = await store.DeadLetterExhaustedEmailRowsAsync(10, clock.GetUtcNow(), CancellationToken.None);
            }

            sweptWhileLocked.Should().Be(0, "FOR UPDATE SKIP LOCKED must skip the row locked by FinalizeTerminalAsync without deadlocking or falsely dead-lettering it");
            tDispatcher.IsCompleted.Should().BeFalse();

            releaseFinalizer.TrySetResult();
            await tDispatcher;

            Volatile.Read(ref finalizerEntered).Should().Be(1, "the real EmailOutboxDispatcher.FinalizeTerminalAsync path must execute");

            await using (var scope = hSweep.Provider.CreateAsyncScope())
            {
                var store = (OutboxStore)scope.ServiceProvider.GetRequiredService<IEmailOutboxStore>();
                (await store.DeadLetterExhaustedEmailRowsAsync(10, clock.GetUtcNow(), CancellationToken.None)).Should().Be(0);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var history = await db.NotificationHistory.Where(x => x.OutboxId == outboxId).ToListAsync();
                history.Should().ContainSingle();
                history[0].DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId)).Status.Should().Be(OutboxStatus.Processed);
                (await db.ScheduledNotifications.SingleAsync(s => s.Id == snId)).Status.Should().Be(ScheduledNotificationStatus.Sent);
                (await db.NotificationPreferences.SingleAsync(p => p.UserId == userId)).EmailFailureCount.Should().Be(0);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task EmailFinalization_DeadLetterSweepWinsFirst_DispatcherRecognizesLostLease_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var hDisp = CreateBreakerProvider(isolatedCs, clock, out var transport);
            await using var hSweep = CreateBreakerProvider(isolatedCs, clock, out _);

            var userId = Guid.CreateVersion7();
            Guid outboxId;
            Guid snId;
            await using (var scope = hDisp.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = new Show { Title = "Silo", ShowType = ShowType.Tv };
                var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                var rel = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
                rel.Episode = ep;
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "dlwin@example.com", Email = "dlwin@example.com", EmailConfirmed = true, DisplayName = "DLWin", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", Language = "en", TimeZone = "UTC", UpdatedAt = BaseNow });
                db.Shows.Add(show);
                db.Seasons.Add(season);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(rel);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = BaseNow });
                db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true, AiredNotificationsEnabled = true, PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email] });
                var sn = new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = rel.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DueAtUtc = BaseNow.AddMinutes(-5),
                    ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Enqueued,
                    IdempotencyKey = $"dlwin:{Guid.NewGuid():N}",
                    CreatedAt = BaseNow.AddMinutes(-5),
                    UpdatedAt = BaseNow.AddMinutes(-5),
                };
                var outbox = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = sn.Id,
                    EpisodeReleaseId = rel.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = sn.IdempotencyKey,
                    Status = OutboxStatus.Pending,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    NextAttemptAt = BaseNow.AddMinutes(-1),
                    CreatedAt = BaseNow.AddMinutes(-5),
                };
                db.ScheduledNotifications.Add(sn);
                db.NotificationOutbox.Add(outbox);
                await db.SaveChangesAsync();
                outboxId = outbox.Id;
                snId = sn.Id;
            }

            var enteredSmtp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSmtp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finalizerEntered = 0;

            transport.OnSendAsync = async _ =>
            {
                enteredSmtp.TrySetResult();
                await releaseSmtp.Task;
                return SmtpSendResult.Ok;
            };

            var tDispatcher = Task.Run(async () =>
            {
                await using var scope = hDisp.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.OnFinalizeTerminalEntered = id =>
                {
                    if (id == outboxId) Interlocked.Exchange(ref finalizerEntered, 1);
                };
                await disp.DispatchOnceAsync(CancellationToken.None);
            });

            await enteredSmtp.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Advance clock past lease and commit dead-letter sweep BEFORE dispatcher enters FinalizeTerminalAsync.
            clock.Advance(TimeSpan.FromMinutes(6));
            int sweptCount;
            await using (var scope = hSweep.Provider.CreateAsyncScope())
            {
                var store = (OutboxStore)scope.ServiceProvider.GetRequiredService<IEmailOutboxStore>();
                sweptCount = await store.DeadLetterExhaustedEmailRowsAsync(10, clock.GetUtcNow(), CancellationToken.None);
            }

            sweptCount.Should().Be(1);
            await using (var db = CreateDbContext(isolatedCs))
            {
                var histAfterSweep = await db.NotificationHistory.Where(x => x.OutboxId == outboxId).ToListAsync();
                histAfterSweep.Should().ContainSingle();
                histAfterSweep[0].DeliveryStatus.Should().Be(DeliveryStatus.Failed);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId)).Status.Should().Be(OutboxStatus.Failed);
                (await db.ScheduledNotifications.SingleAsync(s => s.Id == snId)).Status.Should().Be(ScheduledNotificationStatus.Failed);
            }

            // Release dispatcher; FinalizeTerminalAsync must detect lost lease / existing terminal state cleanly.
            releaseSmtp.TrySetResult();
            await tDispatcher;

            Volatile.Read(ref finalizerEntered).Should().Be(1);
            await using (var db = CreateDbContext(isolatedCs))
            {
                var history = await db.NotificationHistory.Where(x => x.OutboxId == outboxId).ToListAsync();
                history.Should().ContainSingle();
                history[0].DeliveryStatus.Should().Be(DeliveryStatus.Failed);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId)).Status.Should().Be(OutboxStatus.Failed);
                (await db.ScheduledNotifications.SingleAsync(s => s.Id == snId)).Status.Should().Be(ScheduledNotificationStatus.Failed);
                (await db.NotificationPreferences.SingleAsync(p => p.UserId == userId)).EmailFailureCount.Should().Be(0);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task EndToEnd_ReleaseEvent_DueNotification_EmailOutboxDispatcher_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var h = CreateBreakerProvider(isolatedCs, clock, out var transport);

            var userId = Guid.CreateVersion7();
            EpisodeRelease release;
            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = new Show { Title = "Silo", ShowType = ShowType.Tv };
                var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                release = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddMinutes(-5), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
                release.Episode = ep;
                db.Shows.Add(show);
                db.Seasons.Add(season);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(release);
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "e2e@example.com", Email = "e2e@example.com", EmailConfirmed = true, DisplayName = "E2E", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", Language = "tr", TimeZone = "UTC", UpdatedAt = BaseNow });
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = BaseNow });
                db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true, AiredNotificationsEnabled = true, PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email] });
                await db.SaveChangesAsync();
            }

            transport.NextResult = SmtpSendResult.Ok;
            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
                (await notifier.OnReleaseAiredAsync(release, CancellationToken.None)).Should().Be(2);

                var due = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
                (await due.ProcessAsync(10, CancellationToken.None)).Should().Be(2);

                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await disp.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var snEmail = await db.ScheduledNotifications.SingleAsync(s => s.UserId == userId && s.Channel == NotificationChannel.Email);
                snEmail.Status.Should().Be(ScheduledNotificationStatus.Sent);
                var hist = await db.NotificationHistory.SingleAsync(x => x.UserId == userId && x.Channel == NotificationChannel.Email);
                hist.DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.EmailLastDeliveredAt.Should().Be(BaseNow);
                prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(BaseNow);
                var inAppOutbox = await db.NotificationOutbox.SingleAsync(o => o.UserId == userId && o.Channel == NotificationChannel.InApp);
                inAppOutbox.Status.Should().Be(OutboxStatus.Pending);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task GenericOutboxClaim_ExcludesEmailRows_WhileDeadLetterConvergesWithDeliveredHistory()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var h = CreateBreakerProvider(isolatedCs, clock, out _);

            var userId = Guid.CreateVersion7();
            Guid inAppOutboxId;
            Guid emailOutboxId;
            Guid snEmailId;
            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = new Show { Title = "Severance", ShowType = ShowType.Tv };
                var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                var rel = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
                rel.Episode = ep;
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "c@example.com", Email = "c@example.com", EmailConfirmed = true, DisplayName = "C", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.Shows.Add(show);
                db.Seasons.Add(season);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(rel);
                db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true, PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email] });

                var snEmail = new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = rel.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DueAtUtc = BaseNow.AddMinutes(-5),
                    ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Enqueued,
                    IdempotencyKey = $"conv:{Guid.NewGuid():N}",
                    CreatedAt = BaseNow.AddMinutes(-5),
                    UpdatedAt = BaseNow.AddMinutes(-5),
                };
                db.ScheduledNotifications.Add(snEmail);
                snEmailId = snEmail.Id;

                var inAppOutbox = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.InApp,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"inapp:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Pending,
                    NextAttemptAt = BaseNow.AddMinutes(-1),
                    CreatedAt = BaseNow.AddMinutes(-1),
                };
                inAppOutboxId = inAppOutbox.Id;

                // Exhausted email outbox row with ALREADY-COMMITTED Delivered history row (crash after history insert).
                var emailOutbox = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = snEmail.Id,
                    EpisodeReleaseId = rel.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = snEmail.IdempotencyKey,
                    Status = OutboxStatus.Processing,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    NextAttemptAt = BaseNow.AddMinutes(-1),
                    CreatedAt = BaseNow.AddMinutes(-5),
                };
                emailOutboxId = emailOutbox.Id;

                db.NotificationOutbox.AddRange(inAppOutbox, emailOutbox);
                db.NotificationHistory.Add(new NotificationHistoryEntry
                {
                    UserId = userId,
                    OutboxId = emailOutbox.Id,
                    EpisodeReleaseId = rel.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DeviceId = null,
                    Title = "EpisodeAlert",
                    Body = "Accepted before crash",
                    SentAt = BaseNow.AddMinutes(-2),
                    DeliveryStatus = DeliveryStatus.Delivered,
                    ReadAt = BaseNow.AddMinutes(-2),
                });
                await db.SaveChangesAsync();
            }

            // 1. Generic IOutboxStore.ClaimBatchAsync MUST claim InApp and NEVER claim Email.
            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var genericStore = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                var claimed = await genericStore.ClaimBatchAsync(20, TimeSpan.FromMinutes(5), CancellationToken.None);
                claimed.Should().Contain(inAppOutboxId);
                claimed.Should().NotContain(emailOutboxId);
            }

            // 2. Email dead-letter sweep MUST converge with existing Delivered history instead of marking Failed.
            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var emailStore = scope.ServiceProvider.GetRequiredService<IEmailOutboxStore>();
                var claimedEmail = await emailStore.ClaimEmailBatchAsync(20, TimeSpan.FromMinutes(5), CancellationToken.None);
                claimedEmail.Should().BeEmpty();
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                (await db.NotificationHistory.CountAsync(x => x.OutboxId == emailOutboxId)).Should().Be(1);
                var emailRow = await db.NotificationOutbox.SingleAsync(o => o.Id == emailOutboxId);
                emailRow.Status.Should().Be(OutboxStatus.Processed);
                var snRow = await db.ScheduledNotifications.SingleAsync(s => s.Id == snEmailId);
                snRow.Status.Should().Be(ScheduledNotificationStatus.Sent);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task WatchlistSuppression_And_EmailFinalization_NoDeadlock_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var hEmail = CreateBreakerProvider(isolatedCs, clock, out var transport);
            await using var hWatch = CreateBreakerProvider(isolatedCs, clock, out _);

            var userId = Guid.CreateVersion7();
            Guid showId, outboxActiveId, snActiveId, pendingShowSnId, pendingOutboxId;
            await using (var scope = hEmail.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = new Show { Title = "Andor", ShowType = ShowType.Tv };
                showId = show.Id;
                var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
                var ep1 = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                var ep2 = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2 };
                var rel1 = EpisodeRelease.Create(ep1.Id, "US", BaseNow.AddMinutes(-5), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
                rel1.Episode = ep1;
                var rel2 = EpisodeRelease.Create(ep2.Id, "US", BaseNow.AddHours(2), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
                rel2.Episode = ep2;
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "w@example.com", Email = "w@example.com", EmailConfirmed = true, DisplayName = "W", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", Language = "en", TimeZone = "UTC", UpdatedAt = BaseNow });
                db.Shows.Add(show);
                db.Seasons.Add(season);
                db.Episodes.AddRange(ep1, ep2);
                db.EpisodeReleases.AddRange(rel1, rel2);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = BaseNow });
                db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true, AiredNotificationsEnabled = true, PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email] });

                var snShared = new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = rel1.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DueAtUtc = BaseNow.AddMinutes(-1),
                    ReleaseScheduledAtUtc = rel1.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Enqueued,
                    IdempotencyKey = $"wl1:{Guid.NewGuid():N}",
                    CreatedAt = BaseNow.AddMinutes(-1),
                    UpdatedAt = BaseNow.AddMinutes(-1),
                };
                var snPending = new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = rel2.Id,
                    NotificationType = NotificationType.UpcomingReminder,
                    Channel = NotificationChannel.Email,
                    DueAtUtc = BaseNow.AddHours(1),
                    ReleaseScheduledAtUtc = rel2.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Pending,
                    IdempotencyKey = $"wl2:{Guid.NewGuid():N}",
                    CreatedAt = BaseNow.AddMinutes(-1),
                    UpdatedAt = BaseNow.AddMinutes(-1),
                };
                var obActive = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = snShared.Id,
                    EpisodeReleaseId = rel1.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = snShared.IdempotencyKey,
                    Status = OutboxStatus.Pending,
                    NextAttemptAt = BaseNow.AddMinutes(-1),
                    CreatedAt = BaseNow.AddMinutes(-1),
                };
                // Shares snShared with obActive so WatchlistService (Tier 3a -> Tier 3d) locks the exact same ScheduledNotification row
                // that EmailOutboxDispatcher must lock at Tier 3d.
                var obPendingSameSn = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = snShared.Id,
                    EpisodeReleaseId = rel1.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"wl3:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Pending,
                    NextAttemptAt = BaseNow.AddMinutes(10),
                    CreatedAt = BaseNow.AddMinutes(-1),
                };
                db.ScheduledNotifications.AddRange(snShared, snPending);
                db.NotificationOutbox.AddRange(obActive, obPendingSameSn);
                await db.SaveChangesAsync();
                outboxActiveId = obActive.Id;
                snActiveId = snShared.Id;
                pendingShowSnId = snPending.Id;
                pendingOutboxId = obPendingSameSn.Id;
            }

            // Deterministic shared-row overlap:
            // 1. tEmail acquires Tier 3a on obActive and pauses before Tier 3d.
            // 2. tWatch acquires Tier 3a on obPendingSameSn, acquires Tier 3d on snShared (+ snPending), saves, and pauses before COMMIT.
            // 3. tEmail is released and observed via pg_stat_activity actively waiting on tWatch's Tier 3d lock on scheduled_notifications.
            // 4. tWatch commits, unblocking tEmail with zero deadlock and coherent final states.
            transport.NextResult = SmtpSendResult.Ok;
            var emailHoldingTier3a = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseEmail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watchHoldingTier3d = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWatchCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var tEmail = Task.Run(async () =>
            {
                await using var scope = hEmail.Provider.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.AfterOutboxLockedInFinalizeAsync = async _ =>
                {
                    emailHoldingTier3a.TrySetResult();
                    await releaseEmail.Task;
                };
                await disp.DispatchOnceAsync(CancellationToken.None);
            });

            await emailHoldingTier3a.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var tWatch = Task.Run(async () =>
            {
                await using var scope = hWatch.Provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.AcquireUserRowLockAsync(userId, exclusive: false);
                await WatchlistService.SuppressPendingShowNotificationsAsync(db, userId, showId, "show_muted", BaseNow, CancellationToken.None);
                await db.SaveChangesAsync();
                watchHoldingTier3d.TrySetResult();
                await releaseWatchCommit.Task;
                await tx.CommitAsync();
            });

            await watchHoldingTier3d.Task.WaitAsync(TimeSpan.FromSeconds(10));
            releaseEmail.TrySetResult();

            var observedLockWait = false;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            await using (var observerDb = CreateDbContext(isolatedCs))
            {
                while (DateTime.UtcNow < deadline && !tEmail.IsCompleted)
                {
                    var waitingCount = await observerDb.Database.SqlQuery<int>(
                        $"""
                        SELECT COUNT(*)::int AS "Value"
                        FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND pid <> pg_backend_pid()
                          AND state = 'active'
                          AND wait_event_type = 'Lock'
                          AND query ILIKE '%scheduled_notifications%'
                        """).SingleAsync();
                    if (waitingCount > 0)
                    {
                        observedLockWait = true;
                        break;
                    }

                    await Task.Delay(25);
                }
            }

            observedLockWait.Should().BeTrue("EmailOutboxDispatcher must genuinely block on WatchlistService's Tier 3d lock on the shared scheduled_notifications row");
            tEmail.IsCompleted.Should().BeFalse();

            releaseWatchCommit.TrySetResult();
            await Task.WhenAll(tEmail, tWatch);

            await using (var db = CreateDbContext(isolatedCs))
            {
                var hist = await db.NotificationHistory.Where(x => x.OutboxId == outboxActiveId).ToListAsync();
                hist.Should().ContainSingle();
                hist[0].DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
                (await db.NotificationOutbox.SingleAsync(o => o.Id == outboxActiveId)).Status.Should().Be(OutboxStatus.Processed);
                // tWatch committed Cancelled on snShared before tEmail unblocked; ApplyConvergedState must preserve terminal state.
                var sharedSn = await db.ScheduledNotifications.SingleAsync(s => s.Id == snActiveId);
                sharedSn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
                sharedSn.CancelReason.Should().Be("show_muted");
                var supOb = await db.NotificationOutbox.SingleAsync(o => o.Id == pendingOutboxId);
                supOb.Status.Should().Be(OutboxStatus.Processed);
                supOb.LastError.Should().Contain("show_muted");
                var supSn = await db.ScheduledNotifications.SingleAsync(s => s.Id == pendingShowSnId);
                supSn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
                supSn.CancelReason.Should().Be("show_muted");
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task ExpireStalePendingEmailOutboxAsync_PreservesSentScheduledNotification_WhenDeliveredHistoryExists_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            await using var h = CreateBreakerProvider(isolatedCs, clock, out _);

            var userId = Guid.CreateVersion7();
            Guid outboxId, snId;
            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var show = new Show { Title = "Slow Horses", ShowType = ShowType.Tv };
                var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                var rel = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-3));
                rel.Episode = ep;
                db.Users.Add(new ApplicationUser { Id = userId, UserName = "l2@example.com", Email = "l2@example.com", EmailConfirmed = true, DisplayName = "L2", CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.Shows.Add(show);
                db.Seasons.Add(season);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(rel);
                var sn = new ScheduledNotification
                {
                    UserId = userId,
                    EpisodeReleaseId = rel.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DueAtUtc = BaseNow.AddDays(-2),
                    ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                    Status = ScheduledNotificationStatus.Enqueued,
                    IdempotencyKey = $"l2:{Guid.NewGuid():N}",
                    CreatedAt = BaseNow.AddDays(-2),
                    UpdatedAt = BaseNow.AddDays(-2),
                };
                var ob = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = sn.Id,
                    EpisodeReleaseId = rel.Id,
                    ShowId = show.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = sn.IdempotencyKey,
                    Status = OutboxStatus.Pending,
                    NextAttemptAt = BaseNow.AddDays(-2),
                    CreatedAt = BaseNow.AddDays(-2),
                };
                db.ScheduledNotifications.Add(sn);
                db.NotificationOutbox.Add(ob);
                db.NotificationHistory.Add(new NotificationHistoryEntry
                {
                    UserId = userId,
                    OutboxId = ob.Id,
                    NotificationType = NotificationType.Aired,
                    Channel = NotificationChannel.Email,
                    DeviceId = null,
                    Title = "EpisodeAlert",
                    Body = "Delivered",
                    SentAt = BaseNow.AddDays(-2),
                    DeliveryStatus = DeliveryStatus.Delivered,
                    ReadAt = BaseNow.AddDays(-2),
                });
                await db.SaveChangesAsync();
                outboxId = ob.Id;
                snId = sn.Id;
            }

            await using (var scope = h.Provider.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IEmailOutboxStore>();
                (await store.ExpireStalePendingEmailOutboxAsync(TimeSpan.FromHours(24), 10, CancellationToken.None)).Should().Be(1);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var ob = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                ob.Status.Should().Be(OutboxStatus.Processed);
                ob.LastError.Should().BeNull();
                var sn = await db.ScheduledNotifications.SingleAsync(s => s.Id == snId);
                sn.Status.Should().Be(ScheduledNotificationStatus.Sent);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    private static TestProviderHarness CreateBreakerProvider(
        string connectionString,
        FakeTimeProvider clock,
        out FakeTransport transport,
        int threshold = 5,
        IMemoryCache? cache = null,
        int batchSize = 20)
    {
        transport = new FakeTransport();
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = connectionString,
            ["Jwt:SigningKey"] = "integration-test-signing-key-at-least-32-chars",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:RequireVerifiedEmail"] = "true",
            ["Notifications:Email:TransientCircuitBreakerThreshold"] = threshold.ToString(CultureInfo.InvariantCulture),
            ["Notifications:Email:ConfigFailureCooldownSeconds"] = "300",
            ["Notifications:Email:EmailWorkerBatchSize"] = batchSize.ToString(CultureInfo.InvariantCulture),
            ["Smtp:Host"] = "smtp.pg.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "noreply@example.com",
        };
        var config = new ConfigurationBuilder().Add(new ReloadableConfigSource(values)).Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(config, env);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<INotificationEmailTransport>(transport);
        if (cache is not null)
        {
            services.AddSingleton(cache);
        }

        var provider = services.BuildServiceProvider();
        var breaker = (PostgresSmtpCircuitBreaker)provider.GetRequiredService<ISmtpCircuitBreaker>();
        return new TestProviderHarness(provider, breaker, values, config);
    }

    private sealed class TestProviderHarness(
        ServiceProvider provider,
        PostgresSmtpCircuitBreaker breaker,
        Dictionary<string, string?> values,
        IConfigurationRoot config) : IAsyncDisposable
    {
        public ServiceProvider Provider { get; } = provider;
        public PostgresSmtpCircuitBreaker Breaker { get; } = breaker;

        public void ReloadConfig(string newHost)
        {
            values["Smtp:Host"] = newHost;
            config.Reload();
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private sealed class ThrowingMemoryCache : IMemoryCache
    {
        public int RemoveCount { get; private set; }
        public ICacheEntry CreateEntry(object key) => throw new InvalidOperationException("Simulated cache failure.");
        public void Dispose() { }
        public void Remove(object key) => RemoveCount++;
        public bool TryGetValue(object key, out object? value)
        {
            value = null;
            return false;
        }
    }

    private sealed class ReloadableConfigSource(Dictionary<string, string?> values) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new ReloadableConfigProvider(values);
    }

    private sealed class ReloadableConfigProvider(Dictionary<string, string?> values) : ConfigurationProvider
    {
        public override void Load() => Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeTransport : INotificationEmailTransport
    {
        public SmtpSendResult NextResult { get; set; } = SmtpSendResult.Ok;
        public Func<EmailMessageRequest, Task<SmtpSendResult>>? OnSendAsync { get; set; }
        public Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct) =>
            OnSendAsync is not null ? OnSendAsync(message) : Task.FromResult(NextResult);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private async Task MigrateToLatestAsync(string connectionString)
    {
        await using var db = CreateDbContext(connectionString);
        await db.Database.MigrateAsync();
    }

    private async Task<string> CreateIsolatedDatabaseAsync()
    {
        RequireRealPostgres();
        var dbName = $"ea_pr2_email_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        await using (var conn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
            await cmd.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private async Task DropIsolatedDatabaseAsync(string connectionString)
    {
        var targetBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var dbName = targetBuilder.Database;
        if (string.IsNullOrWhiteSpace(dbName) || !dbName.StartsWith("ea_pr2_email_", StringComparison.Ordinal))
        {
            return;
        }

        NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
        var adminBuilder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(adminBuilder.ConnectionString);
        await conn.OpenAsync();
        await using (var terminateCmd = conn.CreateCommand())
        {
            terminateCmd.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid()";
            terminateCmd.Parameters.AddWithValue("db", dbName);
            await terminateCmd.ExecuteNonQueryAsync();
        }
        await using (var dropCmd = conn.CreateCommand())
        {
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\"";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    private static AppDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(options);
    }

    private static async Task<bool> TableExistsAsync(string connectionString, string tableName)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM information_schema.tables
                WHERE table_schema = 'public' AND table_name = @table
            )
            """;
        cmd.Parameters.AddWithValue("table", tableName);
        return (bool)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<List<string>> QueryCheckConstraintsAsync(string connectionString, string tableName)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT con.conname
            FROM pg_constraint con
            INNER JOIN pg_class rel ON rel.oid = con.conrelid
            INNER JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            WHERE nsp.nspname = 'public' AND rel.relname = @table AND con.contype = 'c'
            ORDER BY con.conname
            """;
        cmd.Parameters.AddWithValue("table", tableName);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(reader.GetString(0));
        }
        return list;
    }
}
