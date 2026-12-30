using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using Hangfire;
using Hangfire.Dashboard;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Context;

var workerCli = WorkerEmailConfigCheckRunner.TryParseCli(args);
if (!workerCli.IsValid)
{
    await Console.Error.WriteLineAsync(workerCli.ErrorMessage);
    if (!string.IsNullOrWhiteSpace(workerCli.Usage))
    {
        await Console.Error.WriteLineAsync(workerCli.Usage);
    }

    Environment.ExitCode = 2;
    return;
}

if (workerCli.IsEmailConfigCheck)
{
    Environment.ExitCode = await WorkerEmailConfigCheckRunner.RunFromEnvironmentAsync(
        contentRootPath: null,
        Console.Out,
        Console.Error);
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, lc) => lc
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());

builder.Services.Configure<JobScheduleOptions>(builder.Configuration.GetSection(JobScheduleOptions.Section));
builder.Services.AddScoped<ICurrentUser, SystemCurrentUser>();
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
EmailNotificationStartupValidator.ValidateForStartup(builder.Configuration, builder.Environment);
builder.Services.AddEmailConfigDiagnosticsMonitoring(EmailConfigDiagnosticValues.Services.Worker);
builder.Services.AddScoped<WorkerJobs>();
builder.Services.AddWorkerHealthChecks(builder.Configuration);

if (builder.Configuration.GetValue("Hangfire:Enabled", true))
{
    builder.Services.AddHangfireStorage(builder.Configuration);
    builder.Services.AddHangfireServer(o => o.WorkerCount = Math.Clamp(Environment.ProcessorCount, 2, 8));
}
builder.Services.AddHostedService<WorkerCoordinatorService>();
builder.Services.AddHostedService<EmailOutboxWorkerService>();

var app = builder.Build();

var hangfireEnabled = app.Configuration.GetValue("Hangfire:Enabled", true);
var dashboardEnabled = app.Configuration.GetValue("Hangfire:DashboardEnabled", app.Environment.IsDevelopment());
if (hangfireEnabled && dashboardEnabled)
{
    var authFilter = new LocalDashboardAuth(
        !app.Environment.IsDevelopment(),
        app.Configuration.GetValue("Hangfire:AllowPrivateNetworks", app.Environment.IsDevelopment()),
        app.Configuration["Hangfire:DashboardToken"]);
    app.UseHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization = [authFilter],
        IsReadOnlyFunc = _ => !app.Environment.IsDevelopment(),
    });
}

app.MapWorkerHealthEndpoints();

app.Run();

namespace EpisodeAlert.Worker
{
    public sealed record WorkerCliParseResult(
        bool IsValid,
        bool IsEmailConfigCheck,
        string? ErrorMessage,
        string? Usage);

    /// <summary>
    /// Read-only Worker CLI entry point for <c>email-config-check</c>.
    /// Emits sanitized JSON diagnostics without starting Hangfire, hosted services, DB connections, or SMTP I/O.
    /// </summary>
    public static class WorkerEmailConfigCheckRunner
    {
        public const string CommandName = "email-config-check";
        private const string Usage = "Usage: email-config-check";

        public static WorkerCliParseResult TryParseCli(string[] args)
        {
            if (args.Length == 0 || !string.Equals(args[0], CommandName, StringComparison.Ordinal))
            {
                return new WorkerCliParseResult(true, false, null, null);
            }

            if (args.Length > 1)
            {
                return new WorkerCliParseResult(
                    false,
                    true,
                    $"Unexpected argument '{args[1]}' for {CommandName}.",
                    Usage);
            }

            return new WorkerCliParseResult(true, true, null, null);
        }

        public static async Task<int> RunFromEnvironmentAsync(
            string? contentRootPath,
            TextWriter stdout,
            TextWriter stderr)
        {
            try
            {
                var envName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
                if (string.IsNullOrWhiteSpace(envName))
                {
                    envName = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
                }

                if (string.IsNullOrWhiteSpace(envName))
                {
                    envName = Environments.Production;
                }

                var root = contentRootPath;
                if (string.IsNullOrWhiteSpace(root))
                {
                    root = Environment.GetEnvironmentVariable("ASPNETCORE_CONTENTROOT");
                }

                if (string.IsNullOrWhiteSpace(root))
                {
                    root = Environment.GetEnvironmentVariable("DOTNET_CONTENTROOT");
                }

                if (string.IsNullOrWhiteSpace(root))
                {
                    root = Directory.GetCurrentDirectory();
                }

                var cfgBuilder = new ConfigurationBuilder()
                    .SetBasePath(root)
                    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                    .AddJsonFile($"appsettings.{envName}.json", optional: true, reloadOnChange: false);

                if (string.Equals(envName, Environments.Development, StringComparison.OrdinalIgnoreCase) &&
                    System.Reflection.Assembly.GetEntryAssembly() is { } entryAssembly)
                {
                    cfgBuilder.AddUserSecrets(entryAssembly, optional: true, reloadOnChange: false);
                }

                cfgBuilder.AddEnvironmentVariables();
                var configuration = cfgBuilder.Build();
                var environment = new CliHostEnvironment(envName, root);
                return await RunAsync(configuration, environment, stdout, stderr);
            }
            catch (Exception)
            {
                return await WriteFailureAsync(stderr);
            }
        }

        public static async Task<int> RunAsync(
            IConfiguration configuration,
            IHostEnvironment environment,
            TextWriter stdout,
            TextWriter stderr)
        {
            try
            {
                var diagnostics = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration(
                    EmailConfigDiagnosticValues.Services.Worker,
                    configuration,
                    environment);
                var json = EmailConfigDiagnosticsEvaluator.SerializeSanitizedJson(diagnostics);
                await stdout.WriteLineAsync(json);
                await stdout.FlushAsync();
                return 0;
            }
            catch (Exception)
            {
                return await WriteFailureAsync(stderr);
            }
        }

        private static async Task<int> WriteFailureAsync(TextWriter stderr)
        {
            try
            {
                await stderr.WriteLineAsync("Failed to generate sanitized email configuration diagnostics.");
                await stderr.FlushAsync();
            }
            catch (Exception)
            {
            }

            return 1;
        }

        private sealed class CliHostEnvironment(string environmentName, string contentRootPath) : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = environmentName;
            public string ApplicationName { get; set; } = "EpisodeAlert.Worker";
            public string ContentRootPath { get; set; } = contentRootPath;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }
    }

    public sealed class JobScheduleOptions
    {
        public const string Section = "Jobs";
        public string ScheduleSyncCron { get; set; } = "0 */6 * * *";
        public string FollowedShowsSyncCron { get; set; } = "15 */3 * * *";
        public string AvailabilitySyncCron { get; set; } = "0 3 * * *";
        public string ReleaseVerificationCron { get; set; } = "*/15 * * * *";
        public string ReminderSchedulerCron { get; set; } = "*/5 * * * *";
        public string DueNotificationsCron { get; set; } = "* * * * *";
        public string CleanupCron { get; set; } = "0 4 * * *";
        public int OutboxPollSeconds { get; set; } = 5;
        public int ScheduleSyncDays { get; set; } = 3;
        public string[] DefaultScheduleCountries { get; set; } = ["US", "TR", "GB", "JP"];
    }

    public sealed class WorkerJobs(
        ScheduleSyncService scheduleSync,
        FollowedShowsSyncService followedSync,
        AvailabilitySyncService availabilitySync,
        ReleaseVerificationService verification,
        ReminderScheduler reminderScheduler,
        DueNotificationProcessor dueNotifications,
        OutboxDispatcher outboxDispatcher,
        CleanupService cleanup,
        IOptions<JobScheduleOptions> options,
        EpisodeAlertMetrics metrics,
        ILogger<WorkerJobs> logger,
        ReleaseEventNotifier? releaseEvents = null)
    {
        [SkipConcurrentExecution("episodealert:job:schedule-sync")]
        [AutomaticRetry(Attempts = 2, DelaysInSeconds = [30, 120], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunScheduleSyncAsync(CancellationToken ct) =>
            RunTrackedAsync("schedule-sync", c => scheduleSync.SyncAsync(options.Value.ScheduleSyncDays, options.Value.DefaultScheduleCountries, c), ct);

        [SkipConcurrentExecution("episodealert:job:followed-shows-sync")]
        [AutomaticRetry(Attempts = 2, DelaysInSeconds = [30, 120], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunFollowedShowsSyncAsync(CancellationToken ct) =>
            RunTrackedAsync("followed-shows-sync", c => followedSync.SyncStaleAsync(TimeSpan.FromHours(12), 100, c), ct);

        [SkipConcurrentExecution("episodealert:job:availability-sync")]
        [AutomaticRetry(Attempts = 2, DelaysInSeconds = [30, 120], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunAvailabilitySyncAsync(CancellationToken ct) =>
            RunTrackedAsync("availability-sync", c => availabilitySync.SyncFollowedAsync(c), ct);

        [SkipConcurrentExecution("episodealert:job:release-verification")]
        [AutomaticRetry(Attempts = 2, DelaysInSeconds = [15, 60], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunReleaseVerificationAsync(CancellationToken ct) =>
            RunTrackedAsync("release-verification", c => verification.VerifyDueAsync(100, c), ct);

        [SkipConcurrentExecution("episodealert:job:reminder-scheduler")]
        [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunReminderSchedulerAsync(CancellationToken ct) =>
            RunTrackedAsync("reminder-scheduler", c => reminderScheduler.ReconcileAllAsync(c), ct);

        [SkipConcurrentExecution("episodealert:job:due-notifications")]
        [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunDueNotificationsAsync(CancellationToken ct) =>
            RunTrackedAsync("due-notifications", async c =>
            {
                if (releaseEvents is not null)
                {
                    await releaseEvents.ProcessPendingEventsAsync(50, c);
                }
                await dueNotifications.ProcessAsync(200, c);
                await outboxDispatcher.DispatchAsync(50, c);
            }, ct);

        [SkipConcurrentExecution("episodealert:job:outbox-dispatch")]
        [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunOutboxDispatchAsync(CancellationToken ct) =>
            RunTrackedAsync("outbox-dispatch", c => outboxDispatcher.DispatchAsync(50, c), ct);

        [SkipConcurrentExecution("episodealert:job:cleanup")]
        [AutomaticRetry(Attempts = 2, DelaysInSeconds = [30, 120], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
        public Task RunCleanupAsync(CancellationToken ct) =>
            RunTrackedAsync("cleanup", c => cleanup.CleanupAsync(c), ct);

        internal async Task RunTrackedAsync(string jobName, Func<CancellationToken, Task> action, CancellationToken ct)
        {
            var executionId = Guid.NewGuid().ToString("N")[..12];
            var started = Stopwatch.GetTimestamp();
            using (LogContext.PushProperty("JobName", jobName))
            using (LogContext.PushProperty("ExecutionId", executionId))
            {
                logger.LogInformation("Worker job {JobName} started ({ExecutionId})", jobName, executionId);
                try
                {
                    await action(ct);
                    var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    metrics.RecordWorkerJob(jobName, "ok", elapsedMs);
                    logger.LogInformation("Worker job {JobName} completed in {DurationMs:F1} ms ({ExecutionId})", jobName, elapsedMs, executionId);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    metrics.RecordWorkerJob(jobName, "cancelled", elapsedMs);
                    logger.LogInformation("Worker job {JobName} cancelled after {DurationMs:F1} ms ({ExecutionId})", jobName, elapsedMs, executionId);
                    throw;
                }
                catch (Exception ex)
                {
                    var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    metrics.RecordWorkerJob(jobName, "error", elapsedMs);
                    logger.LogError(ex, "Worker job {JobName} failed after {DurationMs:F1} ms ({ExecutionId})", jobName, elapsedMs, executionId);
                    throw;
                }
            }
        }
    }

    /// <summary>Registers Hangfire recurring jobs and continuously polls the transactional outbox.</summary>
    public sealed class WorkerCoordinatorService(
        IServiceScopeFactory scopes,
        IOptions<JobScheduleOptions> options,
        IConfiguration configuration,
        EpisodeAlertMetrics metrics,
        ILogger<WorkerCoordinatorService> logger,
        WorkerHealthState? healthState = null,
        TimeProvider? clock = null) : BackgroundService
    {
        private readonly TimeProvider _clock = clock ?? TimeProvider.System;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await WaitForSchemaAsync(stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            healthState?.MarkSchemaInitialized();

            await InitializeRecurringJobsWithRetryAsync(stoppingToken);

            var delay = TimeSpan.FromSeconds(WorkerHealthState.NormalizeOutboxPollSeconds(options.Value.OutboxPollSeconds));
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunPollIterationAsync(stoppingToken);
                await Task.Delay(delay, _clock, stoppingToken);
            }
        }

        internal static TimeSpan ComputeBackoffDelay(int attempt) =>
            TimeSpan.FromSeconds(Math.Min(30, 2 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 4))));

        internal async Task InitializeRecurringJobsWithRetryAsync(CancellationToken ct)
        {
            for (var attempt = 1; !ct.IsCancellationRequested; attempt++)
            {
                try
                {
                    InitializeRecurringJobsIfEnabled();
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var delay = ComputeBackoffDelay(attempt);
                    logger.LogWarning(
                        ex,
                        "Recurring job registration failed on attempt {Attempt}; retrying in {DelaySeconds:F0}s",
                        attempt,
                        delay.TotalSeconds);
                    await Task.Delay(delay, _clock, ct);
                }
            }
        }

        internal void InitializeRecurringJobsIfEnabled()
        {
            if (configuration.GetValue("Hangfire:Enabled", true))
            {
                RegisterRecurringJobs();
                healthState?.MarkJobsRegistered();
            }
            else
            {
                healthState?.MarkJobsRegistrationNotRequired();
                logger.LogInformation("Hangfire is disabled; skipping recurring job registration");
            }
        }

        internal async Task RunPollIterationAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var executionId = Guid.NewGuid().ToString("N")[..12];
            var started = Stopwatch.GetTimestamp();
            var iterationBudget = WorkerHealthState.CalculatePollIterationBudget(options.Value.OutboxPollSeconds);
            var iterationDeadline = _clock.GetUtcNow().Add(iterationBudget);
            using var iterationBudgetCts = new CancellationTokenSource(iterationBudget, _clock);
            using var iterationCts = CancellationTokenSource.CreateLinkedTokenSource(ct, iterationBudgetCts.Token);
            var enqueued = 0;
            var dispatched = 0;

            using (LogContext.PushProperty("JobName", "outbox-poll"))
            using (LogContext.PushProperty("ExecutionId", executionId))
            {
                try
                {
                    using var scope = scopes.CreateScope();

                    var remaining = iterationDeadline - _clock.GetUtcNow();
                    if (remaining > TimeSpan.Zero && !iterationCts.IsCancellationRequested)
                    {
                        var releaseBudget = remaining < ReleaseEventNotifier.DefaultBatchTimeBudget
                            ? remaining
                            : ReleaseEventNotifier.DefaultBatchTimeBudget;
                        _ = await scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>()
                            .ProcessPendingEventsAsync(50, releaseBudget, iterationCts.Token);
                    }

                    remaining = iterationDeadline - _clock.GetUtcNow();
                    if (remaining > TimeSpan.Zero && !iterationCts.IsCancellationRequested)
                    {
                        enqueued = await scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>()
                            .ProcessAsync(100, iterationCts.Token);
                    }

                    remaining = iterationDeadline - _clock.GetUtcNow();
                    if (remaining > TimeSpan.Zero && !iterationCts.IsCancellationRequested)
                    {
                        var outboxBudget = remaining < OutboxDispatcher.DefaultBatchTimeBudget
                            ? remaining
                            : OutboxDispatcher.DefaultBatchTimeBudget;
                        dispatched = await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>()
                            .DispatchAsync(50, outboxBudget, iterationCts.Token);
                    }

                    ct.ThrowIfCancellationRequested();
                    var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    healthState?.RecordPollSuccess(_clock.GetUtcNow());
                    if (iterationBudgetCts.IsCancellationRequested)
                    {
                        metrics.RecordWorkerPoll("budget_exceeded", elapsedMs);
                        logger.LogWarning(
                            "Outbox poll stopped early at iteration budget {BudgetSeconds:F0}s after {DurationMs:F1} ms (enqueued={Enqueued}, dispatched={Dispatched}, execution={ExecutionId})",
                            iterationBudget.TotalSeconds, elapsedMs, enqueued, dispatched, executionId);
                    }
                    else
                    {
                        metrics.RecordWorkerPoll("ok", elapsedMs);
                        if (enqueued > 0 || dispatched > 0)
                        {
                            logger.LogInformation(
                                "Outbox poll completed in {DurationMs:F1} ms (enqueued={Enqueued}, dispatched={Dispatched}, execution={ExecutionId})",
                                elapsedMs, enqueued, dispatched, executionId);
                        }
                        else
                        {
                            logger.LogDebug("Outbox poll completed idle in {DurationMs:F1} ms ({ExecutionId})", elapsedMs, executionId);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (iterationBudgetCts.IsCancellationRequested)
                {
                    var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    healthState?.RecordPollSuccess(_clock.GetUtcNow());
                    metrics.RecordWorkerPoll("budget_exceeded", elapsedMs);
                    logger.LogWarning(
                        "Outbox poll stopped early at iteration budget {BudgetSeconds:F0}s after {DurationMs:F1} ms (enqueued={Enqueued}, dispatched={Dispatched}, execution={ExecutionId})",
                        iterationBudget.TotalSeconds, elapsedMs, enqueued, dispatched, executionId);
                }
                catch (Exception ex)
                {
                    var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    healthState?.RecordPollFailure();
                    metrics.RecordWorkerPoll("error", elapsedMs);
                    logger.LogError(ex, "Outbox poll iteration failed after {DurationMs:F1} ms ({ExecutionId})", elapsedMs, executionId);
                }
            }
        }

        internal async Task WaitForSchemaAsync(CancellationToken ct)
        {
            for (var attempt = 1; !ct.IsCancellationRequested; attempt++)
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    _ = await db.NotificationOutbox.AnyAsync(ct);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var delay = ComputeBackoffDelay(attempt);
                    if (attempt % 5 == 1)
                    {
                        logger.LogInformation("Waiting for database migrations to be applied ({Message})...", ex.Message);
                    }
                    await Task.Delay(delay, _clock, ct);
                }
            }
        }

        private void RegisterRecurringJobs()
        {
            using var scope = scopes.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
            var o = options.Value;
            var opts = new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc };
            jobs.AddOrUpdate<WorkerJobs>("schedule-sync", j => j.RunScheduleSyncAsync(CancellationToken.None), o.ScheduleSyncCron, opts);
            jobs.AddOrUpdate<WorkerJobs>("followed-shows-sync", j => j.RunFollowedShowsSyncAsync(CancellationToken.None), o.FollowedShowsSyncCron, opts);
            jobs.AddOrUpdate<WorkerJobs>("availability-sync", j => j.RunAvailabilitySyncAsync(CancellationToken.None), o.AvailabilitySyncCron, opts);
            jobs.AddOrUpdate<WorkerJobs>("release-verification", j => j.RunReleaseVerificationAsync(CancellationToken.None), o.ReleaseVerificationCron, opts);
            jobs.AddOrUpdate<WorkerJobs>("reminder-scheduler", j => j.RunReminderSchedulerAsync(CancellationToken.None), o.ReminderSchedulerCron, opts);
            jobs.AddOrUpdate<WorkerJobs>("due-notifications", j => j.RunDueNotificationsAsync(CancellationToken.None), o.DueNotificationsCron, opts);
            jobs.AddOrUpdate<WorkerJobs>("cleanup", j => j.RunCleanupAsync(CancellationToken.None), o.CleanupCron, opts);
            logger.LogInformation("Registered 7 Hangfire recurring jobs");
        }
    }

    internal sealed class SystemCurrentUser : ICurrentUser
    {
        public Guid? UserIdOrNull => null;
        public Guid UserId => throw new InvalidOperationException("No user context in background worker.");
        public bool IsAuthenticated => false;
    }

    /// <summary>
    /// Authorizes access to the Hangfire Dashboard.
    /// In Production, access is denied unless an explicit <c>Hangfire:DashboardToken</c> is configured and supplied.
    /// In non-Production, access is restricted to loopback or local Docker bridge requests (when enabled) or a valid token.
    /// </summary>
    public sealed class LocalDashboardAuth(bool isProduction, bool allowPrivateNetworks, string? dashboardToken) : IDashboardAuthorizationFilter
    {
        public const string TokenHeader = "X-Hangfire-Token";

        public bool Authorize(DashboardContext context)
        {
            var http = context.GetHttpContext();
            return IsAuthorized(http.Connection.RemoteIpAddress, http.Request.Headers[TokenHeader].FirstOrDefault(), http.Request.Headers.Authorization.FirstOrDefault());
        }

        public bool IsAuthorized(IPAddress? remoteIp, string? tokenHeader, string? authorizationHeader)
        {
            if (!string.IsNullOrWhiteSpace(dashboardToken))
            {
                var candidate = tokenHeader;
                if (string.IsNullOrEmpty(candidate) && authorizationHeader?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
                {
                    candidate = authorizationHeader["Bearer ".Length..].Trim();
                }

                if (!string.IsNullOrEmpty(candidate) &&
                    CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(candidate),
                        Encoding.UTF8.GetBytes(dashboardToken)))
                {
                    return true;
                }

                // Whenever a DashboardToken is explicitly configured, fail closed unless that token matches.
                return false;
            }
            else if (isProduction)
            {
                return false;
            }

            if (remoteIp is null)
            {
                return false;
            }

            if (remoteIp.IsIPv4MappedToIPv6)
            {
                remoteIp = remoteIp.MapToIPv4();
            }

            if (IPAddress.IsLoopback(remoteIp))
            {
                return true;
            }

            if (allowPrivateNetworks && IsPrivateNetwork(remoteIp))
            {
                return true;
            }

            return false;
        }

        private static bool IsPrivateNetwork(IPAddress ip)
        {
            if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return false;
            }
            var b = ip.GetAddressBytes();
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }
    }
}
