using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using Hangfire;
using Hangfire.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class PushDeviceAndWorkerStartupUnitTests
{
    private const string ValidP256dhBase64Url = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U";
    private const string ValidAuthBase64Url = "tBHItJI5svbpez7KI4CCXg";

    [Fact]
    public void RegisterDeviceValidator_Accepts_ValidBase64AndBase64Url_Keys()
    {
        var validator = new RegisterDeviceRequestValidator();

        var urlSafe = new RegisterDeviceRequest(
            DeviceType.WebPush,
            "https://push.example.test/sub/valid-1",
            new PushKeysDto(ValidP256dhBase64Url, ValidAuthBase64Url),
            "TestUA/1.0");
        validator.Validate(urlSafe).IsValid.Should().BeTrue();

        var p256Bytes = new byte[65];
        p256Bytes[0] = 0x04;
        for (var i = 1; i < p256Bytes.Length; i++) p256Bytes[i] = (byte)i;
        var authBytes = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

        var standard = new RegisterDeviceRequest(
            DeviceType.WebPush,
            "https://push.example.test/sub/valid-2",
            new PushKeysDto(Convert.ToBase64String(p256Bytes), Convert.ToBase64String(authBytes)),
            null);
        validator.Validate(standard).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("not-base64!@#", ValidAuthBase64Url)] // invalid encoding
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gISIjJCUmJygpKissLS4vMDEyMzQ1Njc4OTo7PD0-Pw", ValidAuthBase64Url)] // 64 bytes (too short)
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gISIjJCUmJygpKissLS4vMDEyMzQ1Njc4OTo7PD0-P0AA", ValidAuthBase64Url)] // 66 bytes (too long)
    [InlineData("AEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U", ValidAuthBase64Url)] // 65 bytes but leading byte != 0x04
    [InlineData(ValidP256dhBase64Url, "dG9vLXNob3J0")] // auth != 16 bytes
    [InlineData(ValidP256dhBase64Url, "AAAAAAAAAAAAAAAAAAAAAAA=")] // auth = 17 bytes
    [InlineData(ValidP256dhBase64Url, "tBHItJI5svbp-z+KI4CCXg")] // mixed base64 and base64url chars
    public void RegisterDeviceValidator_Rejects_InvalidWebPushKeys(string p256dh, string auth)
    {
        var validator = new RegisterDeviceRequestValidator();
        var req = new RegisterDeviceRequest(
            DeviceType.WebPush,
            "https://push.example.test/sub/bad",
            new PushKeysDto(p256dh, auth),
            null);

        validator.Validate(req).IsValid.Should().BeFalse();
    }

    [Fact]
    public void RegisterDeviceValidator_Rejects_EndpointExceeding2048Utf8Bytes()
    {
        var validator = new RegisterDeviceRequestValidator();
        // 1024 multi-byte UTF-8 chars ('é' = 2 bytes each) -> char length < 2048, UTF-8 byte length > 2048.
        var multiBytePath = new string('é', 1025);
        var endpoint = $"https://push.example.test/{multiBytePath}";
        endpoint.Length.Should().BeLessThan(2048);
        System.Text.Encoding.UTF8.GetByteCount(endpoint).Should().BeGreaterThan(2048);

        var req = new RegisterDeviceRequest(
            DeviceType.WebPush,
            endpoint,
            new PushKeysDto(ValidP256dhBase64Url, ValidAuthBase64Url),
            null);

        var result = validator.Validate(req);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == "Endpoint");
    }

    [Fact]
    public void RegisterDeviceValidator_NullEndpoint_ReturnsValidationErrorWithoutThrowing()
    {
        var validator = new RegisterDeviceRequestValidator();
        var req = new RegisterDeviceRequest(
            DeviceType.WebPush,
            null!,
            new PushKeysDto(ValidP256dhBase64Url, ValidAuthBase64Url),
            null);

        var result = validator.Validate(req);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.PropertyName == "Endpoint");
    }

    [Fact]
    public void RegisterDeviceValidator_OversizedKeys_RejectsWithoutAllocatingDecodeBuffers()
    {
        var hugeP256dh = new string('A', 1_000_000);
        var hugeAuth = new string('B', 1_000_000);

        Rules.TryDecodeBase64OrBase64Url(hugeP256dh, out _).Should().BeFalse();
        Rules.TryDecodeBase64OrBase64Url(hugeAuth, out _).Should().BeFalse();

        var validator = new RegisterDeviceRequestValidator();
        var req = new RegisterDeviceRequest(
            DeviceType.WebPush,
            "https://push.example.test/sub/huge-keys",
            new PushKeysDto(hugeP256dh, hugeAuth),
            null);

        var result = validator.Validate(req);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.PropertyName == "Keys.P256dh");
        result.Errors.Should().ContainSingle(e => e.PropertyName == "Keys.Auth");
    }

    [Fact]
    public async Task RegisterDeviceAsync_EnforcesPerUserDeviceLimit_AndAllowsReRegisteringOwnedEndpoint()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"td018_dev_cap_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        for (var i = 0; i < NotificationDevice.MaxDevicesPerUser; i++)
        {
            db.NotificationDevices.Add(new NotificationDevice
            {
                UserId = userA,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://push.example.test/userA/{i}",
                PublicKey = ValidP256dhBase64Url,
                AuthKey = ValidAuthBase64Url,
                CreatedAt = now,
            });
        }
        db.NotificationDevices.Add(new NotificationDevice
        {
            UserId = userB,
            DeviceType = DeviceType.WebPush,
            PushEndpoint = "https://push.example.test/userB/0",
            PublicKey = ValidP256dhBase64Url,
            AuthKey = ValidAuthBase64Url,
            CreatedAt = now,
        });
        await db.SaveChangesAsync();

        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var sut = new NotificationSettingsService(db, new FakeCurrentUser(userA), clock, scheduler, new FakePushConfig());

        // 21st distinct endpoint is rejected with 409 device_limit_reached.
        var addNew = () => sut.RegisterDeviceAsync(
            new RegisterDeviceRequest(
                DeviceType.WebPush,
                "https://push.example.test/userA/overflow",
                new PushKeysDto(ValidP256dhBase64Url, ValidAuthBase64Url),
                "UA"),
            CancellationToken.None);
        var ex = await addNew.Should().ThrowAsync<ConflictException>();
        ex.Which.Code.Should().Be("device_limit_reached");

        // Cross-user endpoint takeover when already at cap is also rejected.
        var takeover = () => sut.RegisterDeviceAsync(
            new RegisterDeviceRequest(
                DeviceType.WebPush,
                "https://push.example.test/userB/0",
                new PushKeysDto(ValidP256dhBase64Url, ValidAuthBase64Url),
                "UA"),
            CancellationToken.None);
        (await takeover.Should().ThrowAsync<ConflictException>()).Which.Code.Should().Be("device_limit_reached");

        // Re-registering an endpoint already owned by userA succeeds even at the cap.
        var updated = await sut.RegisterDeviceAsync(
            new RegisterDeviceRequest(
                DeviceType.WebPush,
                "https://push.example.test/userA/0",
                new PushKeysDto(ValidP256dhBase64Url, ValidAuthBase64Url),
                "UpdatedUA/2.0"),
            CancellationToken.None);
        updated.UserAgent.Should().Be("UpdatedUA/2.0");
    }

    [Fact]
    public async Task WorkerCoordinator_InitializeRecurringJobsWithRetryAsync_RecoversFromTransientFailuresAndSupportsCancellation()
    {
        WorkerCoordinatorService.ComputeBackoffDelay(1).Should().Be(TimeSpan.FromSeconds(2));
        WorkerCoordinatorService.ComputeBackoffDelay(2).Should().Be(TimeSpan.FromSeconds(4));
        WorkerCoordinatorService.ComputeBackoffDelay(3).Should().Be(TimeSpan.FromSeconds(8));
        WorkerCoordinatorService.ComputeBackoffDelay(4).Should().Be(TimeSpan.FromSeconds(16));
        WorkerCoordinatorService.ComputeBackoffDelay(5).Should().Be(TimeSpan.FromSeconds(30));
        WorkerCoordinatorService.ComputeBackoffDelay(10).Should().Be(TimeSpan.FromSeconds(30));

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var jobManager = new FlakyRecurringJobManager(failuresBeforeSuccess: 2);
        var services = new ServiceCollection();
        services.AddSingleton<IRecurringJobManager>(jobManager);
        await using var sp = services.BuildServiceProvider();

        var healthState = new WorkerHealthState();
        healthState.MarkSchemaInitialized();
        using var metrics = new EpisodeAlertMetrics();

        var coordinator = new WorkerCoordinatorService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions()),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Enabled"] = "true",
            }).Build(),
            metrics,
            NullLogger<WorkerCoordinatorService>.Instance,
            healthState,
            clock);

        var runTask = coordinator.InitializeRecurringJobsWithRetryAsync(CancellationToken.None);

        // Attempt 1 fails -> wait for 1st backoff timer to be scheduled, then advance 2s.
        await WaitUntilAsync(() => jobManager.Attempts >= 1);
        healthState.GetSnapshot().JobsRegistered.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(2));

        // Attempt 2 fails -> advance 4s -> Attempt 3 registers 7 jobs cleanly.
        await WaitUntilAsync(() => jobManager.Attempts >= 2);
        clock.Advance(TimeSpan.FromSeconds(4));

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        jobManager.Attempts.Should().Be(3);
        jobManager.RegisteredJobs.Should().HaveCount(7);
        healthState.GetSnapshot().JobsRegistered.Should().BeTrue();

        // Cancellation during backoff terminates promptly.
        var alwaysFailing = new FlakyRecurringJobManager(failuresBeforeSuccess: int.MaxValue);
        var failServices = new ServiceCollection();
        failServices.AddSingleton<IRecurringJobManager>(alwaysFailing);
        await using var failSp = failServices.BuildServiceProvider();

        var cancelCoordinator = new WorkerCoordinatorService(
            failSp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions()),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Enabled"] = "true",
            }).Build(),
            metrics,
            NullLogger<WorkerCoordinatorService>.Instance,
            new WorkerHealthState(),
            clock);

        using var cts = new CancellationTokenSource();
        var cancelTask = cancelCoordinator.InitializeRecurringJobsWithRetryAsync(cts.Token);
        await WaitUntilAsync(() => alwaysFailing.Attempts >= 1);
        await cts.CancelAsync();
        await FluentActions.Awaiting(() => cancelTask).Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(10);
        }
        condition().Should().BeTrue();
    }

    private sealed class FakeCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePushConfig : IPushConfiguration
    {
        public Task<string?> GetPublicKeyAsync(CancellationToken ct) => Task.FromResult<string?>("BTestPublicKey");
    }

    private sealed class FlakyRecurringJobManager(int failuresBeforeSuccess) : IRecurringJobManager
    {
        private int _callsThisAttempt;
        public int Attempts { get; private set; }
        public List<string> RegisteredJobs { get; } = [];

        public void AddOrUpdate(string recurringJobId, Job job, string cronExpression, RecurringJobOptions options)
        {
            if (_callsThisAttempt == 0)
            {
                Attempts++;
            }

            if (Attempts <= failuresBeforeSuccess)
            {
                _callsThisAttempt = 0;
                throw new InvalidOperationException("Simulated transient Hangfire storage error");
            }

            _callsThisAttempt++;
            RegisteredJobs.Add(recurringJobId);
        }

        public void Trigger(string recurringJobId) { }
        public void RemoveIfExists(string recurringJobId) { }
    }
}
