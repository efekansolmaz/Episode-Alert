using EpisodeAlert.Domain.Common;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Entities;

/// <summary>Anything that can be considered when choosing the effective release of an episode.</summary>
public interface IReleaseCandidate
{
    string CountryCode { get; }
    DateTimeOffset ScheduledAtUtc { get; }
    Confidence Confidence { get; }
    ProviderKind Source { get; }
}

public enum ReleaseChangeKind { None, Rescheduled, Delayed, Retracted }

public sealed record ReleaseChange(ReleaseChangeKind Kind, DateTimeOffset? PreviousScheduledAtUtc, DateTimeOffset? NewScheduledAtUtc)
{
    public static readonly ReleaseChange None = new(ReleaseChangeKind.None, null, null);
    public bool HasChanged => Kind != ReleaseChangeKind.None;
}

/// <summary>
/// Release of an episode in one country (or worldwide, <see cref="RegionCodes.Worldwide"/>) according to one source.
/// </summary>
public class EpisodeRelease : Entity, IReleaseCandidate
{
    public Guid EpisodeId { get; set; }
    public string CountryCode { get; set; } = RegionCodes.Worldwide;
    public DateTimeOffset ScheduledAtUtc { get; set; }
    public bool IsTimeKnown { get; set; } = true;
    public DateTimeOffset OriginalScheduledAtUtc { get; set; }
    public ReleaseStatus Status { get; private set; } = ReleaseStatus.Scheduled;
    public ProviderKind Source { get; set; }
    public Confidence Confidence { get; set; } = Confidence.Medium;
    public string? Network { get; set; }
    public Guid? StreamingPlatformId { get; set; }
    public string? VerificationNote { get; set; }
    public DateTimeOffset? LastVerifiedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Episode? Episode { get; set; }
    public StreamingPlatform? StreamingPlatform { get; set; }

    public static EpisodeRelease Create(Guid episodeId, string countryCode, DateTimeOffset scheduledAtUtc, bool isTimeKnown,
        ProviderKind source, Confidence confidence, DateTimeOffset now)
    {
        var at = Normalize(scheduledAtUtc, isTimeKnown);
        return new EpisodeRelease
        {
            EpisodeId = episodeId,
            CountryCode = RegionCodes.Normalize(countryCode),
            ScheduledAtUtc = at,
            OriginalScheduledAtUtc = at,
            IsTimeKnown = isTimeKnown,
            Source = source,
            Confidence = confidence,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// Date-only releases are stored at 12:00 UTC of the release date so that the calendar date is stable
    /// for every time zone between UTC-11 and UTC+11. Only the date is meaningful.
    /// </summary>
    public static DateTimeOffset Normalize(DateTimeOffset at, bool isTimeKnown)
    {
        var utc = at.ToUniversalTime();
        if (isTimeKnown) return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero);
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, 12, 0, 0, TimeSpan.Zero);
    }

    public DateOnly ReleaseDateUtc => DateOnly.FromDateTime(ScheduledAtUtc.UtcDateTime);

    /// <summary>Applies the latest schedule reported by the source.</summary>
    public ReleaseChange ApplyObservation(DateTimeOffset scheduledAtUtc, bool isTimeKnown, DateTimeOffset now)
    {
        var newAt = Normalize(scheduledAtUtc, isTimeKnown);
        if (newAt == ScheduledAtUtc && isTimeKnown == IsTimeKnown) return ReleaseChange.None;

        var previous = ScheduledAtUtc;
        var previousTimeKnown = IsTimeKnown;
        ScheduledAtUtc = newAt;
        IsTimeKnown = isTimeKnown;
        UpdatedAt = now;

        if (Status == ReleaseStatus.AiredConfirmed)
        {
            if (newAt > now)
            {
                TransitionTo(ReleaseStatus.Unknown, "Source moved a confirmed episode to a future date.", now);
                return new ReleaseChange(ReleaseChangeKind.Retracted, previous, newAt);
            }
            return new ReleaseChange(ReleaseChangeKind.Rescheduled, previous, newAt);
        }

        // Precision upgrade on the same day (date-only -> exact time) is not a delay.
        var movedLater = previousTimeKnown && isTimeKnown
            ? newAt > previous.AddMinutes(1)
            : DateOnly.FromDateTime(newAt.UtcDateTime) > DateOnly.FromDateTime(previous.UtcDateTime);

        if (movedLater)
        {
            TransitionTo(ReleaseStatus.Delayed, $"Moved from {previous:u} to {newAt:u}.", now);
            return new ReleaseChange(ReleaseChangeKind.Delayed, previous, newAt);
        }

        if (Status is ReleaseStatus.Delayed or ReleaseStatus.Unknown && newAt > now)
            TransitionTo(ReleaseStatus.Scheduled, null, now);

        return new ReleaseChange(ReleaseChangeKind.Rescheduled, previous, newAt);
    }

    public bool MarkAiredConfirmed(string note, Confidence confidence, DateTimeOffset now)
    {
        if (Status == ReleaseStatus.AiredConfirmed) return false;
        Confidence = confidence;
        TransitionTo(ReleaseStatus.AiredConfirmed, note, now);
        LastVerifiedAt = now;
        return true;
    }

    public bool MarkUnknown(string note, DateTimeOffset now)
    {
        if (Status == ReleaseStatus.Unknown) return false;
        TransitionTo(ReleaseStatus.Unknown, note, now);
        LastVerifiedAt = now;
        return true;
    }

    public void MarkVerifiedWithoutChange(DateTimeOffset now) => LastVerifiedAt = now;

    private void TransitionTo(ReleaseStatus target, string? note, DateTimeOffset now)
    {
        if (!ReleaseStatusTransitions.CanTransition(Status, target))
            throw new DomainException($"Invalid release status transition {Status} -> {target}.");
        Status = target;
        if (note is not null) VerificationNote = note;
        UpdatedAt = now;
    }

    /// <summary>For seeding/tests only.</summary>
    public void ForceStatus(ReleaseStatus status) => Status = status;
}

public static class ReleaseStatusTransitions
{
    private static readonly Dictionary<ReleaseStatus, ReleaseStatus[]> Allowed = new()
    {
        [ReleaseStatus.Scheduled] = [ReleaseStatus.AiredConfirmed, ReleaseStatus.Delayed, ReleaseStatus.Unknown],
        [ReleaseStatus.Delayed] = [ReleaseStatus.Scheduled, ReleaseStatus.Delayed, ReleaseStatus.AiredConfirmed, ReleaseStatus.Unknown],
        [ReleaseStatus.Unknown] = [ReleaseStatus.Scheduled, ReleaseStatus.Delayed, ReleaseStatus.AiredConfirmed],
        [ReleaseStatus.AiredConfirmed] = [ReleaseStatus.Unknown],
    };

    public static bool CanTransition(ReleaseStatus from, ReleaseStatus to) =>
        from == to && from == ReleaseStatus.Delayed || Allowed[from].Contains(to);
}

public static class RegionCodes
{
    /// <summary>Reserved internal code for releases that happen simultaneously worldwide.</summary>
    public const string Worldwide = "WW";

    public static string Normalize(string? code)
    {
        var normalized = NormalizeOrNull(code);
        return normalized ?? Worldwide;
    }

    public static string? NormalizeOrNull(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var normalized = code.Trim().ToUpperInvariant();
        return IsValidCountry(normalized) ? normalized : null;
    }

    public static bool IsValidCountry(string? code) =>
        code is { Length: 2 } && code.All(c => c is >= 'A' and <= 'Z');
}

