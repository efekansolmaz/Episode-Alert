using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle12WorkerOutboxReliabilityUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"c12-t2-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public void C12M6_PollIterationBudget_AndStageDefaults_RemainSafelyBelowStaleThresholdAcrossAllPollIntervals()
    {
        for (var configuredPollSeconds = 0; configuredPollSeconds <= 120; configuredPollSeconds++)
        {
            var effectivePoll = TimeSpan.FromSeconds(WorkerHealthState.NormalizeOutboxPollSeconds(configuredPollSeconds));
            var staleThreshold = WorkerHealthState.CalculateStaleThreshold(configuredPollSeconds);
            var iterationBudget = WorkerHealthState.CalculatePollIterationBudget(configuredPollSeconds);

            iterationBudget.Should().BeGreaterThan(TimeSpan.Zero);
            (effectivePoll + iterationBudget).Should().BeLessThanOrEqualTo(
                staleThreshold - TimeSpan.FromSeconds(WorkerHealthState.PollBudgetSafetyMarginSeconds),
                $"configured OutboxPollSeconds={configuredPollSeconds} must leave >= {WorkerHealthState.PollBudgetSafetyMarginSeconds}s safety headroom below stale threshold {staleThreshold}");
        }

        // Combined default stage budgets must fit cleanly within the default 5s poll iteration budget.
        var defaultPollBudget = WorkerHealthState.CalculatePollIterationBudget(new JobScheduleOptions().OutboxPollSeconds);
        defaultPollBudget.Should().Be(TimeSpan.FromSeconds(40));
        (ReleaseEventNotifier.DefaultBatchTimeBudget + OutboxDispatcher.DefaultBatchTimeBudget)
            .Should().BeLessThanOrEqualTo(defaultPollBudget);

        var defaultWebPush = new WebPushOptions();
        defaultWebPush.GetPerMessageBudget().Should().BeLessThanOrEqualTo(OutboxDispatcher.DefaultBatchTimeBudget);
    }

    [Fact]
    public async Task C12M6_RunPollIterationAsync_WhenIterationBudgetExpires_StopsCleanlyReleasesClaimsAndKeepsHealthReady()
    {
        var now = new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var dbName = $"c12-m6-poll-{Guid.NewGuid():N}";
        var dbOpts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        var firstDeliveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowChannel = new BlockingUntilCancelledChannel(firstDeliveryStarted);

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddScoped(_ => new AppDbContext(dbOpts));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddScoped<IOutboxStore, OutboxStore>();
        services.AddScoped<IScheduledNotificationStore, ScheduledNotificationStore>();
        services.AddScoped<IReleaseEventStore, ReleaseEventStore>();
        services.AddScoped<UserContextLoader>();
        services.AddScoped<INotificationChannel>(_ => slowChannel);
        services.AddScoped(sp => new ReleaseEventNotifier(
            sp.GetRequiredService<IAppDbContext>(),
            sp.GetRequiredService<UserContextLoader>(),
            clock,
            NullLogger<ReleaseEventNotifier>.Instance,
            sp.GetRequiredService<IScheduledNotificationStore>(),
            sp.GetRequiredService<IReleaseEventStore>(),
            scopeFactory: null));
        services.AddScoped(sp => new DueNotificationProcessor(
            sp.GetRequiredService<IAppDbContext>(),
            sp.GetRequiredService<IScheduledNotificationStore>(),
            sp.GetRequiredService<UserContextLoader>(),
            clock,
            NullLogger<DueNotificationProcessor>.Instance));
        services.AddScoped(sp => new OutboxDispatcher(
            sp.GetRequiredService<IAppDbContext>(),
            sp.GetRequiredService<IOutboxStore>(),
            sp.GetServices<INotificationChannel>(),
            clock,
            NullLogger<OutboxDispatcher>.Instance));

        await using var sp = services.BuildServiceProvider();

        Guid msg1Id;
        Guid msg2Id;
        using (var seedScope = sp.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userId = Guid.NewGuid();
            var m1 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
            var m2 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now.AddSeconds(1));
            msg1Id = m1.Id;
            msg2Id = m2.Id;
            seedDb.NotificationOutbox.AddRange(m1, m2);
            await seedDb.SaveChangesAsync();
        }

        var pollOutcomes = new ConcurrentQueue<string>();
        using var metrics = new EpisodeAlertMetrics();
        using var listener = CreatePollOutcomeListener(metrics, pollOutcomes);
        var healthState = new WorkerHealthState();
        healthState.MarkSchemaInitialized();
        healthState.MarkJobsRegistered();
        healthState.RecordPollSuccess(now);

        var coordinator = new WorkerCoordinatorService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions { OutboxPollSeconds = 5 }),
            new ConfigurationBuilder().Build(),
            metrics,
            NullLogger<WorkerCoordinatorService>.Instance,
            healthState,
            clock);

        var pollTask = coordinator.RunPollIterationAsync(CancellationToken.None);
        await firstDeliveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Advance FakeTimeProvider exactly to the 40s iteration budget (< 60s stale threshold).
        var budget = WorkerHealthState.CalculatePollIterationBudget(5);
        clock.Advance(budget);
        await pollTask.WaitAsync(TimeSpan.FromSeconds(5));

        var eval = healthState.EvaluateReadiness(clock.GetUtcNow(), 5);
        eval.IsReady.Should().BeTrue();
        eval.Reason.Should().Be("ready");
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(0);
        healthState.GetSnapshot().LastSuccessfulPollUtc.Should().Be(clock.GetUtcNow());
        pollOutcomes.Should().ContainSingle().Which.Should().Be("budget_exceeded");

        // Second message claim must be released back to Pending immediately so it is not stuck waiting on a 5m lease.
        using (var verifyScope = sp.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var m2After = await verifyDb.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == msg2Id);
            m2After.Status.Should().Be(OutboxStatus.Pending);
            m2After.RetryCount.Should().Be(0);
            _ = msg1Id;
        }

        // Genuine shutdown cancellation still propagates OperationCanceledException without recording poll success/failure.
        using var shutdownCts = new CancellationTokenSource();
        shutdownCts.Cancel();
        await FluentActions.Awaiting(() => coordinator.RunPollIterationAsync(shutdownCts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task C12H3_OutboxStore_InMemory_AdvancesRetryCountOnExpiredProcessingReclaim_AndDeadLettersAtLimit()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var store = new OutboxStore(db, clock);
        var userId = Guid.NewGuid();
        var relId = Guid.NewGuid();

        var sn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = relId,
            NotificationType = NotificationType.Aired,
            Channel = NotificationChannel.InApp,
            DueAtUtc = clock.GetUtcNow().AddMinutes(-5),
            ReleaseScheduledAtUtc = clock.GetUtcNow().AddMinutes(-5),
            Status = ScheduledNotificationStatus.Enqueued,
            IdempotencyKey = $"c12-h3-inmem-{Guid.NewGuid():N}",
            CreatedAt = clock.GetUtcNow().AddMinutes(-5),
            UpdatedAt = clock.GetUtcNow(),
        };
        var outbox = new NotificationOutboxMessage
        {
            UserId = userId,
            ScheduledNotificationId = sn.Id,
            NotificationType = NotificationType.Aired,
            Channel = NotificationChannel.InApp,
            Payload = NotificationComposer.Test("en").Serialize(),
            IdempotencyKey = sn.IdempotencyKey,
            Status = OutboxStatus.Pending,
            NextAttemptAt = clock.GetUtcNow(),
            CreatedAt = clock.GetUtcNow(),
        };
        db.ScheduledNotifications.Add(sn);
        db.NotificationOutbox.Add(outbox);
        await db.SaveChangesAsync();

        // 1. Initial Pending claim preserves RetryCount = 0; releasing early resets to Pending without incrementing RetryCount.
        var initial = await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
        initial.Should().Equal(outbox.Id);
        outbox.Status.Should().Be(OutboxStatus.Processing);
        outbox.RetryCount.Should().Be(0);

        await store.ReleaseClaimsAsync([outbox.Id], clock.GetUtcNow().Add(OutboxDispatcher.Lease).AddSeconds(1), CancellationToken.None);
        outbox.Status.Should().Be(OutboxStatus.Pending);
        outbox.RetryCount.Should().Be(0);

        // Reclaim from Pending keeps RetryCount = 0.
        (await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None)).Should().Equal(outbox.Id);
        outbox.RetryCount.Should().Be(0);

        // 2. Simulate MaxRetries lease expirations (worker crashes while Processing).
        for (var expectedRetry = 1; expectedRetry <= NotificationOutboxMessage.MaxRetries; expectedRetry++)
        {
            clock.Advance(OutboxDispatcher.Lease + TimeSpan.FromSeconds(1));
            var reclaimed = await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
            reclaimed.Should().Equal(outbox.Id);
            outbox.Status.Should().Be(OutboxStatus.Processing);
            outbox.RetryCount.Should().Be(expectedRetry);
        }

        // 3. One more lease expiration after reaching MaxRetries dead-letters both outbox and linked ScheduledNotification.
        clock.Advance(OutboxDispatcher.Lease + TimeSpan.FromSeconds(1));
        var afterExhaustion = await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None);
        afterExhaustion.Should().BeEmpty();
        outbox.Status.Should().Be(OutboxStatus.Failed);
        outbox.ProcessedAt.Should().Be(clock.GetUtcNow());
        outbox.LastError.Should().NotBeNullOrWhiteSpace();
        sn.Status.Should().Be(ScheduledNotificationStatus.Failed);
        sn.CancelReason.Should().Be("outbox_failed");

        // Subsequent polls never reclaim it again.
        clock.Advance(TimeSpan.FromHours(1));
        (await store.ClaimBatchAsync(10, OutboxDispatcher.Lease, CancellationToken.None)).Should().BeEmpty();
    }

    private static MeterListener CreatePollOutcomeListener(EpisodeAlertMetrics metrics, ConcurrentQueue<string> outcomes)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter) &&
                    instrument.Name == EpisodeAlertMetrics.WorkerPollDurationMsName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (!ReferenceEquals(instrument.Meter, metrics.Meter) ||
                instrument.Name != EpisodeAlertMetrics.WorkerPollDurationMsName)
            {
                return;
            }

            foreach (var tag in tags)
            {
                if (tag.Key == "outcome" && tag.Value is string value)
                {
                    outcomes.Enqueue(value);
                }
            }
        });
        listener.Start();
        return listener;
    }

    private sealed class BlockingUntilCancelledChannel(TaskCompletionSource started) : INotificationChannel
    {
        public NotificationChannel Channel => NotificationChannel.InApp;

        public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
            NotificationOutboxMessage message,
            NotificationPayload payload,
            IReadOnlySet<Guid> alreadyDeliveredDevices,
            [EnumeratorCancellation] CancellationToken ct)
        {
            started.TrySetResult();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            await tcs.Task;
            yield break;
        }
    }
}
