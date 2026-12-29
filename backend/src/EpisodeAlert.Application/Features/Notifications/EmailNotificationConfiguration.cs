namespace EpisodeAlert.Application.Features.Notifications;

public enum SmtpConfigurationStatus
{
    NotConfigured,
    InvalidConfiguration,
    Configured,
}

public enum SmtpSecurityMode
{
    Auto,
    StartTls,
    SslOnConnect,
    None,
}

/// <summary>
/// Read-only operational view of notification email readiness.
/// Never exposes SMTP hostnames, ports, credentials, or sender addresses.
/// </summary>
public interface IEmailNotificationConfig
{
    /// <summary>Operational feature switch (<c>Notifications:Email:Enabled</c>), independent of password-reset SMTP.</summary>
    bool Enabled { get; }

    /// <summary>Structural validation status of SMTP settings (no live network probe).</summary>
    SmtpConfigurationStatus ConfigurationStatus { get; }

    /// <summary>True when required SMTP settings are structurally valid.</summary>
    bool IsConfigured { get; }

    /// <summary>True when the feature is enabled and SMTP configuration is structurally valid (and in PR 2+, circuit breaker is closed).</summary>
    bool CanDeliver { get; }

    /// <summary>Safe, non-secret availability reason code (<c>feature_disabled</c>, <c>smtp_not_configured</c>, <c>smtp_invalid_configuration</c>, or null).</summary>
    string? AvailabilityReason { get; }

    /// <summary>Whether users must have a verified email address before enabling or receiving email notifications.</summary>
    bool RequireVerifiedEmail { get; }

    /// <summary>Maximum time pending <c>Aired</c>/<c>ReleaseChanged</c> emails may remain deferred while email delivery is unavailable.</summary>
    TimeSpan MaxUnavailableDeferralWindow { get; }

    /// <summary>Consecutive recipient-specific permanent SMTP bounces required to suppress automated email delivery.</summary>
    int MaxConsecutivePermanentFailures { get; }

    /// <summary>Initial cooldown duration for the operational SMTP configuration/auth circuit breaker (PR 2+).</summary>
    TimeSpan ConfigFailureCooldown { get; }
}
