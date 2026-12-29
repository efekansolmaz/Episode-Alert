using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Services;

/// <summary>What a source currently says about a past release.</summary>
/// <param name="EpisodeStillListed">Whether the source still lists the episode.</param>
/// <param name="CurrentScheduledAtUtc">The source's current release instant (null if unknown).</param>
/// <param name="CurrentIsTimeKnown">Whether that instant includes a time.</param>
/// <param name="HasPostAirEvidence">Source-specific evidence the episode aired (AniList: next airing episode is later / media finished; TMDB: vote_count &gt; 0).</param>
/// <param name="RuntimeMinutes">Episode runtime if known.</param>
public sealed record VerificationEvidence(
    bool EpisodeStillListed,
    DateTimeOffset? CurrentScheduledAtUtc,
    bool CurrentIsTimeKnown,
    bool HasPostAirEvidence,
    int? RuntimeMinutes);

public enum VerificationOutcome { NoChange, NotYetDue, Confirm, Reschedule, MarkUnknown }

public sealed record VerificationDecision(VerificationOutcome Outcome, string Note, Confidence Confidence = Confidence.Medium);

/// <summary>Source-specific rules deciding when a release can be considered aired. See docs/NOTIFICATIONS.md.</summary>
public static class ReleaseVerificationPolicy
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(14);

    /// <summary>Earliest instant at which verification makes sense for the release.</summary>
    public static DateTimeOffset VerificationDueAt(EpisodeRelease release, int? runtimeMinutes) => release.Source switch
    {
        ProviderKind.Anilist => release.ScheduledAtUtc.AddMinutes(5),
        ProviderKind.Tvmaze when release.IsTimeKnown => release.ScheduledAtUtc.AddMinutes((runtimeMinutes ?? 30) + 30),
        ProviderKind.Tvmaze => release.ScheduledAtUtc.AddHours(36), // date-only: 12:00Z + 36h = end of the date everywhere
        ProviderKind.Tmdb => release.ScheduledAtUtc.AddHours(24),
        _ => DateTimeOffset.MaxValue,
    };

    public static VerificationDecision Evaluate(EpisodeRelease release, VerificationEvidence evidence, DateTimeOffset now)
    {
        if (release.Status == ReleaseStatus.AiredConfirmed)
            return new(VerificationOutcome.NoChange, "Already confirmed.");

        if (release.Source == ProviderKind.DevSeed)
            return new(VerificationOutcome.NoChange, "Development seed data is never auto-confirmed.");

        if (!evidence.EpisodeStillListed)
            return new(VerificationOutcome.MarkUnknown, "Episode is no longer listed by the source.");

        if (evidence.CurrentScheduledAtUtc is { } current &&
            (EpisodeRelease.Normalize(current, evidence.CurrentIsTimeKnown) != release.ScheduledAtUtc ||
             evidence.CurrentIsTimeKnown != release.IsTimeKnown))
            return new(VerificationOutcome.Reschedule, "Source reports a different release time.");

        if (now < VerificationDueAt(release, evidence.RuntimeMinutes))
            return new(VerificationOutcome.NotYetDue, "Verification window not reached.");

        switch (release.Source)
        {
            case ProviderKind.Anilist when evidence.HasPostAirEvidence:
                return new(VerificationOutcome.Confirm, "AniList airing schedule advanced past this episode.", Confidence.High);
            case ProviderKind.Tvmaze when evidence.CurrentScheduledAtUtc is not null:
                return new(VerificationOutcome.Confirm,
                    release.IsTimeKnown
                        ? "TVmaze still lists the episode at its scheduled airstamp after the broadcast window."
                        : "TVmaze still lists the episode on its air date after the date ended (date-only source).",
                    release.IsTimeKnown ? Confidence.High : Confidence.Medium);
            case ProviderKind.Tmdb when evidence.HasPostAirEvidence:
                return new(VerificationOutcome.Confirm, "TMDB has user votes for the episode after its air date.", Confidence.Low);
        }

        if (now - release.ScheduledAtUtc > StaleAfter)
            return new(VerificationOutcome.MarkUnknown, "No verification evidence 14 days after the scheduled date.");

        return new(VerificationOutcome.NoChange, "Insufficient evidence; keeping current state.");
    }
}

/// <summary>Idempotency keys for notifications (see docs/NOTIFICATIONS.md).</summary>
public static class NotificationKeys
{
    public static string Reminder(Guid userId, Guid releaseId, Guid ruleId, DateTimeOffset releaseAtUtc) =>
        $"rem:{userId:N}:{releaseId:N}:{ruleId:N}:{releaseAtUtc.UtcTicks}";

    public static string Aired(Guid userId, Guid episodeId) => $"aired:{userId:N}:{episodeId:N}";

    public static string AiredEmail(Guid userId, Guid episodeId) => $"aired:{userId:N}:{episodeId:N}:email";

    public static string ReleaseChanged(Guid userId, Guid releaseId, DateTimeOffset newReleaseAtUtc) =>
        $"chg:{userId:N}:{releaseId:N}:{newReleaseAtUtc.UtcTicks}";

    public static string ReleaseChangedEmail(Guid userId, Guid releaseId, DateTimeOffset newReleaseAtUtc) =>
        $"chg:{userId:N}:{releaseId:N}:{newReleaseAtUtc.UtcTicks}:email";

    public static string Test(Guid userId, Guid nonce) => $"test:{userId:N}:{nonce:N}";

    public static string TestEmail(Guid userId, Guid nonce) => $"test:{userId:N}:{nonce:N}:email";

    public static string ReleaseEventAired(Guid episodeReleaseId) => $"release_evt:aired:{episodeReleaseId:N}";

    public static string ReleaseEventChanged(Guid episodeReleaseId, DateTimeOffset scheduledAtUtc) =>
        $"release_evt:changed:{episodeReleaseId:N}:{scheduledAtUtc.UtcTicks}";
}
