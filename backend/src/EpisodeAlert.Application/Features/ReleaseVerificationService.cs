using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features;

/// <summary>Applies source-specific verification rules to releases whose scheduled time has passed.</summary>
public sealed class ReleaseVerificationService(
    IAppDbContext db,
    ProviderRegistry providers,
    ReleaseEventNotifier notifier,
    TimeProvider clock,
    ILogger<ReleaseVerificationService> logger,
    ReminderScheduler? reminders = null,
    IServiceScopeFactory? scopeFactory = null)
{
    public async Task<int> VerifyDueAsync(int max, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var recheckBefore = now.AddMinutes(-60);
        var anilistCutoff = now.AddMinutes(-5);
        var tvmazeDateOnlyCutoff = now.AddHours(-36);
        var tmdbCutoff = now.AddHours(-24);

        var followedShowIds = db.UserShows.AsNoTracking().Select(us => us.ShowId);
        var candidates = await db.EpisodeReleases.AsNoTracking()
            .Where(r => (r.Status == ReleaseStatus.Scheduled || r.Status == ReleaseStatus.Delayed) &&
                        r.Source != ProviderKind.DevSeed &&
                        followedShowIds.Contains(r.Episode!.ShowId) &&
                        (r.LastVerifiedAt == null || r.LastVerifiedAt < recheckBefore) &&
                        ((r.Source == ProviderKind.Anilist && r.ScheduledAtUtc <= anilistCutoff) ||
                         (r.Source == ProviderKind.Tvmaze && r.IsTimeKnown &&
                          r.ScheduledAtUtc.AddMinutes((r.Episode!.Runtime ?? 30) + 30) <= now) ||
                         (r.Source == ProviderKind.Tvmaze && !r.IsTimeKnown && r.ScheduledAtUtc <= tvmazeDateOnlyCutoff) ||
                         (r.Source == ProviderKind.Tmdb && r.ScheduledAtUtc <= tmdbCutoff)))
            .OrderBy(r => r.LastVerifiedAt == null ? 0 : 1)
            .ThenBy(r => r.LastVerifiedAt)
            .ThenBy(r => r.ScheduledAtUtc)
            .Take(max)
            .Select(r => new CandidateRelease(
                r.Id,
                r.Episode!.ShowId,
                r.Source,
                r.Episode.Show!.ExternalIds
                    .Where(e => e.Provider == r.Source)
                    .Select(e => e.ExternalId)
                    .FirstOrDefault(),
                r.Episode.SeasonNumber))
            .ToListAsync(ct);

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Prefetch external provider payloads outside database transactions so HTTP I/O never holds DB locks.
        var detailsCache = new Dictionary<(ProviderKind, string), ProviderShowDetails?>();
        foreach (var (source, externalId) in candidates
                     .Where(c => !string.IsNullOrWhiteSpace(c.ExternalId))
                     .Select(c => (c.Source, c.ExternalId!))
                     .Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var provider = providers.Get(source);
            if (provider is null || !provider.IsConfigured)
            {
                continue;
            }

            try
            {
                using var _ = ProviderCacheControl.BypassReads();
                detailsCache[(source, externalId)] = await provider.GetShowDetailsAsync(externalId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ProviderUnavailableException ex)
            {
                logger.LogWarning(ex, "Verification skipped: {Provider} unavailable", source);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unexpected prefetch failure during verification for {Provider}:{ExternalId}", source, externalId);
            }
        }

        // Prefetch older TMDB seasons outside the latest-N show-details window without holding DB locks.
        var tmdbSeasonCache = new Dictionary<(string ExternalId, int SeasonNumber), IReadOnlyList<ProviderEpisode>?>();
        if (providers.Tmdb.IsConfigured)
        {
            foreach (var (externalId, seasonNumber) in candidates
                         .Where(c => c.Source == ProviderKind.Tmdb && !string.IsNullOrWhiteSpace(c.ExternalId))
                         .Select(c => (c.ExternalId!, c.SeasonNumber))
                         .Distinct())
            {
                ct.ThrowIfCancellationRequested();
                if (!detailsCache.TryGetValue((ProviderKind.Tmdb, externalId), out var details) ||
                    details is null ||
                    !RequiresTmdbSeasonFetch(details, seasonNumber))
                {
                    continue;
                }

                try
                {
                    using var _ = ProviderCacheControl.BypassReads();
                    tmdbSeasonCache[(externalId, seasonNumber)] = await providers.Tmdb.GetSeasonEpisodesAsync(
                        externalId,
                        seasonNumber,
                        details.Summary.OriginCountry,
                        details.Network,
                        details.Summary.Status,
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ProviderUnavailableException ex)
                {
                    logger.LogWarning(ex, "Verification skipped for TMDB {ExternalId} season {SeasonNumber}: provider unavailable", externalId, seasonNumber);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Unexpected prefetch failure during verification for TMDB {ExternalId} season {SeasonNumber}", externalId, seasonNumber);
                }
            }
        }

        var processed = 0;
        var totalConfirmed = 0;
        var totalRescheduled = 0;
        foreach (var group in candidates.GroupBy(c => c.ShowId))
        {
            ct.ThrowIfCancellationRequested();
            var releaseIds = group.Select(c => c.ReleaseId).ToList();
            try
            {
                (int showProcessed, int showConfirmed, int showRescheduled) outcome;
                if (scopeFactory is not null)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var itemDb = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
                    var itemNotifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
                    var itemReminders = scope.ServiceProvider.GetService<ReminderScheduler>();
                    outcome = await VerifyShowGroupAsync(itemDb, itemNotifier, itemReminders, group.Key, releaseIds, detailsCache, tmdbSeasonCache, now, ct);
                }
                else
                {
                    db.ClearChangeTracker();
                    outcome = await VerifyShowGroupAsync(db, notifier, reminders, group.Key, releaseIds, detailsCache, tmdbSeasonCache, now, ct);
                    db.ClearChangeTracker();
                }

                processed += outcome.showProcessed;
                totalConfirmed += outcome.showConfirmed;
                totalRescheduled += outcome.showRescheduled;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (scopeFactory is null)
                {
                    db.ClearChangeTracker();
                }
                logger.LogError(ex, "Release verification failed for show {ShowId}; remaining shows will continue", group.Key);
            }
        }

        if (processed > 0)
        {
            logger.LogInformation(
                "Verified {Count} releases; {Confirmed} confirmed aired, {Rescheduled} rescheduled",
                processed, totalConfirmed, totalRescheduled);
        }
        return processed;
    }

    private async Task<(int Processed, int Confirmed, int Rescheduled)> VerifyShowGroupAsync(
        IAppDbContext itemDb,
        ReleaseEventNotifier itemNotifier,
        ReminderScheduler? itemReminders,
        Guid showId,
        IReadOnlyList<Guid> releaseIds,
        IReadOnlyDictionary<(ProviderKind, string), ProviderShowDetails?> detailsCache,
        IReadOnlyDictionary<(string ExternalId, int SeasonNumber), IReadOnlyList<ProviderEpisode>?> tmdbSeasonCache,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var releases = await itemDb.EpisodeReleases
            .Include(r => r.Episode!).ThenInclude(e => e.Show!).ThenInclude(s => s.ExternalIds)
            .Where(r => releaseIds.Contains(r.Id))
            .OrderBy(r => r.ScheduledAtUtc)
            .ToListAsync(ct);

        if (releases.Count == 0)
        {
            return (0, 0, 0);
        }

        var confirmed = new List<EpisodeRelease>();
        var rescheduled = new List<ReleaseChangeEvent>();
        var processed = 0;
        var anyModified = false;

        foreach (var release in releases)
        {
            if (release.Status is not (ReleaseStatus.Scheduled or ReleaseStatus.Delayed))
            {
                continue;
            }

            var episode = release.Episode!;
            var show = episode.Show!;
            var externalId = show.GetExternalId(release.Source);
            var provider = providers.Get(release.Source);
            if (externalId is null || provider is null || !provider.IsConfigured)
            {
                release.MarkVerifiedWithoutChange(now);
                anyModified = true;
                continue;
            }

            if (now < ReleaseVerificationPolicy.VerificationDueAt(release, episode.Runtime))
            {
                continue;
            }

            if (!detailsCache.TryGetValue((release.Source, externalId), out var details))
            {
                // Provider was unavailable during prefetch; keep release unverified to retry next run.
                continue;
            }

            ProviderEpisode? pe;
            if (release.Source == ProviderKind.Tmdb &&
                details is not null &&
                RequiresTmdbSeasonFetch(details, episode.SeasonNumber))
            {
                if (!tmdbSeasonCache.TryGetValue((externalId, episode.SeasonNumber), out var seasonEpisodes))
                {
                    // Older-season fetch failed transiently; keep release unverified to retry next run.
                    continue;
                }

                pe = seasonEpisodes?.FirstOrDefault(e => e.SeasonNumber == episode.SeasonNumber && e.EpisodeNumber == episode.EpisodeNumber);
            }
            else
            {
                pe = details?.Episodes.FirstOrDefault(e => e.SeasonNumber == episode.SeasonNumber && e.EpisodeNumber == episode.EpisodeNumber);
            }

            var info = SelectMatchingReleaseInfo(pe, release.CountryCode);
            var sameCountry = info is not null && RegionCodes.Normalize(info.CountryCode) == release.CountryCode;
            var evidence = new VerificationEvidence(
                EpisodeStillListed: pe is not null && (info is null || sameCountry),
                CurrentScheduledAtUtc: sameCountry ? info!.ScheduledAtUtc : null,
                CurrentIsTimeKnown: sameCountry && info!.IsTimeKnown,
                HasPostAirEvidence: pe?.HasPostAirEvidence ?? false,
                RuntimeMinutes: pe?.Runtime ?? episode.Runtime);

            var decision = ReleaseVerificationPolicy.Evaluate(release, evidence, now);
            switch (decision.Outcome)
            {
                case VerificationOutcome.Confirm:
                    if (release.MarkAiredConfirmed(decision.Note, decision.Confidence, now))
                    {
                        confirmed.Add(release);
                        anyModified = true;
                    }
                    break;
                case VerificationOutcome.Reschedule:
                    var change = release.ApplyObservation(info!.ScheduledAtUtc, info.IsTimeKnown, now);
                    release.LastVerifiedAt = now;
                    anyModified = true;
                    if (change.HasChanged)
                    {
                        rescheduled.Add(new ReleaseChangeEvent(release, change));
                        itemDb.EpisodeSourceObservations.Add(new EpisodeSourceObservation
                        {
                            EpisodeId = episode.Id,
                            Provider = release.Source,
                            SourceReleaseAt = info.IsTimeKnown ? info.ScheduledAtUtc : null,
                            SourceReleaseDate = DateOnly.FromDateTime(info.ScheduledAtUtc.UtcDateTime),
                            SourceStatus = pe!.SourceStatus,
                            RawDataReference = pe.RawReference,
                            ObservedAt = now,
                        });
                    }
                    break;
                case VerificationOutcome.MarkUnknown:
                    if (release.MarkUnknown(decision.Note, now))
                    {
                        anyModified = true;
                    }
                    break;
                default:
                    release.MarkVerifiedWithoutChange(now);
                    anyModified = true;
                    break;
            }
            processed++;
        }

        if (!anyModified)
        {
            return (processed, 0, 0);
        }

        var eligibleRescheduled = GetNotifiableChangedReleases(rescheduled);
        ReleaseEventNotifier.StagedReleaseEvents stagedEvents;
        if (itemDb.Database.IsRelational())
        {
            await using var tx = await itemDb.Database.BeginTransactionAsync(ct);
            await itemDb.SaveChangesAsync(ct);
            stagedEvents = await itemNotifier.StageEventsAsync(confirmed, eligibleRescheduled, ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            await itemDb.SaveChangesAsync(ct);
            stagedEvents = await itemNotifier.StageEventsAsync(confirmed, eligibleRescheduled, ct);
        }

        if (!stagedEvents.IsEmpty)
        {
            try
            {
                await itemNotifier.ProcessEventsPostCommitAsync(stagedEvents, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Post-verification release event fan-out failed for show {ShowId}; worker recovery will retry", showId);
            }
        }

        if (rescheduled.Count > 0 && itemReminders is not null)
        {
            try
            {
                await itemReminders.ReconcileEpisodesAsync([showId], ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Post-verification reminder reconciliation failed for show {ShowId}; periodic scheduler will converge", showId);
            }
        }

        return (processed, confirmed.Count, rescheduled.Count);
    }

    private static List<EpisodeRelease> GetNotifiableChangedReleases(IReadOnlyCollection<ReleaseChangeEvent> rescheduled)
    {
        var list = new List<EpisodeRelease>();
        foreach (var e in rescheduled.Where(e => e.Change.Kind is ReleaseChangeKind.Delayed or ReleaseChangeKind.Rescheduled))
        {
            if (e.Change.PreviousScheduledAtUtc is { } prev && Math.Abs((prev - e.Release.ScheduledAtUtc).TotalMinutes) >= 5)
            {
                list.Add(e.Release);
            }
        }
        return list;
    }

    private static ProviderReleaseInfo? SelectMatchingReleaseInfo(ProviderEpisode? episode, string releaseCountryCode)
    {
        if (episode is null)
        {
            return null;
        }

        if (episode.AdditionalReleases is { Count: > 0 })
        {
            if (episode.Release is not null && RegionCodes.Normalize(episode.Release.CountryCode) == releaseCountryCode)
            {
                return episode.Release;
            }

            foreach (var candidate in episode.AdditionalReleases)
            {
                if (RegionCodes.Normalize(candidate.CountryCode) == releaseCountryCode)
                {
                    return candidate;
                }
            }
        }

        return episode.Release;
    }

    internal static bool RequiresTmdbSeasonFetch(ProviderShowDetails details, int seasonNumber)
    {
        if (seasonNumber < 0 || details.Episodes.Any(e => e.SeasonNumber == seasonNumber))
        {
            return false;
        }

        if (seasonNumber == 0)
        {
            return true;
        }

        if (!details.Seasons.Any(s => s.SeasonNumber == seasonNumber))
        {
            return false;
        }

        return !details.Seasons
            .Select(s => s.SeasonNumber)
            .Distinct()
            .OrderByDescending(n => n)
            .Take(ITmdbProvider.MaxSeasonsPerDetailsSync)
            .Any(n => n == seasonNumber);
    }

    private sealed record CandidateRelease(Guid ReleaseId, Guid ShowId, ProviderKind Source, string? ExternalId, int SeasonNumber);
}
