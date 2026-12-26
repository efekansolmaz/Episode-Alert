using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Validation;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Users;

/// <summary>
/// Resolves a user's saved streaming services to matching local <c>StreamingPlatform.Id</c> values
/// using strictly deterministic ID/key matching and verified TMDB regional equivalence groups.
/// </summary>
public sealed class UserStreamingPlatformMatcher(IAppDbContext db)
{
    /// <summary>
    /// Explicitly verified TMDB regional provider equivalence groups.
    /// Only add entries backed by verified provider evidence — never match by display name or fuzzy heuristics.
    /// </summary>
    public static readonly IReadOnlyList<IReadOnlyList<int>> VerifiedTmdbRegionalEquivalenceGroups =
    [
        // Amazon Prime Video uses TMDB provider 9 in US/GB/DE/JP and 119 in TR/CA/BR/AU/IN.
        [9, 119],
    ];

    private static readonly Dictionary<int, int[]> VerifiedEquivalentsByProviderId = BuildEquivalenceLookup();

    private static Dictionary<int, int[]> BuildEquivalenceLookup()
    {
        var map = new Dictionary<int, int[]>();
        foreach (var group in VerifiedTmdbRegionalEquivalenceGroups)
        {
            var distinct = group.Where(id => id > 0).Distinct().ToArray();
            foreach (var id in distinct)
            {
                map[id] = distinct.Where(other => other != id).ToArray();
            }
        }
        return map;
    }

    public static HashSet<int> ExpandEquivalentTmdbProviderIds(IEnumerable<int> tmdbProviderIds)
    {
        var expanded = new HashSet<int>();
        foreach (var id in tmdbProviderIds)
        {
            if (id <= 0) continue;
            expanded.Add(id);
            if (VerifiedEquivalentsByProviderId.TryGetValue(id, out var equivalents))
            {
                foreach (var equivalent in equivalents)
                {
                    expanded.Add(equivalent);
                }
            }
        }
        return expanded;
    }

    /// <summary>
    /// Reads the user's saved streaming services from PostgreSQL and resolves all matching local
    /// <c>StreamingPlatform.Id</c> values without making any external provider HTTP calls.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> ResolveSubscribedLocalPlatformIdsAsync(Guid userId, CancellationToken ct)
    {
        var savedRows = await db.UserStreamingServices.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => new { x.StreamingPlatformId, x.TmdbProviderId, x.PlatformKey })
            .ToListAsync(ct);

        if (savedRows.Count == 0)
        {
            return [];
        }

        var directLocalIds = new HashSet<Guid>();
        var rawTmdbIds = new HashSet<int>();

        foreach (var row in savedRows)
        {
            if (row.StreamingPlatformId is { } sid && sid != Guid.Empty)
            {
                directLocalIds.Add(sid);
            }

            if (row.TmdbProviderId is { } tid && tid > 0)
            {
                rawTmdbIds.Add(tid);
            }

            if (DiscoveryInputValidation.TryParsePlatformKey(row.PlatformKey, out var parsedKey, out _))
            {
                if (parsedKey.LocalPlatformId is { } localId && localId != Guid.Empty)
                {
                    directLocalIds.Add(localId);
                }

                if (parsedKey.TmdbProviderId is { } keyTmdbId && keyTmdbId > 0)
                {
                    rawTmdbIds.Add(keyTmdbId);
                }
            }
        }

        var expandedTmdbIds = ExpandEquivalentTmdbProviderIds(rawTmdbIds);
        if (directLocalIds.Count == 0 && expandedTmdbIds.Count == 0)
        {
            return [];
        }

        var localIds = directLocalIds.ToList();
        var tmdbIds = expandedTmdbIds.ToList();

        var query = db.StreamingPlatforms.AsNoTracking();
        if (localIds.Count > 0 && tmdbIds.Count > 0)
        {
            query = query.Where(p =>
                localIds.Contains(p.Id) ||
                (p.TmdbProviderId != null && tmdbIds.Contains(p.TmdbProviderId.Value)));
        }
        else if (localIds.Count > 0)
        {
            query = query.Where(p => localIds.Contains(p.Id));
        }
        else
        {
            query = query.Where(p => p.TmdbProviderId != null && tmdbIds.Contains(p.TmdbProviderId.Value));
        }

        return await query
            .Select(p => p.Id)
            .Distinct()
            .ToListAsync(ct);
    }
}
