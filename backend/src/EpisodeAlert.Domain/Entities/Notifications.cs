using EpisodeAlert.Domain.Common;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;

namespace EpisodeAlert.Domain.Entities;

public class NotificationPreferences : Entity
{
    public const string ReasonPermanentBounce = "permanent_bounce";

    public Guid UserId { get; set; }
    public bool Enabled { get; set; } = true;
    public List<NotificationChannel> PreferredChannels { get; set; } = [NotificationChannel.InApp];
    public bool AiredNotificationsEnabled { get; set; } = true;
    public bool ReleaseChangeNotificationsEnabled { get; set; } = true;

    /// <summary>Non-null when the user explicitly unsubscribed from email notifications. Cleared only by explicit resubscribe.</summary>
    public DateTimeOffset? EmailUnsubscribedAt { get; set; }

    /// <summary>Monotonic timestamp of the user's latest explicit email opt-in, unsubscribe, or resubscribe action.</summary>
    public DateTimeOffset? EmailConsentUpdatedAt { get; set; }

    /// <summary>Consecutive genuine recipient-specific permanent SMTP bounce count since the latest valid reset.</summary>
    public int EmailFailureCount { get; set; }

    /// <summary>Non-null when automated delivery suppression paused email notifications after hitting the bounce threshold.</summary>
    public DateTimeOffset? EmailDeliverySuppressedAt { get; set; }

    /// <summary>Bounded machine-readable reason for automated email delivery suppression (e.g., <c>permanent_bounce</c>).</summary>
    public string? EmailDeliverySuppressionReason { get; set; }

    /// <summary>Monotonic timestamp when the user explicitly cleared automated email delivery suppression.</summary>
    public DateTimeOffset? EmailDeliverySuppressionClearedAt { get; set; }

    /// <summary>
    /// Monotonic <c>messageCreatedAt</c> watermark of the newest recorded recipient-specific permanent bounce.
    /// Prevents older late SMTP 250 OK acceptances from resetting failures recorded by newer bounces.
    /// </summary>
    public DateTimeOffset? EmailLastPermanentFailureAt { get; set; }

    /// <summary>
    /// Monotonic <c>messageCreatedAt</c> watermark of the newest email message accepted (SMTP 250 OK) by the configured SMTP server.
    /// Prevents older delayed permanent bounces from incrementing failures after a newer message was already accepted.
    /// </summary>
    public DateTimeOffset? EmailLastAcceptedMessageCreatedAt { get; set; }

    /// <summary>
    /// Monotonic processing/audit timestamp of the most recent successful SMTP 250 OK acceptance by the configured SMTP server.
    /// Does NOT prove inbox delivery or recipient visibility.
    /// </summary>
    public DateTimeOffset? EmailLastDeliveredAt { get; set; }

    public DateTimeOffset? GetEmailResetWatermark() =>
        MaxNullable(EmailConsentUpdatedAt, EmailDeliverySuppressionClearedAt);

    public DateTimeOffset? GetEmailBounceWatermark() =>
        MaxNullable(GetEmailResetWatermark(), EmailLastAcceptedMessageCreatedAt);

    public DateTimeOffset? GetEmailAcceptanceResetWatermark() =>
        MaxNullable(GetEmailResetWatermark(), EmailLastPermanentFailureAt);

    /// <summary>Strict <c>&gt;</c> eligibility check for a genuine recipient-specific permanent bounce.</summary>
    public bool IsPermanentBounceEligible(DateTimeOffset messageCreatedAt)
    {
        var watermark = GetEmailBounceWatermark();
        return watermark is null || messageCreatedAt > watermark.Value;
    }

    /// <summary>Strict <c>&gt;</c> eligibility check for resetting <see cref="EmailFailureCount"/> on SMTP 250 OK acceptance.</summary>
    public bool IsAcceptanceEligibleToResetFailures(DateTimeOffset messageCreatedAt)
    {
        if (EmailDeliverySuppressedAt is not null)
        {
            return false;
        }

        var watermark = GetEmailAcceptanceResetWatermark();
        return watermark is null || messageCreatedAt > watermark.Value;
    }

    /// <summary>Records an explicit consent timestamp monotonically without affecting delivery-health fields.</summary>
    public void RecordEmailConsentUpdated(DateTimeOffset now) =>
        EmailConsentUpdatedAt = MaxNullable(EmailConsentUpdatedAt, now);

    /// <summary>Records an explicit email unsubscribe without modifying delivery-health suppression state.</summary>
    public void MarkEmailUnsubscribed(DateTimeOffset now)
    {
        EmailUnsubscribedAt = MaxNullable(EmailUnsubscribedAt, now);
        EmailConsentUpdatedAt = MaxNullable(EmailConsentUpdatedAt, now);
    }

    /// <summary>Records an explicit authenticated email resubscribe without clearing delivery-health suppression.</summary>
    public void ResubscribeEmail(DateTimeOffset now)
    {
        EmailUnsubscribedAt = null;
        EmailConsentUpdatedAt = MaxNullable(EmailConsentUpdatedAt, now);
    }

    /// <summary>
    /// Explicitly clears automated delivery suppression and resets failure count.
    /// Never modifies <see cref="EmailUnsubscribedAt"/> or <see cref="EmailConsentUpdatedAt"/>.
    /// Preserves historical monotonic watermarks and advances <see cref="EmailDeliverySuppressionClearedAt"/> above them.
    /// </summary>
    public void ClearEmailDeliverySuppression(DateTimeOffset now)
    {
        var floor = MaxNullable(
            MaxNullable(EmailDeliverySuppressionClearedAt, EmailLastPermanentFailureAt),
            EmailLastAcceptedMessageCreatedAt);
        EmailDeliverySuppressionClearedAt = MaxNullable(now, floor);
        EmailFailureCount = 0;
        EmailDeliverySuppressedAt = null;
        EmailDeliverySuppressionReason = null;
    }

    /// <summary>
    /// Records a genuine recipient-specific permanent bounce if <paramref name="messageCreatedAt"/> is strictly newer than the bounce watermark.
    /// </summary>
    /// <returns><see langword="true"/> when the bounce was applied; <see langword="false"/> when ignored as stale.</returns>
    public bool RecordRecipientPermanentBounce(DateTimeOffset messageCreatedAt, int suppressionThreshold, DateTimeOffset now)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(suppressionThreshold, 1);

        if (!IsPermanentBounceEligible(messageCreatedAt))
        {
            return false;
        }

        EmailFailureCount++;
        EmailLastPermanentFailureAt = MaxNullable(EmailLastPermanentFailureAt, messageCreatedAt);
        if (EmailFailureCount >= suppressionThreshold && EmailDeliverySuppressedAt is null)
        {
            EmailDeliverySuppressedAt = now;
            EmailDeliverySuppressionReason = ReasonPermanentBounce;
        }

        return true;
    }

    /// <summary>
    /// Records a successful SMTP 250 OK acceptance (not proof of inbox delivery).
    /// Always advances <see cref="EmailLastDeliveredAt"/> and <see cref="EmailLastAcceptedMessageCreatedAt"/> monotonically,
    /// and resets <see cref="EmailFailureCount"/> only when eligible. Never clears suppression or unsubscribe state.
    /// </summary>
    /// <returns><see langword="true"/> when <see cref="EmailFailureCount"/> was eligible to be reset; otherwise <see langword="false"/>.</returns>
    public bool RecordEmailAccepted(DateTimeOffset messageCreatedAt, DateTimeOffset now)
    {
        EmailLastDeliveredAt = MaxNullable(EmailLastDeliveredAt, now);
        var resetEligible = IsAcceptanceEligibleToResetFailures(messageCreatedAt);
        EmailLastAcceptedMessageCreatedAt = MaxNullable(EmailLastAcceptedMessageCreatedAt, messageCreatedAt);
        if (resetEligible)
        {
            EmailFailureCount = 0;
        }

        return resetEligible;
    }

    private static DateTimeOffset? MaxNullable(DateTimeOffset? a, DateTimeOffset? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a.Value >= b.Value ? a : b;
    }
}

public class ReminderRule : Entity
{
    public const int MinOffsetMinutes = 1;
    public const int MaxOffsetMinutes = 43_200; // 30 days
    public const int MaxRulesPerUser = 20;

    public Guid UserId { get; set; }
    public int OffsetMinutes { get; set; }
    public bool IsEnabled { get; set; } = true;
    public NotificationChannel NotificationChannel { get; set; } = NotificationChannel.InApp;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class NotificationDevice : Entity
{
    public const int MaxDevicesPerUser = 20;

    public Guid UserId { get; set; }
    public DeviceType DeviceType { get; set; } = DeviceType.WebPush;
    public string PushEndpoint { get; set; } = string.Empty;
    public string? PublicKey { get; set; }
    public string? AuthKey { get; set; }
    public string? UserAgent { get; set; }
    public bool IsActive { get; set; } = true;
    public int FailureCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

/// <summary>Persistent reminder / notification intent. PostgreSQL is the source of truth (not Hangfire).</summary>
public class ScheduledNotification : Entity
{
    public const int MaxProcessingAttempts = 5;

    public Guid UserId { get; set; }
    public Guid EpisodeReleaseId { get; set; }
    public Guid? ReminderRuleId { get; set; }
    public NotificationType NotificationType { get; set; }
    public NotificationChannel Channel { get; set; }
    public DateTimeOffset DueAtUtc { get; set; }
    public DateTimeOffset ReleaseScheduledAtUtc { get; set; }
    public int? OffsetMinutes { get; set; }
    public ScheduledNotificationStatus Status { get; set; } = ScheduledNotificationStatus.Pending;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? CancelReason { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    public EpisodeRelease? EpisodeRelease { get; set; }

    public void Cancel(string reason, DateTimeOffset now)
    {
        if (Status is not (ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)) return;
        Status = ScheduledNotificationStatus.Cancelled;
        CancelReason = reason;
        UpdatedAt = now;
        ProcessedAt = now;
    }

    public void Skip(string reason, DateTimeOffset now)
    {
        if (Status is not (ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)) return;
        Status = ScheduledNotificationStatus.Skipped;
        CancelReason = reason;
        UpdatedAt = now;
        ProcessedAt = now;
    }

    public void Defer(DateTimeOffset newDueAtUtc, DateTimeOffset now)
    {
        Status = ScheduledNotificationStatus.Pending;
        DueAtUtc = newDueAtUtc;
        UpdatedAt = now;
    }

    public void MarkClaimed(DateTimeOffset now)
    {
        Status = ScheduledNotificationStatus.Enqueued;
        AttemptCount++;
        UpdatedAt = now;
    }

    public void MarkEnqueued(DateTimeOffset now)
    {
        Status = ScheduledNotificationStatus.Enqueued;
        UpdatedAt = now;
    }

    public void MarkFailed(string reason, string? error, DateTimeOffset now)
    {
        if (Status is not (ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)) return;
        Status = ScheduledNotificationStatus.Failed;
        CancelReason = NotificationOutboxMessage.SafeTruncate(reason, 64);
        LastError = string.IsNullOrWhiteSpace(error) ? null : NotificationOutboxMessage.SafeTruncate(error, 2000);
        UpdatedAt = now;
        ProcessedAt = now;
    }

    public bool Reactivate(DateTimeOffset dueAtUtc, NotificationChannel channel, int? offsetMinutes, DateTimeOffset now)
    {
        if (!ShowNotificationPolicy.CanReactivate(Status, CancelReason))
        {
            return false;
        }

        Status = ScheduledNotificationStatus.Pending;
        CancelReason = null;
        AttemptCount = 0;
        LastError = null;
        ProcessedAt = null;
        DueAtUtc = dueAtUtc;
        Channel = channel;
        OffsetMinutes = offsetMinutes;
        UpdatedAt = now;
        return true;
    }

    public static ScheduledNotification CreateWithId(Guid id, ScheduledNotification template) => new()
    {
        Id = id,
        UserId = template.UserId,
        EpisodeReleaseId = template.EpisodeReleaseId,
        ReminderRuleId = template.ReminderRuleId,
        NotificationType = template.NotificationType,
        Channel = template.Channel,
        DueAtUtc = template.DueAtUtc,
        ReleaseScheduledAtUtc = template.ReleaseScheduledAtUtc,
        OffsetMinutes = template.OffsetMinutes,
        Status = template.Status,
        IdempotencyKey = template.IdempotencyKey,
        CancelReason = template.CancelReason,
        AttemptCount = template.AttemptCount,
        LastError = template.LastError,
        CreatedAt = template.CreatedAt,
        UpdatedAt = template.UpdatedAt,
        ProcessedAt = template.ProcessedAt,
    };
}

/// <summary>Durable release-event fan-out work item persisted atomically with release state transitions.</summary>
public class ReleaseEvent : Entity
{
    public const int MaxAttempts = 6;

    public Guid EpisodeReleaseId { get; set; }
    public NotificationType EventType { get; set; }
    public DateTimeOffset ReleaseScheduledAtUtc { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public ReleaseEventStatus Status { get; set; } = ReleaseEventStatus.Pending;
    public int AttemptCount { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    public EpisodeRelease? EpisodeRelease { get; set; }

    public void MarkProcessed(DateTimeOffset now)
    {
        Status = ReleaseEventStatus.Processed;
        LastError = null;
        ProcessedAt = now;
        UpdatedAt = now;
    }

    /// <summary>Exponential backoff: 30s, 60s, 120s, ... Returns false when retries are exhausted.</summary>
    public bool ScheduleRetry(string error, DateTimeOffset now)
    {
        AttemptCount++;
        LastError = string.IsNullOrWhiteSpace(error) ? "Fan-out error." : NotificationOutboxMessage.SafeTruncate(error, 2000);
        UpdatedAt = now;
        if (AttemptCount > MaxAttempts)
        {
            Status = ReleaseEventStatus.Failed;
            ProcessedAt = now;
            return false;
        }

        Status = ReleaseEventStatus.Pending;
        NextAttemptAt = now.AddSeconds(30 * Math.Pow(2, AttemptCount - 1));
        return true;
    }
}

public class NotificationOutboxMessage : Entity
{
    public const int MaxRetries = 6;

    public Guid UserId { get; set; }
    public Guid? ScheduledNotificationId { get; set; }
    public Guid? EpisodeReleaseId { get; set; }
    public Guid? ShowId { get; set; }
    public NotificationType NotificationType { get; set; }
    public NotificationChannel Channel { get; set; }
    public string Payload { get; set; } = "{}";
    public string IdempotencyKey { get; set; } = string.Empty;
    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;
    public int RetryCount { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    /// <summary>Exponential backoff: 30s, 60s, 120s, ... Returns false when retries are exhausted.</summary>
    public bool ScheduleRetry(string error, DateTimeOffset now)
    {
        RetryCount++;
        LastError = SafeTruncate(error, 2000);
        if (RetryCount > MaxRetries)
        {
            Status = OutboxStatus.Failed;
            ProcessedAt = now;
            return false;
        }
        Status = OutboxStatus.Pending;
        NextAttemptAt = now.AddSeconds(30 * Math.Pow(2, RetryCount - 1));
        return true;
    }

    /// <summary>
    /// Removes PostgreSQL-incompatible null characters (<c>\u0000</c>) and unpaired UTF-16 surrogates
    /// before truncating safely on surrogate-pair boundaries.
    /// </summary>
    public static string SanitizeForPersistence(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        var needsSanitize = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\0')
            {
                needsSanitize = true;
                break;
            }
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    needsSanitize = true;
                    break;
                }
                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize)
        {
            return value;
        }

        var sb = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\0')
            {
                continue;
            }
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(ch);
                    sb.Append(value[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(ch))
            {
                continue;
            }
            sb.Append(ch);
        }

        return sb.ToString();
    }

    public static string SafeTruncate(string value, int maxLength)
    {
        var sanitized = SanitizeForPersistence(value);
        if (sanitized.Length <= maxLength) return sanitized;
        var len = maxLength;
        if (len > 0 && char.IsHighSurrogate(sanitized[len - 1])) len--;
        return sanitized[..len];
    }
}

public class NotificationHistoryEntry : Entity
{
    public Guid UserId { get; set; }
    public Guid OutboxId { get; set; }
    public Guid? EpisodeReleaseId { get; set; }
    public Guid? ShowId { get; set; }
    public NotificationType NotificationType { get; set; }
    public NotificationChannel Channel { get; set; }
    public Guid? DeviceId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string? Url { get; set; }
    public DateTimeOffset SentAt { get; set; }
    public DeliveryStatus DeliveryStatus { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}
