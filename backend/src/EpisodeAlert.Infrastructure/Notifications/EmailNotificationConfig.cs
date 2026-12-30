using System.Globalization;
using System.Net.Mail;
using EpisodeAlert.Application.Features.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure.Notifications;

/// <summary>
/// Feature and operational options for the notification email channel (<c>Notifications:Email</c>).
/// Independent of password-reset SMTP behavior.
/// </summary>
public sealed class EmailNotificationOptions
{
    public const string Section = "Notifications:Email";

    /// <summary>Operational feature switch. Defaults to <c>true</c>; user opt-in remains disabled by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When unset, defaults to <c>true</c> in Production and <c>false</c> outside Production.
    /// </summary>
    public bool? RequireVerifiedEmail { get; set; }

    /// <summary>Maximum hours pending <c>Aired</c>/<c>ReleaseChanged</c> emails may remain deferred while unavailable (clamped 1..72).</summary>
    public int MaxUnavailableDeferralHours { get; set; } = 24;

    /// <summary>Consecutive genuine recipient-specific permanent bounces required to suppress email delivery (clamped 1..20).</summary>
    public int MaxConsecutivePermanentFailures { get; set; } = 3;

    /// <summary>Initial cooldown in seconds for the operational SMTP config/auth circuit breaker (clamped 30..3600).</summary>
    public int ConfigFailureCooldownSeconds { get; set; } = 300;

    /// <summary>Consecutive transient SMTP/network failures in a single Closed generation before opening the breaker (clamped 1..50).</summary>
    public int TransientCircuitBreakerThreshold { get; set; } = 5;

    /// <summary>Per-SMTP-command socket timeout in seconds (clamped 2..15).</summary>
    public int SmtpOperationTimeoutSeconds { get; set; } = 8;

    /// <summary>Total wall-clock timeout per email send in seconds (clamped 4..20, at least SmtpOperationTimeoutSeconds).</summary>
    public int PerMessageTimeoutSeconds { get; set; } = 12;

    /// <summary>Half-open probe lease TTL in seconds before an abandoned probe may be taken over (clamped 15..300).</summary>
    public int HalfOpenProbeLeaseSeconds { get; set; } = 60;

    /// <summary>Dedicated email outbox worker poll interval in seconds (clamped 1..60).</summary>
    public int EmailWorkerPollSeconds { get; set; } = 5;

    /// <summary>Email outbox batch admission budget in seconds; never cancels an in-flight SMTP send (clamped 5..60, at least PerMessageTimeoutSeconds).</summary>
    public int EmailWorkerAdmissionBudgetSeconds { get; set; } = 15;

    /// <summary>Maximum number of email outbox rows claimed per poll iteration (clamped 1..100).</summary>
    public int EmailWorkerBatchSize { get; set; } = 20;

    /// <summary>Dedicated email verification token lifetime in hours (clamped 1..72). Does not affect password-reset tokens (1h).</summary>
    public int EmailVerificationTokenLifetimeHours { get; set; } = 24;

    /// <summary>Email unsubscribe token lifetime in days (clamped 7..90).</summary>
    public int UnsubscribeTokenLifetimeDays { get; set; } = 30;

    public bool GetRequireVerifiedEmail(bool isProduction) => RequireVerifiedEmail ?? isProduction;
    public TimeSpan GetMaxUnavailableDeferralWindow() => TimeSpan.FromHours(Math.Clamp(MaxUnavailableDeferralHours, 1, 72));
    public int GetMaxConsecutivePermanentFailures() => Math.Clamp(MaxConsecutivePermanentFailures, 1, 20);
    public TimeSpan GetConfigFailureCooldown() => TimeSpan.FromSeconds(Math.Clamp(ConfigFailureCooldownSeconds, 30, 3600));
    public int GetTransientCircuitBreakerThreshold() => Math.Clamp(TransientCircuitBreakerThreshold, 1, 50);
    public TimeSpan GetSmtpOperationTimeout() => TimeSpan.FromSeconds(Math.Clamp(SmtpOperationTimeoutSeconds, 2, 15));
    public TimeSpan GetPerMessageTimeout()
    {
        var op = Math.Clamp(SmtpOperationTimeoutSeconds, 2, 15);
        return TimeSpan.FromSeconds(Math.Max(op, Math.Clamp(PerMessageTimeoutSeconds, 4, 20)));
    }
    public TimeSpan GetHalfOpenProbeLeaseDuration() => TimeSpan.FromSeconds(Math.Clamp(HalfOpenProbeLeaseSeconds, 15, 300));
    public TimeSpan GetEmailWorkerPollInterval() => TimeSpan.FromSeconds(Math.Clamp(EmailWorkerPollSeconds, 1, 60));
    public TimeSpan GetEmailWorkerAdmissionBudget()
    {
        var msg = (int)GetPerMessageTimeout().TotalSeconds;
        return TimeSpan.FromSeconds(Math.Max(msg, Math.Clamp(EmailWorkerAdmissionBudgetSeconds, 5, 60)));
    }
    public int GetEmailWorkerBatchSize() => Math.Clamp(EmailWorkerBatchSize, 1, 100);
    public TimeSpan GetEmailVerificationTokenLifetime() => TimeSpan.FromHours(Math.Clamp(EmailVerificationTokenLifetimeHours, 1, 72));
    public TimeSpan GetUnsubscribeTokenLifetime() => TimeSpan.FromDays(Math.Clamp(UnsubscribeTokenLifetimeDays, 7, 90));
}

/// <summary>
/// Independent read-only SMTP options for notification email readiness validation.
/// Resolves <c>Notifications:Email:Smtp</c> as a per-key overlay over legacy <c>Smtp</c>,
/// never mutating <see cref="Auth.SmtpOptions"/> or password-reset <c>EmailSender</c> behavior.
/// </summary>
public sealed class NotificationSmtpOptions
{
    public const string DedicatedSection = "Notifications:Email:Smtp";
    public const string LegacySection = "Smtp";
    public const string Section = LegacySection;

    private const int DefaultPort = 587;
    private const string DefaultFrom = "EpisodeAlert <no-reply@episodealert.local>";
    private const bool DefaultEnableSsl = true;

    private readonly Dictionary<string, string> _keySources = new(StringComparer.OrdinalIgnoreCase);

    public string? Host { get; set; }
    public int Port { get; set; } = DefaultPort;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = DefaultFrom;
    public bool EnableSsl { get; set; } = DefaultEnableSsl;
    public bool? UseAuthentication { get; set; }
    public string? SecurityMode { get; set; }

    internal bool HasDedicatedSettings { get; private set; }
    internal string? RawInvalidSettingKey { get; private set; }

    /// <summary>
    /// Binds notification SMTP options using <c>Notifications:Email:Smtp</c> as a strict per-key overlay
    /// on top of legacy <c>Smtp</c>. Explicitly supplied dedicated values never fall back to legacy values.
    /// Never throws on malformed values; records only the invalid configuration key name.
    /// </summary>
    public static void BindFromConfiguration(IConfiguration configuration, NotificationSmtpOptions target)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(target);

        target._keySources.Clear();
        target.HasDedicatedSettings = false;
        target.RawInvalidSettingKey = null;
        target.Host = null;
        target.Port = DefaultPort;
        target.User = null;
        target.Password = null;
        target.From = DefaultFrom;
        target.EnableSsl = DefaultEnableSsl;
        target.UseAuthentication = null;
        target.SecurityMode = null;

        var dedicated = configuration.GetSection(DedicatedSection);
        var legacy = configuration.GetSection(LegacySection);

        if (TryResolveValue(dedicated, legacy, "Host", target, out var hostRaw, out var hostKey))
        {
            target.Host = hostRaw;
            if (string.IsNullOrWhiteSpace(hostRaw) && hostKey.StartsWith(DedicatedSection + ":", StringComparison.Ordinal))
            {
                target.RecordRawInvalid(hostKey);
            }
        }

        if (TryResolveValue(dedicated, legacy, "Port", target, out var portRaw, out var portKey))
        {
            if (int.TryParse(portRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort))
            {
                target.Port = parsedPort;
            }
            else
            {
                target.RecordRawInvalid(portKey);
            }
        }

        if (TryResolveValue(dedicated, legacy, "User", target, out var userRaw, out _))
        {
            target.User = userRaw;
        }

        if (TryResolveValue(dedicated, legacy, "Password", target, out var passwordRaw, out _))
        {
            target.Password = passwordRaw;
        }

        if (TryResolveValue(dedicated, legacy, "From", target, out var fromRaw, out _))
        {
            target.From = fromRaw;
        }

        if (TryResolveValue(dedicated, legacy, "EnableSsl", target, out var enableSslRaw, out var enableSslKey))
        {
            if (bool.TryParse(enableSslRaw.Trim(), out var parsedEnableSsl))
            {
                target.EnableSsl = parsedEnableSsl;
            }
            else
            {
                target.RecordRawInvalid(enableSslKey);
            }
        }

        if (TryResolveValue(dedicated, legacy, "UseAuthentication", target, out var useAuthRaw, out var useAuthKey))
        {
            if (bool.TryParse(useAuthRaw.Trim(), out var parsedUseAuth))
            {
                target.UseAuthentication = parsedUseAuth;
            }
            else
            {
                target.RecordRawInvalid(useAuthKey);
            }
        }

        if (TryResolveValue(dedicated, legacy, "SecurityMode", target, out var securityModeRaw, out var securityModeKey))
        {
            target.SecurityMode = securityModeRaw;
            if (string.IsNullOrWhiteSpace(securityModeRaw) && securityModeKey.StartsWith(DedicatedSection + ":", StringComparison.Ordinal))
            {
                target.RecordRawInvalid(securityModeKey);
            }
        }
    }

    private static bool TryResolveValue(
        IConfigurationSection dedicated,
        IConfigurationSection legacy,
        string key,
        NotificationSmtpOptions target,
        out string value,
        out string fullKey)
    {
        var dedicatedValue = dedicated.GetSection(key).Value;
        if (dedicatedValue is not null)
        {
            target.HasDedicatedSettings = true;
            target._keySources[key] = DedicatedSection;
            value = dedicatedValue;
            fullKey = $"{DedicatedSection}:{key}";
            return true;
        }

        var legacyValue = legacy.GetSection(key).Value;
        if (legacyValue is not null)
        {
            target._keySources[key] = LegacySection;
            value = legacyValue;
            fullKey = $"{LegacySection}:{key}";
            return true;
        }

        value = string.Empty;
        fullKey = $"{(target.HasDedicatedSettings ? DedicatedSection : LegacySection)}:{key}";
        return false;
    }

    private void RecordRawInvalid(string fullKey) => RawInvalidSettingKey ??= fullKey;

    private string KeyName(string key)
    {
        var section = _keySources.TryGetValue(key, out var src)
            ? src
            : (HasDedicatedSettings ? DedicatedSection : LegacySection);
        return $"{section}:{key}";
    }

    /// <summary>
    /// Performs pure structural validation without opening any network connection or throwing exceptions.
    /// Returns only a bounded setting key name on failure (never values, hostnames, or credentials).
    /// </summary>
    public SmtpConfigurationValidationResult ValidateConfiguration(bool isProduction)
    {
        if (RawInvalidSettingKey is not null)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, RawInvalidSettingKey);
        }

        var hasHost = !string.IsNullOrWhiteSpace(Host);
        var hasUser = !string.IsNullOrWhiteSpace(User);
        var hasPassword = !string.IsNullOrWhiteSpace(Password);

        if (!hasHost)
        {
            if (hasUser || hasPassword || UseAuthentication == true || HasDedicatedSettings)
            {
                return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("Host"));
            }

            return new(SmtpConfigurationStatus.NotConfigured, null);
        }

        var trimmedHost = Host!.Trim();
        if (trimmedHost.Length > 255 ||
            trimmedHost.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            Uri.CheckHostName(trimmedHost) == UriHostNameType.Unknown)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("Host"));
        }

        if (Port is <= 0 or > 65535)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("Port"));
        }

        if (string.IsNullOrWhiteSpace(From) ||
            From.Contains('\r') ||
            From.Contains('\n') ||
            !MailAddress.TryCreate(From.Trim(), out var parsedFrom) ||
            string.IsNullOrWhiteSpace(parsedFrom.Address))
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("From"));
        }

        SmtpSecurityMode effectiveMode;
        if (!string.IsNullOrWhiteSpace(SecurityMode))
        {
            var rawMode = SecurityMode.Trim();
            if (rawMode.Any(char.IsDigit) || !Enum.TryParse<SmtpSecurityMode>(rawMode, ignoreCase: true, out effectiveMode) || !Enum.IsDefined(effectiveMode))
            {
                return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("SecurityMode"));
            }
        }
        else
        {
            effectiveMode = EnableSsl ? SmtpSecurityMode.Auto : SmtpSecurityMode.None;
        }

        if (effectiveMode == SmtpSecurityMode.SslOnConnect && Port == 25)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("SecurityMode"));
        }

        bool authActive;
        if (UseAuthentication == true)
        {
            if (!hasUser || !hasPassword)
            {
                return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName(!hasUser ? "User" : "Password"));
            }
            authActive = true;
        }
        else if (UseAuthentication == false)
        {
            authActive = false;
        }
        else
        {
            if (hasUser != hasPassword)
            {
                return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName(!hasUser ? "User" : "Password"));
            }
            authActive = hasUser;
        }

        if (isProduction && authActive && effectiveMode == SmtpSecurityMode.None)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("SecurityMode"));
        }

        return new(SmtpConfigurationStatus.Configured, null);
    }
}

public sealed record SmtpConfigurationValidationResult(SmtpConfigurationStatus Status, string? InvalidSettingKey);

/// <summary>
/// Evaluates notification-email operational readiness without failing startup or exposing SMTP secrets.
/// </summary>
public sealed class EmailNotificationConfig : IEmailNotificationConfig, IEmailNotificationRuntimeOptions
{
    private readonly IOptionsMonitor<EmailNotificationOptions> _emailOptions;
    private readonly IOptionsMonitor<NotificationSmtpOptions> _smtpOptions;
    private readonly IHostEnvironment _env;
    private readonly ILogger<EmailNotificationConfig> _logger;
    private int _loggedInvalidWarning;

    public EmailNotificationConfig(
        IOptionsMonitor<EmailNotificationOptions> emailOptions,
        IOptionsMonitor<NotificationSmtpOptions> smtpOptions,
        IHostEnvironment env,
        ILogger<EmailNotificationConfig> logger)
    {
        _emailOptions = emailOptions;
        _smtpOptions = smtpOptions;
        _env = env;
        _logger = logger;
    }

    public bool Enabled => _emailOptions.CurrentValue.Enabled;

    public SmtpConfigurationStatus ConfigurationStatus => EvaluateValidation().Status;

    public bool IsConfigured => ConfigurationStatus == SmtpConfigurationStatus.Configured;

    public bool CanDeliver => Enabled && IsConfigured;

    public string? AvailabilityReason
    {
        get
        {
            if (!Enabled)
            {
                return "feature_disabled";
            }

            return ConfigurationStatus switch
            {
                SmtpConfigurationStatus.NotConfigured => "smtp_not_configured",
                SmtpConfigurationStatus.InvalidConfiguration => "smtp_invalid_configuration",
                _ => null,
            };
        }
    }

    public bool RequireVerifiedEmail => _emailOptions.CurrentValue.GetRequireVerifiedEmail(_env.IsProduction());

    public TimeSpan MaxUnavailableDeferralWindow => _emailOptions.CurrentValue.GetMaxUnavailableDeferralWindow();

    public int MaxConsecutivePermanentFailures => _emailOptions.CurrentValue.GetMaxConsecutivePermanentFailures();

    public TimeSpan ConfigFailureCooldown => _emailOptions.CurrentValue.GetConfigFailureCooldown();

    public int TransientCircuitBreakerThreshold => _emailOptions.CurrentValue.GetTransientCircuitBreakerThreshold();

    public TimeSpan SmtpOperationTimeout => _emailOptions.CurrentValue.GetSmtpOperationTimeout();

    public TimeSpan PerMessageTimeout => _emailOptions.CurrentValue.GetPerMessageTimeout();

    public TimeSpan HalfOpenProbeLeaseDuration => _emailOptions.CurrentValue.GetHalfOpenProbeLeaseDuration();

    public TimeSpan EmailWorkerPollInterval => _emailOptions.CurrentValue.GetEmailWorkerPollInterval();

    public TimeSpan EmailWorkerAdmissionBudget => _emailOptions.CurrentValue.GetEmailWorkerAdmissionBudget();

    public int EmailWorkerBatchSize => _emailOptions.CurrentValue.GetEmailWorkerBatchSize();

    public TimeSpan EmailVerificationTokenLifetime => _emailOptions.CurrentValue.GetEmailVerificationTokenLifetime();

    public TimeSpan UnsubscribeTokenLifetime => _emailOptions.CurrentValue.GetUnsubscribeTokenLifetime();

    private SmtpConfigurationValidationResult EvaluateValidation()
    {
        var result = _smtpOptions.CurrentValue.ValidateConfiguration(_env.IsProduction());
        if (result.Status == SmtpConfigurationStatus.InvalidConfiguration)
        {
            if (Interlocked.Exchange(ref _loggedInvalidWarning, 1) == 0)
            {
                _logger.LogWarning(
                    "Notification email SMTP configuration is structurally invalid (setting={SettingKey}). Notification email delivery is unavailable until fixed.",
                    result.InvalidSettingKey);
            }
        }
        else
        {
            Interlocked.Exchange(ref _loggedInvalidWarning, 0);
        }

        return result;
    }
}
