using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace EpisodeAlert.API.Common;

/// <summary>
/// Redacts bearer-equivalent secrets from request paths and query strings before logging.
/// </summary>
public static class RequestPathRedactor
{
    private const string CalendarFeedPrefix = "/api/calendar/feed/";
    private const string UnsubscribePrefix = "/api/notifications/email/unsubscribe/";

    public static string Redact(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        var queryIndex = path.IndexOf('?');
        var pathPart = queryIndex >= 0 ? path[..queryIndex] : path;
        var queryPart = queryIndex >= 0 ? RedactQueryString(path[queryIndex..]) : string.Empty;

        if (pathPart.StartsWith(CalendarFeedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = pathPart[CalendarFeedPrefix.Length..];
            if (remainder.Length > 0 && !remainder.Equals("rotate", StringComparison.OrdinalIgnoreCase))
            {
                var redacted = remainder.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)
                    ? $"{CalendarFeedPrefix}[redacted].ics"
                    : $"{CalendarFeedPrefix}[redacted]";
                return redacted + queryPart;
            }
        }

        if (pathPart.StartsWith(UnsubscribePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = pathPart[UnsubscribePrefix.Length..];
            if (remainder.Length > 0 && !remainder.Equals("one-click", StringComparison.OrdinalIgnoreCase))
            {
                return $"{UnsubscribePrefix}[redacted]{queryPart}";
            }
        }

        return pathPart + queryPart;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string RedactQueryString(string? query)
    {
        if (string.IsNullOrEmpty(query)) return string.Empty;

        var fragmentIndex = query.IndexOf('#');
        var mainPart = fragmentIndex >= 0 ? query[..fragmentIndex] : query;
        var fragmentPart = fragmentIndex >= 0 ? query[fragmentIndex..] : string.Empty;

        var hasLeadingQuestionMark = mainPart.StartsWith('?');
        var body = hasLeadingQuestionMark ? mainPart[1..] : mainPart;
        if (body.Length == 0)
        {
            return query;
        }

        var segments = body.Split('&');
        var changed = false;
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var eqIndex = segment.IndexOf('=');
            if (eqIndex < 0)
            {
                continue;
            }

            var rawKey = segment[..eqIndex];
            // Fail closed on undecodable keys so malformed percent-encoding cannot bypass token redaction.
            if (!TryDecodeQueryKey(rawKey, out var decodedKey) ||
                string.Equals(decodedKey, "token", StringComparison.OrdinalIgnoreCase))
            {
                var replacement = $"{rawKey}=[redacted]";
                if (!string.Equals(segment, replacement, StringComparison.Ordinal))
                {
                    segments[i] = replacement;
                    changed = true;
                }
            }
        }

        if (!changed)
        {
            return query;
        }

        var rebuilt = string.Join('&', segments);
        return (hasLeadingQuestionMark ? "?" + rebuilt : rebuilt) + fragmentPart;
    }

    private static bool TryDecodeQueryKey(string rawKey, out string decodedKey)
    {
        if (rawKey.IndexOfAny(['%', '+']) < 0)
        {
            decodedKey = rawKey;
            return true;
        }

        var bytes = new List<byte>(rawKey.Length);
        for (var i = 0; i < rawKey.Length; i++)
        {
            var ch = rawKey[i];
            if (ch == '+')
            {
                bytes.Add((byte)' ');
            }
            else if (ch == '%')
            {
                if (i + 2 >= rawKey.Length ||
                    !TryParseHexNibble(rawKey[i + 1], out var hi) ||
                    !TryParseHexNibble(rawKey[i + 2], out var lo))
                {
                    decodedKey = string.Empty;
                    return false;
                }

                bytes.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else if (ch <= 0x7F)
            {
                bytes.Add((byte)ch);
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(rawKey, i, 1));
            }
        }

        try
        {
            decodedKey = StrictUtf8.GetString(bytes.ToArray());
            return true;
        }
        catch (DecoderFallbackException)
        {
            decodedKey = string.Empty;
            return false;
        }
    }

    private static bool TryParseHexNibble(char ch, out int value)
    {
        if (ch is >= '0' and <= '9')
        {
            value = ch - '0';
            return true;
        }

        if (ch is >= 'a' and <= 'f')
        {
            value = ch - 'a' + 10;
            return true;
        }

        if (ch is >= 'A' and <= 'F')
        {
            value = ch - 'A' + 10;
            return true;
        }

        value = 0;
        return false;
    }
}

/// <summary>
/// Ensures structured Path, RequestPath, QueryString, PathAndQuery, and RawTarget properties on all Serilog events
/// (including exceptions and ASP.NET scopes) never retain raw private calendar feed tokens, verification tokens, or unsubscribe tokens.
/// </summary>
public sealed class SensitivePathRedactionEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        RedactProperty(logEvent, propertyFactory, "Path", RequestPathRedactor.Redact);
        RedactProperty(logEvent, propertyFactory, "RequestPath", RequestPathRedactor.Redact);
        RedactProperty(logEvent, propertyFactory, "QueryString", RequestPathRedactor.RedactQueryString);
        RedactProperty(logEvent, propertyFactory, "PathAndQuery", RequestPathRedactor.Redact);
        RedactProperty(logEvent, propertyFactory, "RawTarget", RequestPathRedactor.Redact);
    }

    private static void RedactProperty(
        LogEvent logEvent,
        ILogEventPropertyFactory propertyFactory,
        string propertyName,
        Func<string?, string> redact)
    {
        if (logEvent.Properties.TryGetValue(propertyName, out var prop) &&
            prop is ScalarValue { Value: string rawValue })
        {
            var redacted = redact(rawValue);
            if (!string.Equals(redacted, rawValue, StringComparison.Ordinal))
            {
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(propertyName, redacted));
            }
        }
    }
}
