namespace EpisodeAlert.Application.Features.Notifications;

/// <summary>
/// Bounded, non-secret constants for sanitized email configuration diagnostics shared by API and Worker.
/// </summary>
public static class EmailConfigDiagnosticValues
{
    public static class Services
    {
        public const string Api = "api";
        public const string Worker = "worker";
    }

    public static class ConfigSources
    {
        public const string None = "none";
        public const string LegacySmtp = "legacy_smtp";
        public const string DedicatedEmailSmtp = "dedicated_email_smtp";
        public const string MixedDedicatedOverlay = "mixed_dedicated_overlay";
    }

    public static class EffectiveSecurityModes
    {
        public const string StartTls = "starttls";
        public const string SslOnConnect = "ssl_on_connect";
        public const string Auto = "auto";
        public const string None = "none";
        public const string Invalid = "invalid";
    }

    public static class CredentialModes
    {
        public const string None = "none";
        public const string InlinePassword = "inline_password";
        public const string PasswordFile = "password_file";
        public const string Invalid = "invalid";
    }
}

/// <summary>
/// Common sanitized email configuration diagnostics representation shared across API and Worker.
/// Never contains raw SMTP hostnames, usernames, sender addresses, passwords, secret-file paths,
/// tokens, or connection strings.
/// </summary>
public sealed record SanitizedEmailConfigDiagnostics(
    string Service,
    string Status,
    string ConfigSource,
    string EffectiveSecurityMode,
    string CredentialMode,
    string ConfigFingerprint,
    string? InvalidSettingKey);

/// <summary>
/// Evaluates the current sanitized email configuration diagnostics snapshot for a given service identity.
/// </summary>
public interface IEmailConfigDiagnosticsProvider
{
    SanitizedEmailConfigDiagnostics GetDiagnostics(string serviceName);
}
