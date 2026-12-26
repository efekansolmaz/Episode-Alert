using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.IntegrationTests;

public sealed class MilestoneM342HealthTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Theory]
    [InlineData(-5, 1, 60)]
    [InlineData(0, 1, 60)]
    [InlineData(5, 5, 60)]
    [InlineData(15, 15, 90)]
    [InlineData(30, 30, 180)]
    [InlineData(60, 60, 360)]
    [InlineData(300, 60, 360)]
    public void WorkerHealthState_ClampsPollIntervalAndCalculatesStaleThresholdConsistently(
        int configuredSeconds,
        int expectedEffectiveSeconds,
        int expectedStaleSeconds)
    {
        WorkerHealthState.NormalizeOutboxPollSeconds(configuredSeconds).Should().Be(expectedEffectiveSeconds);
        WorkerHealthState.CalculateStaleThreshold(configuredSeconds).Should().Be(TimeSpan.FromSeconds(expectedStaleSeconds));
    }

    [Fact]
    public void WorkerHealthState_EvaluatesAllReadinessTransitionsAndStaleThreshold()
    {
        var t0 = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        var state = new WorkerHealthState();

        // 1. Initial state is not ready
        state.EvaluateReadiness(t0, 5).Should().Be(new WorkerReadinessEvaluation(false, "schema_not_initialized"));

        // 2. Schema initialized, jobs not yet registered -> not ready
        state.MarkSchemaInitialized();
        state.EvaluateReadiness(t0, 5).Should().Be(new WorkerReadinessEvaluation(false, "jobs_not_registered"));

        // 3. Jobs registered, no successful poll yet -> not ready
        state.MarkJobsRegistered();
        state.GetSnapshot().JobsRegistered.Should().BeTrue();
        state.GetSnapshot().JobsRegistrationNotRequired.Should().BeFalse();
        state.EvaluateReadiness(t0, 5).Should().Be(new WorkerReadinessEvaluation(false, "poll_not_completed"));

        // 4. First successful poll -> ready
        state.RecordPollSuccess(t0);
        state.EvaluateReadiness(t0, 5).Should().Be(new WorkerReadinessEvaluation(true, "ready"));
        state.GetSnapshot().ConsecutivePollFailures.Should().Be(0);

        // 5. 1 and 2 failures still tolerated; 3 consecutive failures -> unready
        state.RecordPollFailure();
        state.RecordPollFailure();
        state.GetSnapshot().ConsecutivePollFailures.Should().Be(2);
        state.EvaluateReadiness(t0.AddSeconds(10), 5).IsReady.Should().BeTrue();

        state.RecordPollFailure();
        state.GetSnapshot().ConsecutivePollFailures.Should().Be(3);
        state.EvaluateReadiness(t0.AddSeconds(15), 5).Should().Be(new WorkerReadinessEvaluation(false, "consecutive_poll_failures"));

        // 6. Success after failures resets failure counter and restores readiness
        var t1 = t0.AddSeconds(20);
        state.RecordPollSuccess(t1);
        state.GetSnapshot().ConsecutivePollFailures.Should().Be(0);
        state.GetSnapshot().LastSuccessfulPollUtc.Should().Be(t1);
        state.EvaluateReadiness(t1.AddSeconds(60), 5).IsReady.Should().BeTrue();

        // 7. Stale polling (> 60s for 5s interval; > 90s for 15s interval; > 360s for 300s clamped to 60s) -> unready
        state.EvaluateReadiness(t1.AddSeconds(61), 5).Should().Be(new WorkerReadinessEvaluation(false, "poll_stale"));
        state.EvaluateReadiness(t1.AddSeconds(90), 15).IsReady.Should().BeTrue();
        state.EvaluateReadiness(t1.AddSeconds(91), 15).Should().Be(new WorkerReadinessEvaluation(false, "poll_stale"));
        state.EvaluateReadiness(t1.AddSeconds(360), 300).IsReady.Should().BeTrue();
        state.EvaluateReadiness(t1.AddSeconds(361), 300).Should().Be(new WorkerReadinessEvaluation(false, "poll_stale"));
    }

    [Fact]
    public async Task WorkerHealthState_ConcurrentUpdates_RemainThreadSafe()
    {
        var state = new WorkerHealthState();
        state.MarkSchemaInitialized();
        state.MarkJobsRegistered();
        var baseTime = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            for (var j = 0; j < 200; j++)
            {
                if ((i + j) % 2 == 0)
                {
                    state.RecordPollSuccess(baseTime.AddSeconds(j));
                }
                else
                {
                    state.RecordPollFailure();
                }
                _ = state.GetSnapshot();
                _ = state.EvaluateReadiness(baseTime.AddSeconds(j + 1), 5);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        // Final deterministic reset proves state is coherent and uncorrupted
        var finalTime = baseTime.AddMinutes(5);
        state.RecordPollSuccess(finalTime);
        var snap = state.GetSnapshot();
        snap.SchemaInitialized.Should().BeTrue();
        snap.JobsRegistered.Should().BeTrue();
        snap.JobsRegistrationNotRequired.Should().BeFalse();
        snap.ConsecutivePollFailures.Should().Be(0);
        snap.LastSuccessfulPollUtc.Should().Be(finalTime);
    }

    [Fact]
    public async Task ApiHealthEndpoints_LiveIndependentOfDb_ReadyChecksPostgres_AndHidesSecrets()
    {
        // 1. Healthy PostgreSQL 17
        await using var healthyFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var healthyClient = healthyFactory.CreateClient();

        var liveResp = await healthyClient.GetAsync("/health/live");
        liveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        liveResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        using (var doc = JsonDocument.Parse(await liveResp.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("status").GetString().Should().Be("healthy");
        }

        var readyResp = await healthyClient.GetAsync("/health/ready");
        readyResp.StatusCode.Should().Be(HttpStatusCode.OK);
        readyResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        using (var doc = JsonDocument.Parse(await readyResp.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("status").GetString().Should().Be("healthy");
            doc.RootElement.GetProperty("checks").GetProperty("postgres").GetProperty("status").GetString().Should().Be("healthy");
        }

        // 2. Unreachable PostgreSQL: /health/live stays 200, /health/ready returns 503 with zero secret leakage
        const string brokenSecret = "SuperSecretDbPassword_M342!";
        var brokenCs = $"Host=127.0.0.1;Port=1;Database=broken_db;Username=broken_user;Password={brokenSecret};Timeout=1;Command Timeout=1";
        await using var baseBrokenFactory = new EpisodeAlertApiFactory(brokenCs);
        await using var brokenFactory = baseBrokenFactory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:MigrateOnStartup"] = "false",
            })));
        using var brokenClient = brokenFactory.CreateClient();

        (await brokenClient.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);

        var brokenReady = await brokenClient.GetAsync("/health/ready");
        brokenReady.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await brokenReady.Content.ReadAsStringAsync();
        body.Should().NotContain(brokenSecret);
        body.Should().NotContain("broken_user");
        body.Should().NotContain("broken_db");
        body.Should().NotContain("NpgsqlException");
        using (var doc = JsonDocument.Parse(body))
        {
            doc.RootElement.GetProperty("status").GetString().Should().Be("unhealthy");
            doc.RootElement.GetProperty("checks").GetProperty("postgres").GetProperty("status").GetString().Should().Be("unhealthy");
        }
    }

    [Fact]
    public async Task WorkerCoordinator_RealFailureCancellationAndRecoveryPaths_DriveReadinessAndMetrics()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));
        var faultInterceptor = new ControllablePollFaultInterceptor();
        await using var workerHost = await StartWorkerTestHostAsync(
            postgres.ConnectionString,
            clock,
            outboxPollSeconds: 15,
            faultInterceptor: faultInterceptor);
        await EnsureMigratedAsync(workerHost);
        using var client = workerHost.GetTestClient();
        var healthState = workerHost.Services.GetRequiredService<WorkerHealthState>();

        var pollOutcomes = new ConcurrentQueue<string>();
        var (metrics, listener) = CreateIsolatedWorkerPollMetrics(pollOutcomes);
        using var _metrics = metrics;
        using var _listener = listener;

        var coordinator = new WorkerCoordinatorService(
            workerHost.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions { OutboxPollSeconds = 15 }),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Enabled"] = "true",
            }).Build(),
            metrics,
            NullLogger<WorkerCoordinatorService>.Instance,
            healthState,
            clock);

        // 1. Live is 200 immediately; Ready is 503 before startup gates & first poll
        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        healthState.MarkSchemaInitialized();
        coordinator.InitializeRecurringJobsIfEnabled();
        healthState.GetSnapshot().JobsRegistered.Should().BeTrue();
        healthState.GetSnapshot().JobsRegistrationNotRequired.Should().BeFalse();
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        // 2. First real poll succeeds against PostgreSQL 17 -> Ready 200
        await coordinator.RunPollIterationAsync(CancellationToken.None);
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(0);
        healthState.GetSnapshot().LastSuccessfulPollUtc.Should().Be(clock.GetUtcNow());
        var readyOk = await client.GetAsync("/health/ready");
        readyOk.StatusCode.Should().Be(HttpStatusCode.OK);
        readyOk.Headers.CacheControl?.NoStore.Should().BeTrue();
        using (var doc = JsonDocument.Parse(await readyOk.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("status").GetString().Should().Be("healthy");
            doc.RootElement.GetProperty("checks").GetProperty("postgres").GetProperty("status").GetString().Should().Be("healthy");
            doc.RootElement.GetProperty("checks").GetProperty("worker_coordinator").GetProperty("status").GetString().Should().Be("healthy");
        }
        DrainOutcomes(pollOutcomes).Should().Equal("ok");

        // 3. Scenario A — Standard exceptions through real RunPollIterationAsync:
        //    1st & 2nd failures increment counter by 1 each (still 200); 3rd failure -> 503
        faultInterceptor.ExceptionToThrow = () => new InvalidOperationException("Simulated DB poll failure");
        await coordinator.RunPollIterationAsync(CancellationToken.None);
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(1);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        DrainOutcomes(pollOutcomes).Should().Equal("error");

        // 4. Scenario B — Non-shutdown TaskCanceledException (e.g., DB/HTTP timeout while stoppingToken is NOT cancelled):
        //    Must NOT terminate poll iteration; must increment failure count by 1 and record error metric
        faultInterceptor.ExceptionToThrow = () => new TaskCanceledException("Simulated transient DB timeout");
        await coordinator.RunPollIterationAsync(CancellationToken.None);
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(2);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        DrainOutcomes(pollOutcomes).Should().Equal("error");

        // 3rd consecutive failure via non-shutdown OperationCanceledException -> Ready becomes 503, Live stays 200
        faultInterceptor.ExceptionToThrow = () => new OperationCanceledException("Simulated inner operation timeout");
        await coordinator.RunPollIterationAsync(CancellationToken.None);
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(3);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        DrainOutcomes(pollOutcomes).Should().Equal("error");

        // 5. Scenario D — Recovery: clear fault, advance clock, run real poll -> timestamp updates, failures reset, Ready 200
        faultInterceptor.ExceptionToThrow = null;
        clock.Advance(TimeSpan.FromSeconds(20));
        var recoveryTime = clock.GetUtcNow();
        await coordinator.RunPollIterationAsync(CancellationToken.None);
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(0);
        healthState.GetSnapshot().LastSuccessfulPollUtc.Should().Be(recoveryTime);
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        DrainOutcomes(pollOutcomes).Should().Equal("ok");

        // 6. Scenario C — Genuine shutdown cancellation: propagates, does NOT increment failures or record error metric
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelAct = () => coordinator.RunPollIterationAsync(cts.Token);
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();
        healthState.GetSnapshot().ConsecutivePollFailures.Should().Be(0);
        DrainOutcomes(pollOutcomes).Should().BeEmpty();
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 7. Advancing clock past stale threshold (OutboxPollSeconds=15 => 90s) -> Ready 503, Live stays 200
        clock.Advance(TimeSpan.FromSeconds(91));
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 8. Unreachable PostgreSQL on Worker -> Live stays 200, Ready 503 with zero secret leakage
        const string workerSecret = "WorkerDbSecret_M342!";
        var brokenCs = $"Host=127.0.0.1;Port=1;Database=wdb;Username=wuser;Password={workerSecret};Timeout=1;Command Timeout=1";
        await using var brokenWorker = await StartWorkerTestHostAsync(brokenCs, clock, outboxPollSeconds: 5);
        var brokenState = brokenWorker.Services.GetRequiredService<WorkerHealthState>();
        brokenState.MarkSchemaInitialized();
        brokenState.MarkJobsRegistered();
        brokenState.RecordPollSuccess(clock.GetUtcNow());

        using var brokenClient = brokenWorker.GetTestClient();
        (await brokenClient.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
        var brokenReady = await brokenClient.GetAsync("/health/ready");
        brokenReady.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var brokenBody = await brokenReady.Content.ReadAsStringAsync();
        brokenBody.Should().NotContain(workerSecret);
        brokenBody.Should().NotContain("wuser");
        brokenBody.Should().NotContain("NpgsqlException");
    }

    [Fact]
    public async Task WorkerCoordinator_HangfireEnabledAndDisabled_HandleJobsRegistrationGateAccurately()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero));

        // 1. Hangfire:Enabled = false -> JobsRegistered remains false, JobsRegistrationNotRequired becomes true, Ready 200 after poll
        await using var disabledHost = await StartWorkerTestHostAsync(postgres.ConnectionString, clock, outboxPollSeconds: 5);
        await EnsureMigratedAsync(disabledHost);
        using var disabledClient = disabledHost.GetTestClient();
        var disabledState = disabledHost.Services.GetRequiredService<WorkerHealthState>();
        var disabledCoordinator = new WorkerCoordinatorService(
            disabledHost.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions { OutboxPollSeconds = 5 }),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Enabled"] = "false",
            }).Build(),
            disabledHost.Services.GetRequiredService<EpisodeAlertMetrics>(),
            NullLogger<WorkerCoordinatorService>.Instance,
            disabledState,
            clock);

        disabledState.MarkSchemaInitialized();
        disabledCoordinator.InitializeRecurringJobsIfEnabled();
        disabledState.GetSnapshot().JobsRegistered.Should().BeFalse();
        disabledState.GetSnapshot().JobsRegistrationNotRequired.Should().BeTrue();

        await disabledCoordinator.RunPollIterationAsync(CancellationToken.None);
        (await disabledClient.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Hangfire:Enabled = true with failing registration -> neither flag is set, Ready stays 503
        await using var failingJobsHost = await StartWorkerTestHostAsync(
            postgres.ConnectionString,
            clock,
            outboxPollSeconds: 5,
            recurringJobManager: new StubRecurringJobManager(throwOnAddOrUpdate: true));
        using var failingClient = failingJobsHost.GetTestClient();
        var failingState = failingJobsHost.Services.GetRequiredService<WorkerHealthState>();
        var failingCoordinator = new WorkerCoordinatorService(
            failingJobsHost.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions { OutboxPollSeconds = 5 }),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Enabled"] = "true",
            }).Build(),
            failingJobsHost.Services.GetRequiredService<EpisodeAlertMetrics>(),
            NullLogger<WorkerCoordinatorService>.Instance,
            failingState,
            clock);

        failingState.MarkSchemaInitialized();
        var registerAct = () => failingCoordinator.InitializeRecurringJobsIfEnabled();
        registerAct.Should().Throw<InvalidOperationException>();
        failingState.GetSnapshot().JobsRegistered.Should().BeFalse();
        failingState.GetSnapshot().JobsRegistrationNotRequired.Should().BeFalse();
        await failingCoordinator.RunPollIterationAsync(CancellationToken.None);
        (await failingClient.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task WorkerCoordinator_WaitForSchemaAsync_RetriesNonShutdownTimeoutCancellation_AndPropagatesShutdownCancellation()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var faultInterceptor = new ControllablePollFaultInterceptor();
        await using var workerHost = await StartWorkerTestHostAsync(
            postgres.ConnectionString,
            clock,
            outboxPollSeconds: 15,
            faultInterceptor: faultInterceptor);
        await EnsureMigratedAsync(workerHost);

        var coordinator = new WorkerCoordinatorService(
            workerHost.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions { OutboxPollSeconds = 15 }),
            new ConfigurationBuilder().Build(),
            workerHost.Services.GetRequiredService<EpisodeAlertMetrics>(),
            NullLogger<WorkerCoordinatorService>.Instance,
            new WorkerHealthState(),
            clock);

        var attempts = 0;
        faultInterceptor.ExceptionToThrow = () =>
        {
            attempts++;
            faultInterceptor.ExceptionToThrow = null;
            return new TaskCanceledException("Simulated Npgsql command timeout");
        };

        var waitTask = coordinator.WaitForSchemaAsync(CancellationToken.None);
        for (var i = 0; i < 100 && attempts < 1; i++)
        {
            await Task.Delay(10);
        }
        attempts.Should().Be(1);
        waitTask.IsCompleted.Should().BeFalse();

        // Advance FakeTimeProvider by 2s (first backoff step) -> retry succeeds cleanly.
        clock.Advance(TimeSpan.FromSeconds(2));
        await waitTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Genuine shutdown cancellation mid-query propagates OperationCanceledException.
        using var cts = new CancellationTokenSource();
        faultInterceptor.ExceptionToThrow = () =>
        {
            cts.Cancel();
            return new TaskCanceledException("Shutdown cancellation");
        };
        await FluentActions.Awaiting(() => coordinator.WaitForSchemaAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task EnsureMigratedAsync(WebApplication host)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    private static async Task<WebApplication> StartWorkerTestHostAsync(
        string connectionString,
        TimeProvider clock,
        int outboxPollSeconds,
        ControllablePollFaultInterceptor? faultInterceptor = null,
        IRecurringJobManager? recurringJobManager = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = connectionString,
            ["Jwt:SigningKey"] = "integration-test-signing-key-at-least-32-chars!!",
            ["Providers:Mode"] = "Fixtures",
            ["WebPush:PublicKey"] = "",
            ["WebPush:PrivateKey"] = "",
        });
        builder.Services.Configure<JobScheduleOptions>(o => o.OutboxPollSeconds = outboxPollSeconds);
        builder.Services.AddScoped<ICurrentUser, TestSystemCurrentUser>();
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);

        if (faultInterceptor is not null)
        {
            builder.Services.RemoveAll<DbContextOptions<AppDbContext>>();
            builder.Services.RemoveAll<AppDbContext>();
            builder.Services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                    .UseSnakeCaseNamingConvention()
                    .AddInterceptors(faultInterceptor));
        }

        builder.Services.Replace(ServiceDescriptor.Singleton(clock));
        builder.Services.AddSingleton<IRecurringJobManager>(recurringJobManager ?? new StubRecurringJobManager(throwOnAddOrUpdate: false));
        builder.Services.AddWorkerHealthChecks(builder.Configuration);

        var app = builder.Build();
        app.MapWorkerHealthEndpoints();
        await app.StartAsync();
        return app;
    }

    private static (EpisodeAlertMetrics Metrics, MeterListener Listener) CreateIsolatedWorkerPollMetrics(
        ConcurrentQueue<string> outcomes)
    {
        var metrics = new EpisodeAlertMetrics();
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
            if (!ReferenceEquals(instrument.Meter, metrics.Meter))
            {
                return;
            }

            foreach (var tag in tags)
            {
                if (tag.Key == "outcome" && tag.Value is string outcome)
                {
                    outcomes.Enqueue(outcome);
                }
            }
        });
        listener.Start();

        return (metrics, listener);
    }

    private static List<string> DrainOutcomes(ConcurrentQueue<string> queue)
    {
        var list = new List<string>();
        while (queue.TryDequeue(out var item))
        {
            list.Add(item);
        }
        return list;
    }

    private sealed class ControllablePollFaultInterceptor : DbCommandInterceptor
    {
        public Func<Exception>? ExceptionToThrow { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var factory = ExceptionToThrow;
            if (factory is not null)
            {
                throw factory();
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class StubRecurringJobManager(bool throwOnAddOrUpdate) : IRecurringJobManager
    {
        public void AddOrUpdate(string recurringJobId, Job job, string cronExpression, RecurringJobOptions options)
        {
            if (throwOnAddOrUpdate)
            {
                throw new InvalidOperationException("Simulated Hangfire storage failure");
            }
        }

        public void Trigger(string recurringJobId)
        {
        }

        public void RemoveIfExists(string recurringJobId)
        {
        }
    }

    private sealed class TestSystemCurrentUser : ICurrentUser
    {
        public Guid? UserIdOrNull => null;
        public Guid UserId => throw new InvalidOperationException("No user context in background worker.");
        public bool IsAuthenticated => false;
    }
}
