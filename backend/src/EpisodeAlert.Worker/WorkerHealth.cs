using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Worker;

public sealed record WorkerHealthSnapshot(
    bool SchemaInitialized,
    bool JobsRegistered,
    bool JobsRegistrationNotRequired,
    DateTimeOffset? LastSuccessfulPollUtc,
    int ConsecutivePollFailures);

public sealed record WorkerReadinessEvaluation(bool IsReady, string Reason);

/// <summary>
/// Thread-safe singleton tracking background worker startup and outbox polling health.
/// Stores strictly non-sensitive operational flags and UTC timestamps.
/// </summary>
public sealed class WorkerHealthState
{
    public const int MinOutboxPollSeconds = 1;
    public const int MaxOutboxPollSeconds = 60;
    public const int MaxConsecutiveFailures = 3;
    public const int MinimumStaleSeconds = 60;
    public const int StalePollMultiplier = 6;
    public const int PollBudgetSafetyMarginSeconds = 15;
    public const int MaxPollIterationBudgetSeconds = 40;

    private readonly Lock _gate = new();
    private bool _schemaInitialized;
    private bool _jobsRegistered;
    private bool _jobsRegistrationNotRequired;
    private DateTimeOffset? _lastSuccessfulPollUtc;
    private int _consecutivePollFailures;

    public void MarkSchemaInitialized()
    {
        lock (_gate)
        {
            _schemaInitialized = true;
        }
    }

    public void MarkJobsRegistered()
    {
        lock (_gate)
        {
            _jobsRegistered = true;
            _jobsRegistrationNotRequired = false;
        }
    }

    public void MarkJobsRegistrationNotRequired()
    {
        lock (_gate)
        {
            _jobsRegistered = false;
            _jobsRegistrationNotRequired = true;
        }
    }

    public void RecordPollSuccess(DateTimeOffset utcNow)
    {
        lock (_gate)
        {
            _lastSuccessfulPollUtc = utcNow.ToUniversalTime();
            _consecutivePollFailures = 0;
        }
    }

    public void RecordPollFailure()
    {
        lock (_gate)
        {
            _consecutivePollFailures++;
        }
    }

    public WorkerHealthSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new WorkerHealthSnapshot(
                _schemaInitialized,
                _jobsRegistered,
                _jobsRegistrationNotRequired,
                _lastSuccessfulPollUtc,
                _consecutivePollFailures);
        }
    }

    public static int NormalizeOutboxPollSeconds(int outboxPollSeconds) =>
        Math.Clamp(outboxPollSeconds, MinOutboxPollSeconds, MaxOutboxPollSeconds);

    public static TimeSpan CalculateStaleThreshold(int outboxPollSeconds)
    {
        var effectivePollSeconds = NormalizeOutboxPollSeconds(outboxPollSeconds);
        var thresholdSeconds = Math.Max((long)MinimumStaleSeconds, (long)effectivePollSeconds * StalePollMultiplier);
        return TimeSpan.FromSeconds(thresholdSeconds);
    }

    public static TimeSpan CalculatePollIterationBudget(int outboxPollSeconds)
    {
        var effectivePollSeconds = NormalizeOutboxPollSeconds(outboxPollSeconds);
        var staleSeconds = (int)CalculateStaleThreshold(effectivePollSeconds).TotalSeconds;
        var safeSeconds = Math.Max(1, staleSeconds - effectivePollSeconds - PollBudgetSafetyMarginSeconds);
        return TimeSpan.FromSeconds(Math.Min(MaxPollIterationBudgetSeconds, safeSeconds));
    }

    public WorkerReadinessEvaluation EvaluateReadiness(DateTimeOffset utcNow, int outboxPollSeconds)
    {
        var snap = GetSnapshot();
        if (!snap.SchemaInitialized)
        {
            return new WorkerReadinessEvaluation(false, "schema_not_initialized");
        }

        if (!snap.JobsRegistered && !snap.JobsRegistrationNotRequired)
        {
            return new WorkerReadinessEvaluation(false, "jobs_not_registered");
        }

        if (snap.LastSuccessfulPollUtc is null)
        {
            return new WorkerReadinessEvaluation(false, "poll_not_completed");
        }

        if (snap.ConsecutivePollFailures >= MaxConsecutiveFailures)
        {
            return new WorkerReadinessEvaluation(false, "consecutive_poll_failures");
        }

        var elapsed = utcNow.ToUniversalTime() - snap.LastSuccessfulPollUtc.Value;
        if (elapsed > CalculateStaleThreshold(outboxPollSeconds))
        {
            return new WorkerReadinessEvaluation(false, "poll_stale");
        }

        return new WorkerReadinessEvaluation(true, "ready");
    }
}

public sealed class WorkerCoordinatorHealthCheck(
    WorkerHealthState state,
    IOptions<JobScheduleOptions> options,
    TimeProvider clock) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var eval = state.EvaluateReadiness(clock.GetUtcNow(), options.Value.OutboxPollSeconds);
        return Task.FromResult(eval.IsReady
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy(eval.Reason));
    }
}

public static class WorkerHealthEndpoints
{
    public static IHealthChecksBuilder AddWorkerHealthChecks(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<WorkerHealthState>();
        var cs = EpisodeAlert.Infrastructure.DependencyInjection.GetConnectionString(configuration);
        var hc = services.AddHealthChecks();
        if (!cs.StartsWith("InMemory", StringComparison.OrdinalIgnoreCase))
        {
            hc.AddNpgSql(
                sp => EpisodeAlert.Infrastructure.DependencyInjection.GetConnectionString(sp.GetRequiredService<IConfiguration>()),
                name: "postgres",
                tags: ["ready"]);
        }
        hc.AddCheck<WorkerCoordinatorHealthCheck>("worker_coordinator", tags: ["ready"]);
        return hc;
    }

    public static void MapWorkerHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks("/health/live", CreateOptions(_ => false));
        endpoints.MapHealthChecks("/health/ready", CreateOptions(r => r.Tags.Contains("ready")));
    }

    private static HealthCheckOptions CreateOptions(Func<HealthCheckRegistration, bool> predicate) => new()
    {
        Predicate = predicate,
        ResponseWriter = WriteResponseAsync,
        ResultStatusCodes =
        {
            [HealthStatus.Healthy] = StatusCodes.Status200OK,
            [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
            [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
        },
    };

    private static Task WriteResponseAsync(HttpContext context, HealthReport report)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";

        var checks = new Dictionary<string, object>(report.Entries.Count, StringComparer.Ordinal);
        foreach (var (name, entry) in report.Entries)
        {
            checks[name] = new
            {
                status = ToLowerStatus(entry.Status),
                durationMs = Math.Round(entry.Duration.TotalMilliseconds, 2),
            };
        }

        var payload = new
        {
            status = ToLowerStatus(report.Status),
            checks,
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(payload), context.RequestAborted);
    }

    private static string ToLowerStatus(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "healthy",
        HealthStatus.Degraded => "degraded",
        _ => "unhealthy",
    };
}
