using System.Text;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using FluentAssertions;

namespace EpisodeAlert.UnitTests;

public sealed class MilestoneM33UnitTests
{
    [Fact]
    public void ICalendarFormatter_RendersValidRfc5545_WithUtcAndDateOnlyEvents()
    {
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var timedId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var dateOnlyId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var missingDateId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var missingTimedId = Guid.Parse("44444444-4444-4444-4444-444444444444");

        var events = new[]
        {
            new ICalendarEvent(
                timedId, "Show; With, Special\\Chars", ShowType.Tv, 1, 2,
                "Pilot\nPart 2", 45,
                new DateTimeOffset(2026, 11, 25, 20, 0, 0, TimeSpan.Zero),
                new DateOnly(2026, 11, 25),
                IsTimeKnown: true, ReleaseStatus.Scheduled, "US", "Netflix"),
            new ICalendarEvent(
                dateOnlyId, "Anime Quest", ShowType.Anime, 2, 10,
                null, null,
                new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero),
                new DateOnly(2026, 11, 26),
                IsTimeKnown: false, ReleaseStatus.Delayed, "JP", null),
            new ICalendarEvent(
                missingDateId, "Broken Date Show", ShowType.Tv, 1, 1,
                null, null,
                default, default, IsTimeKnown: false, ReleaseStatus.Unknown, "US", null),
            new ICalendarEvent(
                missingTimedId, "Broken Timed Show", ShowType.Tv, 1, 1,
                null, null,
                default, new DateOnly(2026, 11, 26), IsTimeKnown: true, ReleaseStatus.Unknown, "US", null),
        };

        var ics = ICalendarFormatter.Render(events, now);

        ics.Should().StartWith("BEGIN:VCALENDAR\r\n");
        ics.Should().EndWith("END:VCALENDAR\r\n");
        ics.Should().Contain("VERSION:2.0\r\n");
        ics.Should().Contain("PRODID:-//EpisodeAlert//Release Calendar//EN\r\n");
        ics.Should().Contain($"UID:episode-{timedId:D}@episodealert.app\r\n");
        ics.Should().Contain("DTSTART:20261125T200000Z\r\n");
        ics.Should().Contain("DTEND:20261125T204500Z\r\n");
        ics.Should().Contain("STATUS:CONFIRMED\r\n");
        ics.Should().Contain("CATEGORIES:TV\r\n");

        // Escaped special characters in unfolded text
        var unfolded = ics.Replace("\r\n ", string.Empty);
        unfolded.Should().Contain(@"SUMMARY:Show\; With\, Special\\Chars S01E02 - Pilot\nPart 2");

        // Date-only event uses VALUE=DATE with exclusive next-day DTEND and TENTATIVE for delayed
        ics.Should().Contain($"UID:episode-{dateOnlyId:D}@episodealert.app\r\n");
        ics.Should().Contain("DTSTART;VALUE=DATE:20261126\r\n");
        ics.Should().Contain("DTEND;VALUE=DATE:20261127\r\n");
        ics.Should().Contain("STATUS:TENTATIVE\r\n");
        ics.Should().Contain("CATEGORIES:ANIME\r\n");

        // Missing date/time events are skipped safely
        ics.Should().NotContain(missingDateId.ToString("D"));
        ics.Should().NotContain(missingTimedId.ToString("D"));
    }

    [Fact]
    public void ICalendarFormatter_FoldsLinesWithin75Utf8Octets_WithoutSplittingMultiByteCharacters()
    {
        var longTurkish = "SUMMARY:" + string.Concat(Enumerable.Repeat("Şğüöçİ ", 20));
        var folded = ICalendarFormatter.FoldLine(longTurkish);

        var lines = folded.Split("\r\n");
        lines.Length.Should().BeGreaterThan(2);
        foreach (var line in lines)
        {
            Encoding.UTF8.GetByteCount(line).Should().BeLessThanOrEqualTo(ICalendarFormatter.MaxOctetsPerLine);
        }
        for (var i = 1; i < lines.Length; i++)
        {
            lines[i].Should().StartWith(" ");
        }
        folded.Replace("\r\n ", string.Empty).Should().Be(longTurkish);
    }

    [Fact]
    public void CsvExportFormatter_EscapesRfc4180AndNeutralizesSpreadsheetFormulas()
    {
        CsvExportFormatter.EscapeField(null).Should().BeEmpty();
        CsvExportFormatter.EscapeField("plain").Should().Be("plain");
        CsvExportFormatter.EscapeField("a,b").Should().Be("\"a,b\"");
        CsvExportFormatter.EscapeField("say \"hi\"").Should().Be("\"say \"\"hi\"\"\"");
        CsvExportFormatter.EscapeField("line1\nline2").Should().Be("\"line1\nline2\"");

        // Formula injection triggers are prefixed with a single quote (including whitespace/newline prefixes)
        CsvExportFormatter.EscapeField("=CMD|' /C calc'!A0").Should().Be("'=CMD|' /C calc'!A0");
        CsvExportFormatter.EscapeField("+1+2").Should().Be("'+1+2");
        CsvExportFormatter.EscapeField("-2+3").Should().Be("'-2+3");
        CsvExportFormatter.EscapeField("@SUM(A1:A2)").Should().Be("'@SUM(A1:A2)");
        CsvExportFormatter.EscapeField("=SUM(A1,B1)").Should().Be("\"'=SUM(A1,B1)\"");
        CsvExportFormatter.EscapeField("  =SUM(A1:A2)").Should().Be("'  =SUM(A1:A2)");
        CsvExportFormatter.EscapeField(" +1+2").Should().Be("' +1+2");
        CsvExportFormatter.EscapeField("\n=CMD|' /C calc'!A0").Should().Be("\"'\n=CMD|' /C calc'!A0\"");
        CsvExportFormatter.EscapeField("\t=1+1").Should().Be("'\t=1+1");

        var row = CsvExportFormatter.FormatRow("show", "Şeker, \"Tatlı\"", "=1+1");
        row.Should().Be("show,\"Şeker, \"\"Tatlı\"\"\",'=1+1");
    }
}
