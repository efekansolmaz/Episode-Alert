using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.Storage;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle11WebPushAndHangfireUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"c11-h3-h7-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static NotificationDevice CreateDevice(Guid userId, DateTimeOffset createdAt, string? suffix = null) => new()
    {
        UserId = userId,
        DeviceType = DeviceType.WebPush,
        PushEndpoint = $"https://fcm.googleapis.com/fcm/send/{suffix ?? Guid.NewGuid().ToString("N")}",
        PublicKey = "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM",
        AuthKey = "tBHItJI5svbpez7KI4CCXg",
        IsActive = true,
        CreatedAt = createdAt,
    };

    private static (WebPushNotificationChannel Channel, NotificationDevice Device) CreateSingleDeviceChannel(
        AppDbContext db,
        FakeTimeProvider clock,
        IWebPushSender sender,
        WebPushOptions? customOptions = null)
    {
        var userId = Guid.NewGuid();
        var now = clock.GetUtcNow();
        var device = CreateDevice(userId, now);
        db.NotificationDevices.Add(device);
        db.SaveChanges();

        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("c11-test");
        var vapid = PushKeyProvider.GenerateVapidKeys();
        var options = customOptions ?? new WebPushOptions();
        options.PublicKey ??= vapid.PublicKey;
        options.PrivateKey ??= vapid.PrivateKey;
        var wrapped = Options.Create(options);
        var keyProvider = new PushKeyProvider(db, dp, wrapped, clock, NullLogger<PushKeyProvider>.Instance);
        var channel = new WebPushNotificationChannel(
            db, keyProvider, sender, wrapped, clock, NullLogger<WebPushNotificationChannel>.Instance);
        return (channel, device);
    }

    private static async Task<List<ChannelDeliveryResult>> CollectAsync(
        WebPushNotificationChannel channel,
        NotificationOutboxMessage msg,
        CancellationToken ct = default)
    {
        var payload = NotificationPayload.Deserialize(msg.Payload);
        var results = new List<ChannelDeliveryResult>();
        await foreach (var r in channel.DeliverAsync(msg, payload, new HashSet<Guid>(), ct))
        {
            results.Add(r);
        }
        return results;
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task C10NewH3_Repeated429Or5xx_IncrementsFailureCount_AndDeactivatesDeviceAtThreshold(HttpStatusCode statusCode)
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var sender = new DelegateWebPushSender((_, _) => Task.FromResult(statusCode));
        var (channel, device) = CreateSingleDeviceChannel(db, clock, sender, new WebPushOptions
        {
            MaxConsecutiveTransientFailures = 3,
        });
        var msg = DueNotificationProcessor.CreateTest(device.UserId, "en", NotificationChannel.WebPush, clock.GetUtcNow());

        // Attempts 1 & 2 remain transient and keep device active
        var r1 = await CollectAsync(channel, msg);
        r1.Should().ContainSingle().Which.IsTransientFailure.Should().BeTrue();
        device.FailureCount.Should().Be(1);
        device.IsActive.Should().BeTrue();

        var r2 = await CollectAsync(channel, msg);
        r2.Should().ContainSingle().Which.IsTransientFailure.Should().BeTrue();
        device.FailureCount.Should().Be(2);
        device.IsActive.Should().BeTrue();

        // Attempt 3 reaches threshold -> deactivated and non-transient so retry loop stops cleanly
        var r3 = await CollectAsync(channel, msg);
        r3.Should().ContainSingle().Which.IsTransientFailure.Should().BeFalse();
        device.FailureCount.Should().Be(3);
        device.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task C10NewH3_TransportException_AndPerDeviceTimeout_TrackFailures_AndDeactivateAtThreshold()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var attempt = 0;
        var sender = new DelegateWebPushSender(async (_, ct) =>
        {
            attempt++;
            if (attempt == 1)
            {
                throw new HttpRequestException("Connection reset by peer");
            }
            if (attempt == 2)
            {
                // Hang until PerDeviceTimeoutSeconds fires via FakeTimeProvider
                var tcs = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                return await tcs.Task;
            }
            throw new IOException("Unexpected socket EOF");
        });

        var (channel, device) = CreateSingleDeviceChannel(db, clock, sender, new WebPushOptions
        {
            MaxConsecutiveTransientFailures = 3,
            PerDeviceTimeoutSeconds = 2,
            PerMessageBudgetSeconds = 30,
        });
        var msg = DueNotificationProcessor.CreateTest(device.UserId, "en", NotificationChannel.WebPush, clock.GetUtcNow());

        // Attempt 1: HttpRequestException
        var r1 = await CollectAsync(channel, msg);
        r1.Should().ContainSingle().Which.IsTransientFailure.Should().BeTrue();
        device.FailureCount.Should().Be(1);
        device.IsActive.Should().BeTrue();

        // Attempt 2: Per-device timeout via FakeTimeProvider advance
        var deliverTask = CollectAsync(channel, msg);
        for (var i = 0; i < 30 && attempt < 2; i++)
        {
            await Task.Yield();
        }
        clock.Advance(TimeSpan.FromSeconds(3));
        var r2 = await deliverTask;
        r2.Should().ContainSingle().Which.IsTransientFailure.Should().BeTrue();
        r2[0].Error.Should().Contain("timed out");
        device.FailureCount.Should().Be(2);
        device.IsActive.Should().BeTrue();

        // Attempt 3: IOException reaches threshold -> deactivated
        var r3 = await CollectAsync(channel, msg);
        r3.Should().ContainSingle().Which.IsTransientFailure.Should().BeFalse();
        device.FailureCount.Should().Be(3);
        device.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task C10NewH3_SuccessfulDelivery_ResetsConsecutiveFailureCounter()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var nextStatus = HttpStatusCode.TooManyRequests;
        var sender = new DelegateWebPushSender((_, _) => Task.FromResult(nextStatus));
        var (channel, device) = CreateSingleDeviceChannel(db, clock, sender, new WebPushOptions
        {
            MaxConsecutiveTransientFailures = 4,
        });
        var msg = DueNotificationProcessor.CreateTest(device.UserId, "en", NotificationChannel.WebPush, clock.GetUtcNow());

        await CollectAsync(channel, msg);
        await CollectAsync(channel, msg);
        device.FailureCount.Should().Be(2);
        device.IsActive.Should().BeTrue();

        nextStatus = HttpStatusCode.Created;
        var ok = await CollectAsync(channel, msg);
        ok.Should().ContainSingle().Which.Status.Should().Be(DeliveryStatus.Delivered);
        device.FailureCount.Should().Be(0);
        device.IsActive.Should().BeTrue();
        device.LastUsedAt.Should().Be(clock.GetUtcNow());

        // Subsequent single failure starts from 1, not 3
        nextStatus = HttpStatusCode.ServiceUnavailable;
        await CollectAsync(channel, msg);
        device.FailureCount.Should().Be(1);
        device.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task C10NewH3_MultipleDevices_EnforcesBoundedConcurrency_AndPerMessageBudgetWithoutPenalizingQueuedDevices()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var devices = Enumerable.Range(0, 6).Select(i => CreateDevice(userId, clock.GetUtcNow().AddSeconds(i), $"dev-{i}")).ToList();
        db.NotificationDevices.AddRange(devices);
        await db.SaveChangesAsync();

        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("c11-conc");
        var vapid = PushKeyProvider.GenerateVapidKeys();
        var options = Options.Create(new WebPushOptions
        {
            PublicKey = vapid.PublicKey,
            PrivateKey = vapid.PrivateKey,
            MaxConcurrentDeviceDeliveries = 2,
            PerDeviceTimeoutSeconds = 10,
            PerMessageBudgetSeconds = 3,
            MaxConsecutiveTransientFailures = 2,
        });
        var keyProvider = new PushKeyProvider(db, dp, options, clock, NullLogger<PushKeyProvider>.Instance);

        var inFlight = 0;
        var maxObserved = 0;
        var startedCount = 0;
        var allFirstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new DelegateWebPushSender(async (_, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            while (true)
            {
                var prevMax = Volatile.Read(ref maxObserved);
                if (current <= prevMax || Interlocked.CompareExchange(ref maxObserved, current, prevMax) == prevMax)
                {
                    break;
                }
            }

            if (Interlocked.Increment(ref startedCount) >= 2)
            {
                allFirstWaveStarted.TrySetResult();
            }

            try
            {
                var tcs = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                return await tcs.Task;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        var channel = new WebPushNotificationChannel(db, keyProvider, sender, options, clock, NullLogger<WebPushNotificationChannel>.Instance);
        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, clock.GetUtcNow());

        var collectTask = CollectAsync(channel, msg);
        await allFirstWaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(4));

        var results = await collectTask.WaitAsync(TimeSpan.FromSeconds(5));
        results.Should().HaveCount(6);
        results.Should().OnlyContain(r => r.IsTransientFailure);
        maxObserved.Should().Be(2, "outbound deliveries must run concurrently up to MaxConcurrentDeviceDeliveries");

        // 2 devices actually started and timed out (+1 failure), while 4 queued devices never acquired a slot (0 failures)
        devices.Count(d => d.FailureCount == 1).Should().Be(2);
        devices.Count(d => d.FailureCount == 0).Should().Be(4);
        devices.Should().OnlyContain(d => d.IsActive);
    }

    [Fact]
    public async Task C10NewH3_OutboxDispatcher_ReleasesRemainingClaimsOnBudgetStop_AndSkipsSupersededLease()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var msg1 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, clock.GetUtcNow());
        var msg2 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, clock.GetUtcNow());
        var msg3 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, clock.GetUtcNow());

        // Simulate claim by OutboxStore setting Processing + 5m lease
        var leaseExpiry = clock.GetUtcNow().Add(OutboxDispatcher.Lease);
        foreach (var m in new[] { msg1, msg2, msg3 })
        {
            m.Status = OutboxStatus.Processing;
            m.NextAttemptAt = leaseExpiry;
        }
        // Supersede msg2's NextAttemptAt as if another worker reclaimed it after lease expiration
        msg2.NextAttemptAt = leaseExpiry.AddMinutes(3);

        db.NotificationOutbox.AddRange(msg1, msg2, msg3);
        await db.SaveChangesAsync();
        db.ClearChangeTracker();

        var store = new RecordingOutboxStore([msg1.Id, msg2.Id, msg3.Id]);
        // Advancing clock after first item expires the short batch budget so msg3 claim must be released
        var budgetChannel = new AdvancingClockChannel(clock, TimeSpan.FromSeconds(2));
        var dispatcher = new OutboxDispatcher(
            db,
            store,
            [budgetChannel],
            clock,
            NullLogger<OutboxDispatcher>.Instance,
            batchTimeBudget: TimeSpan.FromSeconds(1));

        var processed = await dispatcher.DispatchAsync(50, CancellationToken.None);
        processed.Should().Be(1, "batch should stop right after budget expires before starting msg2/msg3");
        store.ReleasedCalls.Should().ContainSingle();
        store.ReleasedCalls[0].Ids.Should().BeEquivalentTo([msg2.Id, msg3.Id]);

        // Also verify superseded lease check in isolation when Dispatcher claims [msg2.Id] directly
        var store2 = new RecordingOutboxStore([msg2.Id]);
        var dispatcher2 = new OutboxDispatcher(
            db,
            store2,
            [new InAppNotificationChannel()],
            clock,
            NullLogger<OutboxDispatcher>.Instance);
        await dispatcher2.DispatchAsync(10, CancellationToken.None);
        (await db.NotificationHistory.CountAsync(h => h.OutboxId == msg2.Id)).Should().Be(0,
            "message whose NextAttemptAt was superseded by another worker must not deliver duplicates");
    }

    [Fact]
    public void C10NewH7_SkipConcurrentExecutionAttribute_CancelsImmediatelyOnContention_AndWorkerJobsHaveExplicitPolicies()
    {
        var filter = new SkipConcurrentExecutionAttribute("episodealert:test-lock");
        var method = typeof(DummyHangfireJobs).GetMethod(nameof(DummyHangfireJobs.ExecuteAsync), BindingFlags.Static | BindingFlags.Public)!;
        var bgJob = new BackgroundJob("job-1", new Job(method), DateTime.UtcNow);
        var cancelToken = Substitute.For<IJobCancellationToken>();

        // 1. Contended lock -> immediately sets Canceled = true without blocking
        var storage = Substitute.For<JobStorage>();
        var contendedConnection = Substitute.For<IStorageConnection>();
        contendedConnection.AcquireDistributedLock("episodealert:test-lock", TimeSpan.Zero)
            .Returns(_ => throw new DistributedLockTimeoutException("episodealert:test-lock"));
        var performCtx1 = new PerformContext(storage, contendedConnection, bgJob, cancelToken);
        var performing1 = new PerformingContext(performCtx1);

        filter.OnPerforming(performing1);
        performing1.Canceled.Should().BeTrue();
        var performed1 = new PerformedContext(performCtx1, null, true, null);
        filter.OnPerformed(performed1);

        // 2. Uncontended lock -> acquires and disposes lock cleanly on OnPerformed
        var acquiredLock = Substitute.For<IDisposable>();
        var freeConnection = Substitute.For<IStorageConnection>();
        freeConnection.AcquireDistributedLock("episodealert:test-lock", TimeSpan.Zero).Returns(acquiredLock);
        var performCtx2 = new PerformContext(storage, freeConnection, bgJob, cancelToken);
        var performing2 = new PerformingContext(performCtx2);

        filter.OnPerforming(performing2);
        performing2.Canceled.Should().BeFalse();
        var performed2 = new PerformedContext(performCtx2, null, false, null);
        filter.OnPerformed(performed2);
        acquiredLock.Received(1).Dispose();

        // 3. Verify all WorkerJobs public Run*Async methods replace DisableConcurrentExecution with SkipConcurrentExecution
        var jobMethods = typeof(WorkerJobs).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name.StartsWith("Run", StringComparison.Ordinal))
            .ToList();
        jobMethods.Should().HaveCount(8);
        foreach (var jm in jobMethods)
        {
            jm.GetCustomAttributes<DisableConcurrentExecutionAttribute>().Should().BeEmpty($"{jm.Name} must not block worker pool");
            jm.GetCustomAttributes<SkipConcurrentExecutionAttribute>().Should().ContainSingle($"{jm.Name} must use non-blocking SkipConcurrentExecutionAttribute");
            jm.GetCustomAttributes<AutomaticRetryAttribute>().Should().ContainSingle($"{jm.Name} must declare explicit AutomaticRetry policy");
        }

        // High-frequency polling jobs avoid retry pileups (Attempts = 0), while infrequent sync/cleanup keep bounded transient retries (> 0)
        typeof(WorkerJobs).GetMethod(nameof(WorkerJobs.RunDueNotificationsAsync))!
            .GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts.Should().Be(0);
        typeof(WorkerJobs).GetMethod(nameof(WorkerJobs.RunOutboxDispatchAsync))!
            .GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts.Should().Be(0);
        typeof(WorkerJobs).GetMethod(nameof(WorkerJobs.RunCleanupAsync))!
            .GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts.Should().BeGreaterThan(0);
        typeof(WorkerJobs).GetMethod(nameof(WorkerJobs.RunScheduleSyncAsync))!
            .GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts.Should().BeGreaterThan(0);
    }

    [Fact]
    public void C10NewH7_SanitizeForPersistence_StripsNullBytesAndUnpairedSurrogates_WhilePreservingValidEmoji()
    {
        var raw = "Show\0Title\uD800Mid\uDC00End🎉!";
        var clean = NotificationOutboxMessage.SanitizeForPersistence(raw);
        clean.Should().Be("ShowTitleMidEnd🎉!");
        clean.Should().NotContain("\0");

        var payloadJson = new NotificationPayload("Title\0Bad\uD83D", "Body\0🎉", "/shows/1\0", "ep-1\0", "en\0").Serialize();
        payloadJson.Should().NotContain("\\u0000");
        var decoded = JsonSerializer.Deserialize<NotificationPayload>(payloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        decoded.Title.Should().Be("TitleBad");
        decoded.Body.Should().Be("Body🎉");
        decoded.Url.Should().Be("/shows/1");
    }

    [Fact]
    public async Task C10NewH7_DueNotificationProcessor_DeadLettersPoisonAndRetryExhaustedScheduledNotifications()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();

        var userId = Guid.NewGuid();
        var show = new Show { Title = "Poison\0Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep = new Episode { Show = show, ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var rel = EpisodeRelease.Create(ep.Id, "US", now, true, ProviderKind.Tvmaze, Confidence.High, now);
        rel.Episode = ep;
        var snExhausted = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            EpisodeRelease = rel,
            NotificationType = NotificationType.Aired,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = now,
            Status = ScheduledNotificationStatus.Pending,
            AttemptCount = ScheduledNotification.MaxProcessingAttempts - 1,
            IdempotencyKey = "k-exhausted",
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now.AddMinutes(-10),
        };
        var snHealthy = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            EpisodeRelease = rel,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            Status = ScheduledNotificationStatus.Pending,
            IdempotencyKey = "k-healthy",
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now.AddMinutes(-10),
        };
        // Set release in the future for UpcomingReminder validity
        rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(2), true, ProviderKind.Tvmaze, Confidence.High, now);
        rel.Episode = ep;
        snExhausted.EpisodeReleaseId = rel.Id;
        snExhausted.EpisodeRelease = rel;
        snExhausted.ReleaseScheduledAtUtc = rel.ScheduledAtUtc;
        snHealthy.EpisodeReleaseId = rel.Id;
        snHealthy.EpisodeRelease = rel;
        snHealthy.ReleaseScheduledAtUtc = rel.ScheduledAtUtc;

        db.Shows.Add(show);
        db.Seasons.Add(season);
        db.Episodes.Add(ep);
        db.EpisodeReleases.Add(rel);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        db.ScheduledNotifications.AddRange(snExhausted, snHealthy);
        await db.SaveChangesAsync();

        var store = new ScheduledNotificationStore(db, clock);
        var wrappedDb = new ThrowingSaveContext(db, new DbUpdateException("Simulated exhausted DB error"));

        // 1. Single-item permanent/exhausted failure dead-letters immediately instead of infinite retry
        var singleProcessor = new DueNotificationProcessor(
            wrappedDb,
            new FixedScheduledStore([snExhausted.Id]),
            new UserContextLoader(db),
            clock,
            NullLogger<DueNotificationProcessor>.Instance);
        snExhausted.AttemptCount = ScheduledNotification.MaxProcessingAttempts;
        await db.SaveChangesAsync();

        wrappedDb.ThrowOnceThenSucceed();
        var count = await singleProcessor.ProcessAsync(10, CancellationToken.None);
        count.Should().Be(0);

        var reloaded = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snExhausted.Id);
        reloaded.Status.Should().Be(ScheduledNotificationStatus.Failed);
        reloaded.CancelReason.Should().Be("max_attempts_exceeded");
        reloaded.LastError.Should().Contain("Simulated exhausted DB error");

        // Subsequent ClaimDueBatchAsync never reclaims dead-lettered rows
        var claimedAgain = await store.ClaimDueBatchAsync(10, CancellationToken.None);
        claimedAgain.Should().NotContain(snExhausted.Id);

        // 2. Reactivate resets AttemptCount and LastError
        var entity = await db.ScheduledNotifications.FirstAsync(s => s.Id == snExhausted.Id);
        entity.Status = ScheduledNotificationStatus.Pending;
        entity.Cancel("notifications_disabled", now);
        entity.Reactivate(now.AddHours(1), NotificationChannel.InApp, 0, now).Should().BeTrue();
        entity.AttemptCount.Should().Be(0);
        entity.LastError.Should().BeNull();

        // 3. Multi-item batch fallback dead-letters exhausted poison item while still delivering healthy sibling
        var snPoison = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.Aired,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            Status = ScheduledNotificationStatus.Enqueued,
            AttemptCount = ScheduledNotification.MaxProcessingAttempts,
            IdempotencyKey = "k-multi-poison",
            CreatedAt = now.AddMinutes(-10),
            UpdatedAt = now.AddMinutes(-10),
        };
        db.ScheduledNotifications.Add(snPoison);
        await db.SaveChangesAsync();

        var batchProcessor = new DueNotificationProcessor(
            wrappedDb,
            new FixedScheduledStore([snPoison.Id, snHealthy.Id]),
            new UserContextLoader(db),
            clock,
            NullLogger<DueNotificationProcessor>.Instance);
        // Fail batch SaveChangesAsync AND Fail snPoison's fallback SaveChangesAsync -> dead-letters snPoison, saves snHealthy
        wrappedDb.ThrowForKeys("k-multi-poison");
        var fallbackEnqueued = await batchProcessor.ProcessAsync(10, CancellationToken.None);
        fallbackEnqueued.Should().Be(1);

        var poisonAfter = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snPoison.Id);
        poisonAfter.Status.Should().Be(ScheduledNotificationStatus.Failed);
        poisonAfter.CancelReason.Should().Be("max_attempts_exceeded");
        var healthyAfter = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == snHealthy.Id);
        healthyAfter.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
    }

    private sealed class DummyHangfireJobs
    {
        public static Task ExecuteAsync() => Task.CompletedTask;
    }

    private sealed class DelegateWebPushSender(Func<NotificationDevice, CancellationToken, Task<HttpStatusCode>> fn) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string payloadJson, string topic, VapidAuthentication vapid, CancellationToken ct) =>
            fn(device, ct);
    }

    private sealed class RecordingOutboxStore(IReadOnlyList<Guid> ids) : IOutboxStore
    {
        public List<(IReadOnlyList<Guid> Ids, DateTimeOffset MaxExpiry)> ReleasedCalls { get; } = [];
        public Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct) => Task.FromResult(ids);
        public Task ReleaseClaimsAsync(IReadOnlyList<Guid> releasedIds, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct)
        {
            ReleasedCalls.Add((releasedIds, maxExpectedLeaseExpiry));
            return Task.CompletedTask;
        }
    }

    private sealed class FixedScheduledStore(IReadOnlyList<Guid> ids) : IScheduledNotificationStore
    {
        public Task<IReadOnlyList<Guid>> ClaimDueBatchAsync(int batchSize, CancellationToken ct) => Task.FromResult(ids);
        public Task<int> InsertIgnoreConflictsAsync(IReadOnlyList<ScheduledNotification> notifications, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class AdvancingClockChannel(FakeTimeProvider clock, TimeSpan step) : INotificationChannel
    {
        public NotificationChannel Channel => NotificationChannel.InApp;
        public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
            NotificationOutboxMessage message,
            NotificationPayload payload,
            IReadOnlySet<Guid> alreadyDeliveredDevices,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            clock.Advance(step);
            await Task.CompletedTask;
            yield return new(null, DeliveryStatus.Delivered, false, null);
        }
    }

    private sealed class ThrowingSaveContext(AppDbContext inner, Exception toThrow) : IAppDbContext
    {
        public bool ShouldThrowOnSave { get; set; }
        private bool _throwOnce;
        private readonly HashSet<string> _failingOutboxKeys = new(StringComparer.Ordinal);
        public void ThrowOnceThenSucceed() { ShouldThrowOnSave = false; _throwOnce = true; _failingOutboxKeys.Clear(); }
        public void ThrowForKeys(params string[] keys)
        {
            ShouldThrowOnSave = false;
            _throwOnce = false;
            _failingOutboxKeys.Clear();
            foreach (var k in keys) _failingOutboxKeys.Add(k);
        }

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
        public Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;
        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public bool IsPermanentDataException(Exception exception) => inner.IsPermanentDataException(exception);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) => inner.FilterUserShowsByTitle(query, searchTerm);
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var hasFailingOutbox = _failingOutboxKeys.Count > 0 && inner.ChangeTracker.Entries<NotificationOutboxMessage>()
                .Any(e => e.State == EntityState.Added && _failingOutboxKeys.Contains(e.Entity.IdempotencyKey));
            if (ShouldThrowOnSave || _throwOnce || hasFailingOutbox)
            {
                _throwOnce = false;
                throw toThrow;
            }
            return inner.SaveChangesAsync(cancellationToken);
        }
    }
}
