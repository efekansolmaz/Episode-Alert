using System.Net.Sockets;
using System.Text.RegularExpressions;
using EpisodeAlert.Application.Features.Notifications;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.Infrastructure.Notifications;

internal enum SmtpOperationStage
{
    Unknown = 0,
    Connect = 1,
    Authenticate = 2,
    Send = 3,
}

/// <summary>
/// Pure, deterministic classifier mapping SMTP/TLS/network exceptions to structured outcomes.
/// Never copies raw SMTP response banners, hostnames, credentials, or recipient addresses into output strings.
/// </summary>
internal static partial class SmtpFailureClassifier
{
    private static readonly HashSet<string> RecipientPermanentEnhancedCodes = new(StringComparer.Ordinal)
    {
        "5.1.1", // Bad destination mailbox address
        "5.1.2", // Bad destination system address
        "5.1.3", // Bad destination mailbox address syntax
        "5.1.6", // Destination mailbox has moved, no forwarding address
        "5.1.10", // Recipient address has null MX
        "5.2.1", // Mailbox disabled, not accepting messages
    };

    private static readonly HashSet<string> SenderOrRelayPolicyEnhancedCodes = new(StringComparer.Ordinal)
    {
        "5.1.7", // Bad sender mailbox address syntax
        "5.1.8", // Bad sender system address
    };

    private static readonly string[] PolicyOrRelayKeywords =
    [
        "relay",
        "blacklist",
        "blocklist",
        "dnsbl",
        "rbl",
        "spam",
        "policy",
        "spf",
        "dkim",
        "dmarc",
        "reputation",
        "not permitted",
        "unauthorized",
        "authentication",
        "client host",
        "blocked",
        "denied",
    ];

    private static readonly string[] RecipientPermanentKeywords =
    [
        "user unknown",
        "no such user",
        "unknown user",
        "mailbox unavailable",
        "mailbox not found",
        "does not exist",
        "invalid recipient",
        "no such recipient",
        "mailbox disabled",
        "account disabled",
        "not found",
        "bad destination",
        "user not local",
    ];

    public static SmtpSendResult ClassifyException(
        Exception ex,
        bool callerCancelled,
        SmtpOperationStage stage = SmtpOperationStage.Unknown,
        SecureSocketOptions secureSocketOptions = SecureSocketOptions.None)
    {
        if (callerCancelled && ex is OperationCanceledException)
        {
            return new SmtpSendResult(false, SmtpFailureKind.CallerCancelled, "caller_cancelled", "caller_cancelled");
        }

        if (ex is OperationCanceledException or TimeoutException)
        {
            return new SmtpSendResult(false, SmtpFailureKind.TransientTimeout, "smtp_timeout", "smtp_timeout");
        }

        if (ex is AuthenticationException)
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.OperationalAuthFailure,
                "smtp_auth_failed",
                "smtp_auth_failed");
        }

        if (ex is SslHandshakeException or System.Security.Authentication.AuthenticationException)
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.OperationalTlsFailure,
                "smtp_tls_failed",
                "smtp_tls_failed");
        }

        if (ex is NotSupportedException &&
            stage == SmtpOperationStage.Connect &&
            secureSocketOptions == SecureSocketOptions.StartTls)
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.OperationalTlsFailure,
                "smtp_tls_not_supported",
                "smtp_tls_not_supported");
        }

        if (ex is SmtpCommandException cmdEx)
        {
            return ClassifySmtpCommand(cmdEx.ErrorCode, (int)cmdEx.StatusCode, cmdEx.Message);
        }

        if (ex is SmtpProtocolException)
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.TransientSmtpFailure,
                "smtp_protocol_error",
                "smtp_protocol_error");
        }

        if (ex is SocketException or IOException)
        {
            return new SmtpSendResult(
                false,
                SmtpFailureKind.TransientNetworkFailure,
                "smtp_network_error",
                "smtp_network_error");
        }

        // Unrecognized unexpected exceptions fail safe as transient so they never poison recipient bounce counters.
        return new SmtpSendResult(
            false,
            SmtpFailureKind.TransientSmtpFailure,
            "smtp_unexpected_error",
            "smtp_unexpected_error");
    }

    internal static SmtpSendResult ClassifySmtpCommand(SmtpErrorCode errorCode, int statusCode, string? responseMessage)
    {
        var enhanced = ExtractEnhancedStatusCode(responseMessage);

        // 1. Transient 4xx or 4.x.x enhanced code.
        if (statusCode is >= 400 and < 500 || (enhanced is not null && enhanced.StartsWith("4.", StringComparison.Ordinal)))
        {
            var code = statusCode is >= 400 and < 500 ? $"smtp_transient_{statusCode}" : "smtp_transient_4xx";
            return new SmtpSendResult(false, SmtpFailureKind.TransientSmtpFailure, code, code);
        }

        // 2. Authentication failures (explicit 530/534/535/538 or 5.7.8/5.7.9).
        if (enhanced is "5.7.8" or "5.7.9" || statusCode is 534 or 535 or 538)
        {
            var code = $"smtp_{statusCode}_auth_failed";
            return new SmtpSendResult(false, SmtpFailureKind.OperationalAuthFailure, code, code);
        }

        // 3. TLS required / STARTTLS failure (530 or 5.7.0 mentioning TLS/STARTTLS).
        if (statusCode == 530)
        {
            var isTls = responseMessage is not null &&
                        (responseMessage.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase) ||
                         responseMessage.Contains("TLS", StringComparison.OrdinalIgnoreCase) ||
                         responseMessage.Contains("encryption", StringComparison.OrdinalIgnoreCase));
            return isTls
                ? new SmtpSendResult(false, SmtpFailureKind.OperationalTlsFailure, "smtp_530_tls_required", "smtp_530_tls_required")
                : new SmtpSendResult(false, SmtpFailureKind.OperationalAuthFailure, "smtp_530_auth_required", "smtp_530_auth_required");
        }

        if (enhanced == "5.7.0" &&
            responseMessage is not null &&
            (responseMessage.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase) ||
             responseMessage.Contains("TLS", StringComparison.OrdinalIgnoreCase)))
        {
            return new SmtpSendResult(false, SmtpFailureKind.OperationalTlsFailure, "smtp_tls_required", "smtp_tls_required");
        }

        // 4. Sender/relay/reputation/policy rejections (never blame recipient).
        if (errorCode == SmtpErrorCode.SenderNotAccepted ||
            (enhanced is not null && (SenderOrRelayPolicyEnhancedCodes.Contains(enhanced) || enhanced.StartsWith("5.7.", StringComparison.Ordinal))))
        {
            var suffix = enhanced is not null ? enhanced.Replace('.', '_') : statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var code = $"smtp_policy_{suffix}";
            return new SmtpSendResult(false, SmtpFailureKind.OperationalSenderOrRelayPolicyFailure, code, code);
        }

        // 5. Genuine recipient-specific permanent bounces.
        if (errorCode == SmtpErrorCode.RecipientNotAccepted)
        {
            if (enhanced is not null && RecipientPermanentEnhancedCodes.Contains(enhanced))
            {
                var code = $"smtp_recipient_permanent_{statusCode}_{enhanced.Replace('.', '_')}";
                return new SmtpSendResult(false, SmtpFailureKind.RecipientPermanentFailure, code, code);
            }

            // Without an enhanced status code, never blindly blame the recipient for bare 550/551/553 rejections.
            if (enhanced is null && statusCode is 550 or 551 or 553)
            {
                if (ContainsAnyKeyword(responseMessage, PolicyOrRelayKeywords))
                {
                    var policyCode = $"smtp_policy_{statusCode}";
                    return new SmtpSendResult(false, SmtpFailureKind.OperationalSenderOrRelayPolicyFailure, policyCode, policyCode);
                }

                if (ContainsAnyKeyword(responseMessage, RecipientPermanentKeywords))
                {
                    var code = $"smtp_recipient_permanent_{statusCode}";
                    return new SmtpSendResult(false, SmtpFailureKind.RecipientPermanentFailure, code, code);
                }
            }

            // Any other RCPT TO 5xx (e.g., ambiguous bare 550/554, 5.2.2 mailbox full, 5.4.x, 5.6.x) is treated safely as message/ambiguous 5xx.
            var ambiguousCode = $"smtp_ambiguous_{statusCode}";
            return new SmtpSendResult(false, SmtpFailureKind.MessageOrAmbiguous5xx, ambiguousCode, ambiguousCode);
        }

        // 6. MailFrom/Unexpected command 550/554 rejections indicate sender/server policy rather than recipient.
        if (errorCode == SmtpErrorCode.UnexpectedStatusCode && statusCode is 550 or 554)
        {
            var code = $"smtp_policy_{statusCode}";
            return new SmtpSendResult(false, SmtpFailureKind.OperationalSenderOrRelayPolicyFailure, code, code);
        }

        // 7. Message-level or ambiguous 5xx (552 size limit, 554 DATA rejection, 5.6.x, etc.).
        if (statusCode is >= 500 and < 600)
        {
            var code = $"smtp_message_or_ambiguous_{statusCode}";
            return new SmtpSendResult(false, SmtpFailureKind.MessageOrAmbiguous5xx, code, code);
        }

        return new SmtpSendResult(false, SmtpFailureKind.TransientSmtpFailure, "smtp_unknown_error", "smtp_unknown_error");
    }

    private static bool ContainsAnyKeyword(string? message, string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        foreach (var keyword in keywords)
        {
            if (message.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? ExtractEnhancedStatusCode(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var match = EnhancedCodeRegex().Match(message);
        return match.Success ? match.Groups[1].Value : null;
    }

    // Numeric/dot negative lookarounds prevent matching substrings inside IPv4 addresses (e.g., "5.1.1.2").
    [GeneratedRegex(@"(?<![\d.])([245]\.\d{1,3}\.\d{1,3})(?![\d.])", RegexOptions.CultureInvariant)]
    private static partial Regex EnhancedCodeRegex();
}
