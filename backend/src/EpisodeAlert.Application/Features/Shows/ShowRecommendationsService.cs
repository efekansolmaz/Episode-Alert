using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Shows;

/// <summary>
/// Loads bounded similar and related titles from the source show's external provider(s)
/// with conservative deduplication, batch local catalog hydration, and per-user follow state.
/// </summary>
public sealed class ShowRecommendationsService(
    IAppDbContext db,
    ICurrentUser currentUser,
    ProviderRegistry providers,
    ILogger<ShowRecommendationsService> logger)
{
    public const int MaxRecommendations = 12;

    public async Task<ShowRecommendationsResponse> GetRecommendationsAsync(Guid showId, CancellationToken ct)
    {
        var source = await db.Shows.AsNoTracking()
            .Where(s => s.Id == showId)
            .Select(s => new
            {
                s.Id,
                s.ShowType,
                s.DataOrigin,
                ExternalIds = s.ExternalIds.Select(e => new { e.Provider, e.ExternalId }).ToList(),
            })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Show", showId);

        if (source.DataOrigin == DataOrigin.DevSeed)
        {
            return new ShowRecommendationsResponse(showId, [], []);
        }

        ProviderKind[] providerOrder = source.ShowType == ShowType.Anime
            ? [ProviderKind.Anilist, ProviderKind.Tmdb]
            : [ProviderKind.Tmdb, ProviderKind.Anilist];

        var candidates = new List<(ProviderKind Kind, string ExternalId)>();
        foreach (var kind in providerOrder)
        {
            var match = source.ExternalIds.FirstOrDefault(e => e.Provider == kind && !string.IsNullOrWhiteSpace(e.ExternalId));
            if (match is not null)
            {
                candidates.Add((kind, match.ExternalId.Trim()));
            }
        }

        if (candidates.Count == 0)
        {
            return new ShowRecommendationsResponse(showId, [], []);
        }

        var statuses = new List<ProviderStatusDto>(candidates.Count);
        IReadOnlyList<ProviderRecommendation> rawRecommendations = [];
        var anySucceeded = false;
        ProviderUnavailableException? lastFailure = null;

        foreach (var (kind, externalId) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var apiName = ProviderNames.ToApi(kind);
            var provider = providers.Get(kind);
            if (provider is null || !provider.IsConfigured)
            {
                statuses.Add(new ProviderStatusDto(apiName, "not_configured", null));
                continue;
            }

            try
            {
                rawRecommendations = kind switch
                {
                    ProviderKind.Tmdb => await providers.Tmdb.GetRecommendationsAsync(externalId, MaxRecommendations, ct),
                    ProviderKind.Anilist => await providers.AniList.GetRecommendationsAsync(externalId, MaxRecommendations, ct),
                    _ => [],
                };
                statuses.Add(new ProviderStatusDto(apiName, "ok", null));
                anySucceeded = true;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ProviderUnavailableException ex)
            {
                logger.LogWarning(
                    "Recommendations unavailable from provider {Provider} for show {ShowId}: {ExceptionType}",
                    kind,
                    showId,
                    ex.GetType().Name);
                statuses.Add(new ProviderStatusDto(apiName, "unavailable", "The provider is temporarily unavailable."));
                lastFailure = ex;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Unexpected error loading recommendations from provider {Provider} for show {ShowId}",
                    kind,
                    showId);
                statuses.Add(new ProviderStatusDto(apiName, "unavailable", "The provider is temporarily unavailable."));
                lastFailure = new ProviderUnavailableException(kind, "Recommendations temporarily unavailable.", ex);
            }
        }

        if (!anySucceeded)
        {
            if (lastFailure is not null)
            {
                throw lastFailure;
            }

            return new ShowRecommendationsResponse(showId, [], statuses);
        }

        var sourceExternalKeys = new HashSet<(ProviderKind Provider, string ExternalId)>(ExternalKeyComparer.Instance);
        foreach (var ext in source.ExternalIds)
        {
            if (!string.IsNullOrWhiteSpace(ext.ExternalId))
            {
                sourceExternalKeys.Add((ext.Provider, ext.ExternalId.Trim()));
            }
        }

        var seenProviderKeys = new HashSet<(ProviderKind Provider, string ExternalId)>(ExternalKeyComparer.Instance);
        var filtered = new List<ProviderRecommendation>(Math.Min(rawRecommendations.Count, MaxRecommendations));
        foreach (var recommendation in rawRecommendations)
        {
            var summary = recommendation.Summary;
            if (string.IsNullOrWhiteSpace(summary.ExternalId) || string.IsNullOrWhiteSpace(summary.Title))
            {
                continue;
            }

            var trimmedExternalId = summary.ExternalId.Trim();
            var primaryKey = (summary.Provider, trimmedExternalId);
            if (sourceExternalKeys.Contains(primaryKey))
            {
                continue;
            }

            if (IsSourceCrossReference(summary.CrossReferences, sourceExternalKeys))
            {
                continue;
            }

            if (!seenProviderKeys.Add(primaryKey))
            {
                continue;
            }

            var normalizedSummary = trimmedExternalId == summary.ExternalId
                ? summary
                : summary with { ExternalId = trimmedExternalId };
            filtered.Add(recommendation with { Summary = normalizedSummary });
        }

        if (filtered.Count == 0)
        {
            return new ShowRecommendationsResponse(showId, [], statuses);
        }

        var providerKinds = filtered.Select(r => r.Summary.Provider).Distinct().ToList();
        var externalIds = filtered.Select(r => r.Summary.ExternalId).Distinct(StringComparer.Ordinal).ToList();
        var localMatches = await db.ShowExternalIds.AsNoTracking()
            .Where(e => providerKinds.Contains(e.Provider) && externalIds.Contains(e.ExternalId))
            .Select(e => new { e.Provider, e.ExternalId, e.ShowId })
            .ToListAsync(ct);

        var localMap = new Dictionary<(ProviderKind Provider, string ExternalId), Guid>(ExternalKeyComparer.Instance);
        foreach (var match in localMatches)
        {
            localMap.TryAdd((match.Provider, match.ExternalId.Trim()), match.ShowId);
        }

        var resolvedEntries = new List<(ProviderRecommendation Recommendation, Guid? LocalShowId)>(MaxRecommendations);
        var seenLocalIds = new HashSet<Guid>();
        foreach (var recommendation in filtered)
        {
            Guid? localId = localMap.TryGetValue((recommendation.Summary.Provider, recommendation.Summary.ExternalId), out var sid)
                ? sid
                : null;

            if (localId == showId)
            {
                continue;
            }

            if (localId is { } id && !seenLocalIds.Add(id))
            {
                continue;
            }

            resolvedEntries.Add((recommendation, localId));
            if (resolvedEntries.Count >= MaxRecommendations)
            {
                break;
            }
        }

        var candidateLocalIds = resolvedEntries
            .Where(x => x.LocalShowId.HasValue)
            .Select(x => x.LocalShowId!.Value)
            .Distinct()
            .ToList();

        HashSet<Guid> followedIds = [];
        if (candidateLocalIds.Count > 0 && currentUser.UserIdOrNull is { } userId && userId != Guid.Empty)
        {
            followedIds = (await db.UserShows.AsNoTracking()
                .Where(us => us.UserId == userId && candidateLocalIds.Contains(us.ShowId))
                .Select(us => us.ShowId)
                .ToListAsync(ct)).ToHashSet();
        }

        var items = resolvedEntries
            .Select(entry => entry.Recommendation.ToRecommendationItem(
                entry.LocalShowId,
                entry.LocalShowId is { } id && followedIds.Contains(id)))
            .ToList();

        return new ShowRecommendationsResponse(showId, items, statuses);
    }

    private static bool IsSourceCrossReference(
        IReadOnlyDictionary<ProviderKind, string> crossReferences,
        HashSet<(ProviderKind Provider, string ExternalId)> sourceKeys)
    {
        foreach (var (refKind, refId) in crossReferences)
        {
            if (!string.IsNullOrWhiteSpace(refId) && sourceKeys.Contains((refKind, refId.Trim())))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ExternalKeyComparer : IEqualityComparer<(ProviderKind Provider, string ExternalId)>
    {
        public static readonly ExternalKeyComparer Instance = new();

        public bool Equals((ProviderKind Provider, string ExternalId) x, (ProviderKind Provider, string ExternalId) y) =>
            x.Provider == y.Provider && string.Equals(x.ExternalId, y.ExternalId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((ProviderKind Provider, string ExternalId) obj) =>
            HashCode.Combine(obj.Provider, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ExternalId));
    }
}
