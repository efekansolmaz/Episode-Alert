using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure.Notifications;

/// <summary>
/// Shared, deterministic, sanitized email configuration evaluator and fingerprint calculator.
/// Used identically by both API and Worker to detect configuration drift without exposing secrets,
/// secret-file paths, raw usernames, raw SMTP hosts, raw sender addresses, or connection strings.
/// </summary>
public static class EmailConfigDiagnosticsEvaluator
{
    // Retained at v1 because PR C2 is unreleased and has no external fingerprint consumers.
    public const string FingerprintSchemaVersion = "v1";

    private const string DefaultPublicUrl = "http://localhost:8080";

    private static readonly JsonSerializerOptions SanitizedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static SanitizedEmailConfigDiagnostics EvaluateFromConfiguration(
        string serviceName,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var emailOptions = new EmailNotificationOptions();
        EmailNotificationOptions.BindFromConfiguration(configuration, emailOptions);
        var smtpOptions = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(configuration, smtpOptions);
        var appOptions = configuration.GetSection(AppOptions.Section).Get<AppOptions>()
            ?? new AppOptions();

        return Evaluate(serviceName, emailOptions, smtpOptions, appOptions, environment.IsProduction());
    }

    public static SanitizedEmailConfigDiagnostics Evaluate(
        string serviceName,
        EmailNotificationOptions emailOptions,
        NotificationSmtpOptions smtpOptions,
        AppOptions appOptions,
        bool isProduction)
    {
        ArgumentNullException.ThrowIfNull(emailOptions);
        ArgumentNullException.ThrowIfNull(smtpOptions);
        ArgumentNullException.ThrowIfNull(appOptions);

        var normalizedService = NormalizeServiceName(serviceName);
        var validation = smtpOptions.ValidateConfiguration(isProduction);
        var status = emailOptions.HasBindingError
            ? nameof(SmtpConfigurationStatus.InvalidConfiguration)
            : validation.Status.ToString();
        var configSource = smtpOptions.ResolveConfigSource();
        var effectiveSecurityMode = ResolveSecurityModeLabel(smtpOptions);
        var credentialMode = smtpOptions.ResolveCredentialMode(out var hasPassword);
        var hasUser = !string.IsNullOrWhiteSpace(smtpOptions.User);
        var authMode = smtpOptions.UseAuthentication switch
        {
            true => "enabled",
            false => "disabled",
            null => hasUser && hasPassword ? "enabled" : "disabled",
        };
        var invalidSettingKey = emailOptions.HasBindingError
            ? emailOptions.InvalidSettingKey ?? validation.InvalidSettingKey
            : validation.InvalidSettingKey;

        // Normalized host, From, and public URL participate only in the one-way hash;
        // raw host and From values are never emitted in diagnostics or logs.
        var normalizedHost = NormalizeHost(smtpOptions.Host);
        var normalizedFrom = NormalizeFrom(smtpOptions.From);
        var normalizedPublicUrl = NormalizePublicUrl(appOptions.PublicUrl);

        var canonical = new StringBuilder(512);
        AppendField(canonical, "schema_version", FingerprintSchemaVersion);
        AppendField(canonical, "is_production", FormatBool(isProduction));
        AppendField(canonical, "enabled", FormatBool(emailOptions.Enabled));
        AppendField(canonical, "email_options_binding_error", FormatBool(emailOptions.HasBindingError));
        AppendField(canonical, "require_verified_email", FormatBool(emailOptions.GetRequireVerifiedEmail(isProduction)));
        AppendField(canonical, "require_configured_in_production", FormatBool(emailOptions.RequireConfiguredInProduction));
        AppendField(canonical, "status", status);
        AppendOptionalField(canonical, "invalid_setting_key", invalidSettingKey);
        AppendField(canonical, "config_source", configSource);
        AppendField(canonical, "smtp_host", normalizedHost);
        AppendField(canonical, "smtp_port", smtpOptions.Port.ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "effective_security_mode", effectiveSecurityMode);
        AppendField(canonical, "auth_mode", authMode);
        AppendField(canonical, "credential_mode", credentialMode);
        AppendField(canonical, "has_user", FormatBool(hasUser));
        AppendField(canonical, "has_password", FormatBool(hasPassword));
        AppendField(canonical, "from", normalizedFrom);
        AppendField(canonical, "public_url", normalizedPublicUrl);
        AppendField(canonical, "max_unavailable_deferral_hours", ((int)emailOptions.GetMaxUnavailableDeferralWindow().TotalHours).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "max_consecutive_permanent_failures", emailOptions.GetMaxConsecutivePermanentFailures().ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "config_failure_cooldown_seconds", ((int)emailOptions.GetConfigFailureCooldown().TotalSeconds).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "transient_circuit_breaker_threshold", emailOptions.GetTransientCircuitBreakerThreshold().ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "smtp_operation_timeout_seconds", ((int)emailOptions.GetSmtpOperationTimeout().TotalSeconds).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "per_message_timeout_seconds", ((int)emailOptions.GetPerMessageTimeout().TotalSeconds).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "half_open_probe_lease_seconds", ((int)emailOptions.GetHalfOpenProbeLeaseDuration().TotalSeconds).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "email_worker_poll_seconds", ((int)emailOptions.GetEmailWorkerPollInterval().TotalSeconds).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "email_worker_admission_budget_seconds", ((int)emailOptions.GetEmailWorkerAdmissionBudget().TotalSeconds).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "email_worker_batch_size", emailOptions.GetEmailWorkerBatchSize().ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "email_verification_token_lifetime_hours", ((int)emailOptions.GetEmailVerificationTokenLifetime().TotalHours).ToString(CultureInfo.InvariantCulture));
        AppendField(canonical, "unsubscribe_token_lifetime_days", ((int)emailOptions.GetUnsubscribeTokenLifetime().TotalDays).ToString(CultureInfo.InvariantCulture));

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        var fingerprint = $"{FingerprintSchemaVersion}:{Convert.ToHexStringLower(digest.AsSpan(0, 16))}";

        return new SanitizedEmailConfigDiagnostics(
            normalizedService,
            status,
            configSource,
            effectiveSecurityMode,
            credentialMode,
            fingerprint,
            invalidSettingKey);
    }

    public static string SerializeSanitizedJson(SanitizedEmailConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        return JsonSerializer.Serialize(diagnostics, SanitizedJsonOptions);
    }

    internal static string NormalizeHost(string? rawHost)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return string.Empty;
        }

        var trimmed = rawHost.Trim();
        if (trimmed.Length > 255 ||
            trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            Uri.CheckHostName(trimmed) == UriHostNameType.Unknown)
        {
            return "<invalid>";
        }

        var ipCandidate = trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2
            ? trimmed[1..^1]
            : trimmed;
        if (IPAddress.TryParse(ipCandidate, out var ip))
        {
            return ip.ToString().ToLowerInvariant();
        }

        return trimmed.ToLowerInvariant();
    }

    internal static string NormalizePublicUrl(string? rawUrl)
    {
        var trimmed = rawUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
            parsed.Scheme is "http" or "https")
        {
            return FormatCanonicalUri(parsed);
        }

        return FormatCanonicalUri(new Uri(DefaultPublicUrl));
    }

    internal static string NormalizeFrom(string? rawFrom)
    {
        if (string.IsNullOrWhiteSpace(rawFrom))
        {
            return string.Empty;
        }

        if (rawFrom.Contains('\r') ||
            rawFrom.Contains('\n') ||
            !MailAddress.TryCreate(rawFrom.Trim(), out var parsed) ||
            string.IsNullOrWhiteSpace(parsed.Address))
        {
            return "<invalid>";
        }

        var address = parsed.Address.Trim().ToLowerInvariant();
        var displayName = parsed.DisplayName?.Trim();
        return string.IsNullOrEmpty(displayName)
            ? address
            : $"{displayName} <{address}>";
    }

    private static string FormatCanonicalUri(Uri uri) =>
        uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + uri.AbsolutePath.TrimEnd('/');

    private static string ResolveSecurityModeLabel(NotificationSmtpOptions smtpOptions)
    {
        if (!smtpOptions.TryResolveEffectiveSecurityMode(out var effectiveMode))
        {
            return EmailConfigDiagnosticValues.EffectiveSecurityModes.Invalid;
        }

        return effectiveMode switch
        {
            SmtpSecurityMode.StartTls => EmailConfigDiagnosticValues.EffectiveSecurityModes.StartTls,
            SmtpSecurityMode.SslOnConnect => EmailConfigDiagnosticValues.EffectiveSecurityModes.SslOnConnect,
            SmtpSecurityMode.Auto => EmailConfigDiagnosticValues.EffectiveSecurityModes.Auto,
            SmtpSecurityMode.None => EmailConfigDiagnosticValues.EffectiveSecurityModes.None,
            _ => EmailConfigDiagnosticValues.EffectiveSecurityModes.Invalid,
        };
    }

    private static string NormalizeServiceName(string? serviceName) =>
        string.Equals(serviceName, EmailConfigDiagnosticValues.Services.Worker, StringComparison.OrdinalIgnoreCase)
            ? EmailConfigDiagnosticValues.Services.Worker
            : EmailConfigDiagnosticValues.Services.Api;

    // UTF-8 byte-count length prefix ensures injective, delimiter-safe canonical framing.
    private static void AppendField(StringBuilder sb, string key, string value)
    {
        sb.Append(key);
        sb.Append('=');
        sb.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture));
        sb.Append(':');
        sb.Append(value);
        sb.Append('\n');
    }

    private static void AppendOptionalField(StringBuilder sb, string key, string? value)
    {
        if (value is null)
        {
            sb.Append(key);
            sb.Append("=null\n");
            return;
        }

        AppendField(sb, key, value);
    }

    private static string FormatBool(bool value) => value ? "true" : "false";
}

/// <summary>
/// Options-monitor-backed provider returning the live sanitized email configuration diagnostics snapshot.
/// </summary>
public sealed class EmailConfigDiagnosticsProvider(
    IOptionsMonitor<EmailNotificationOptions> emailOptions,
    IOptionsMonitor<NotificationSmtpOptions> smtpOptions,
    IOptionsMonitor<AppOptions> appOptions,
    IHostEnvironment env) : IEmailConfigDiagnosticsProvider
{
    public SanitizedEmailConfigDiagnostics GetDiagnostics(string serviceName) =>
        EmailConfigDiagnosticsEvaluator.Evaluate(
            serviceName,
            emailOptions.CurrentValue,
            smtpOptions.CurrentValue,
            appOptions.CurrentValue,
            env.IsProduction());
}

/// <summary>
/// Emits structured, sanitized email configuration diagnostics on startup and whenever the
/// effective configuration fingerprint changes during configuration reload.
/// </summary>
public sealed class EmailConfigDiagnosticsMonitor : IHostedService, IDisposable
{
    private const string BindingErrorSentinel = "__configuration_binding_failed__";
    private readonly string _serviceName;
    private readonly IEmailConfigDiagnosticsProvider _provider;
    private readonly IOptionsMonitor<EmailNotificationOptions> _emailOptions;
    private readonly IOptionsMonitor<NotificationSmtpOptions> _smtpOptions;
    private readonly IOptionsMonitor<AppOptions> _appOptions;
    private readonly ILogger<EmailConfigDiagnosticsMonitor> _logger;
    private readonly object _sync = new();
    private string? _lastLoggedFingerprint;
    private IDisposable? _emailSubscription;
    private IDisposable? _smtpSubscription;
    private IDisposable? _appSubscription;
    private bool _disposed;

    public EmailConfigDiagnosticsMonitor(
        string serviceName,
        IEmailConfigDiagnosticsProvider provider,
        IOptionsMonitor<EmailNotificationOptions> emailOptions,
        IOptionsMonitor<NotificationSmtpOptions> smtpOptions,
        IOptionsMonitor<AppOptions> appOptions,
        ILogger<EmailConfigDiagnosticsMonitor> logger)
    {
        _serviceName = serviceName;
        _provider = provider;
        _emailOptions = emailOptions;
        _smtpOptions = smtpOptions;
        _appOptions = appOptions;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            // Subscribe before evaluating startup state under the same lock so no reload event
            // can slip between initial snapshot emission and listener registration.
            _emailSubscription ??= _emailOptions.OnChange(_ => HandleReload());
            _smtpSubscription ??= _smtpOptions.OnChange(_ => HandleReload());
            _appSubscription ??= _appOptions.OnChange(_ => HandleReload());
            LogStartupCore();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeSubscriptions();
        return Task.CompletedTask;
    }

    public void LogStartup()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            LogStartupCore();
        }
    }

    private void LogStartupCore()
    {
        var diagnostics = _provider.GetDiagnostics(_serviceName);
        _lastLoggedFingerprint = diagnostics.ConfigFingerprint;
        EmitLog("startup", diagnostics);
    }

    public void HandleReload()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            SanitizedEmailConfigDiagnostics diagnostics;
            try
            {
                diagnostics = _provider.GetDiagnostics(_serviceName);
            }
            catch (Exception)
            {
                if (string.Equals(_lastLoggedFingerprint, BindingErrorSentinel, StringComparison.Ordinal))
                {
                    return;
                }

                _lastLoggedFingerprint = BindingErrorSentinel;
                _logger.LogWarning(
                    "Email config diagnostics (reload): service={Service} reason={Reason}",
                    _serviceName,
                    "configuration_binding_failed");
                return;
            }

            if (string.Equals(_lastLoggedFingerprint, diagnostics.ConfigFingerprint, StringComparison.Ordinal))
            {
                return;
            }

            _lastLoggedFingerprint = diagnostics.ConfigFingerprint;
            EmitLog("reload", diagnostics);
        }
    }

    private void EmitLog(string phase, SanitizedEmailConfigDiagnostics d)
    {
        var level = string.Equals(d.Status, nameof(SmtpConfigurationStatus.InvalidConfiguration), StringComparison.Ordinal)
            ? LogLevel.Warning
            : LogLevel.Information;

        _logger.Log(
            level,
            "Email config diagnostics ({EventPhase}): service={Service} status={Status} configSource={ConfigSource} effectiveSecurityMode={EffectiveSecurityMode} credentialMode={CredentialMode} configFingerprint={ConfigFingerprint} invalidSettingKey={InvalidSettingKey}",
            phase,
            d.Service,
            d.Status,
            d.ConfigSource,
            d.EffectiveSecurityMode,
            d.CredentialMode,
            d.ConfigFingerprint,
            d.InvalidSettingKey ?? "none");
    }

    private void DisposeSubscriptions()
    {
        lock (_sync)
        {
            _emailSubscription?.Dispose();
            _emailSubscription = null;
            _smtpSubscription?.Dispose();
            _smtpSubscription = null;
            _appSubscription?.Dispose();
            _appSubscription = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        DisposeSubscriptions();
    }
}

public static class EmailConfigDiagnosticsServiceCollectionExtensions
{
    public static IServiceCollection AddEmailConfigDiagnosticsMonitoring(
        this IServiceCollection services,
        string serviceName)
    {
        services.AddSingleton<IHostedService>(sp => new EmailConfigDiagnosticsMonitor(
            serviceName,
            sp.GetRequiredService<IEmailConfigDiagnosticsProvider>(),
            sp.GetRequiredService<IOptionsMonitor<EmailNotificationOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<NotificationSmtpOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<AppOptions>>(),
            sp.GetRequiredService<ILogger<EmailConfigDiagnosticsMonitor>>()));
        return services;
    }
}
