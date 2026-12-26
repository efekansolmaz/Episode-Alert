using Serilog.Core;
using Serilog.Events;

namespace EpisodeAlert.API.Common;

/// <summary>
/// Redacts bearer-equivalent secrets from request paths before logging.
/// </summary>
public static class RequestPathRedactor
{
    private const string CalendarFeedPrefix = "/api/calendar/feed/";

    public static string Redact(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        if (path.StartsWith(CalendarFeedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = path[CalendarFeedPrefix.Length..];
            if (remainder.Length > 0 && !remainder.Equals("rotate", StringComparison.OrdinalIgnoreCase))
            {
                return remainder.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)
                    ? $"{CalendarFeedPrefix}[redacted].ics"
                    : $"{CalendarFeedPrefix}[redacted]";
            }
        }

        return path;
    }
}

/// <summary>
/// Ensures structured RequestPath properties on all Serilog events (including exceptions and ASP.NET scopes)
/// never retain raw private calendar feed tokens.
/// </summary>
public sealed class SensitivePathRedactionEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Properties.TryGetValue("RequestPath", out var prop) &&
            prop is ScalarValue { Value: string rawPath })
        {
            var redacted = RequestPathRedactor.Redact(rawPath);
            if (!string.Equals(redacted, rawPath, StringComparison.Ordinal))
            {
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("RequestPath", redacted));
            }
        }
    }
}
