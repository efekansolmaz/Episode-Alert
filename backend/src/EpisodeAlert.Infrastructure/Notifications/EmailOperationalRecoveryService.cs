using System.Globalization;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.Infrastructure.Notifications;

public sealed record EmailBreakerDiagnosticsSnapshot(
    SmtpCircuitBreakerStateKind State,
    int ConsecutiveFailures,
    DateTimeOffset? OpenedAt,
    DateTimeOffset? CooldownUntil,
    string? LastFailureCategory,
    long ResetEpoch,
    long StateGeneration,
    long Version);

public sealed record EmailOutboxDiagnosticsCounts(
    int Pending,
    int Processing,
    int Processed,
    int Failed,
    int ExpiredProcessingLeases,
    int StalePendingCount);

/// <summary>
/// Aggregate-only operational diagnostics snapshot. Contains zero PII, email addresses, credentials, hostnames, or tokens.
/// </summary>
public sealed record EmailDiagnosticsSnapshot(
    DateTimeOffset GeneratedAtUtc,
    bool Enabled,
    bool IsConfigured,
    SmtpConfigurationStatus ConfigurationStatus,
    string? AvailabilityReason,
    bool RequireVerifiedEmail,
    EmailBreakerDiagnosticsSnapshot Breaker,
    EmailOutboxDiagnosticsCounts Outbox,
    int SuppressedUsersCount,
    int UnsubscribedUsersCount,
    string Service = EmailConfigDiagnosticValues.Services.Api,
    string Status = "NotConfigured",
    string ConfigSource = EmailConfigDiagnosticValues.ConfigSources.None,
    string EffectiveSecurityMode = EmailConfigDiagnosticValues.EffectiveSecurityModes.None,
    string CredentialMode = EmailConfigDiagnosticValues.CredentialModes.None,
    string ConfigFingerprint = "",
    string? InvalidSettingKey = null);

public sealed record EmailRequeueResult(
    int Inspected,
    int Eligible,
    int Requeued,
    int SkippedAlreadyRequeued,
    int SkippedPermanentOrPoison,
    int SkippedDelivered,
    bool DryRun);

public enum EmailCliCommandKind
{
    None,
    EmailDiagnostics,
    EmailBreakerReset,
    EmailRequeueFailed,
}

public sealed record EmailCliParseResult(
    bool IsValid,
    EmailCliCommandKind Command,
    string BreakerResetReason,
    int RequeueSinceHours,
    int RequeueMaxRows,
    bool RequeueDryRun,
    string? ErrorMessage,
    string? Usage)
{
    public static EmailCliParseResult NotCliCommand() =>
        new(true, EmailCliCommandKind.None, "operator_reset", 24, 100, false, null, null);

    public static EmailCliParseResult Diagnostics() =>
        new(true, EmailCliCommandKind.EmailDiagnostics, "operator_reset", 24, 100, false, null, null);

    public static EmailCliParseResult BreakerReset(string reason) =>
        new(true, EmailCliCommandKind.EmailBreakerReset, reason, 24, 100, false, null, null);

    public static EmailCliParseResult RequeueFailed(int sinceHours, int maxRows, bool dryRun) =>
        new(true, EmailCliCommandKind.EmailRequeueFailed, "operator_reset", sinceHours, maxRows, dryRun, null, null);

    public static EmailCliParseResult Error(EmailCliCommandKind command, string errorMessage, string usage) =>
        new(false, command, "operator_reset", 24, 100, false, errorMessage, usage);
}

/// <summary>
/// Strict argument parser for operator email CLI commands.
/// Rejects unknown flags, missing/malformed values, out-of-range integers, duplicates, and unexpected positionals.
/// Never falls back to live requeue when an argument is invalid.
/// </summary>
public static class EmailOperationalCliParser
{
    public const int MinSinceHours = 1;
    public const int MaxSinceHours = 168;
    public const int MinMaxRows = 1;
    public const int MaxMaxRows = 500;

    private const string DiagnosticsUsage = "Usage: email-diagnostics";
    private const string BreakerResetUsage = "Usage: email-breaker-reset [--reason <non-empty-text>]";
    private const string RequeueUsage = "Usage: email-requeue-failed [--dry-run] [--since-hours <1..168>] [--max-rows <1..500>]";

    public static EmailCliParseResult TryParse(string[] args)
    {
        if (args.Length == 0)
        {
            return EmailCliParseResult.NotCliCommand();
        }

        return args[0] switch
        {
            "email-diagnostics" => ParseDiagnostics(args),
            "email-breaker-reset" => ParseBreakerReset(args),
            "email-requeue-failed" => ParseRequeueFailed(args),
            _ => EmailCliParseResult.NotCliCommand(),
        };
    }

    private static EmailCliParseResult ParseDiagnostics(string[] args)
    {
        if (args.Length > 1)
        {
            return EmailCliParseResult.Error(
                EmailCliCommandKind.EmailDiagnostics,
                $"Unexpected argument '{args[1]}' for email-diagnostics.",
                DiagnosticsUsage);
        }

        return EmailCliParseResult.Diagnostics();
    }

    private static EmailCliParseResult ParseBreakerReset(string[] args)
    {
        var reason = "operator_reset";
        var reasonSeen = false;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--reason", StringComparison.Ordinal))
            {
                if (reasonSeen)
                {
                    return EmailCliParseResult.Error(
                        EmailCliCommandKind.EmailBreakerReset,
                        "Duplicate flag '--reason'.",
                        BreakerResetUsage);
                }

                if (i + 1 >= args.Length)
                {
                    return EmailCliParseResult.Error(
                        EmailCliCommandKind.EmailBreakerReset,
                        "Missing value for '--reason'.",
                        BreakerResetUsage);
                }

                var value = args[++i];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                {
                    return EmailCliParseResult.Error(
                        EmailCliCommandKind.EmailBreakerReset,
                        "Flag '--reason' requires a non-empty value.",
                        BreakerResetUsage);
                }

                reason = value.Trim();
                reasonSeen = true;
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                return EmailCliParseResult.Error(
                    EmailCliCommandKind.EmailBreakerReset,
                    $"Unknown flag '{arg}'.",
                    BreakerResetUsage);
            }
            else
            {
                return EmailCliParseResult.Error(
                    EmailCliCommandKind.EmailBreakerReset,
                    $"Unexpected positional argument '{arg}'.",
                    BreakerResetUsage);
            }
        }

        return EmailCliParseResult.BreakerReset(reason);
    }

    private static EmailCliParseResult ParseRequeueFailed(string[] args)
    {
        var sinceHours = 24;
        var maxRows = 100;
        var dryRun = false;
        var sinceHoursSeen = false;
        var maxRowsSeen = false;
        var dryRunSeen = false;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--dry-run", StringComparison.Ordinal))
            {
                if (dryRunSeen)
                {
                    return EmailCliParseResult.Error(
                        EmailCliCommandKind.EmailRequeueFailed,
                        "Duplicate flag '--dry-run'.",
                        RequeueUsage);
                }

                dryRun = true;
                dryRunSeen = true;
            }
            else if (string.Equals(arg, "--since-hours", StringComparison.Ordinal))
            {
                if (sinceHoursSeen)
                {
                    return EmailCliParseResult.Error(
                        EmailCliCommandKind.EmailRequeueFailed,
                        "Duplicate flag '--since-hours'.",
                        RequeueUsage);
                }

                if (!TryParseBoundedInt(args, ref i, "--since-hours", MinSinceHours, MaxSinceHours, out sinceHours, out var error))
                {
                    return EmailCliParseResult.Error(EmailCliCommandKind.EmailRequeueFailed, error, RequeueUsage);
                }

                sinceHoursSeen = true;
            }
            else if (string.Equals(arg, "--max-rows", StringComparison.Ordinal))
            {
                if (maxRowsSeen)
                {
                    return EmailCliParseResult.Error(
                        EmailCliCommandKind.EmailRequeueFailed,
                        "Duplicate flag '--max-rows'.",
                        RequeueUsage);
                }

                if (!TryParseBoundedInt(args, ref i, "--max-rows", MinMaxRows, MaxMaxRows, out maxRows, out var error))
                {
                    return EmailCliParseResult.Error(EmailCliCommandKind.EmailRequeueFailed, error, RequeueUsage);
                }

                maxRowsSeen = true;
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                return EmailCliParseResult.Error(
                    EmailCliCommandKind.EmailRequeueFailed,
                    $"Unknown flag '{arg}'.",
                    RequeueUsage);
            }
            else
            {
                return EmailCliParseResult.Error(
                    EmailCliCommandKind.EmailRequeueFailed,
                    $"Unexpected positional argument '{arg}'.",
                    RequeueUsage);
            }
        }

        return EmailCliParseResult.RequeueFailed(sinceHours, maxRows, dryRun);
    }

    private static bool TryParseBoundedInt(
        string[] args,
        ref int index,
        string flag,
        int min,
        int max,
        out int value,
        out string error)
    {
        value = 0;
        if (index + 1 >= args.Length)
        {
            error = $"Missing value for '{flag}'.";
            return false;
        }

        var raw = args[++index];
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            error = $"Invalid integer value '{raw}' for '{flag}'.";
            return false;
        }

        if (value < min || value > max)
        {
            error = $"Value {value} for '{flag}' must be between {min} and {max}.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

/// <summary>
/// Safe operator-facing diagnostics, circuit-breaker reset, and non-destructive email outbox requeue service.
/// Never deletes or mutates original terminal <see cref="NotificationHistoryEntry"/> or <see cref="NotificationOutboxMessage"/> rows.
/// </summary>
public sealed class EmailOperationalRecoveryService(
    IServiceScopeFactory scopeFactory,
    IEmailNotificationConfig emailConfig,
    ISmtpCircuitBreaker circuitBreaker,
    TimeProvider clock,
    IEmailConfigDiagnosticsProvider? diagnosticsProvider = null)
{
    private const string OutboxIdempotencyUniqueIndex = "ix_notification_outbox_idempotency_key";
    private const string LeaseExpiryErrorText = "Exceeded maximum delivery attempts after worker lease expiry.";

    private static readonly string[] RetryableErrorPrefixes =
    [
        "smtp_transient_",
        "smtp_protocol_error",
        "smtp_network_error",
        "smtp_timeout",
        "smtp_unexpected_error",
        "smtp_unknown_error",
        "smtp_auth_failed",
        "smtp_tls_failed",
        "smtp_tls_required",
        "smtp_530_auth_required",
        "smtp_530_tls_required",
        "smtp_534_auth_failed",
        "smtp_535_auth_failed",
        "smtp_538_auth_failed",
        "smtp_policy_",
        "smtp_not_configured",
        "smtp_circuit_",
        "smtp_operational_failure",
    ];

    private static readonly string[] NonRetryableErrorMarkers =
    [
        "pre_send_error:",
        "smtp_recipient_permanent",
        "invalid_recipient_address",
        "permanent_bounce",
        "smtp_ambiguous_",
        "smtp_message_or_ambiguous_",
    ];

    public async Task<EmailDiagnosticsSnapshot> GetDiagnosticsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var staleCutoff = now.Subtract(emailConfig.MaxUnavailableDeferralWindow);
        var breaker = await circuitBreaker.GetLiveStateAsync(ct);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var emailOutbox = db.NotificationOutbox.AsNoTracking().Where(o => o.Channel == NotificationChannel.Email);
        var pending = await emailOutbox.CountAsync(o => o.Status == OutboxStatus.Pending, ct);
        var processing = await emailOutbox.CountAsync(o => o.Status == OutboxStatus.Processing, ct);
        var processed = await emailOutbox.CountAsync(o => o.Status == OutboxStatus.Processed, ct);
        var failed = await emailOutbox.CountAsync(o => o.Status == OutboxStatus.Failed, ct);
        var expiredLeases = await emailOutbox.CountAsync(o => o.Status == OutboxStatus.Processing && o.NextAttemptAt <= now, ct);
        var stalePending = await emailOutbox.CountAsync(o => o.Status == OutboxStatus.Pending && o.CreatedAt <= staleCutoff, ct);

        var suppressedUsers = await db.NotificationPreferences.AsNoTracking().CountAsync(p => p.EmailDeliverySuppressedAt != null, ct);
        var unsubscribedUsers = await db.NotificationPreferences.AsNoTracking().CountAsync(p => p.EmailUnsubscribedAt != null, ct);

        var diag = diagnosticsProvider?.GetDiagnostics(EmailConfigDiagnosticValues.Services.Api);

        return new EmailDiagnosticsSnapshot(
            now,
            emailConfig.Enabled,
            emailConfig.IsConfigured,
            emailConfig.ConfigurationStatus,
            emailConfig.AvailabilityReason,
            emailConfig.RequireVerifiedEmail,
            new EmailBreakerDiagnosticsSnapshot(
                breaker.State,
                breaker.ConsecutiveFailures,
                breaker.OpenedAt,
                breaker.CooldownUntil,
                breaker.LastFailureCategory,
                breaker.ResetEpoch,
                breaker.StateGeneration,
                breaker.Version),
            new EmailOutboxDiagnosticsCounts(
                pending,
                processing,
                processed,
                failed,
                expiredLeases,
                stalePending),
            suppressedUsers,
            unsubscribedUsers,
            diag?.Service ?? EmailConfigDiagnosticValues.Services.Api,
            diag?.Status ?? emailConfig.ConfigurationStatus.ToString(),
            diag?.ConfigSource ?? EmailConfigDiagnosticValues.ConfigSources.None,
            diag?.EffectiveSecurityMode ?? EmailConfigDiagnosticValues.EffectiveSecurityModes.None,
            diag?.CredentialMode ?? EmailConfigDiagnosticValues.CredentialModes.None,
            diag?.ConfigFingerprint ?? string.Empty,
            diag?.InvalidSettingKey);
    }

    public async Task<EmailBreakerDiagnosticsSnapshot> ResetBreakerAsync(string reason, CancellationToken ct)
    {
        var normalized = string.IsNullOrWhiteSpace(reason) ? "operator_reset" : reason.Trim();
        if (normalized.Length > 64)
        {
            normalized = normalized[..64];
        }

        var updated = await circuitBreaker.ResetAsync(normalized, ct);
        return new EmailBreakerDiagnosticsSnapshot(
            updated.State,
            updated.ConsecutiveFailures,
            updated.OpenedAt,
            updated.CooldownUntil,
            updated.LastFailureCategory,
            updated.ResetEpoch,
            updated.StateGeneration,
            updated.Version);
    }

    public async Task<EmailRequeueResult> RequeueFailedOutboxAsync(
        TimeSpan sinceWindow,
        int maxRows,
        bool dryRun,
        CancellationToken ct)
    {
        var clampedHours = Math.Clamp(sinceWindow.TotalHours, 1, 168);
        var clampedWindow = TimeSpan.FromHours(clampedHours);
        var clampedMax = Math.Clamp(maxRows, 1, 500);
        var now = clock.GetUtcNow();
        var cutoff = now.Subtract(clampedWindow);

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var candidates = await db.NotificationOutbox.AsNoTracking()
            .Where(o => o.Channel == NotificationChannel.Email &&
                        o.Status == OutboxStatus.Failed &&
                        o.CreatedAt >= cutoff)
            .OrderBy(o => o.CreatedAt)
            .ThenBy(o => o.Id)
            .Take(clampedMax)
            .ToListAsync(ct);

        if (candidates.Count == 0)
        {
            return new EmailRequeueResult(0, 0, 0, 0, 0, 0, dryRun);
        }

        var candidateIds = candidates.Select(c => c.Id).ToList();
        var histories = await db.NotificationHistory.AsNoTracking()
            .Where(h => candidateIds.Contains(h.OutboxId) && h.Channel == NotificationChannel.Email && h.DeviceId == null)
            .Select(h => new { h.OutboxId, h.DeliveryStatus, h.Error })
            .ToListAsync(ct);
        var historyByOutbox = histories
            .GroupBy(h => h.OutboxId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var requeueKeys = candidates.Select(c => BuildRequeueKey(c.Id)).ToList();
        var existingRequeueKeys = (await db.NotificationOutbox.AsNoTracking()
                .Where(o => requeueKeys.Contains(o.IdempotencyKey))
                .Select(o => o.IdempotencyKey)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var eligible = 0;
        var requeued = 0;
        var skippedAlreadyRequeued = 0;
        var skippedPermanentOrPoison = 0;
        var skippedDelivered = 0;

        foreach (var old in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var histEntries = historyByOutbox.GetValueOrDefault(old.Id);
            if (histEntries is not null && histEntries.Any(h => h.DeliveryStatus == DeliveryStatus.Delivered))
            {
                skippedDelivered++;
                continue;
            }

            var failedHistories = histEntries?.Where(h => h.DeliveryStatus == DeliveryStatus.Failed).ToList();
            var hasNonRetryableHistory = failedHistories is not null &&
                                         failedHistories.Any(h => IsNonRetryablePermanentOrPoisonError(h.Error));
            var histError = failedHistories?.FirstOrDefault()?.Error;
            if (hasNonRetryableHistory || !IsEligibleForRequeue(old.LastError, histError))
            {
                skippedPermanentOrPoison++;
                continue;
            }

            var requeueKey = BuildRequeueKey(old.Id);
            if (existingRequeueKeys.Contains(requeueKey))
            {
                skippedAlreadyRequeued++;
                continue;
            }

            eligible++;
            if (dryRun)
            {
                continue;
            }

            var inserted = await TryInsertRequeuedOutboxAsync(old, requeueKey, now, ct);
            if (inserted)
            {
                requeued++;
                existingRequeueKeys.Add(requeueKey);
            }
            else
            {
                skippedAlreadyRequeued++;
            }
        }

        return new EmailRequeueResult(
            candidates.Count,
            eligible,
            requeued,
            skippedAlreadyRequeued,
            skippedPermanentOrPoison,
            skippedDelivered,
            dryRun);
    }

    private async Task<bool> TryInsertRequeuedOutboxAsync(
        NotificationOutboxMessage original,
        string requeueKey,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var isRelational = db.Database.IsRelational();

        if (!isRelational)
        {
            if (await db.NotificationOutbox.AnyAsync(o => o.IdempotencyKey == requeueKey, ct))
            {
                return false;
            }

            db.NotificationOutbox.Add(CreateRequeuedMessage(original, requeueKey, now));
            await db.SaveChangesAsync(ct);
            return true;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Tier 1: users FOR SHARE -> Tier 3a: lock original outbox row and insert new requeued row.
        if (!await db.AcquireUserRowLockAsync(original.UserId, exclusive: false, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            return false;
        }

        await db.LockOutboxIdsByIdsAsync([original.Id], ct);
        var currentStatus = await db.NotificationOutbox.AsNoTracking()
            .Where(o => o.Id == original.Id)
            .Select(o => (OutboxStatus?)o.Status)
            .FirstOrDefaultAsync(ct);
        if (currentStatus != OutboxStatus.Failed)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return false;
        }

        var message = CreateRequeuedMessage(original, requeueKey, now);
        db.NotificationOutbox.Add(message);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, OutboxIdempotencyUniqueIndex))
        {
            await tx.RollbackAsync(CancellationToken.None);
            return false;
        }
    }

    private static NotificationOutboxMessage CreateRequeuedMessage(
        NotificationOutboxMessage original,
        string requeueKey,
        DateTimeOffset now) =>
        new()
        {
            UserId = original.UserId,
            ScheduledNotificationId = null, // Original terminal ScheduledNotification/history stay immutable.
            EpisodeReleaseId = original.EpisodeReleaseId,
            ShowId = original.ShowId,
            NotificationType = original.NotificationType,
            Channel = NotificationChannel.Email,
            Payload = original.Payload,
            IdempotencyKey = requeueKey,
            Status = OutboxStatus.Pending,
            RetryCount = 0,
            NextAttemptAt = now,
            CreatedAt = now,
        };

    public static string BuildRequeueKey(Guid originalOutboxId) => $"requeue:{originalOutboxId:N}";

    internal static bool IsEligibleForRequeue(string? outboxLastError, string? historyError)
    {
        if (IsNonRetryablePermanentOrPoisonError(outboxLastError) ||
            IsNonRetryablePermanentOrPoisonError(historyError))
        {
            return false;
        }

        var effectiveError = !string.IsNullOrWhiteSpace(historyError) ? historyError : outboxLastError;
        return IsRetryableOperationalError(effectiveError);
    }

    internal static bool IsRetryableOperationalError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        var trimmed = error.Trim();
        if (IsNonRetryablePermanentOrPoisonError(trimmed))
        {
            return false;
        }

        if (EmailPreSendFailureClassifier.IsTransientRequeueableCode(trimmed))
        {
            return true;
        }

        if (string.Equals(trimmed, LeaseExpiryErrorText, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var prefix in RetryableErrorPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsNonRetryablePermanentOrPoisonError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        foreach (var marker in NonRetryableErrorMarkers)
        {
            if (error.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
