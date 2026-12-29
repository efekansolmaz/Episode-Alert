namespace EpisodeAlert.Domain.Entities;

/// <summary>
/// Singleton persistent state for the shared cross-process notification email SMTP circuit breaker.
/// Separate from user notification preferences and password-reset SMTP behavior.
/// </summary>
public class SmtpCircuitBreakerState
{
    public const string EmailSmtpName = "email_smtp";

    public const string StateClosed = "closed";
    public const string StateOpen = "open";
    public const string StateHalfOpen = "half_open";

    public string Name { get; set; } = EmailSmtpName;
    public string State { get; set; } = StateClosed;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? OpenedAt { get; set; }
    public DateTimeOffset? CooldownUntil { get; set; }
    public string? LastFailureCategory { get; set; }
    public string? HalfOpenProbeOwner { get; set; }
    public DateTimeOffset? HalfOpenProbeStartedAt { get; set; }

    /// <summary>Monotonic counter incremented only on configuration-reload or administrative resets.</summary>
    public long ResetEpoch { get; set; }

    /// <summary>
    /// Monotonic counter incremented on every state-period boundary
    /// (Closed→Open, Open→HalfOpen, expired HalfOpen→HalfOpen, HalfOpen→Closed, HalfOpen→Open, Any→Closed reset).
    /// Ensures distinct Closed periods never share a generation while allowing concurrent failures inside one Closed period.
    /// </summary>
    public long StateGeneration { get; set; }

    /// <summary>Monotonic counter incremented on every committed row mutation.</summary>
    public long Version { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
