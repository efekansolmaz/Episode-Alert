using EpisodeAlert.Application.Features.Notifications;

namespace EpisodeAlert.Application.Contracts;

/// <summary>
/// Safe read-only view of email notification readiness, circuit-breaker status, and caller consent/health state.
/// Never exposes SMTP hostnames, ports, credentials, or raw SMTP responses.
/// </summary>
public sealed record EmailConfigDto(
    bool Enabled,
    bool Configured,
    SmtpConfigurationStatus ConfigurationStatus,
    bool CanDeliver,
    string? AvailabilityReason,
    DateTimeOffset? CooldownUntil,
    bool RequireVerifiedEmail,
    bool EmailConfirmed,
    DateTimeOffset? UnsubscribedAt,
    DateTimeOffset? DeliverySuppressedAt,
    string? DeliverySuppressionReason,
    int FailureCount,
    DateTimeOffset? LastDeliveredAt,
    string? ConfigFingerprint = null,
    string? ConfigSource = null,
    string? EffectiveSecurityMode = null,
    string? CredentialMode = null,
    string? InvalidSettingKey = null);
