using System.Collections.Concurrent;
using System.Net;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle12WebPushSemaphoreRaceUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"c12-m1-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static NotificationDevice CreateDevice(Guid userId, DateTimeOffset createdAt, string suffix) => new()
    {
        UserId = userId,
        DeviceType = DeviceType.WebPush,
        PushEndpoint = $"https://fcm.googleapis.com/fcm/send/{suffix}",
        PublicKey = "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM",
        AuthKey = "tBHItJI5svbpez7KI4CCXg",
        IsActive = true,
        CreatedAt = createdAt,
    };

    private static WebPushNotificationChannel CreateChannel(
        AppDbContext db,
        FakeTimeProvider clock,
        IWebPushSender sender,
        WebPushOptions customOptions)
    {
        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("c12-m1-test");
        var vapid = PushKeyProvider.GenerateVapidKeys();
        customOptions.PublicKey ??= vapid.PublicKey;
        customOptions.PrivateKey ??= vapid.PrivateKey;
        var wrapped = Options.Create(customOptions);
        var keyProvider = new PushKeyProvider(db, dp, wrapped, clock, NullLogger<PushKeyProvider>.Instance);
        return new WebPushNotificationChannel(
            db,
            keyProvider,
            sender,
            wrapped,
            clock,
            NullLogger<WebPushNotificationChannel>.Instance);
    }

    private static async Task<List<ChannelDeliveryResult>> CollectAsync(
        WebPushNotificationChannel channel,
        NotificationOutboxMessage msg,
        CancellationToken ct = default)
    {
        var payload = NotificationPayload.Deserialize(msg.Payload);
        var results = new List<ChannelDeliveryResult>();
        await foreach (var result in channel.DeliverAsync(msg, payload, new HashSet<Guid>(), ct))
        {
            results.Add(result);
        }

        return results;
    }

    private static void RecordMax(ref int maxObserved, int current)
    {
        while (true)
        {
            var prev = Volatile.Read(ref maxObserved);
            if (current <= prev || Interlocked.CompareExchange(ref maxObserved, current, prev) == prev)
            {
                return;
            }
        }
    }

    [Fact]
    public async Task C12M1_BudgetExpiresDuringSemaphoreReleaseRace_NeverInvokesSenderOrPenalizesQueuedDevices()
    {
        for (var iteration = 0; iteration < 25; iteration++)
        {
            await using var db = CreateInMemoryDb();
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
            var userId = Guid.NewGuid();
            var devices = Enumerable.Range(0, 8)
                .Select(i => CreateDevice(userId, clock.GetUtcNow().AddSeconds(i), $"race-{iteration}-{i}"))
                .ToList();
            db.NotificationDevices.AddRange(devices);
            await db.SaveChangesAsync();

            var inFlight = 0;
            var maxObserved = 0;
            var startedCount = 0;
            var senderInvokedIds = new ConcurrentBag<Guid>();
            var firstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var sender = new TestWebPushSender(async (device, ct) =>
            {
                senderInvokedIds.Add(device.Id);
                var current = Interlocked.Increment(ref inFlight);
                RecordMax(ref maxObserved, current);

                if (Interlocked.Increment(ref startedCount) >= 2)
                {
                    firstWaveStarted.TrySetResult();
                }

                try
                {
                    // Intentionally omit RunContinuationsAsynchronously so cancellation triggers
                    // finally { semaphore.Release(); } synchronously during clock.Advance(),
                    // exercising the exact Release()-before-WaitAsync-cancellation race.
                    var tcs = new TaskCompletionSource<HttpStatusCode>();
                    using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                    return await tcs.Task;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            });

            var channel = CreateChannel(db, clock, sender, new WebPushOptions
            {
                MaxConcurrentDeviceDeliveries = 2,
                PerDeviceTimeoutSeconds = 10,
                PerMessageBudgetSeconds = 3,
                MaxConsecutiveTransientFailures = 2,
            });
            var deliveryStart = clock.GetUtcNow();
            var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, deliveryStart);

            var collectTask = CollectAsync(channel, msg);
            await firstWaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(4));

            var results = await collectTask.WaitAsync(TimeSpan.FromSeconds(5));
            results.Should().HaveCount(8);
            results.Should().OnlyContain(r => r.Status == DeliveryStatus.Failed && r.IsTransientFailure);

            maxObserved.Should().Be(2);
            Volatile.Read(ref inFlight).Should().Be(0);
            senderInvokedIds.Distinct().Should().HaveCount(2,
                "queued devices woken by semaphore.Release after budget expiry must not invoke sender");
            devices.Count(d => d.FailureCount == 1).Should().Be(2);
            devices.Count(d => d.FailureCount == 0).Should().Be(6);
            devices.Should().OnlyContain(d => d.IsActive);
        }
    }

    [Fact]
    public async Task C12M1_MixedSucceededFailedInFlightAndQueuedDevices_CountsOnlyActualFailures_AndPreservesDeactivation()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var devices = Enumerable.Range(0, 6)
            .Select(i => CreateDevice(userId, clock.GetUtcNow().AddSeconds(i), $"mixed-{i}"))
            .ToList();
        db.NotificationDevices.AddRange(devices);
        await db.SaveChangesAsync();

        var wave1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wave1Started = 0;
        var wave1Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wave2Started = 0;
        var wave2Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = 0;
        var maxObserved = 0;
        var senderInvokedIds = new ConcurrentBag<Guid>();

        var sender = new TestWebPushSender(async (device, ct) =>
        {
            senderInvokedIds.Add(device.Id);
            var current = Interlocked.Increment(ref inFlight);
            RecordMax(ref maxObserved, current);
            try
            {
                if (device.Id == devices[0].Id || device.Id == devices[1].Id)
                {
                    if (Interlocked.Increment(ref wave1Started) == 2)
                    {
                        wave1Ready.TrySetResult();
                    }

                    await wave1Release.Task.WaitAsync(ct);
                    return device.Id == devices[0].Id
                        ? HttpStatusCode.Created
                        : HttpStatusCode.ServiceUnavailable;
                }

                if (Interlocked.Increment(ref wave2Started) == 2)
                {
                    wave2Ready.TrySetResult();
                }

                var blockTcs = new TaskCompletionSource<HttpStatusCode>();
                using var reg = ct.Register(() => blockTcs.TrySetCanceled(ct));
                return await blockTcs.Task;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        var channel = CreateChannel(db, clock, sender, new WebPushOptions
        {
            MaxConcurrentDeviceDeliveries = 2,
            PerDeviceTimeoutSeconds = 10,
            PerMessageBudgetSeconds = 3,
            MaxConsecutiveTransientFailures = 2,
        });
        var deliveryStart = clock.GetUtcNow();
        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, deliveryStart);

        var collectTask = CollectAsync(channel, msg);
        await wave1Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        wave1Release.TrySetResult();
        await wave2Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(4));

        var results = await collectTask.WaitAsync(TimeSpan.FromSeconds(5));
        results.Should().HaveCount(6);
        maxObserved.Should().Be(2);
        Volatile.Read(ref inFlight).Should().Be(0);

        var byDevice = results.ToDictionary(r => r.DeviceId!.Value);
        byDevice[devices[0].Id].Status.Should().Be(DeliveryStatus.Delivered);
        byDevice[devices[1].Id].Should().BeEquivalentTo(new ChannelDeliveryResult(devices[1].Id, DeliveryStatus.Failed, true, "HTTP 503"));
        byDevice[devices[2].Id].IsTransientFailure.Should().BeTrue();
        byDevice[devices[3].Id].IsTransientFailure.Should().BeTrue();
        byDevice[devices[4].Id].IsTransientFailure.Should().BeTrue();
        byDevice[devices[5].Id].IsTransientFailure.Should().BeTrue();

        devices[0].FailureCount.Should().Be(0);
        devices[0].LastUsedAt.Should().Be(deliveryStart);
        devices[1].FailureCount.Should().Be(1);
        devices[2].FailureCount.Should().Be(1);
        devices[3].FailureCount.Should().Be(1);
        devices[4].FailureCount.Should().Be(0);
        devices[5].FailureCount.Should().Be(0);
        devices.Should().OnlyContain(d => d.IsActive);

        senderInvokedIds.Should().NotContain(devices[4].Id);
        senderInvokedIds.Should().NotContain(devices[5].Id);

        // Next attempt where dev-1 fails again reaches MaxConsecutiveTransientFailures=2 and deactivates dev-1.
        var secondAttemptChannel = CreateChannel(
            db,
            clock,
            new TestWebPushSender((d, _) => Task.FromResult(
                d.Id == devices[1].Id ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created)),
            new WebPushOptions
            {
                MaxConcurrentDeviceDeliveries = 2,
                PerDeviceTimeoutSeconds = 10,
                PerMessageBudgetSeconds = 30,
                MaxConsecutiveTransientFailures = 2,
            });
        var secondMsg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, clock.GetUtcNow());
        var secondResults = await CollectAsync(secondAttemptChannel, secondMsg);
        var dev1Second = secondResults.Single(r => r.DeviceId == devices[1].Id);
        dev1Second.Status.Should().Be(DeliveryStatus.Failed);
        dev1Second.IsTransientFailure.Should().BeFalse();
        devices[1].FailureCount.Should().Be(2);
        devices[1].IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task C12M1_CallerCancellationWhileWaitingOnSemaphore_DoesNotPenalizeDevices_OrLeakRunningTasks()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var devices = Enumerable.Range(0, 6)
            .Select(i => CreateDevice(userId, clock.GetUtcNow().AddSeconds(i), $"cancel-{i}"))
            .ToList();
        db.NotificationDevices.AddRange(devices);
        await db.SaveChangesAsync();

        var inFlight = 0;
        var startedCount = 0;
        var firstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var senderInvokedIds = new ConcurrentBag<Guid>();

        var sender = new TestWebPushSender(async (device, ct) =>
        {
            senderInvokedIds.Add(device.Id);
            Interlocked.Increment(ref inFlight);
            if (Interlocked.Increment(ref startedCount) >= 2)
            {
                firstWaveStarted.TrySetResult();
            }

            try
            {
                var tcs = new TaskCompletionSource<HttpStatusCode>();
                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                return await tcs.Task;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        var channel = CreateChannel(db, clock, sender, new WebPushOptions
        {
            MaxConcurrentDeviceDeliveries = 2,
            PerDeviceTimeoutSeconds = 10,
            PerMessageBudgetSeconds = 30,
            MaxConsecutiveTransientFailures = 3,
        });
        var deliveryStart = clock.GetUtcNow();
        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, deliveryStart);

        using var callerCts = new CancellationTokenSource();
        var collectTask = CollectAsync(channel, msg, callerCts.Token);
        await firstWaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        callerCts.Cancel();

        var act = () => collectTask.WaitAsync(TimeSpan.FromSeconds(5));
        await act.Should().ThrowAsync<OperationCanceledException>();

        Volatile.Read(ref inFlight).Should().Be(0);
        senderInvokedIds.Distinct().Should().HaveCount(2);
        devices.Should().OnlyContain(d => d.FailureCount == 0 && d.IsActive);
    }

    [Fact]
    public async Task C12M1_MultiWaveDeliveryWithMixedErrorsAndPerDeviceTimeout_EnforcesConcurrencyWithoutPermitLeakOrOverRelease()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var devices = Enumerable.Range(0, 12)
            .Select(i => CreateDevice(userId, clock.GetUtcNow().AddSeconds(i), $"wave-{i}"))
            .ToList();
        db.NotificationDevices.AddRange(devices);
        await db.SaveChangesAsync();

        var inFlight = 0;
        var maxObserved = 0;
        var wave1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wave1Started = 0;
        var wave1Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutDeviceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sender = new TestWebPushSender(async (device, ct) =>
        {
            var current = Interlocked.Increment(ref inFlight);
            RecordMax(ref maxObserved, current);
            try
            {
                if (device.Id == devices[0].Id || device.Id == devices[1].Id || device.Id == devices[2].Id)
                {
                    if (Interlocked.Increment(ref wave1Started) == 3)
                    {
                        wave1Ready.TrySetResult();
                    }

                    await wave1Release.Task.WaitAsync(ct);
                    return HttpStatusCode.Created;
                }

                if (device.Id == devices[3].Id || device.Id == devices[4].Id || device.Id == devices[5].Id)
                {
                    return HttpStatusCode.ServiceUnavailable;
                }

                if (device.Id == devices[6].Id || device.Id == devices[7].Id)
                {
                    throw new HttpRequestException("Simulated network drop");
                }

                if (device.Id == devices[8].Id)
                {
                    return HttpStatusCode.Gone;
                }

                if (device.Id == devices[9].Id)
                {
                    timeoutDeviceStarted.TrySetResult();
                    var tcs = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                    return await tcs.Task;
                }

                return HttpStatusCode.Created;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        var channel = CreateChannel(db, clock, sender, new WebPushOptions
        {
            MaxConcurrentDeviceDeliveries = 3,
            PerDeviceTimeoutSeconds = 2,
            PerMessageBudgetSeconds = 30,
            MaxConsecutiveTransientFailures = 3,
        });
        var deliveryStart = clock.GetUtcNow();
        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, deliveryStart);

        var collectTask = CollectAsync(channel, msg);
        await wave1Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        wave1Release.TrySetResult();
        await timeoutDeviceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(3));

        var results = await collectTask.WaitAsync(TimeSpan.FromSeconds(5));
        results.Should().HaveCount(12);
        maxObserved.Should().Be(3);
        Volatile.Read(ref inFlight).Should().Be(0);

        foreach (var idx in new[] { 0, 1, 2, 10, 11 })
        {
            devices[idx].FailureCount.Should().Be(0);
            devices[idx].IsActive.Should().BeTrue();
            devices[idx].LastUsedAt.Should().Be(deliveryStart);
        }

        foreach (var idx in new[] { 3, 4, 5, 6, 7, 9 })
        {
            devices[idx].FailureCount.Should().Be(1);
            devices[idx].IsActive.Should().BeTrue();
        }

        devices[8].IsActive.Should().BeFalse();
        devices[8].FailureCount.Should().Be(0);
    }

    [Fact]
    public async Task C12M1_EarlyConsumerBreak_CancelsRemainingWorkCleanlyWithoutPenalizingQueuedDevices()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var devices = Enumerable.Range(0, 6)
            .Select(i => CreateDevice(userId, clock.GetUtcNow().AddSeconds(i), $"break-{i}"))
            .ToList();
        db.NotificationDevices.AddRange(devices);
        await db.SaveChangesAsync();

        var inFlight = 0;
        var blockedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var senderInvokedIds = new ConcurrentBag<Guid>();

        var sender = new TestWebPushSender(async (device, ct) =>
        {
            senderInvokedIds.Add(device.Id);
            Interlocked.Increment(ref inFlight);
            try
            {
                if (device.Id == devices[0].Id)
                {
                    return HttpStatusCode.Created;
                }

                blockedStarted.TrySetResult();
                var tcs = new TaskCompletionSource<HttpStatusCode>();
                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
                return await tcs.Task;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });

        var channel = CreateChannel(db, clock, sender, new WebPushOptions
        {
            MaxConcurrentDeviceDeliveries = 1,
            PerDeviceTimeoutSeconds = 10,
            PerMessageBudgetSeconds = 30,
            MaxConsecutiveTransientFailures = 3,
        });
        var deliveryStart = clock.GetUtcNow();
        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, deliveryStart);
        var payload = NotificationPayload.Deserialize(msg.Payload);

        var received = new List<ChannelDeliveryResult>();
        await foreach (var result in channel.DeliverAsync(msg, payload, new HashSet<Guid>(), CancellationToken.None))
        {
            received.Add(result);
            if (result.Status == DeliveryStatus.Delivered)
            {
                await blockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                break;
            }
        }

        received.Should().ContainSingle().Which.DeviceId.Should().Be(devices[0].Id);
        Volatile.Read(ref inFlight).Should().Be(0);
        senderInvokedIds.Distinct().Should().HaveCount(2);
        for (var i = 2; i < devices.Count; i++)
        {
            senderInvokedIds.Should().NotContain(devices[i].Id);
            devices[i].FailureCount.Should().Be(0);
            devices[i].IsActive.Should().BeTrue();
        }
    }

    private sealed class TestWebPushSender(Func<NotificationDevice, CancellationToken, Task<HttpStatusCode>> fn) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(
            NotificationDevice device,
            string payloadJson,
            string topic,
            VapidAuthentication vapid,
            CancellationToken ct) =>
            fn(device, ct);
    }
}
