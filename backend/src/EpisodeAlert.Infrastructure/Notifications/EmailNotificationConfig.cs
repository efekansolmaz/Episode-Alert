using System.Globalization;
using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Text;
using EpisodeAlert.Application.Features.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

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

    /// <summary>
    /// When <c>true</c> in Production, startup fails fast if notification SMTP is not configured
    /// (or if <see cref="Enabled"/> is <c>false</c>). Defaults to <c>false</c> so unconfigured SMTP
    /// remains optional until explicitly required.
    /// </summary>
    public bool RequireConfiguredInProduction { get; set; }

    internal bool HasBindingError { get; private set; }
    internal string? InvalidSettingKey { get; private set; }

    /// <summary>
    /// Safely binds <c>Notifications:Email</c> options without throwing <c>ConfigurationBinder</c> exceptions
    /// or leaking raw malformed configuration values during startup or options reload.
    /// </summary>
    public static void BindFromConfiguration(IConfiguration configuration, EmailNotificationOptions target)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(target);

        var section = configuration.GetSection(Section);
        target.HasBindingError = false;
        target.InvalidSettingKey = null;
        target.Enabled = true;
        target.RequireVerifiedEmail = null;
        target.MaxUnavailableDeferralHours = 24;
        target.MaxConsecutivePermanentFailures = 3;
        target.ConfigFailureCooldownSeconds = 300;
        target.TransientCircuitBreakerThreshold = 5;
        target.SmtpOperationTimeoutSeconds = 8;
        target.PerMessageTimeoutSeconds = 12;
        target.HalfOpenProbeLeaseSeconds = 60;
        target.EmailWorkerPollSeconds = 5;
        target.EmailWorkerAdmissionBudgetSeconds = 15;
        target.EmailWorkerBatchSize = 20;
        target.EmailVerificationTokenLifetimeHours = 24;
        target.UnsubscribeTokenLifetimeDays = 30;
        target.RequireConfiguredInProduction = false;

        TryBindBool(section, nameof(Enabled), target, v => target.Enabled = v);
        TryBindNullableBool(section, nameof(RequireVerifiedEmail), target, v => target.RequireVerifiedEmail = v);
        TryBindInt(section, nameof(MaxUnavailableDeferralHours), target, v => target.MaxUnavailableDeferralHours = v);
        TryBindInt(section, nameof(MaxConsecutivePermanentFailures), target, v => target.MaxConsecutivePermanentFailures = v);
        TryBindInt(section, nameof(ConfigFailureCooldownSeconds), target, v => target.ConfigFailureCooldownSeconds = v);
        TryBindInt(section, nameof(TransientCircuitBreakerThreshold), target, v => target.TransientCircuitBreakerThreshold = v);
        TryBindInt(section, nameof(SmtpOperationTimeoutSeconds), target, v => target.SmtpOperationTimeoutSeconds = v);
        TryBindInt(section, nameof(PerMessageTimeoutSeconds), target, v => target.PerMessageTimeoutSeconds = v);
        TryBindInt(section, nameof(HalfOpenProbeLeaseSeconds), target, v => target.HalfOpenProbeLeaseSeconds = v);
        TryBindInt(section, nameof(EmailWorkerPollSeconds), target, v => target.EmailWorkerPollSeconds = v);
        TryBindInt(section, nameof(EmailWorkerAdmissionBudgetSeconds), target, v => target.EmailWorkerAdmissionBudgetSeconds = v);
        TryBindInt(section, nameof(EmailWorkerBatchSize), target, v => target.EmailWorkerBatchSize = v);
        TryBindInt(section, nameof(EmailVerificationTokenLifetimeHours), target, v => target.EmailVerificationTokenLifetimeHours = v);
        TryBindInt(section, nameof(UnsubscribeTokenLifetimeDays), target, v => target.UnsubscribeTokenLifetimeDays = v);
        TryBindBool(section, nameof(RequireConfiguredInProduction), target, v => target.RequireConfiguredInProduction = v);
    }

    private static void TryBindBool(IConfigurationSection section, string key, EmailNotificationOptions target, Action<bool> assign)
    {
        var raw = section.GetSection(key).Value;
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        if (bool.TryParse(raw.Trim(), out var parsed))
        {
            assign(parsed);
        }
        else
        {
            target.RecordBindingError(key);
        }
    }

    private static void TryBindNullableBool(IConfigurationSection section, string key, EmailNotificationOptions target, Action<bool?> assign)
    {
        var raw = section.GetSection(key).Value;
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        if (bool.TryParse(raw.Trim(), out var parsed))
        {
            assign(parsed);
        }
        else
        {
            target.RecordBindingError(key);
        }
    }

    private static void TryBindInt(IConfigurationSection section, string key, EmailNotificationOptions target, Action<int> assign)
    {
        var raw = section.GetSection(key).Value;
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            assign(parsed);
        }
        else
        {
            target.RecordBindingError(key);
        }
    }

    private void RecordBindingError(string key)
    {
        HasBindingError = true;
        InvalidSettingKey ??= $"{Section}:{key}";
    }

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
    private const int MaxPasswordFileBytes = 16 * 1024;
    private const uint FileTypeDisk = 1;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly string[] PlaceholderSenderDomains =
    [
        "example.com",
        "example.org",
        "example.net",
        "example",
        "invalid",
        "localhost",
        "local",
    ];

    private readonly Dictionary<string, string> _keySources = new(StringComparer.OrdinalIgnoreCase);
    private bool _passwordLoadedFromFile;
    private string? _resolvedFilePassword;
    private bool _hasInvalidCredentialPair;

    public string? Host { get; set; }
    public int Port { get; set; } = DefaultPort;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? PasswordFile { get; set; }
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
        target.PasswordFile = null;
        target._passwordLoadedFromFile = false;
        target._resolvedFilePassword = null;
        target._hasInvalidCredentialPair = false;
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

        var dedicatedPassword = dedicated.GetSection("Password").Value;
        var dedicatedPasswordFile = dedicated.GetSection("PasswordFile").Value;
        var legacyPassword = legacy.GetSection("Password").Value;
        var legacyPasswordFile = legacy.GetSection("PasswordFile").Value;

        var hasDedicatedCredential = (dedicatedPassword is not null && dedicatedPassword.Length > 0)
            || (dedicatedPasswordFile is not null && dedicatedPasswordFile.Length > 0);
        var hasLegacyCredential = (legacyPassword is not null && legacyPassword.Length > 0)
            || (legacyPasswordFile is not null && legacyPasswordFile.Length > 0);

        if (hasDedicatedCredential)
        {
            target.HasDedicatedSettings = true;
            BindCredentialPair(dedicatedPassword, dedicatedPasswordFile, DedicatedSection, isDedicated: true, target);
        }
        else if (hasLegacyCredential)
        {
            BindCredentialPair(legacyPassword, legacyPasswordFile, LegacySection, isDedicated: false, target);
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

    private static void BindCredentialPair(
        string? rawPassword,
        string? rawPasswordFile,
        string sectionName,
        bool isDedicated,
        NotificationSmtpOptions target)
    {
        if (rawPassword is not null)
        {
            target._keySources["Password"] = sectionName;
        }

        if (rawPasswordFile is not null)
        {
            target._keySources["PasswordFile"] = sectionName;
        }

        var hasInlinePassword = !string.IsNullOrWhiteSpace(rawPassword);
        var hasPasswordFilePath = !string.IsNullOrWhiteSpace(rawPasswordFile);
        var passwordFileWhitespaceOnly = rawPasswordFile is not null && rawPasswordFile.Length > 0 && string.IsNullOrWhiteSpace(rawPasswordFile);
        var passwordFileExplicitEmpty = rawPasswordFile is not null && rawPasswordFile.Length == 0;

        if (hasInlinePassword && hasPasswordFilePath)
        {
            target._hasInvalidCredentialPair = true;
            target.PasswordFile = rawPasswordFile;
            target.RecordRawInvalid($"{sectionName}:PasswordFile");
            return;
        }

        if (passwordFileWhitespaceOnly)
        {
            target._hasInvalidCredentialPair = true;
            target.PasswordFile = rawPasswordFile;
            target.RecordRawInvalid($"{sectionName}:PasswordFile");
            return;
        }

        if (hasPasswordFilePath)
        {
            target.PasswordFile = rawPasswordFile;
            target._keySources["Password"] = sectionName;
            if (TryReadSecretFile(rawPasswordFile!.Trim(), out var secret))
            {
                target._resolvedFilePassword = secret;
                target._passwordLoadedFromFile = true;
                target.Password = secret;
            }
            else
            {
                target._hasInvalidCredentialPair = true;
                target.RecordRawInvalid($"{sectionName}:PasswordFile");
            }

            return;
        }

        if (hasInlinePassword)
        {
            target.Password = rawPassword;
            return;
        }

        if (passwordFileExplicitEmpty)
        {
            if (isDedicated && (rawPassword is null || rawPassword.Length == 0))
            {
                target._hasInvalidCredentialPair = true;
                target.PasswordFile = rawPasswordFile;
                target.RecordRawInvalid($"{sectionName}:PasswordFile");
                return;
            }
        }

        if (rawPassword is not null && rawPassword.Length > 0)
        {
            target.Password = rawPassword;
        }
    }

    [DllImport("kernel32.dll", SetLastError = false)]
    private static extern uint GetFileType(SafeFileHandle hFile);

    private static bool IsWindowsSpecialDeviceOrPipePath(string path) =>
        path.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("//./", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"\\?\pipe\", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("//?/pipe/", StringComparison.OrdinalIgnoreCase);

    internal static bool TryReadSecretFile(string path, out string secret)
    {
        secret = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0 || IsWindowsSpecialDeviceOrPipePath(path))
        {
            return false;
        }

        try
        {
            var effectivePath = path;
            var resolved = File.ResolveLinkTarget(path, returnFinalTarget: true);
            if (resolved is DirectoryInfo)
            {
                return false;
            }

            if (resolved is not null)
            {
                if (!resolved.Exists)
                {
                    return false;
                }

                effectivePath = resolved.FullName;
                if (IsWindowsSpecialDeviceOrPipePath(effectivePath))
                {
                    return false;
                }
            }

            if (Directory.Exists(effectivePath) || !File.Exists(effectivePath))
            {
                return false;
            }

            var info = new FileInfo(effectivePath);
            if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                return false;
            }

            // Reject empty, oversized, and non-regular POSIX files (FIFOs, sockets, char/block devices) before opening.
            if (info.Length <= 0 || info.Length > MaxPasswordFileBytes)
            {
                return false;
            }

            using var stream = new FileStream(effectivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!stream.CanSeek)
            {
                return false;
            }

            if (OperatingSystem.IsWindows() && GetFileType(stream.SafeFileHandle) != FileTypeDisk)
            {
                return false;
            }

            if (stream.Length <= 0 || stream.Length > MaxPasswordFileBytes)
            {
                return false;
            }

            var buffer = new byte[MaxPasswordFileBytes + 1];
            var totalRead = 0;

            while (totalRead < buffer.Length)
            {
                var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead == 0 || totalRead > MaxPasswordFileBytes)
            {
                return false;
            }

            var offset = 0;
            if (totalRead >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                offset = 3;
            }

            var decoded = StrictUtf8.GetString(buffer, offset, totalRead - offset);
            var trimmed = decoded.TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                return false;
            }

            secret = trimmed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException or DecoderFallbackException)
        {
            secret = string.Empty;
            return false;
        }
    }

    internal bool TryResolveEffectivePassword(out string? password, out string? invalidKey)
    {
        if (_passwordLoadedFromFile)
        {
            password = _resolvedFilePassword;
            invalidKey = null;
            return true;
        }

        if (PasswordFile is not null)
        {
            if (!string.IsNullOrWhiteSpace(Password) && !string.IsNullOrWhiteSpace(PasswordFile))
            {
                password = null;
                invalidKey = KeyName("PasswordFile");
                return false;
            }

            if (string.IsNullOrWhiteSpace(PasswordFile))
            {
                if (!string.IsNullOrWhiteSpace(Password) && PasswordFile.Length == 0)
                {
                    password = Password;
                    invalidKey = null;
                    return true;
                }

                password = null;
                invalidKey = KeyName("PasswordFile");
                return false;
            }

            if (TryReadSecretFile(PasswordFile.Trim(), out var fileSecret))
            {
                password = fileSecret;
                invalidKey = null;
                return true;
            }

            password = null;
            invalidKey = KeyName("PasswordFile");
            return false;
        }

        password = Password;
        invalidKey = null;
        return true;
    }

    internal static bool IsPlaceholderSenderDomain(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized) ||
            normalized.StartsWith('.') ||
            normalized.Contains("..", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var domain in PlaceholderSenderDomains)
        {
            if (normalized.Equals(domain, StringComparison.Ordinal) ||
                normalized.EndsWith("." + domain, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal bool TryResolveEffectiveSecurityMode(out SmtpSecurityMode effectiveMode)
    {
        if (SecurityMode is not null && SecurityMode.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(SecurityMode) || SecurityMode.Any(char.IsControl))
            {
                effectiveMode = default;
                return false;
            }

            switch (SecurityMode.Trim().ToLowerInvariant())
            {
                case "auto":
                    effectiveMode = SmtpSecurityMode.Auto;
                    return true;
                case "starttls":
                    effectiveMode = SmtpSecurityMode.StartTls;
                    return true;
                case "sslonconnect":
                    effectiveMode = SmtpSecurityMode.SslOnConnect;
                    return true;
                case "none":
                    effectiveMode = SmtpSecurityMode.None;
                    return true;
                default:
                    effectiveMode = default;
                    return false;
            }
        }

        if (!EnableSsl)
        {
            effectiveMode = SmtpSecurityMode.None;
            return true;
        }

        effectiveMode = Port == 465 ? SmtpSecurityMode.SslOnConnect : SmtpSecurityMode.StartTls;
        return true;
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
        if (dedicatedValue is not null && dedicatedValue.Length > 0)
        {
            target.HasDedicatedSettings = true;
            target._keySources[key] = DedicatedSection;
            value = dedicatedValue;
            fullKey = $"{DedicatedSection}:{key}";
            return true;
        }

        var legacyValue = legacy.GetSection(key).Value;
        if (legacyValue is not null && legacyValue.Length > 0)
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

    internal string ResolveConfigSource()
    {
        var hasDedicated = HasDedicatedSettings;
        var hasLegacy = false;
        foreach (var source in _keySources.Values)
        {
            if (string.Equals(source, DedicatedSection, StringComparison.Ordinal))
            {
                hasDedicated = true;
            }
            else if (string.Equals(source, LegacySection, StringComparison.Ordinal))
            {
                hasLegacy = true;
            }
        }

        if (hasDedicated && hasLegacy)
        {
            return EmailConfigDiagnosticValues.ConfigSources.MixedDedicatedOverlay;
        }

        if (hasDedicated)
        {
            return EmailConfigDiagnosticValues.ConfigSources.DedicatedEmailSmtp;
        }

        if (hasLegacy)
        {
            return EmailConfigDiagnosticValues.ConfigSources.LegacySmtp;
        }

        var hasDirectValue = !string.IsNullOrWhiteSpace(Host)
            || !string.IsNullOrWhiteSpace(User)
            || !string.IsNullOrWhiteSpace(Password)
            || !string.IsNullOrWhiteSpace(PasswordFile)
            || UseAuthentication is not null
            || !string.IsNullOrWhiteSpace(SecurityMode);
        return hasDirectValue
            ? EmailConfigDiagnosticValues.ConfigSources.LegacySmtp
            : EmailConfigDiagnosticValues.ConfigSources.None;
    }

    internal string ResolveCredentialMode(out bool hasPassword)
    {
        if (_hasInvalidCredentialPair)
        {
            hasPassword = false;
            return EmailConfigDiagnosticValues.CredentialModes.Invalid;
        }

        if (RawInvalidSettingKey is not null &&
            RawInvalidSettingKey.EndsWith(":PasswordFile", StringComparison.Ordinal))
        {
            hasPassword = false;
            return EmailConfigDiagnosticValues.CredentialModes.Invalid;
        }

        if (!TryResolveEffectivePassword(out var effectivePassword, out _))
        {
            hasPassword = false;
            return EmailConfigDiagnosticValues.CredentialModes.Invalid;
        }

        hasPassword = !string.IsNullOrWhiteSpace(effectivePassword);
        if (_passwordLoadedFromFile || !string.IsNullOrWhiteSpace(PasswordFile))
        {
            return EmailConfigDiagnosticValues.CredentialModes.PasswordFile;
        }

        if (hasPassword)
        {
            return EmailConfigDiagnosticValues.CredentialModes.InlinePassword;
        }

        return EmailConfigDiagnosticValues.CredentialModes.None;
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

        if (!TryResolveEffectivePassword(out var effectivePassword, out var passwordErrorKey))
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, passwordErrorKey);
        }

        var hasHost = !string.IsNullOrWhiteSpace(Host);
        var hasUser = !string.IsNullOrWhiteSpace(User);
        var hasPassword = !string.IsNullOrWhiteSpace(effectivePassword);

        if (!hasHost)
        {
            if (hasUser || hasPassword || UseAuthentication == true || HasDedicatedSettings || !string.IsNullOrWhiteSpace(PasswordFile))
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

        if (isProduction && IsPlaceholderSenderDomain(parsedFrom.Host))
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("From"));
        }

        if (!TryResolveEffectiveSecurityMode(out var effectiveMode))
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("SecurityMode"));
        }

        if (effectiveMode == SmtpSecurityMode.SslOnConnect && Port == 25)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("SecurityMode"));
        }

        if (isProduction && effectiveMode is SmtpSecurityMode.None or SmtpSecurityMode.Auto)
        {
            return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName("SecurityMode"));
        }

        if (UseAuthentication == true)
        {
            if (!hasUser || !hasPassword)
            {
                return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName(!hasUser ? "User" : "Password"));
            }
        }
        else if (UseAuthentication == false)
        {
            // Explicit unauthenticated relay (still requires TLS in Production).
        }
        else
        {
            if (hasUser != hasPassword)
            {
                return new(SmtpConfigurationStatus.InvalidConfiguration, KeyName(!hasUser ? "User" : "Password"));
            }
        }

        return new(SmtpConfigurationStatus.Configured, null);
    }
}

public sealed record SmtpConfigurationValidationResult(SmtpConfigurationStatus Status, string? InvalidSettingKey);

/// <summary>
/// Fails fast at startup in Production when notification SMTP configuration is invalid,
/// or when unconfigured SMTP is explicitly prohibited via
/// <see cref="EmailNotificationOptions.RequireConfiguredInProduction"/>.
/// Exception messages expose only static guidance and bounded configuration key names.
/// </summary>
public static class EmailNotificationStartupValidator
{
    public static void ValidateForStartup(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        if (!environment.IsProduction())
        {
            return;
        }

        var emailOptions = new EmailNotificationOptions();
        EmailNotificationOptions.BindFromConfiguration(configuration, emailOptions);
        if (emailOptions.HasBindingError)
        {
            throw new InvalidOperationException(
                $"Notification email configuration is invalid in Production (setting={emailOptions.InvalidSettingKey}). Fix the configuration before starting the service.");
        }

        var smtp = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(configuration, smtp);
        var validation = smtp.ValidateConfiguration(isProduction: true);

        if (!emailOptions.Enabled)
        {
            if (emailOptions.RequireConfiguredInProduction)
            {
                throw new InvalidOperationException(
                    "Notification email configuration is invalid in Production: Notifications:Email:RequireConfiguredInProduction cannot be true while Notifications:Email:Enabled is false.");
            }

            if (smtp.HasDedicatedSettings && validation.Status == SmtpConfigurationStatus.InvalidConfiguration)
            {
                throw new InvalidOperationException(
                    $"Notification email SMTP configuration is invalid in Production (setting={validation.InvalidSettingKey}). Fix the configuration before starting the service.");
            }

            return;
        }

        if (validation.Status == SmtpConfigurationStatus.InvalidConfiguration)
        {
            throw new InvalidOperationException(
                $"Notification email SMTP configuration is invalid in Production (setting={validation.InvalidSettingKey}). Fix the configuration before starting the service.");
        }

        if (validation.Status == SmtpConfigurationStatus.NotConfigured && emailOptions.RequireConfiguredInProduction)
        {
            throw new InvalidOperationException(
                "Notification email SMTP configuration is required in Production (Notifications:Email:RequireConfiguredInProduction=true), but no SMTP host is configured (set Notifications:Email:Smtp:Host or Smtp:Host).");
        }
    }
}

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
        var emailOptions = _emailOptions.CurrentValue;
        var result = emailOptions.HasBindingError
            ? new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, emailOptions.InvalidSettingKey)
            : _smtpOptions.CurrentValue.ValidateConfiguration(_env.IsProduction());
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
