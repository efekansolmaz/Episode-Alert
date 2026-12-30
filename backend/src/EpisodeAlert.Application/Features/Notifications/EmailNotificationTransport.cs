using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Features.Notifications;

public enum SmtpFailureKind
{
    None = 0,
    RecipientPermanentFailure = 1,
    MessageOrAmbiguous5xx = 2,
    OperationalAuthFailure = 3,
    OperationalTlsFailure = 4,
    OperationalSenderOrRelayPolicyFailure = 5,
    TransientSmtpFailure = 6,
    TransientNetworkFailure = 7,
    TransientTimeout = 8,
    CallerCancelled = 9,
    ConfigurationUnavailable = 10,
}

public sealed record EmailMessageRequest(
    string ToAddress,
    string? ToDisplayName,
    string Subject,
    string TextBody,
    string HtmlBody,
    string MessageId,
    IReadOnlyDictionary<string, string>? Headers = null);

public sealed record SmtpSendResult(
    bool Accepted,
    SmtpFailureKind FailureKind,
    string? SafeErrorCode,
    string? SafeSummary)
{
    public static readonly SmtpSendResult Ok = new(true, SmtpFailureKind.None, null, null);

    public bool IsOperationalFailure => FailureKind is
        SmtpFailureKind.OperationalAuthFailure or
        SmtpFailureKind.OperationalTlsFailure or
        SmtpFailureKind.OperationalSenderOrRelayPolicyFailure;

    public bool IsTransientFailure => FailureKind is
        SmtpFailureKind.TransientSmtpFailure or
        SmtpFailureKind.TransientNetworkFailure or
        SmtpFailureKind.TransientTimeout;

    public bool ProvesInfraHealth => Accepted || FailureKind is
        SmtpFailureKind.RecipientPermanentFailure or
        SmtpFailureKind.MessageOrAmbiguous5xx;
}

/// <summary>Transport abstraction for notification and verification emails (never logs PII or SMTP transcripts).</summary>
public interface INotificationEmailTransport
{
    Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct);
}

public enum SmtpCircuitBreakerStateKind
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2,
}

public sealed record SmtpCircuitBreakerSnapshot(
    SmtpCircuitBreakerStateKind State,
    int ConsecutiveFailures,
    DateTimeOffset? OpenedAt,
    DateTimeOffset? CooldownUntil,
    string? LastFailureCategory,
    string? HalfOpenProbeOwner,
    DateTimeOffset? HalfOpenProbeStartedAt,
    long ResetEpoch,
    long StateGeneration,
    long Version,
    DateTimeOffset UpdatedAt)
{
    public SmtpClosedAdmission CreateClosedAdmission()
    {
        if (State != SmtpCircuitBreakerStateKind.Closed)
        {
            throw new InvalidOperationException($"Cannot create a closed admission token while breaker state is {State}.");
        }

        return new SmtpClosedAdmission(ResetEpoch, StateGeneration, Version, ConsecutiveFailures, this);
    }

    public bool IsCooldownExpired(DateTimeOffset now) =>
        CooldownUntil is null || CooldownUntil.Value <= now;

    public bool IsHalfOpenProbeExpired(DateTimeOffset now, TimeSpan probeLeaseDuration) =>
        HalfOpenProbeStartedAt is null || HalfOpenProbeStartedAt.Value <= now.Subtract(probeLeaseDuration);
}

/// <summary>Fencing token captured immediately before a Closed-mode SMTP send.</summary>
public sealed record SmtpClosedAdmission(
    long ResetEpoch,
    long StateGeneration,
    long VersionAtAdmission,
    int ConsecutiveFailuresAtAdmission,
    SmtpCircuitBreakerSnapshot Snapshot);

/// <summary>Exclusive fencing lease captured before a HalfOpen probe SMTP send.</summary>
public sealed record SmtpProbeLease(
    string Owner,
    long ResetEpoch,
    long StateGeneration,
    long Version,
    DateTimeOffset StartedAt);

public sealed record SmtpBreakerMutationResult(
    bool Applied,
    bool TransitionedToOpen,
    bool TransitionedToClosed,
    SmtpCircuitBreakerSnapshot? Snapshot);

/// <summary>
/// Shared cross-process SMTP circuit breaker with three-counter fencing
/// (<c>reset_epoch</c>, <c>state_generation</c>, <c>version</c>).
/// Exposes zero un-fenced mutation methods.
/// </summary>
public interface ISmtpCircuitBreaker
{
    /// <summary>Reads authoritative live state directly from PostgreSQL (never process-local cache).</summary>
    Task<SmtpCircuitBreakerSnapshot> GetLiveStateAsync(CancellationToken ct);

    /// <summary>Reads process-local cached state (up to 15s TTL) for read-only availability reporting.</summary>
    Task<SmtpCircuitBreakerSnapshot> GetCachedStateAsync(CancellationToken ct);

    /// <summary>Attempts to transition Open(expired cooldown) or HalfOpen(expired lease) into a fenced HalfOpen probe lease.</summary>
    Task<SmtpProbeLease?> TryAcquireHalfOpenProbeAsync(
        string owner,
        long expectedResetEpoch,
        long expectedStateGeneration,
        CancellationToken ct);

    Task<SmtpBreakerMutationResult> RecordClosedSuccessAsync(SmtpClosedAdmission admission, CancellationToken ct);

    Task<SmtpBreakerMutationResult> RecordClosedTransientFailureAsync(
        SmtpClosedAdmission admission,
        string failureCategory,
        CancellationToken ct);

    Task<SmtpBreakerMutationResult> RecordClosedOperationalFailureAsync(
        SmtpClosedAdmission admission,
        string failureCategory,
        CancellationToken ct);

    Task<SmtpBreakerMutationResult> RecordProbeSuccessAsync(SmtpProbeLease lease, CancellationToken ct);

    Task<SmtpBreakerMutationResult> RecordProbeFailureAsync(
        SmtpProbeLease lease,
        string failureCategory,
        bool isOperational,
        CancellationToken ct);

    /// <summary>Releases a HalfOpen probe cleanly back to Open(cooldown expired) without incrementing failure count.</summary>
    Task<SmtpBreakerMutationResult> ReleaseHalfOpenProbeAsync(SmtpProbeLease lease, CancellationToken ct);

    /// <summary>Authoritative administrative/configuration reset incrementing reset_epoch, state_generation, and version.</summary>
    Task<SmtpCircuitBreakerSnapshot> ResetAsync(string reason, CancellationToken ct);
}

public sealed record EmailDeliveryAvailability(
    bool Enabled,
    bool IsConfigured,
    SmtpConfigurationStatus ConfigurationStatus,
    bool CanDeliver,
    string? Reason,
    DateTimeOffset? CooldownUntil,
    SmtpCircuitBreakerStateKind BreakerState);

public interface IEmailDeliveryAvailabilityService
{
    Task<EmailDeliveryAvailability> GetAvailabilityAsync(CancellationToken ct);
}

/// <summary>Clamped runtime timing and threshold options for the email notification pipeline.</summary>
public interface IEmailNotificationRuntimeOptions
{
    int TransientCircuitBreakerThreshold { get; }
    TimeSpan SmtpOperationTimeout { get; }
    TimeSpan PerMessageTimeout { get; }
    TimeSpan HalfOpenProbeLeaseDuration { get; }
    TimeSpan EmailWorkerPollInterval { get; }
    TimeSpan EmailWorkerAdmissionBudget { get; }
    int EmailWorkerBatchSize { get; }
    TimeSpan EmailVerificationTokenLifetime { get; }
    TimeSpan UnsubscribeTokenLifetime { get; }
}

public sealed record UnsubscribeTokenPayload(
    Guid UserId,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Authenticated, purpose-isolated token service for email unsubscribe links and RFC 8058 one-click headers.
/// Never shares purpose strings with email verification or password-reset tokens.
/// </summary>
public interface IEmailUnsubscribeTokenService
{
    string CreateToken(Guid userId, DateTimeOffset issuedAtUtc);

    bool TryValidateToken(string? token, out UnsubscribeTokenPayload? payload);
}

public interface IAppPublicUrlProvider
{
    Uri GetPublicBaseUrl();
}

public enum EmailVerificationSendStatus
{
    Sent = 0,
    Unavailable = 1,
    AlreadyVerified = 2,
    UserNotFound = 3,
    TransientFailure = 4,
    PermanentFailure = 5,
}

public sealed record EmailVerificationSendResult(
    EmailVerificationSendStatus Status,
    string? SafeErrorCode = null);

public interface IEmailVerificationSender
{
    Task<EmailVerificationSendResult> SendVerificationEmailAsync(Guid userId, string locale, CancellationToken ct);
}

/// <summary>Complete projection returned atomically by <see cref="IEmailOutboxStore.ClaimEmailBatchAsync"/>.</summary>
public sealed record ClaimedEmailOutboxItem(
    Guid Id,
    Guid UserId,
    Guid? ScheduledNotificationId,
    Guid? EpisodeReleaseId,
    Guid? ShowId,
    NotificationType NotificationType,
    NotificationChannel Channel,
    string Payload,
    string IdempotencyKey,
    int RetryCount,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset CreatedAt,
    string? LastError);

/// <summary>
/// Segregated email-only outbox store keeping the existing <see cref="IOutboxStore"/> contract untouched.
/// </summary>
public interface IEmailOutboxStore
{
    Task<bool> HasDueEmailOutboxAsync(CancellationToken ct);

    Task<IReadOnlyList<ClaimedEmailOutboxItem>> ClaimEmailBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct);

    Task DeferClaimedEmailAsync(
        Guid id,
        DateTimeOffset expectedLeaseExpiry,
        DateTimeOffset nextAttemptAt,
        string reason,
        CancellationToken ct);

    Task ReleaseClaimedEmailAsync(
        IReadOnlyList<Guid> ids,
        DateTimeOffset maxExpectedLeaseExpiry,
        CancellationToken ct);

    Task<int> ExpireStalePendingEmailOutboxAsync(
        TimeSpan maxUnavailableDeferralWindow,
        int batchSize,
        CancellationToken ct);
}
