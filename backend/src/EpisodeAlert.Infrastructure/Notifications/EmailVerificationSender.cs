using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure.Notifications;

public sealed class EmailVerificationTokenProviderOptions : DataProtectionTokenProviderOptions
{
    public EmailVerificationTokenProviderOptions()
    {
        Name = EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName;
        TokenLifespan = TimeSpan.FromHours(24);
    }
}

/// <summary>
/// Dedicated 24-hour email confirmation token provider isolated from the 1-hour password-reset token provider.
/// </summary>
public sealed class EmailVerificationDataProtectionTokenProvider<TUser>(
    IDataProtectionProvider dataProtectionProvider,
    IOptions<EmailVerificationTokenProviderOptions> options,
    ILogger<DataProtectorTokenProvider<TUser>> logger)
    : DataProtectorTokenProvider<TUser>(dataProtectionProvider, options, logger)
    where TUser : class
{
    public const string ProviderName = "EmailVerification";
}

public sealed class AppPublicUrlProvider(IOptionsMonitor<AppOptions> appOptions) : IAppPublicUrlProvider
{
    public Uri GetPublicBaseUrl()
    {
        var raw = appOptions.CurrentValue.PublicUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(raw) &&
            Uri.TryCreate(raw, UriKind.Absolute, out var parsed) &&
            parsed.Scheme is "http" or "https")
        {
            return parsed;
        }

        return new Uri("http://localhost:8080");
    }
}

/// <summary>
/// Internal sender for email verification messages using the isolated MailKit transport and v14 SMTP circuit breaker.
/// Never logs email addresses, verification tokens, or SMTP transcripts.
/// </summary>
public sealed class EmailVerificationSender(
    UserManager<ApplicationUser> userManager,
    INotificationEmailTransport transport,
    ISmtpCircuitBreaker circuitBreaker,
    IEmailNotificationConfig emailConfig,
    IEmailNotificationRuntimeOptions runtimeOptions,
    NotificationEmailTemplateRenderer renderer,
    IAppPublicUrlProvider publicUrlProvider,
    TimeProvider clock,
    ILogger<EmailVerificationSender> logger) : IEmailVerificationSender
{
    private static readonly TimeSpan ProbeReleaseTimeout = TimeSpan.FromSeconds(3);

    public async Task<EmailVerificationSendResult> SendVerificationEmailAsync(Guid userId, string locale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!emailConfig.Enabled || !emailConfig.IsConfigured)
        {
            return new EmailVerificationSendResult(EmailVerificationSendStatus.Unavailable, emailConfig.AvailabilityReason);
        }

        var user = await userManager.FindByIdAsync(userId.ToString("D"));
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            return new EmailVerificationSendResult(EmailVerificationSendStatus.UserNotFound, "user_not_found");
        }

        if (user.EmailConfirmed)
        {
            return new EmailVerificationSendResult(EmailVerificationSendStatus.AlreadyVerified, "already_verified");
        }

        var now = clock.GetUtcNow();
        var live = await circuitBreaker.GetLiveStateAsync(ct);

        SmtpClosedAdmission? closedAdmission = null;
        SmtpProbeLease? probeLease = null;

        if (live.State == SmtpCircuitBreakerStateKind.Closed)
        {
            closedAdmission = live.CreateClosedAdmission();
        }
        else
        {
            var canProbe = (live.State == SmtpCircuitBreakerStateKind.Open && live.IsCooldownExpired(now)) ||
                           (live.State == SmtpCircuitBreakerStateKind.HalfOpen &&
                            live.IsHalfOpenProbeExpired(now, runtimeOptions.HalfOpenProbeLeaseDuration));
            if (!canProbe)
            {
                return new EmailVerificationSendResult(EmailVerificationSendStatus.Unavailable, "smtp_circuit_open");
            }

            var owner = $"email-verify-probe:{Guid.NewGuid():N}";
            probeLease = await circuitBreaker.TryAcquireHalfOpenProbeAsync(owner, live.ResetEpoch, live.StateGeneration, ct);
            if (probeLease is null)
            {
                return new EmailVerificationSendResult(EmailVerificationSendStatus.Unavailable, "smtp_circuit_open");
            }
        }

        var sent = false;
        try
        {
            var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
            var baseUrl = publicUrlProvider.GetPublicBaseUrl();
            var verifyPath = $"/verify-email?userId={Uri.EscapeDataString(user.Id.ToString("D"))}&token={Uri.EscapeDataString(token)}";
            var verifyUrl = new Uri(baseUrl, verifyPath);
            var normalizedLocale = string.Equals(locale, "tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en";
            var rendered = renderer.RenderVerificationEmail(
                user.DisplayName,
                normalizedLocale,
                verifyUrl,
                runtimeOptions.EmailVerificationTokenLifetime);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Auto-Submitted"] = "auto-generated",
            };
            var request = new EmailMessageRequest(
                user.Email,
                user.DisplayName,
                rendered.Subject,
                rendered.TextBody,
                rendered.HtmlBody,
                $"ea-verify-{user.Id:N}-{Guid.NewGuid():N}@episodealert.local",
                headers);

            var sendResult = await transport.SendAsync(request, ct);
            sent = true;

            if (sendResult.FailureKind == SmtpFailureKind.ConfigurationUnavailable)
            {
                if (probeLease is not null)
                {
                    await SafeReleaseProbeAsync(probeLease);
                }

                return new EmailVerificationSendResult(EmailVerificationSendStatus.Unavailable, sendResult.SafeErrorCode);
            }

            await RecordOutcomeAsync(sendResult, closedAdmission, probeLease);

            if (sendResult.Accepted)
            {
                return new EmailVerificationSendResult(EmailVerificationSendStatus.Sent);
            }

            if (sendResult.IsOperationalFailure)
            {
                return new EmailVerificationSendResult(EmailVerificationSendStatus.Unavailable, sendResult.SafeErrorCode);
            }

            if (sendResult.IsTransientFailure)
            {
                return new EmailVerificationSendResult(EmailVerificationSendStatus.TransientFailure, sendResult.SafeErrorCode);
            }

            return new EmailVerificationSendResult(EmailVerificationSendStatus.PermanentFailure, sendResult.SafeErrorCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!sent && probeLease is not null)
            {
                await SafeReleaseProbeAsync(probeLease);
            }

            throw;
        }
        catch (Exception ex)
        {
            if (!sent && probeLease is not null)
            {
                await SafeReleaseProbeAsync(probeLease);
            }

            logger.LogWarning("Email verification send encountered an unexpected error (error={ErrorType}).", ex.GetType().Name);
            return new EmailVerificationSendResult(EmailVerificationSendStatus.TransientFailure, "verification_send_error");
        }
    }

    private async Task RecordOutcomeAsync(
        SmtpSendResult result,
        SmtpClosedAdmission? closedAdmission,
        SmtpProbeLease? probeLease)
    {
        if (probeLease is not null)
        {
            if (result.ProvesInfraHealth)
            {
                await circuitBreaker.RecordProbeSuccessAsync(probeLease, CancellationToken.None);
            }
            else if (result.IsOperationalFailure || result.IsTransientFailure)
            {
                await circuitBreaker.RecordProbeFailureAsync(
                    probeLease,
                    result.SafeErrorCode ?? "smtp_probe_failed",
                    result.IsOperationalFailure,
                    CancellationToken.None);
            }
            else
            {
                await SafeReleaseProbeAsync(probeLease);
            }

            return;
        }

        if (closedAdmission is null)
        {
            return;
        }

        if (result.Accepted)
        {
            await circuitBreaker.RecordClosedSuccessAsync(closedAdmission, CancellationToken.None);
        }
        else if (result.IsOperationalFailure)
        {
            await circuitBreaker.RecordClosedOperationalFailureAsync(
                closedAdmission,
                result.SafeErrorCode ?? "smtp_operational_failure",
                CancellationToken.None);
        }
        else if (result.IsTransientFailure)
        {
            await circuitBreaker.RecordClosedTransientFailureAsync(
                closedAdmission,
                result.SafeErrorCode ?? "smtp_transient_failure",
                CancellationToken.None);
        }
    }

    private async Task SafeReleaseProbeAsync(SmtpProbeLease lease)
    {
        try
        {
            using var releaseCts = new CancellationTokenSource(ProbeReleaseTimeout);
            await circuitBreaker.ReleaseHalfOpenProbeAsync(lease, releaseCts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release half-open email verification probe lease.");
        }
    }
}
