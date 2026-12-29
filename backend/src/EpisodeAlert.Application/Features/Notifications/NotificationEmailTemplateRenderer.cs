using System.Net;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Features.Notifications;

public sealed record RenderedEmail(string Subject, string TextBody, string HtmlBody);

/// <summary>
/// Deterministic English and Turkish email template renderer producing HTML-encoded HTML + plain-text bodies.
/// Never includes credentials, internal IDs, or unencoded user content.
/// </summary>
public sealed class NotificationEmailTemplateRenderer
{
    public RenderedEmail RenderNotification(
        NotificationType type,
        NotificationPayload payload,
        string locale,
        Uri publicBaseUrl,
        string? unsubscribeUrl = null)
    {
        var tr = string.Equals(locale, "tr", StringComparison.OrdinalIgnoreCase);
        var title = string.IsNullOrWhiteSpace(payload.Title) ? "EpisodeAlert" : payload.Title.Trim();
        var body = string.IsNullOrWhiteSpace(payload.Body) ? string.Empty : payload.Body.Trim();
        var actionUrl = BuildSafeAbsoluteUrl(publicBaseUrl, payload.Url);

        var subject = type switch
        {
            NotificationType.UpcomingReminder => tr
                ? $"Yaklaşan Bölüm: {title}"
                : $"Upcoming Episode: {title}",
            NotificationType.Aired => tr
                ? $"Yayınlandı: {title}"
                : $"Now Aired: {title}",
            NotificationType.ReleaseChanged => tr
                ? $"Yayın Zamanı Değişti: {title}"
                : $"Release Time Changed: {title}",
            NotificationType.Test => tr
                ? "EpisodeAlert Test E-postası"
                : "EpisodeAlert Test Email",
            _ => title,
        };

        var ctaLabel = tr ? "EpisodeAlert'te Görüntüle" : "View in EpisodeAlert";
        var footerLine = tr
            ? "Bu e-postayı EpisodeAlert bildirim tercihleriniz açık olduğu için aldınız."
            : "You received this email because email notifications are enabled in your EpisodeAlert settings.";
        var unsubscribeLabel = tr ? "E-posta bildirimlerinden çık" : "Unsubscribe from email notifications";
        var safeUnsubscribe = NormalizeOptionalAbsoluteUrl(unsubscribeUrl);

        var textLines = new List<string> { title };
        if (body.Length > 0)
        {
            textLines.Add(string.Empty);
            textLines.Add(body);
        }

        if (actionUrl is not null)
        {
            textLines.Add(string.Empty);
            textLines.Add($"{ctaLabel}: {actionUrl}");
        }

        textLines.Add(string.Empty);
        textLines.Add("---");
        textLines.Add(footerLine);
        if (safeUnsubscribe is not null)
        {
            textLines.Add($"{unsubscribeLabel}: {safeUnsubscribe}");
        }

        var encodedTitle = WebUtility.HtmlEncode(title);
        var encodedBody = WebUtility.HtmlEncode(body);
        var encodedCta = WebUtility.HtmlEncode(ctaLabel);
        var encodedFooter = WebUtility.HtmlEncode(footerLine);
        var encodedUnsub = WebUtility.HtmlEncode(unsubscribeLabel);
        var htmlLang = tr ? "tr" : "en";

        var ctaHtml = actionUrl is null
            ? string.Empty
            : $"<p style=\"margin:24px 0;\"><a href=\"{WebUtility.HtmlEncode(actionUrl)}\" style=\"display:inline-block;padding:10px 18px;background:#2563eb;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;\">{encodedCta}</a></p>";

        var bodyHtml = encodedBody.Length == 0
            ? string.Empty
            : $"<p style=\"margin:12px 0;color:#334155;font-size:15px;line-height:1.5;\">{encodedBody}</p>";

        var unsubHtml = safeUnsubscribe is null
            ? string.Empty
            : $"<p style=\"margin:8px 0 0;\"><a href=\"{WebUtility.HtmlEncode(safeUnsubscribe)}\" style=\"color:#64748b;\">{encodedUnsub}</a></p>";

        var html =
            $"<!DOCTYPE html><html lang=\"{htmlLang}\"><head><meta charset=\"utf-8\" /><title>{WebUtility.HtmlEncode(subject)}</title></head>" +
            $"<body style=\"font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:#f8fafc;margin:0;padding:24px;\">" +
            $"<div style=\"max-width:560px;margin:0 auto;background:#ffffff;border:1px solid #e2e8f0;border-radius:10px;padding:24px;\">" +
            $"<h1 style=\"margin:0 0 8px;font-size:20px;color:#0f172a;\">{encodedTitle}</h1>" +
            bodyHtml +
            ctaHtml +
            $"<hr style=\"border:none;border-top:1px solid #e2e8f0;margin:24px 0 16px;\" />" +
            $"<p style=\"margin:0;font-size:12px;color:#64748b;\">{encodedFooter}</p>" +
            unsubHtml +
            $"</div></body></html>";

        return new RenderedEmail(subject, string.Join("\n", textLines), html);
    }

    public RenderedEmail RenderVerificationEmail(
        string? displayName,
        string locale,
        Uri verificationUrl,
        TimeSpan tokenLifetime)
    {
        ArgumentNullException.ThrowIfNull(verificationUrl);
        var tr = string.Equals(locale, "tr", StringComparison.OrdinalIgnoreCase);
        var safeName = string.IsNullOrWhiteSpace(displayName)
            ? (tr ? "Merhaba" : "Hello")
            : (tr ? $"Merhaba {displayName.Trim()}" : $"Hello {displayName.Trim()}");
        var hours = Math.Max(1, (int)Math.Round(tokenLifetime.TotalHours));

        var subject = tr
            ? "EpisodeAlert e-posta adresinizi doğrulayın"
            : "Verify your EpisodeAlert email address";
        var intro = tr
            ? "E-posta bildirimlerini etkinleştirmek için lütfen e-posta adresinizi doğrulayın."
            : "Please verify your email address to enable email notifications on EpisodeAlert.";
        var ctaLabel = tr ? "E-posta Adresini Doğrula" : "Verify Email Address";
        var expiryLine = tr
            ? $"Bu doğrulama bağlantısı {hours} saat içinde sona erecektir."
            : $"This verification link expires in {hours} hour{(hours == 1 ? string.Empty : "s")}.";
        var ignoreLine = tr
            ? "Bu isteği siz yapmadıysanız bu e-postayı güvenle yok sayabilirsiniz."
            : "If you did not request this email, you can safely ignore it.";

        var urlText = verificationUrl.ToString();
        var text = string.Join(
            "\n",
            [
                safeName + ",",
                string.Empty,
                intro,
                string.Empty,
                $"{ctaLabel}: {urlText}",
                string.Empty,
                expiryLine,
                ignoreLine,
            ]);

        var htmlLang = tr ? "tr" : "en";
        var html =
            $"<!DOCTYPE html><html lang=\"{htmlLang}\"><head><meta charset=\"utf-8\" /><title>{WebUtility.HtmlEncode(subject)}</title></head>" +
            $"<body style=\"font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:#f8fafc;margin:0;padding:24px;\">" +
            $"<div style=\"max-width:560px;margin:0 auto;background:#ffffff;border:1px solid #e2e8f0;border-radius:10px;padding:24px;\">" +
            $"<h1 style=\"margin:0 0 12px;font-size:20px;color:#0f172a;\">{WebUtility.HtmlEncode(subject)}</h1>" +
            $"<p style=\"margin:0 0 12px;color:#334155;font-size:15px;line-height:1.5;\">{WebUtility.HtmlEncode(safeName)},</p>" +
            $"<p style=\"margin:0 0 20px;color:#334155;font-size:15px;line-height:1.5;\">{WebUtility.HtmlEncode(intro)}</p>" +
            $"<p style=\"margin:0 0 20px;\"><a href=\"{WebUtility.HtmlEncode(urlText)}\" style=\"display:inline-block;padding:10px 18px;background:#2563eb;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;\">{WebUtility.HtmlEncode(ctaLabel)}</a></p>" +
            $"<p style=\"margin:0 0 8px;color:#64748b;font-size:13px;\">{WebUtility.HtmlEncode(expiryLine)}</p>" +
            $"<p style=\"margin:0;color:#64748b;font-size:13px;\">{WebUtility.HtmlEncode(ignoreLine)}</p>" +
            $"</div></body></html>";

        return new RenderedEmail(subject, text, html);
    }

    private static string? BuildSafeAbsoluteUrl(Uri baseUrl, string? relativeOrPath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrPath))
        {
            return null;
        }

        var trimmed = relativeOrPath.Trim();
        if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        return Uri.TryCreate(baseUrl, trimmed, out var combined) &&
               combined.Scheme is "http" or "https"
            ? combined.ToString()
            : null;
    }

    private static string? NormalizeOptionalAbsoluteUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        return Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri) &&
               uri.Scheme is "http" or "https"
            ? uri.ToString()
            : null;
    }
}
