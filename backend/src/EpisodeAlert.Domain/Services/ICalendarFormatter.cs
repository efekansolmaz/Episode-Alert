using System.Globalization;
using System.Text;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Services;

public sealed record ICalendarEvent(
    Guid EpisodeId,
    string ShowTitle,
    ShowType ShowType,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeTitle,
    int? RuntimeMinutes,
    DateTimeOffset ScheduledAtUtc,
    DateOnly ReleaseDateUtc,
    bool IsTimeKnown,
    ReleaseStatus Status,
    string CountryCode,
    string? PlatformName);

/// <summary>
/// Pure RFC 5545 iCalendar generator with UTF-8 octet-aware 75-byte line folding and text escaping.
/// </summary>
public static class ICalendarFormatter
{
    public const int MaxOctetsPerLine = 75;
    private const string CrLf = "\r\n";

    public static string Render(
        IEnumerable<ICalendarEvent> events,
        DateTimeOffset generatedAtUtc,
        string calendarName = "EpisodeAlert")
    {
        var sb = new StringBuilder(1024);
        AppendFoldedLine(sb, "BEGIN:VCALENDAR");
        AppendFoldedLine(sb, "VERSION:2.0");
        AppendFoldedLine(sb, "PRODID:-//EpisodeAlert//Release Calendar//EN");
        AppendFoldedLine(sb, "CALSCALE:GREGORIAN");
        AppendFoldedLine(sb, "METHOD:PUBLISH");
        AppendFoldedLine(sb, $"X-WR-CALNAME:{EscapeText(calendarName)}");
        AppendFoldedLine(sb, "X-WR-TIMEZONE:UTC");
        AppendFoldedLine(sb, "REFRESH-INTERVAL;VALUE=DURATION:PT1H");
        AppendFoldedLine(sb, "X-PUBLISHED-TTL:PT1H");

        var dtStamp = FormatUtcTimestamp(generatedAtUtc);

        foreach (var ev in events)
        {
            if (ev.IsTimeKnown ? ev.ScheduledAtUtc == default : ev.ReleaseDateUtc == default)
            {
                continue;
            }

            AppendFoldedLine(sb, "BEGIN:VEVENT");
            AppendFoldedLine(sb, $"UID:episode-{ev.EpisodeId:D}@episodealert.app");
            AppendFoldedLine(sb, $"DTSTAMP:{dtStamp}");

            if (ev.IsTimeKnown)
            {
                var startUtc = ev.ScheduledAtUtc.ToUniversalTime();
                var durationMinutes = ev.RuntimeMinutes is > 0 ? ev.RuntimeMinutes.Value : 60;
                var endUtc = startUtc.AddMinutes(durationMinutes);
                AppendFoldedLine(sb, $"DTSTART:{FormatUtcTimestamp(startUtc)}");
                AppendFoldedLine(sb, $"DTEND:{FormatUtcTimestamp(endUtc)}");
            }
            else
            {
                var startDate = ev.ReleaseDateUtc;
                var endDate = startDate.AddDays(1);
                AppendFoldedLine(sb, $"DTSTART;VALUE=DATE:{FormatDate(startDate)}");
                AppendFoldedLine(sb, $"DTEND;VALUE=DATE:{FormatDate(endDate)}");
            }

            var code = $"S{ev.SeasonNumber:D2}E{ev.EpisodeNumber:D2}";
            var summary = string.IsNullOrWhiteSpace(ev.EpisodeTitle)
                ? $"{ev.ShowTitle} {code}"
                : $"{ev.ShowTitle} {code} - {ev.EpisodeTitle.Trim()}";
            AppendFoldedLine(sb, $"SUMMARY:{EscapeText(summary)}");

            var descriptionParts = new List<string>(4) { $"{ev.ShowTitle} ({code})" };
            if (!string.IsNullOrWhiteSpace(ev.EpisodeTitle))
            {
                descriptionParts.Add($"Episode: {ev.EpisodeTitle.Trim()}");
            }
            if (!string.IsNullOrWhiteSpace(ev.PlatformName))
            {
                descriptionParts.Add($"Platform: {ev.PlatformName.Trim()}");
            }
            if (!string.IsNullOrWhiteSpace(ev.CountryCode))
            {
                descriptionParts.Add($"Region: {ev.CountryCode.Trim().ToUpperInvariant()}");
            }
            AppendFoldedLine(sb, $"DESCRIPTION:{EscapeText(string.Join("\n", descriptionParts))}");

            var icalStatus = ev.Status is ReleaseStatus.Delayed or ReleaseStatus.Unknown
                ? "TENTATIVE"
                : "CONFIRMED";
            AppendFoldedLine(sb, $"STATUS:{icalStatus}");

            var category = ev.ShowType == ShowType.Anime ? "ANIME" : "TV";
            AppendFoldedLine(sb, $"CATEGORIES:{category}");
            AppendFoldedLine(sb, "END:VEVENT");
        }

        AppendFoldedLine(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    public static string EscapeText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length + 8);
        foreach (var ch in normalized)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case ';': sb.Append(@"\;"); break;
                case ',': sb.Append(@"\,"); break;
                case '\n': sb.Append(@"\n"); break;
                default:
                    if (ch >= 0x20 || ch == '\t')
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Folds a content line per RFC 5545 Section 3.1 so no line exceeds 75 UTF-8 octets,
    /// without splitting surrogate pairs or multi-byte UTF-8 sequences.
    /// </summary>
    public static string FoldLine(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= MaxOctetsPerLine)
        {
            return line;
        }

        var sb = new StringBuilder(line.Length + 16);
        var currentOctets = 0;

        foreach (var rune in line.EnumerateRunes())
        {
            var runeOctets = rune.Utf8SequenceLength;
            if (currentOctets + runeOctets > MaxOctetsPerLine && currentOctets > 0)
            {
                sb.Append(CrLf);
                sb.Append(' ');
                currentOctets = 1; // leading single space counts toward the 75-octet limit
            }
            sb.Append(rune.ToString());
            currentOctets += runeOctets;
        }

        return sb.ToString();
    }

    private static void AppendFoldedLine(StringBuilder sb, string line)
    {
        sb.Append(FoldLine(line));
        sb.Append(CrLf);
    }

    private static string FormatUtcTimestamp(DateTimeOffset utc) =>
        utc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
