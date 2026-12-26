using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Services;

public sealed record ReminderRuleSpec(Guid RuleId, int OffsetMinutes, NotificationChannel Channel);

public sealed record PlannedReminder(Guid RuleId, int OffsetMinutes, NotificationChannel Channel, DateTimeOffset DueAtUtc, bool AdjustedForQuietHours);

public sealed record SkippedReminder(Guid RuleId, string Reason);

public sealed record ReminderPlan(IReadOnlyList<PlannedReminder> Planned, IReadOnlyList<SkippedReminder> Skipped);

/// <summary>
/// Pure reminder calculation. See docs/NOTIFICATIONS.md "Reminder calculation".
/// </summary>
public static class ReminderPlanner
{
    public const int MinutesPerDay = 1440;
    /// <summary>Local time used for whole-day reminders of releases whose time is unknown.</summary>
    public static readonly TimeOnly DateOnlyReminderTime = new(9, 0);

    public static ReminderPlan Plan(
        DateTimeOffset releaseAtUtc,
        bool isTimeKnown,
        IEnumerable<ReminderRuleSpec> rules,
        TimeZoneInfo userTimeZone,
        QuietHours? quietHours,
        DateTimeOffset now)
    {
        var planned = new List<PlannedReminder>();
        var skipped = new List<SkippedReminder>();

        // For date-only releases the effective "start" is the beginning of that date in the user's zone.
        var releaseDate = DateOnly.FromDateTime(releaseAtUtc.UtcDateTime);
        var effectiveRelease = isTimeKnown
            ? releaseAtUtc
            : TimeZones.ToUtc(releaseDate.ToDateTime(TimeOnly.MinValue), userTimeZone);

        if (effectiveRelease <= now)
        {
            skipped.AddRange(rules.Select(r => new SkippedReminder(r.RuleId, "release_passed")));
            return new ReminderPlan(planned, skipped);
        }

        foreach (var rule in rules)
        {
            if (rule.OffsetMinutes <= 0) { skipped.Add(new(rule.RuleId, "invalid_offset")); continue; }

            var wholeDays = rule.OffsetMinutes % MinutesPerDay == 0;
            DateTimeOffset due;
            if (!isTimeKnown)
            {
                if (!wholeDays) { skipped.Add(new(rule.RuleId, "time_unknown")); continue; }
                var dueDate = releaseDate.AddDays(-(rule.OffsetMinutes / MinutesPerDay));
                due = TimeZones.ToUtc(dueDate.ToDateTime(DateOnlyReminderTime), userTimeZone);
            }
            else if (wholeDays)
            {
                // Same local wall-clock time N days earlier (DST aware).
                var local = TimeZones.ToLocal(releaseAtUtc, userTimeZone);
                due = TimeZones.ToUtc(local.AddDays(-(rule.OffsetMinutes / MinutesPerDay)), userTimeZone);
            }
            else
            {
                due = releaseAtUtc.AddMinutes(-rule.OffsetMinutes);
            }

            var adjusted = false;
            if (quietHours is { IsEmpty: false } qh)
            {
                var window = qh.WindowContaining(TimeZones.ToLocal(due, userTimeZone));
                if (window is not null)
                {
                    var beforeWindow = TimeZones.ToUtc(window.Value.Start, userTimeZone).AddMinutes(-1);
                    var afterWindow = TimeZones.ToUtc(window.Value.End, userTimeZone);
                    if (beforeWindow > now) { due = beforeWindow; adjusted = true; }
                    else if (afterWindow < effectiveRelease) { due = afterWindow; adjusted = true; }
                    else { skipped.Add(new(rule.RuleId, "quiet_hours")); continue; }
                }
            }

            if (due <= now) { skipped.Add(new(rule.RuleId, "due_passed")); continue; }
            if (due >= effectiveRelease) { skipped.Add(new(rule.RuleId, "after_release")); continue; }

            planned.Add(new PlannedReminder(rule.RuleId, rule.OffsetMinutes, rule.Channel, due, adjusted));
        }

        return new ReminderPlan(planned, skipped);
    }
}
