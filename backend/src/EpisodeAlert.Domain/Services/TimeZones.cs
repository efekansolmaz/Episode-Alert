namespace EpisodeAlert.Domain.Services;

/// <summary>Time zone helpers based on IANA ids with explicit DST handling.</summary>
public static class TimeZones
{
    public static TimeZoneInfo FindOrUtc(string? ianaId)
    {
        if (string.IsNullOrWhiteSpace(ianaId)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(ianaId); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
        catch (InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    public static bool IsValid(string? ianaId)
    {
        if (string.IsNullOrWhiteSpace(ianaId)) return false;
        try { TimeZoneInfo.FindSystemTimeZoneById(ianaId); return true; }
        catch (Exception) { return false; }
    }

    public static DateTime ToLocal(DateTimeOffset utc, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(utc.UtcDateTime, tz);

    /// <summary>
    /// Converts a local wall-clock time to UTC. Times inside a DST gap are moved forward by the gap length;
    /// ambiguous times (DST fall-back) resolve to the first (earlier) occurrence.
    /// </summary>
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo tz)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(local))
        {
            // Walk forward minute by minute until we leave the gap (gaps are at most a few hours).
            var probe = local;
            var guard = 0;
            while (tz.IsInvalidTime(probe) && guard++ < 24 * 60) probe = probe.AddMinutes(1);
            var gap = probe - local;
            var offsetAfter = tz.GetUtcOffset(probe);
            return new DateTimeOffset(local.Add(gap), offsetAfter).ToUniversalTime();
        }
        if (tz.IsAmbiguousTime(local))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(local);
            var first = offsets.Max(); // larger offset = earlier instant
            return new DateTimeOffset(local, first).ToUniversalTime();
        }
        return new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();
    }
}

/// <summary>A daily do-not-disturb window in local time. Start == End means an empty window.</summary>
public readonly record struct QuietHours(TimeOnly Start, TimeOnly End)
{
    public bool IsEmpty => Start == End;

    public bool Contains(TimeOnly t)
    {
        if (IsEmpty) return false;
        return Start < End ? t >= Start && t < End : t >= Start || t < End;
    }

    /// <summary>Returns the (local) window containing <paramref name="local"/>, or null when outside.</summary>
    public (DateTime Start, DateTime End)? WindowContaining(DateTime local)
    {
        var t = TimeOnly.FromDateTime(local);
        if (!Contains(t)) return null;
        var date = local.Date;
        if (Start < End) return (date + Start.ToTimeSpan(), date + End.ToTimeSpan());
        return t >= Start
            ? (date + Start.ToTimeSpan(), date.AddDays(1) + End.ToTimeSpan())
            : (date.AddDays(-1) + Start.ToTimeSpan(), date + End.ToTimeSpan());
    }

    /// <summary>Defers an instant that falls into quiet hours to the end of the window.</summary>
    public DateTimeOffset DeferToEnd(DateTimeOffset utc, TimeZoneInfo tz)
    {
        var window = WindowContaining(TimeZones.ToLocal(utc, tz));
        if (window is null)
        {
            return utc;
        }

        var end = DateTime.SpecifyKind(window.Value.End, DateTimeKind.Unspecified);
        DateTimeOffset result;
        if (tz.IsAmbiguousTime(end))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(end);
            var earlier = new DateTimeOffset(end, offsets.Max()).ToUniversalTime();
            var later = new DateTimeOffset(end, offsets.Min()).ToUniversalTime();
            result = earlier > utc ? earlier : later;
        }
        else
        {
            result = TimeZones.ToUtc(end, tz);
        }

        return result > utc ? result : utc.AddMinutes(1);
    }
}
