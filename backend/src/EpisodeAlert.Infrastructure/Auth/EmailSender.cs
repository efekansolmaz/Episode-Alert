using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure.Auth;

public sealed class SmtpOptions
{
    public const string Section = "Smtp";
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "EpisodeAlert <no-reply@episodealert.local>";
    public bool EnableSsl { get; set; } = true;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host);
}

/// <summary>Sends email via SMTP when configured; otherwise logs the message in Development only.</summary>
public sealed class EmailSender(IOptions<SmtpOptions> options, IHostEnvironment env, ILogger<EmailSender> logger) : IEmailSender
{
    public const int SendTimeoutMs = 10_000;

    public async Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.IsConfigured)
        {
            if (env.IsDevelopment() || env.IsEnvironment("Testing") || env.IsEnvironment("E2E"))
                logger.LogWarning("SMTP not configured. Email to {To} — {Subject}: {Body}", to, subject, htmlBody);
            else
                logger.LogError("SMTP not configured; email '{Subject}' could not be sent.", subject);
            return;
        }

        using var message = new MailMessage
        {
            From = ParseFromAddress(o.From),
            Subject = subject,
            Body = htmlBody,
            IsBodyHtml = true,
        };
        message.To.Add(to);
        using var client = new SmtpClient(o.Host, o.Port)
        {
            EnableSsl = o.EnableSsl,
            Timeout = SendTimeoutMs,
        };
        if (!string.IsNullOrEmpty(o.User)) client.Credentials = new NetworkCredential(o.User, o.Password);

        await SendCoreAsync(async token =>
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(SendTimeoutMs));
            await client.SendMailAsync(message, timeoutCts.Token);
        }, subject, ct);
    }

    internal async Task SendCoreAsync(Func<CancellationToken, Task> deliverAsync, string subject, CancellationToken ct)
    {
        try
        {
            await deliverAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to send email '{Subject}'", subject);
        }
    }

    internal static MailAddress ParseFromAddress(string from)
    {
        if (string.IsNullOrWhiteSpace(from) || !MailAddress.TryCreate(from.Trim(), out var parsed))
        {
            throw new InvalidOperationException("Smtp:From must be a valid email address.");
        }

        return string.IsNullOrWhiteSpace(parsed.DisplayName)
            ? new MailAddress(parsed.Address, "EpisodeAlert")
            : parsed;
    }
}
