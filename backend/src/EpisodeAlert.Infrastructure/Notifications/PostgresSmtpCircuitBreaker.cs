using System.Collections.Concurrent;
using System.Data;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EpisodeAlert.Infrastructure.Notifications;

/// <summary>
/// Shared cross-process PostgreSQL-backed SMTP circuit breaker implementing the v14 three-counter fencing model:
/// <c>reset_epoch</c> (config/admin reset), <c>state_generation</c> (state-period boundary), and <c>version</c> (every row mutation).
/// </summary>
public sealed class PostgresSmtpCircuitBreaker : ISmtpCircuitBreaker, IDisposable
{
    internal const string CacheKey = "episodealert:email_smtp_breaker_snapshot";
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InMemoryDbGates = new(StringComparer.Ordinal);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMemoryCache _cache;
    private readonly IEmailNotificationConfig _emailConfig;
    private readonly IEmailNotificationRuntimeOptions _runtimeOptions;
    private readonly TimeProvider _clock;
    private readonly EpisodeAlertMetrics _metrics;
    private readonly ILogger<PostgresSmtpCircuitBreaker> _logger;
    private readonly IDisposable? _smtpChangeToken;
    private readonly IDisposable? _emailChangeToken;

    // Serializes ONLY database-backed configuration-reload resets.
    private readonly SemaphoreSlim _resetGate = new(1, 1);

    // Pure synchronous nanosecond critical section guarding _cache, _configGeneration, and _appliedConfigGeneration.
    // Never await or check CancellationToken while holding this lock.
    private readonly Lock _cacheLock = new();
    private long _configGeneration;
    private long _appliedConfigGeneration;
    private int _disposed;

    // Optional deterministic test hooks (never used in production).
    internal Func<Task>? BeforeDatabaseReadAsync { get; set; }
    internal Action<SmtpCircuitBreakerSnapshot>? AfterDatabaseMutationCommitted { get; set; }
    internal Action<SmtpCircuitBreakerSnapshot>? BeforeCachePublish { get; set; }
    internal long CurrentConfigGeneration => CaptureConfigGeneration();

    private sealed record CachedBreakerEntry(long ConfigGeneration, SmtpCircuitBreakerSnapshot Snapshot);

    public PostgresSmtpCircuitBreaker(
        IServiceScopeFactory scopeFactory,
        IMemoryCache cache,
        IOptionsMonitor<NotificationSmtpOptions> smtpOptions,
        IOptionsMonitor<EmailNotificationOptions> emailOptions,
        IEmailNotificationConfig emailConfig,
        IEmailNotificationRuntimeOptions runtimeOptions,
        TimeProvider clock,
        EpisodeAlertMetrics metrics,
        ILogger<PostgresSmtpCircuitBreaker> logger)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;
        _emailConfig = emailConfig;
        _runtimeOptions = runtimeOptions;
        _clock = clock;
        _metrics = metrics;
        _logger = logger;

        _smtpChangeToken = smtpOptions.OnChange(_ => OnConfigurationChanged());
        _emailChangeToken = emailOptions.OnChange(_ => OnConfigurationChanged());
    }

    private void OnConfigurationChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_cacheLock)
        {
            _configGeneration++;
            SafeRemoveCacheCore();
        }
    }

    public async Task<SmtpCircuitBreakerSnapshot> GetLiveStateAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var observedGen = await EnsureConfigResetAppliedAsync(ct);

            if (BeforeDatabaseReadAsync is { } hook)
            {
                await hook();
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var snapshot = await ReadLiveSnapshotAsync(db, ct);

            lock (_cacheLock)
            {
                if (_configGeneration != observedGen || _appliedConfigGeneration != observedGen)
                {
                    continue;
                }
            }

            TryPublishSnapshot(observedGen, snapshot, isConfigResetApplied: false);
            return snapshot;
        }
    }

    public Task<SmtpCircuitBreakerSnapshot> GetCachedStateAsync(CancellationToken ct)
    {
        lock (_cacheLock)
        {
            if (_configGeneration == _appliedConfigGeneration &&
                _cache.TryGetValue(CacheKey, out object? raw) &&
                raw is CachedBreakerEntry entry &&
                entry.ConfigGeneration == _configGeneration)
            {
                return Task.FromResult(entry.Snapshot);
            }
        }

        return GetLiveStateAsync(ct);
    }

    public async Task<SmtpProbeLease?> TryAcquireHalfOpenProbeAsync(
        string owner,
        long expectedResetEpoch,
        long expectedStateGeneration,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var observedGen = await EnsureConfigResetAppliedAsync(ct);
        var now = _clock.GetUtcNow();
        var probeExpiryCutoff = now.Subtract(_runtimeOptions.HalfOpenProbeLeaseDuration);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = 'half_open',
                    half_open_probe_owner = @owner,
                    half_open_probe_started_at = @now,
                    state_generation = state_generation + 1,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                  AND (
                      (state = 'open' AND (cooldown_until IS NULL OR cooldown_until <= @now))
                      OR
                      (state = 'half_open' AND (half_open_probe_started_at IS NULL OR half_open_probe_started_at <= @probeExpiryCutoff))
                  )
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("owner", owner),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("expectedResetEpoch", expectedResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", expectedStateGeneration),
                    new NpgsqlParameter("probeExpiryCutoff", probeExpiryCutoff.ToUniversalTime()),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.ResetEpoch != expectedResetEpoch || row.StateGeneration != expectedStateGeneration)
                {
                    return false;
                }

                var openEligible = row.State == SmtpCircuitBreakerState.StateOpen &&
                                   (row.CooldownUntil is null || row.CooldownUntil.Value <= now);
                var halfOpenExpired = row.State == SmtpCircuitBreakerState.StateHalfOpen &&
                                      (row.HalfOpenProbeStartedAt is null || row.HalfOpenProbeStartedAt.Value <= probeExpiryCutoff);
                if (!openEligible && !halfOpenExpired)
                {
                    return false;
                }

                row.State = SmtpCircuitBreakerState.StateHalfOpen;
                row.HalfOpenProbeOwner = owner;
                row.HalfOpenProbeStartedAt = now;
                row.StateGeneration++;
                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return null;
        }

        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        _metrics.RecordEmailCircuitBreakerTransition("open_or_expired_half_open", "half_open", "probe_acquired");
        return new SmtpProbeLease(owner, updated.ResetEpoch, updated.StateGeneration, updated.Version, updated.HalfOpenProbeStartedAt ?? now);
    }

    public async Task<SmtpBreakerMutationResult> RecordClosedSuccessAsync(SmtpClosedAdmission admission, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(admission);

        // Provably semantics-preserving fast path: any failure since admission incremented version,
        // so SQL `version = @expectedVersion` would match 0 rows anyway.
        if (admission.ConsecutiveFailuresAtAdmission == 0)
        {
            return new SmtpBreakerMutationResult(false, false, false, admission.Snapshot);
        }

        var observedGen = CaptureConfigGeneration();
        var now = _clock.GetUtcNow();

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET consecutive_failures = 0,
                    last_failure_category = NULL,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND state = 'closed'
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                  AND version = @expectedVersion
                  AND consecutive_failures > 0
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("expectedResetEpoch", admission.ResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", admission.StateGeneration),
                    new NpgsqlParameter("expectedVersion", admission.VersionAtAdmission),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.State != SmtpCircuitBreakerState.StateClosed ||
                    row.ResetEpoch != admission.ResetEpoch ||
                    row.StateGeneration != admission.StateGeneration ||
                    row.Version != admission.VersionAtAdmission ||
                    row.ConsecutiveFailures <= 0)
                {
                    return false;
                }

                row.ConsecutiveFailures = 0;
                row.LastFailureCategory = null;
                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return new SmtpBreakerMutationResult(false, false, false, null);
        }

        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        return new SmtpBreakerMutationResult(true, false, false, updated);
    }

    public async Task<SmtpBreakerMutationResult> RecordClosedTransientFailureAsync(
        SmtpClosedAdmission admission,
        string failureCategory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(admission);
        var category = NormalizeCategory(failureCategory);
        var observedGen = CaptureConfigGeneration();
        var now = _clock.GetUtcNow();
        var threshold = _runtimeOptions.TransientCircuitBreakerThreshold;
        var cooldownUntil = now.Add(_emailConfig.ConfigFailureCooldown);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = CASE
                        WHEN consecutive_failures + 1 >= @threshold THEN 'open'
                        ELSE 'closed'
                    END,
                    consecutive_failures = consecutive_failures + 1,
                    opened_at = CASE
                        WHEN consecutive_failures + 1 >= @threshold THEN @now
                        ELSE opened_at
                    END,
                    cooldown_until = CASE
                        WHEN consecutive_failures + 1 >= @threshold THEN @cooldownUntil
                        ELSE cooldown_until
                    END,
                    last_failure_category = @failureCategory,
                    half_open_probe_owner = NULL,
                    half_open_probe_started_at = NULL,
                    state_generation = CASE
                        WHEN consecutive_failures + 1 >= @threshold THEN state_generation + 1
                        ELSE state_generation
                    END,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND state = 'closed'
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("threshold", threshold),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("cooldownUntil", cooldownUntil.ToUniversalTime()),
                    new NpgsqlParameter("failureCategory", category),
                    new NpgsqlParameter("expectedResetEpoch", admission.ResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", admission.StateGeneration),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.State != SmtpCircuitBreakerState.StateClosed ||
                    row.ResetEpoch != admission.ResetEpoch ||
                    row.StateGeneration != admission.StateGeneration)
                {
                    return false;
                }

                var nextCount = row.ConsecutiveFailures + 1;
                row.ConsecutiveFailures = nextCount;
                row.LastFailureCategory = category;
                row.HalfOpenProbeOwner = null;
                row.HalfOpenProbeStartedAt = null;
                if (nextCount >= threshold)
                {
                    row.State = SmtpCircuitBreakerState.StateOpen;
                    row.OpenedAt = now;
                    row.CooldownUntil = cooldownUntil;
                    row.StateGeneration++;
                }

                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return new SmtpBreakerMutationResult(false, false, false, null);
        }

        var opened = updated.State == SmtpCircuitBreakerStateKind.Open;
        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        if (opened)
        {
            _metrics.RecordEmailCircuitBreakerTransition("closed", "open", category);
            _logger.LogWarning("Notification email SMTP circuit breaker opened after transient failures (category={Category}, count={Count}).", category, updated.ConsecutiveFailures);
        }

        return new SmtpBreakerMutationResult(true, opened, false, updated);
    }

    public async Task<SmtpBreakerMutationResult> RecordClosedOperationalFailureAsync(
        SmtpClosedAdmission admission,
        string failureCategory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(admission);
        var category = NormalizeCategory(failureCategory);
        var observedGen = CaptureConfigGeneration();
        var now = _clock.GetUtcNow();
        var cooldownUntil = now.Add(_emailConfig.ConfigFailureCooldown);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = 'open',
                    consecutive_failures = consecutive_failures + 1,
                    opened_at = @now,
                    cooldown_until = @cooldownUntil,
                    last_failure_category = @failureCategory,
                    half_open_probe_owner = NULL,
                    half_open_probe_started_at = NULL,
                    state_generation = state_generation + 1,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND state = 'closed'
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("cooldownUntil", cooldownUntil.ToUniversalTime()),
                    new NpgsqlParameter("failureCategory", category),
                    new NpgsqlParameter("expectedResetEpoch", admission.ResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", admission.StateGeneration),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.State != SmtpCircuitBreakerState.StateClosed ||
                    row.ResetEpoch != admission.ResetEpoch ||
                    row.StateGeneration != admission.StateGeneration)
                {
                    return false;
                }

                row.State = SmtpCircuitBreakerState.StateOpen;
                row.ConsecutiveFailures++;
                row.OpenedAt = now;
                row.CooldownUntil = cooldownUntil;
                row.LastFailureCategory = category;
                row.HalfOpenProbeOwner = null;
                row.HalfOpenProbeStartedAt = null;
                row.StateGeneration++;
                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return new SmtpBreakerMutationResult(false, false, false, null);
        }

        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        _metrics.RecordEmailCircuitBreakerTransition("closed", "open", category);
        _logger.LogWarning("Notification email SMTP circuit breaker opened immediately on operational failure (category={Category}).", category);
        return new SmtpBreakerMutationResult(true, true, false, updated);
    }

    public async Task<SmtpBreakerMutationResult> RecordProbeSuccessAsync(SmtpProbeLease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var observedGen = CaptureConfigGeneration();
        var now = _clock.GetUtcNow();

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = 'closed',
                    consecutive_failures = 0,
                    opened_at = NULL,
                    cooldown_until = NULL,
                    last_failure_category = NULL,
                    half_open_probe_owner = NULL,
                    half_open_probe_started_at = NULL,
                    state_generation = state_generation + 1,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND state = 'half_open'
                  AND half_open_probe_owner = @owner
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                  AND version = @expectedVersion
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("owner", lease.Owner),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("expectedResetEpoch", lease.ResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", lease.StateGeneration),
                    new NpgsqlParameter("expectedVersion", lease.Version),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.State != SmtpCircuitBreakerState.StateHalfOpen ||
                    !string.Equals(row.HalfOpenProbeOwner, lease.Owner, StringComparison.Ordinal) ||
                    row.ResetEpoch != lease.ResetEpoch ||
                    row.StateGeneration != lease.StateGeneration ||
                    row.Version != lease.Version)
                {
                    return false;
                }

                row.State = SmtpCircuitBreakerState.StateClosed;
                row.ConsecutiveFailures = 0;
                row.OpenedAt = null;
                row.CooldownUntil = null;
                row.LastFailureCategory = null;
                row.HalfOpenProbeOwner = null;
                row.HalfOpenProbeStartedAt = null;
                row.StateGeneration++;
                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return new SmtpBreakerMutationResult(false, false, false, null);
        }

        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        _metrics.RecordEmailCircuitBreakerTransition("half_open", "closed", "probe_succeeded");
        return new SmtpBreakerMutationResult(true, false, true, updated);
    }

    public async Task<SmtpBreakerMutationResult> RecordProbeFailureAsync(
        SmtpProbeLease lease,
        string failureCategory,
        bool isOperational,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var category = NormalizeCategory(failureCategory);
        var observedGen = CaptureConfigGeneration();
        var now = _clock.GetUtcNow();
        var cooldownUntil = now.Add(_emailConfig.ConfigFailureCooldown);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = 'open',
                    consecutive_failures = consecutive_failures + 1,
                    opened_at = @now,
                    cooldown_until = @cooldownUntil,
                    last_failure_category = @failureCategory,
                    half_open_probe_owner = NULL,
                    half_open_probe_started_at = NULL,
                    state_generation = state_generation + 1,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND state = 'half_open'
                  AND half_open_probe_owner = @owner
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                  AND version = @expectedVersion
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("owner", lease.Owner),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("cooldownUntil", cooldownUntil.ToUniversalTime()),
                    new NpgsqlParameter("failureCategory", category),
                    new NpgsqlParameter("expectedResetEpoch", lease.ResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", lease.StateGeneration),
                    new NpgsqlParameter("expectedVersion", lease.Version),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.State != SmtpCircuitBreakerState.StateHalfOpen ||
                    !string.Equals(row.HalfOpenProbeOwner, lease.Owner, StringComparison.Ordinal) ||
                    row.ResetEpoch != lease.ResetEpoch ||
                    row.StateGeneration != lease.StateGeneration ||
                    row.Version != lease.Version)
                {
                    return false;
                }

                row.State = SmtpCircuitBreakerState.StateOpen;
                row.ConsecutiveFailures++;
                row.OpenedAt = now;
                row.CooldownUntil = cooldownUntil;
                row.LastFailureCategory = category;
                row.HalfOpenProbeOwner = null;
                row.HalfOpenProbeStartedAt = null;
                row.StateGeneration++;
                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return new SmtpBreakerMutationResult(false, false, false, null);
        }

        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        _metrics.RecordEmailCircuitBreakerTransition("half_open", "open", isOperational ? category : "probe_transient_failed");
        return new SmtpBreakerMutationResult(true, true, false, updated);
    }

    public async Task<SmtpBreakerMutationResult> ReleaseHalfOpenProbeAsync(SmtpProbeLease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var observedGen = CaptureConfigGeneration();
        var now = _clock.GetUtcNow();

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        SmtpCircuitBreakerSnapshot? updated;
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = 'open',
                    cooldown_until = LEAST(COALESCE(cooldown_until, @now), @now),
                    half_open_probe_owner = NULL,
                    half_open_probe_started_at = NULL,
                    state_generation = state_generation + 1,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                  AND state = 'half_open'
                  AND half_open_probe_owner = @owner
                  AND reset_epoch = @expectedResetEpoch
                  AND state_generation = @expectedStateGeneration
                  AND version = @expectedVersion
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("owner", lease.Owner),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                    new NpgsqlParameter("expectedResetEpoch", lease.ResetEpoch),
                    new NpgsqlParameter("expectedStateGeneration", lease.StateGeneration),
                    new NpgsqlParameter("expectedVersion", lease.Version),
                ],
                ct);
        }
        else
        {
            updated = await ExecuteInMemoryAsync(db, now, row =>
            {
                if (row.State != SmtpCircuitBreakerState.StateHalfOpen ||
                    !string.Equals(row.HalfOpenProbeOwner, lease.Owner, StringComparison.Ordinal) ||
                    row.ResetEpoch != lease.ResetEpoch ||
                    row.StateGeneration != lease.StateGeneration ||
                    row.Version != lease.Version)
                {
                    return false;
                }

                row.State = SmtpCircuitBreakerState.StateOpen;
                row.CooldownUntil = row.CooldownUntil is { } existing && existing < now ? existing : now;
                row.HalfOpenProbeOwner = null;
                row.HalfOpenProbeStartedAt = null;
                row.StateGeneration++;
                row.Version++;
                row.UpdatedAt = now;
                return true;
            }, ct);
        }

        if (updated is null)
        {
            EvictCache();
            return new SmtpBreakerMutationResult(false, false, false, null);
        }

        AfterDatabaseMutationCommitted?.Invoke(updated);
        TryPublishSnapshot(observedGen, updated, isConfigResetApplied: false);
        _metrics.RecordEmailCircuitBreakerTransition("half_open", "open", "probe_released");
        return new SmtpBreakerMutationResult(true, true, false, updated);
    }

    public async Task<SmtpCircuitBreakerSnapshot> ResetAsync(string reason, CancellationToken ct)
    {
        var safeReason = NormalizeCategory(reason);
        await _resetGate.WaitAsync(ct);
        try
        {
            long targetGen;
            lock (_cacheLock)
            {
                targetGen = ++_configGeneration;
                SafeRemoveCacheCore();
            }

            var snapshot = await ExecuteDatabaseResetAsync(ct);
            AfterDatabaseMutationCommitted?.Invoke(snapshot);
            TryPublishSnapshot(targetGen, snapshot, isConfigResetApplied: true);
            _metrics.RecordEmailCircuitBreakerTransition("any", "closed", safeReason);
            return snapshot;
        }
        finally
        {
            _resetGate.Release();
        }
    }

    private async Task<long> EnsureConfigResetAppliedAsync(CancellationToken ct)
    {
        long observedGen;
        lock (_cacheLock)
        {
            observedGen = _configGeneration;
            if (_appliedConfigGeneration == observedGen)
            {
                return observedGen;
            }
        }

        await _resetGate.WaitAsync(ct);
        try
        {
            long targetGen;
            lock (_cacheLock)
            {
                targetGen = _configGeneration;
                if (_appliedConfigGeneration == targetGen)
                {
                    return targetGen;
                }
            }

            var snapshot = await ExecuteDatabaseResetAsync(ct);
            AfterDatabaseMutationCommitted?.Invoke(snapshot);
            TryPublishSnapshot(targetGen, snapshot, isConfigResetApplied: true);
            _metrics.RecordEmailCircuitBreakerTransition("any", "closed", "config_reload");
            return targetGen;
        }
        finally
        {
            _resetGate.Release();
        }
    }

    private async Task<SmtpCircuitBreakerSnapshot> ExecuteDatabaseResetAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            var updated = await ExecuteReturningAsync(
                db,
                """
                UPDATE smtp_circuit_breaker_states
                SET state = 'closed',
                    consecutive_failures = 0,
                    opened_at = NULL,
                    cooldown_until = NULL,
                    last_failure_category = NULL,
                    half_open_probe_owner = NULL,
                    half_open_probe_started_at = NULL,
                    reset_epoch = reset_epoch + 1,
                    state_generation = state_generation + 1,
                    version = version + 1,
                    updated_at = @now
                WHERE name = @name
                RETURNING name, state, consecutive_failures, opened_at, cooldown_until,
                          last_failure_category, half_open_probe_owner, half_open_probe_started_at,
                          reset_epoch, state_generation, version, updated_at;
                """,
                [
                    new NpgsqlParameter("name", SmtpCircuitBreakerState.EmailSmtpName),
                    new NpgsqlParameter("now", now.ToUniversalTime()),
                ],
                ct);

            return updated ?? throw new InvalidOperationException("SMTP circuit breaker singleton row disappeared during reset.");
        }

        return (await ExecuteInMemoryAsync(db, now, row =>
        {
            row.State = SmtpCircuitBreakerState.StateClosed;
            row.ConsecutiveFailures = 0;
            row.OpenedAt = null;
            row.CooldownUntil = null;
            row.LastFailureCategory = null;
            row.HalfOpenProbeOwner = null;
            row.HalfOpenProbeStartedAt = null;
            row.ResetEpoch++;
            row.StateGeneration++;
            row.Version++;
            row.UpdatedAt = now;
            return true;
        }, ct))!;
    }

    private async Task<SmtpCircuitBreakerSnapshot> ReadLiveSnapshotAsync(AppDbContext db, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (db.Database.IsRelational())
        {
            await EnsureRowExistsRelationalAsync(db, now, ct);
            var row = await db.SmtpCircuitBreakerStates.AsNoTracking()
                .SingleAsync(x => x.Name == SmtpCircuitBreakerState.EmailSmtpName, ct);
            return ToSnapshot(row);
        }

        var gate = GetInMemoryGate(db);
        await gate.WaitAsync(ct);
        try
        {
            var row = await EnsureRowExistsInMemoryAsync(db, now, ct);
            return ToSnapshot(row);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task EnsureRowExistsRelationalAsync(AppDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        FormattableString sql = $"""
            INSERT INTO smtp_circuit_breaker_states (
                name, state, consecutive_failures,
                opened_at, cooldown_until, last_failure_category,
                half_open_probe_owner, half_open_probe_started_at,
                reset_epoch, state_generation, version, updated_at
            )
            VALUES (
                {SmtpCircuitBreakerState.EmailSmtpName}, {SmtpCircuitBreakerState.StateClosed}, 0,
                NULL, NULL, NULL,
                NULL, NULL,
                0, 0, 0, {now.ToUniversalTime()}
            )
            ON CONFLICT (name) DO NOTHING
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(sql, ct);
    }

    private static async Task<SmtpCircuitBreakerSnapshot?> ExecuteReturningAsync(
        AppDbContext db,
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(ct);
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            foreach (var parameter in parameters)
            {
                cmd.Parameters.Add(parameter);
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            return new SmtpCircuitBreakerSnapshot(
                ParseState(reader.GetString(1)),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3).ToUniversalTime(),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4).ToUniversalTime(),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7).ToUniversalTime(),
                reader.GetInt64(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.GetFieldValue<DateTimeOffset>(11).ToUniversalTime());
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task<SmtpCircuitBreakerSnapshot?> ExecuteInMemoryAsync(
        AppDbContext db,
        DateTimeOffset now,
        Func<SmtpCircuitBreakerState, bool> mutate,
        CancellationToken ct)
    {
        var gate = GetInMemoryGate(db);
        await gate.WaitAsync(ct);
        try
        {
            var row = await EnsureRowExistsInMemoryAsync(db, now, ct);
            if (!mutate(row))
            {
                return null;
            }

            await db.SaveChangesAsync(ct);
            return ToSnapshot(row);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<SmtpCircuitBreakerState> EnsureRowExistsInMemoryAsync(
        AppDbContext db,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = await db.SmtpCircuitBreakerStates
            .SingleOrDefaultAsync(x => x.Name == SmtpCircuitBreakerState.EmailSmtpName, ct);
        if (existing is not null)
        {
            return existing;
        }

        var row = new SmtpCircuitBreakerState
        {
            Name = SmtpCircuitBreakerState.EmailSmtpName,
            State = SmtpCircuitBreakerState.StateClosed,
            ConsecutiveFailures = 0,
            ResetEpoch = 0,
            StateGeneration = 0,
            Version = 0,
            UpdatedAt = now.ToUniversalTime(),
        };
        db.SmtpCircuitBreakerStates.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    // Uses public IDbContextOptions.Extensions Info.LogFragment to avoid internal InMemoryOptionsExtension (EF1001).
    private static SemaphoreSlim GetInMemoryGate(AppDbContext db)
    {
        var options = db.GetService<IDbContextOptions>();
        var fragment = options.Extensions
            .Select(e => e.Info.LogFragment)
            .FirstOrDefault(f => f.Contains("StoreName=", StringComparison.Ordinal))
            ?? "default_inmemory";
        return InMemoryDbGates.GetOrAdd(fragment, static _ => new SemaphoreSlim(1, 1));
    }

    private long CaptureConfigGeneration()
    {
        lock (_cacheLock)
        {
            return _configGeneration;
        }
    }

    /// <summary>
    /// Publishes a committed DB snapshot to the process-local cache synchronously with NO CancellationToken.
    /// Rejects stale config generations and refuses to regress (ResetEpoch, StateGeneration, Version).
    /// </summary>
    internal void TryPublishSnapshot(long observedConfigGen, SmtpCircuitBreakerSnapshot snapshot, bool isConfigResetApplied)
    {
        BeforeCachePublish?.Invoke(snapshot);

        Exception? publishError = null;
        lock (_cacheLock)
        {
            if (isConfigResetApplied && observedConfigGen > _appliedConfigGeneration)
            {
                _appliedConfigGeneration = observedConfigGen;
            }

            if (observedConfigGen != _configGeneration || _appliedConfigGeneration != _configGeneration)
            {
                SafeRemoveCacheCore();
                return;
            }

            try
            {
                if (_cache.TryGetValue(CacheKey, out object? raw) &&
                    raw is CachedBreakerEntry existing &&
                    existing.ConfigGeneration == observedConfigGen &&
                    !IsNewer(snapshot, existing.Snapshot))
                {
                    return;
                }

                _cache.Set(
                    CacheKey,
                    new CachedBreakerEntry(observedConfigGen, snapshot),
                    new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = CacheTtl,
                        Size = 1,
                    });
            }
            catch (Exception ex)
            {
                publishError = ex;
                SafeRemoveCacheCore();
            }
        }

        if (publishError is not null)
        {
            _logger.LogWarning(
                "Failed to publish SMTP circuit breaker snapshot to local cache (error={ErrorType}); evicted entry safely.",
                publishError.GetType().Name);
        }
    }

    private void EvictCache()
    {
        lock (_cacheLock)
        {
            SafeRemoveCacheCore();
        }
    }

    private void SafeRemoveCacheCore()
    {
        try
        {
            _cache.Remove(CacheKey);
        }
        catch (Exception)
        {
            // Never let cache eviction failures abort committed DB state handling.
        }
    }

    private static bool IsNewer(SmtpCircuitBreakerSnapshot candidate, SmtpCircuitBreakerSnapshot existing)
    {
        if (candidate.ResetEpoch != existing.ResetEpoch)
        {
            return candidate.ResetEpoch > existing.ResetEpoch;
        }

        if (candidate.StateGeneration != existing.StateGeneration)
        {
            return candidate.StateGeneration > existing.StateGeneration;
        }

        return candidate.Version > existing.Version;
    }

    private static SmtpCircuitBreakerStateKind ParseState(string state) => state switch
    {
        SmtpCircuitBreakerState.StateOpen => SmtpCircuitBreakerStateKind.Open,
        SmtpCircuitBreakerState.StateHalfOpen => SmtpCircuitBreakerStateKind.HalfOpen,
        _ => SmtpCircuitBreakerStateKind.Closed,
    };

    private static SmtpCircuitBreakerSnapshot ToSnapshot(SmtpCircuitBreakerState row) => new(
        ParseState(row.State),
        row.ConsecutiveFailures,
        row.OpenedAt?.ToUniversalTime(),
        row.CooldownUntil?.ToUniversalTime(),
        row.LastFailureCategory,
        row.HalfOpenProbeOwner,
        row.HalfOpenProbeStartedAt?.ToUniversalTime(),
        row.ResetEpoch,
        row.StateGeneration,
        row.Version,
        row.UpdatedAt.ToUniversalTime());

    private static string NormalizeCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return "unknown";
        }

        var trimmed = category.Trim();
        return trimmed.Length <= 64 ? trimmed : trimmed[..64];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _smtpChangeToken?.Dispose();
        _emailChangeToken?.Dispose();
        _resetGate.Dispose();
    }
}

/// <summary>
/// Read-only email delivery availability facade combining static config readiness with cached breaker state (≤15s lag).
/// Never used for SMTP admission (workers always read live DB state).
/// </summary>
public sealed class EmailDeliveryAvailabilityService(
    IEmailNotificationConfig config,
    ISmtpCircuitBreaker breaker) : IEmailDeliveryAvailabilityService
{
    public async Task<EmailDeliveryAvailability> GetAvailabilityAsync(CancellationToken ct)
    {
        var enabled = config.Enabled;
        var status = config.ConfigurationStatus;
        var configured = status == SmtpConfigurationStatus.Configured;

        if (!enabled)
        {
            return new EmailDeliveryAvailability(false, configured, status, false, "feature_disabled", null, SmtpCircuitBreakerStateKind.Closed);
        }

        if (!configured)
        {
            var reason = status == SmtpConfigurationStatus.InvalidConfiguration
                ? "smtp_invalid_configuration"
                : "smtp_not_configured";
            return new EmailDeliveryAvailability(true, false, status, false, reason, null, SmtpCircuitBreakerStateKind.Closed);
        }

        var snap = await breaker.GetCachedStateAsync(ct);
        if (snap.State == SmtpCircuitBreakerStateKind.Closed)
        {
            return new EmailDeliveryAvailability(true, true, status, true, null, null, snap.State);
        }

        var breakerReason = snap.State == SmtpCircuitBreakerStateKind.HalfOpen
            ? "smtp_circuit_half_open"
            : "smtp_circuit_open";
        return new EmailDeliveryAvailability(true, true, status, false, breakerReason, snap.CooldownUntil, snap.State);
    }
}
