using System.Net.Mail;
using EpisodeAlert.Application.Features.Notifications;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MailKitSmtpClient = MailKit.Net.Smtp.SmtpClient;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.Infrastructure.Notifications;

internal interface IMailKitSmtpClient : IAsyncDisposable
{
    int Timeout { get; set; }
    bool IsConnected { get; }
    Task ConnectAsync(string host, int port, SecureSocketOptions options, CancellationToken cancellationToken);
    Task AuthenticateAsync(string userName, string password, CancellationToken cancellationToken);
    Task SendAsync(MimeMessage message, CancellationToken cancellationToken);
    Task DisconnectAsync(bool quit, CancellationToken cancellationToken);
}

internal interface IMailKitSmtpClientFactory
{
    IMailKitSmtpClient Create();
}

internal sealed class MailKitSmtpClientFactory : IMailKitSmtpClientFactory
{
    public IMailKitSmtpClient Create() => new MailKitSmtpClientAdapter();

    private sealed class MailKitSmtpClientAdapter : IMailKitSmtpClient
    {
        // ProtocolLogger is intentionally never attached to prevent leaking credentials, addresses, or wire transcripts.
        private readonly MailKitSmtpClient _inner = new();

        public int Timeout
        {
            get => _inner.Timeout;
            set => _inner.Timeout = value;
        }

        public bool IsConnected => _inner.IsConnected;

        public Task ConnectAsync(string host, int port, SecureSocketOptions options, CancellationToken cancellationToken) =>
            _inner.ConnectAsync(host, port, options, cancellationToken);

        public Task AuthenticateAsync(string userName, string password, CancellationToken cancellationToken) =>
            _inner.AuthenticateAsync(userName, password, cancellationToken);

        public async Task SendAsync(MimeMessage message, CancellationToken cancellationToken) =>
            _ = await _inner.SendAsync(FormatOptions.Default, new SendRequest(message), cancellationToken);

        public Task DisconnectAsync(bool quit, CancellationToken cancellationToken) =>
            _inner.DisconnectAsync(quit, cancellationToken);

        public ValueTask DisposeAsync()
        {
            _inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// MailKit-based SMTP transport for notification and verification emails.
/// Strictly isolated from password-reset <c>EmailSender</c>. Never logs PII, credentials, or SMTP transcripts.
/// </summary>
public sealed class MailKitNotificationEmailTransport : INotificationEmailTransport
{
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(2);

    private readonly IOptionsMonitor<NotificationSmtpOptions> _smtpOptions;
    private readonly IEmailNotificationRuntimeOptions _runtimeOptions;
    private readonly IHostEnvironment _env;
    private readonly IMailKitSmtpClientFactory _clientFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<MailKitNotificationEmailTransport> _logger;

    internal MailKitNotificationEmailTransport(
        IOptionsMonitor<NotificationSmtpOptions> smtpOptions,
        IEmailNotificationRuntimeOptions runtimeOptions,
        IHostEnvironment env,
        IMailKitSmtpClientFactory clientFactory,
        TimeProvider clock,
        ILogger<MailKitNotificationEmailTransport> logger)
    {
        _smtpOptions = smtpOptions;
        _runtimeOptions = runtimeOptions;
        _env = env;
        _clientFactory = clientFactory;
        _clock = clock;
        _logger = logger;
    }

    public async Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var smtp = _smtpOptions.CurrentValue;
        var validation = smtp.ValidateConfiguration(_env.IsProduction());
        if (validation.Status != SmtpConfigurationStatus.Configured)
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.ConfigurationUnavailable,
                "smtp_not_configured",
                "smtp_not_configured");
        }

        if (!MailboxAddress.TryParse(message.ToAddress.Trim(), out var recipient))
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.RecipientPermanentFailure,
                "invalid_recipient_address",
                "invalid_recipient_address");
        }

        if (!string.IsNullOrWhiteSpace(message.ToDisplayName))
        {
            recipient.Name = message.ToDisplayName.Trim();
        }

        var mime = BuildMimeMessage(smtp, message, recipient);
        var isProduction = _env.IsProduction();
        if (!smtp.TryResolveEffectivePassword(out var effectivePassword, out _))
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.ConfigurationUnavailable,
                "smtp_invalid_configuration",
                "smtp_invalid_configuration");
        }

        var secureSocketOptions = ResolveSecureSocketOptions(smtp, isProduction);
        var shouldAuthenticate = ResolveUseAuthentication(smtp, effectivePassword);

        var opTimeoutMs = (int)Math.Clamp(_runtimeOptions.SmtpOperationTimeout.TotalMilliseconds, 1_000, 60_000);
        using var messageTimeoutCts = new CancellationTokenSource(_runtimeOptions.PerMessageTimeout, _clock);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, messageTimeoutCts.Token);

        await using var client = _clientFactory.Create();
        client.Timeout = opTimeoutMs;

        var stage = SmtpOperationStage.Unknown;
        try
        {
            stage = SmtpOperationStage.Connect;
            await client.ConnectAsync(smtp.Host!.Trim(), smtp.Port, secureSocketOptions, linkedCts.Token);
            if (shouldAuthenticate)
            {
                stage = SmtpOperationStage.Authenticate;
                await client.AuthenticateAsync(smtp.User!.Trim(), effectivePassword!, linkedCts.Token);
            }

            stage = SmtpOperationStage.Send;
            await client.SendAsync(mime, linkedCts.Token);
            return SmtpSendResult.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var result = SmtpFailureClassifier.ClassifyException(
                ex,
                callerCancelled: ct.IsCancellationRequested,
                stage,
                secureSocketOptions);
            _logger.LogWarning(
                "Notification email SMTP send failed (kind={FailureKind}, code={ErrorCode}).",
                result.FailureKind,
                result.SafeErrorCode);
            return result;
        }
        finally
        {
            await TryDisconnectQuietlyAsync(client);
        }
    }

    private async Task TryDisconnectQuietlyAsync(IMailKitSmtpClient client)
    {
        if (!client.IsConnected)
        {
            return;
        }

        try
        {
            using var disconnectCts = new CancellationTokenSource(DisconnectTimeout);
            await client.DisconnectAsync(quit: true, disconnectCts.Token);
        }
        catch (Exception)
        {
            // Never allow disconnect/QUIT errors to mask a committed 250 OK or classified SMTP failure.
        }
    }

    private static MimeMessage BuildMimeMessage(NotificationSmtpOptions smtp, EmailMessageRequest request, MailboxAddress recipient)
    {
        var parsedFrom = new MailAddress(smtp.From.Trim());
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(parsedFrom.DisplayName, parsedFrom.Address));
        mime.To.Add(recipient);
        mime.Subject = request.Subject;
        mime.MessageId = request.MessageId.Trim().Trim('<', '>');

        if (request.Headers is not null)
        {
            foreach (var (name, value) in request.Headers)
            {
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value))
                {
                    mime.Headers.Replace(name, value);
                }
            }
        }

        var builder = new BodyBuilder
        {
            TextBody = request.TextBody,
            HtmlBody = request.HtmlBody,
        };
        mime.Body = builder.ToMessageBody();
        return mime;
    }

    internal static SecureSocketOptions ResolveSecureSocketOptions(NotificationSmtpOptions smtp, bool isProduction = false)
    {
        if (!smtp.TryResolveEffectiveSecurityMode(out var effectiveMode))
        {
            return isProduction
                ? (smtp.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls)
                : SecureSocketOptions.Auto;
        }

        if (isProduction && effectiveMode is SmtpSecurityMode.None or SmtpSecurityMode.Auto)
        {
            throw new InvalidOperationException("Insecure SMTP SecurityMode is prohibited in Production.");
        }

        return effectiveMode switch
        {
            SmtpSecurityMode.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurityMode.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurityMode.None => SecureSocketOptions.None,
            _ => SecureSocketOptions.Auto,
        };
    }

    private static bool ResolveUseAuthentication(NotificationSmtpOptions smtp, string? effectivePassword)
    {
        if (smtp.UseAuthentication is { } explicitAuth)
        {
            return explicitAuth;
        }

        return !string.IsNullOrWhiteSpace(smtp.User) && !string.IsNullOrWhiteSpace(effectivePassword);
    }
}
