using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Shows;

public readonly record struct AiredEpisodeEvaluationPolicy(bool ExcludeDelayed)
{
    public static readonly AiredEpisodeEvaluationPolicy UpNext = new(ExcludeDelayed: false);
    public static readonly AiredEpisodeEvaluationPolicy Watchlist = new(ExcludeDelayed: true);
}

public sealed record EpisodeReleaseProjection(
    Guid EpisodeId,
    string CountryCode,
    DateTimeOffset ScheduledAtUtc,
    bool IsTimeKnown,
    ReleaseStatus Status,
    Confidence Confidence,
    ProviderKind Source) : IReleaseCandidate
{
    public DateOnly ReleaseDateUtc => DateOnly.FromDateTime(ScheduledAtUtc.UtcDateTime);
}

public sealed record AiredUnwatchedEpisode(
    Guid EpisodeId,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeName,
    DateOnly? AirDate,
    DateTimeOffset? ScheduledAtUtc,
    bool IsTimeKnown,
    string? CountryCode,
    ReleaseStatus? ReleaseStatus)
{
    public NextUnwatchedEpisodeDto ToNextUnwatchedDto() =>
        new(
            EpisodeId,
            SeasonNumber,
            EpisodeNumber,
            EpisodeName,
            AirDate,
            ScheduledAtUtc,
            IsTimeKnown,
            CountryCode,
            ReleaseStatus);
}

public sealed record ShowAiredUnwatchedSummary(int AiredUnwatchedCount, AiredUnwatchedEpisode NextEpisode);

/// <summary>
/// Shared, policy-driven evaluator for genuinely aired, unwatched episodes resolved against a user's
/// primary and additional release regions (never streaming availability filter country).
/// </summary>
public static class AiredEpisodeEvaluator
{
    public static bool IsEpisodeAired(
        DateOnly? airDate,
        EpisodeReleaseProjection? resolvedRelease,
        DateTimeOffset now,
        DateOnly todayUtc,
        AiredEpisodeEvaluationPolicy policy)
    {
        if (resolvedRelease is not null)
        {
            if (resolvedRelease.Status == ReleaseStatus.AiredConfirmed)
            {
                return true;
            }

            if (resolvedRelease.Status == ReleaseStatus.Unknown)
            {
                return false;
            }

            if (policy.ExcludeDelayed && resolvedRelease.Status == ReleaseStatus.Delayed)
            {
                return false;
            }

            return resolvedRelease.IsTimeKnown
                ? resolvedRelease.ScheduledAtUtc <= now
                : resolvedRelease.ReleaseDateUtc < todayUtc;
        }

        return airDate is { } d && d < todayUtc;
    }

    /// <summary>
    /// Strict-superset SQL prefilter narrowing watchlist rows to shows that may contain at least one
    /// aired, unwatched episode under the given policy. Final accuracy is enforced by
    /// <see cref="EvaluateByShowAsync"/> using per-episode regional release resolution.
    /// </summary>
    public static IQueryable<UserShow> FilterCandidateAiredUnwatchedShows(
        IQueryable<UserShow> baseQuery,
        IAppDbContext db,
        Guid userId,
        DateTimeOffset now,
        AiredEpisodeEvaluationPolicy policy)
    {
        var cutoffUtc = now.AddDays(1);
        var todayUtc = DateOnly.FromDateTime(now.UtcDateTime);

        if (policy.ExcludeDelayed)
        {
            return baseQuery.Where(us =>
                db.Episodes.Any(e =>
                    e.ShowId == us.ShowId &&
                    !db.UserEpisodeProgress.Any(p => p.UserId == userId && p.IsWatched && p.EpisodeId == e.Id) &&
                    (
                        e.Releases.Any(r =>
                            r.Status == ReleaseStatus.AiredConfirmed ||
                            (r.Status != ReleaseStatus.Unknown &&
                             r.Status != ReleaseStatus.Delayed &&
                             r.ScheduledAtUtc <= cutoffUtc)) ||
                        (!e.Releases.Any() && e.AirDate != null && e.AirDate < todayUtc)
                    )));
        }

        return baseQuery.Where(us =>
            db.Episodes.Any(e =>
                e.ShowId == us.ShowId &&
                !db.UserEpisodeProgress.Any(p => p.UserId == userId && p.IsWatched && p.EpisodeId == e.Id) &&
                (
                    e.Releases.Any(r =>
                        r.Status == ReleaseStatus.AiredConfirmed ||
                        (r.Status != ReleaseStatus.Unknown && r.ScheduledAtUtc <= cutoffUtc)) ||
                    (!e.Releases.Any() && e.AirDate != null && e.AirDate < todayUtc)
                )));
    }

    /// <summary>
    /// Evaluates aired, unwatched episode counts and the deterministic next episode to watch for the
    /// specified shows using two batched read-only queries (zero N+1 queries).
    /// Shows with zero eligible episodes are omitted from the returned dictionary.
    /// </summary>
    public static async Task<Dictionary<Guid, ShowAiredUnwatchedSummary>> EvaluateByShowAsync(
        IAppDbContext db,
        Guid userId,
        IReadOnlyCollection<Guid> showIds,
        UserContext ctx,
        DateTimeOffset now,
        AiredEpisodeEvaluationPolicy policy,
        CancellationToken ct)
    {
        if (showIds.Count == 0)
        {
            return [];
        }

        var cutoffUtc = now.AddDays(1);
        var todayUtc = DateOnly.FromDateTime(now.UtcDateTime);

        var candidateQuery = policy.ExcludeDelayed
            ? db.Episodes.AsNoTracking().Where(e =>
                showIds.Contains(e.ShowId) &&
                !db.UserEpisodeProgress.Any(p => p.UserId == userId && p.IsWatched && p.EpisodeId == e.Id) &&
                (
                    e.Releases.Any(r =>
                        r.Status == ReleaseStatus.AiredConfirmed ||
                        (r.Status != ReleaseStatus.Unknown &&
                         r.Status != ReleaseStatus.Delayed &&
                         r.ScheduledAtUtc <= cutoffUtc)) ||
                    (!e.Releases.Any() && e.AirDate != null && e.AirDate < todayUtc)
                ))
            : db.Episodes.AsNoTracking().Where(e =>
                showIds.Contains(e.ShowId) &&
                !db.UserEpisodeProgress.Any(p => p.UserId == userId && p.IsWatched && p.EpisodeId == e.Id) &&
                (
                    e.Releases.Any(r =>
                        r.Status == ReleaseStatus.AiredConfirmed ||
                        (r.Status != ReleaseStatus.Unknown && r.ScheduledAtUtc <= cutoffUtc)) ||
                    (!e.Releases.Any() && e.AirDate != null && e.AirDate < todayUtc)
                ));

        var unwatchedEpisodes = await candidateQuery
            .Select(e => new
            {
                e.Id,
                e.ShowId,
                e.SeasonNumber,
                e.EpisodeNumber,
                e.Name,
                e.AirDate,
            })
            .ToListAsync(ct);

        if (unwatchedEpisodes.Count == 0)
        {
            return [];
        }

        var candidateEpisodeIds = unwatchedEpisodes.Select(e => e.Id).ToList();
        var releaseRows = await db.EpisodeReleases.AsNoTracking()
            .Where(r => candidateEpisodeIds.Contains(r.EpisodeId))
            .Select(r => new EpisodeReleaseProjection(
                r.EpisodeId,
                r.CountryCode,
                r.ScheduledAtUtc,
                r.IsTimeKnown,
                r.Status,
                r.Confidence,
                r.Source))
            .ToListAsync(ct);

        var releasesByEpisode = releaseRows
            .GroupBy(r => r.EpisodeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var summaries = new Dictionary<Guid, ShowAiredUnwatchedSummary>();
        foreach (var group in unwatchedEpisodes.GroupBy(e => e.ShowId))
        {
            var eligible = new List<AiredUnwatchedEpisode>();
            foreach (var episode in group)
            {
                var episodeReleases = releasesByEpisode.TryGetValue(episode.Id, out var list) ? list : [];
                var chosen = ReleaseRegionResolver.Resolve(
                    episodeReleases,
                    ctx.PrimaryCountry,
                    ctx.AdditionalCountries,
                    includeOriginal: true);

                if (IsEpisodeAired(episode.AirDate, chosen, now, todayUtc, policy))
                {
                    eligible.Add(new AiredUnwatchedEpisode(
                        episode.Id,
                        episode.SeasonNumber,
                        episode.EpisodeNumber,
                        episode.Name,
                        episode.AirDate,
                        chosen?.ScheduledAtUtc,
                        chosen?.IsTimeKnown ?? false,
                        chosen?.CountryCode,
                        chosen?.Status));
                }
            }

            if (eligible.Count == 0)
            {
                continue;
            }

            var next = eligible
                .OrderBy(x => x.SeasonNumber == 0 ? int.MaxValue : x.SeasonNumber)
                .ThenBy(x => x.EpisodeNumber)
                .ThenBy(x => x.EpisodeId)
                .First();

            summaries[group.Key] = new ShowAiredUnwatchedSummary(eligible.Count, next);
        }

        return summaries;
    }
}
