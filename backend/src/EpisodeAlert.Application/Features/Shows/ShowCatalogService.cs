using System.Globalization;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Shows;

/// <summary>Discovery use cases (search, popular, genres) that combine providers with failure isolation.</summary>
public sealed class ShowCatalogService(
    IAppDbContext db,
    ICurrentUser currentUser,
    ProviderRegistry providers,
    ILogger<ShowCatalogService> logger,
    UserContextLoader? contexts = null)
{
    private static readonly string[] CatalogGenres =
        ["Action", "Adventure", "Comedy", "Crime", "Documentary", "Drama", "Family", "Fantasy", "History", "Horror",
         "Mystery", "Romance", "Science-Fiction", "Thriller", "War", "Western"];

    private static readonly Dictionary<string, string> AnimeGenreToTmdbGenreId = new(StringComparer.OrdinalIgnoreCase)
    {
        ["16"] = "16",
        ["animation"] = "16",
        ["10759"] = "10759",
        ["action"] = "10759",
        ["adventure"] = "10759",
        ["action & adventure"] = "10759",
        ["35"] = "35",
        ["comedy"] = "35",
        ["80"] = "80",
        ["crime"] = "80",
        ["99"] = "99",
        ["documentary"] = "99",
        ["18"] = "18",
        ["drama"] = "18",
        ["10751"] = "10751",
        ["family"] = "10751",
        ["10762"] = "10762",
        ["kids"] = "10762",
        ["9648"] = "9648",
        ["mystery"] = "9648",
        ["10765"] = "10765",
        ["fantasy"] = "10765",
        ["sci-fi"] = "10765",
        ["science-fiction"] = "10765",
        ["science fiction"] = "10765",
        ["sci-fi & fantasy"] = "10765",
        ["10768"] = "10768",
        ["war"] = "10768",
        ["war & politics"] = "10768",
        ["37"] = "37",
        ["western"] = "37",
    };

    private static readonly Dictionary<string, string[]> TmdbGenreIdToCatalogNames = new(StringComparer.Ordinal)
    {
        ["16"] = ["Animation"],
        ["10759"] = ["Action", "Adventure", "Action & Adventure"],
        ["35"] = ["Comedy"],
        ["80"] = ["Crime"],
        ["99"] = ["Documentary"],
        ["18"] = ["Drama"],
        ["10751"] = ["Family"],
        ["10762"] = ["Kids"],
        ["9648"] = ["Mystery"],
        ["10765"] = ["Sci-Fi & Fantasy", "Sci-Fi", "Science-Fiction", "Fantasy"],
        ["10768"] = ["War", "War & Politics"],
        ["37"] = ["Western"],
    };

    public async Task<SearchResponse> SearchAsync(string query, string type, CancellationToken ct)
    {
        query = query.Trim();
        var tasks = new List<(IShowProvider Provider, Task<IReadOnlyList<ProviderShowSummary>> Task)>();
        var statuses = new List<ProviderStatusDto>();

        void Add(IShowProvider p)
        {
            if (!p.IsConfigured) { statuses.Add(new(ProviderNames.ToApi(p.Kind), "not_configured", null)); return; }
            tasks.Add((p, p.SearchAsync(query, ct)));
        }

        if (type is "all" or "tv") { Add(providers.TvMaze); Add(providers.Tmdb); }
        if (type is "all" or "anime") Add(providers.AniList);

        var results = new List<ProviderShowSummary>();
        foreach (var (provider, task) in tasks)
        {
            try
            {
                results.AddRange(await task);
                statuses.Add(new(ProviderNames.ToApi(provider.Kind), "ok", null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Search failed for provider {Provider}", provider.Kind);
                statuses.Add(new(ProviderNames.ToApi(provider.Kind), "unavailable", "The provider is temporarily unavailable."));
            }
        }

        // Interleave so each provider's most relevant results come first, then de-duplicate.
        var ordered = results
            .Select((r, i) => (r, rank: RankWithinProvider(results, r)))
            .OrderBy(x => x.rank).ThenBy(x => ProviderOrder(x.r.Provider, x.r.ShowType))
            .Select(x => x.r);
        var deduped = Deduplicate(ordered).Take(40).ToList();
        var items = await AttachInternalStateAsync(deduped, ct);
        return new SearchResponse(items, statuses);
    }

    private static int RankWithinProvider(List<ProviderShowSummary> all, ProviderShowSummary r) =>
        all.Where(x => x.Provider == r.Provider).ToList().IndexOf(r);

    private static int ProviderOrder(ProviderKind p, ShowType t) => p switch
    {
        ProviderKind.Anilist => t == ShowType.Anime ? 0 : 3,
        ProviderKind.Tvmaze => 1,
        ProviderKind.Tmdb => 2,
        _ => 4,
    };

    public static IEnumerable<ProviderShowSummary> Deduplicate(IEnumerable<ProviderShowSummary> items)
    {
        var seen = new HashSet<string>();
        foreach (var item in items)
        {
            var key = $"{NormalizeTitle(item.Title)}|{item.FirstAirDate?.Year}";
            if (seen.Add(key)) yield return item;
        }
    }

    public static string NormalizeTitle(string title)
    {
        var formD = title.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in formD)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    public Task<PopularResponse> GetPopularAsync(ShowType type, string sort, string? genre, string? country, int page, CancellationToken ct) =>
        GetPopularAsync(type, sort, genre, country, page, watchRegion: null, platforms: null, availability: null, ct);

    public async Task<PopularResponse> GetPopularAsync(
        ShowType type,
        string sort,
        string? genre,
        string? country,
        int page,
        string? watchRegion,
        IReadOnlyList<DiscoverPlatformFilterKey>? platforms,
        IReadOnlyList<AvailabilityType>? availability,
        CancellationToken ct)
    {
        var requestedPlatforms = platforms ?? [];
        var requestedAvailability = availability ?? [];
        var hasWatchFilters = requestedPlatforms.Count > 0 || requestedAvailability.Count > 0;
        var safePage = Math.Clamp(page, 1, 20);

        if (!hasWatchFilters)
        {
            var query = new DiscoverQuery(type, sort, genre, country, safePage);
            var statuses = new List<ProviderStatusDto>();
            IShowProvider provider = type == ShowType.Anime ? providers.AniList : providers.Tmdb;

            if (provider.IsConfigured)
            {
                try
                {
                    var list = type == ShowType.Anime
                        ? await providers.AniList.BrowseAsync(query, ct)
                        : await providers.Tmdb.DiscoverAsync(query, ct);
                    statuses.Add(new(ProviderNames.ToApi(provider.Kind), "ok", null));
                    return new PopularResponse(await AttachInternalStateAsync(list, ct), statuses, ProviderNames.ToApi(provider.Kind));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Popular listing failed for {Provider}", provider.Kind);
                    statuses.Add(new(ProviderNames.ToApi(provider.Kind), "unavailable", "The provider is temporarily unavailable."));
                }
            }
            else
            {
                statuses.Add(new(ProviderNames.ToApi(provider.Kind), "not_configured", null));
            }

            return await QueryCatalogFallbackAsync(type, genre, country, safePage, watchRegion: null, localPlatformIds: [], availabilityTypes: [], statuses, ct);
        }

        // Regional streaming platform / monetization filtering is active.
        // Never route anime platform-filtered requests through AniList (it does not support regional streaming filters).
        var effectiveWatchRegion = watchRegion;
        if (string.IsNullOrWhiteSpace(effectiveWatchRegion))
        {
            if (currentUser.UserIdOrNull is { } uid && uid != Guid.Empty)
            {
                var loader = contexts ?? new UserContextLoader(db);
                effectiveWatchRegion = (await loader.LoadAsync(uid, ct)).PrimaryCountry;
            }
            else
            {
                effectiveWatchRegion = "US";
            }
        }

        var (resolvedTmdbIds, resolvedLocalIds, allKeysResolvedToTmdb) = await ResolvePlatformFiltersAsync(requestedPlatforms, ct);
        var canUseTmdbForPlatforms = requestedPlatforms.Count == 0 || allKeysResolvedToTmdb;
        var filteredStatuses = new List<ProviderStatusDto>();

        if (type == ShowType.Anime)
        {
            string? tmdbAnimeGenre = "16";
            var animeGenreSupported = true;
            if (!string.IsNullOrWhiteSpace(genre))
            {
                if (AnimeGenreToTmdbGenreId.TryGetValue(genre.Trim(), out var mappedId))
                {
                    tmdbAnimeGenre = mappedId == "16" ? "16" : $"16,{mappedId}";
                }
                else
                {
                    animeGenreSupported = false;
                }
            }

            if (providers.Tmdb.IsConfigured && canUseTmdbForPlatforms && animeGenreSupported)
            {
                try
                {
                    var tmdbQuery = new DiscoverQuery(
                        ShowType.Anime,
                        sort,
                        tmdbAnimeGenre,
                        country ?? "JP",
                        safePage,
                        effectiveWatchRegion,
                        resolvedTmdbIds,
                        requestedAvailability);
                    var list = await providers.Tmdb.DiscoverAsync(tmdbQuery, ct);
                    filteredStatuses.Add(new(
                        "tmdb",
                        "ok",
                        "Regional anime platform filtering uses TMDB/JustWatch availability data; AniList does not support regional platform filtering."));
                    return new PopularResponse(await AttachInternalStateAsync(list, ct), filteredStatuses, "tmdb");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Filtered anime discovery failed for TMDB in {WatchRegion}", effectiveWatchRegion);
                    filteredStatuses.Add(new(
                        "tmdb",
                        "unavailable",
                        "TMDB is temporarily unavailable; showing local catalog anime availability. AniList does not support regional platform filtering."));
                }
            }
            else if (!providers.Tmdb.IsConfigured)
            {
                filteredStatuses.Add(new(
                    "tmdb",
                    "not_configured",
                    "TMDB is not configured on this server; showing local catalog anime availability. AniList does not support regional platform filtering."));
            }
            else if (!animeGenreSupported)
            {
                filteredStatuses.Add(new(
                    "tmdb",
                    "unavailable",
                    $"Genre '{genre}' is not supported by TMDB regional anime filtering; showing local catalog matches. AniList does not support regional platform filtering."));
            }
            else
            {
                filteredStatuses.Add(new(
                    "tmdb",
                    "unavailable",
                    "One or more selected platforms are only known in the local catalog; showing local catalog anime matches. AniList does not support regional platform filtering."));
            }
        }
        else
        {
            if (providers.Tmdb.IsConfigured && canUseTmdbForPlatforms)
            {
                try
                {
                    var tmdbQuery = new DiscoverQuery(
                        ShowType.Tv,
                        sort,
                        genre,
                        country,
                        safePage,
                        effectiveWatchRegion,
                        resolvedTmdbIds,
                        requestedAvailability);
                    var list = await providers.Tmdb.DiscoverAsync(tmdbQuery, ct);
                    filteredStatuses.Add(new("tmdb", "ok", null));
                    return new PopularResponse(await AttachInternalStateAsync(list, ct), filteredStatuses, "tmdb");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Filtered TV discovery failed for TMDB in {WatchRegion}", effectiveWatchRegion);
                    filteredStatuses.Add(new("tmdb", "unavailable", "TMDB is temporarily unavailable; showing local catalog availability."));
                }
            }
            else if (!providers.Tmdb.IsConfigured)
            {
                filteredStatuses.Add(new("tmdb", "not_configured", "TMDB is not configured on this server; showing local catalog availability."));
            }
            else
            {
                filteredStatuses.Add(new("tmdb", "unavailable", "One or more selected platforms are only known in the local catalog; showing local catalog matches."));
            }
        }

        if (requestedPlatforms.Count > 0 && resolvedLocalIds.Count == 0)
        {
            return new PopularResponse([], filteredStatuses, "catalog");
        }

        return await QueryCatalogFallbackAsync(
            type,
            genre,
            country,
            safePage,
            effectiveWatchRegion,
            resolvedLocalIds,
            requestedAvailability,
            filteredStatuses,
            ct);
    }

    private async Task<(IReadOnlyList<int> TmdbIds, IReadOnlyList<Guid> LocalIds, bool AllKeysResolvedToTmdb)> ResolvePlatformFiltersAsync(
        IReadOnlyList<DiscoverPlatformFilterKey> requested,
        CancellationToken ct)
    {
        if (requested.Count == 0)
        {
            return ([], [], true);
        }

        var directTmdbIds = requested.Where(k => k.TmdbProviderId.HasValue).Select(k => k.TmdbProviderId!.Value).Distinct().ToList();
        var directLocalIds = requested.Where(k => k.LocalPlatformId.HasValue).Select(k => k.LocalPlatformId!.Value).Distinct().ToList();

        var localRows = await db.StreamingPlatforms.AsNoTracking()
            .Where(p => (directLocalIds.Count > 0 && directLocalIds.Contains(p.Id))
                        || (directTmdbIds.Count > 0 && p.TmdbProviderId != null && directTmdbIds.Contains(p.TmdbProviderId.Value)))
            .Select(p => new { p.Id, p.TmdbProviderId })
            .ToListAsync(ct);

        var tmdbIds = new HashSet<int>(directTmdbIds);
        var localIds = new HashSet<Guid>();
        var localToTmdb = new Dictionary<Guid, int?>();
        foreach (var row in localRows)
        {
            localIds.Add(row.Id);
            localToTmdb[row.Id] = row.TmdbProviderId;
            if (row.TmdbProviderId is { } tid && tid > 0)
            {
                tmdbIds.Add(tid);
            }
        }

        var allResolvedToTmdb = true;
        foreach (var key in requested)
        {
            if (key.TmdbProviderId.HasValue)
            {
                continue;
            }

            if (key.LocalPlatformId is { } lid && localToTmdb.TryGetValue(lid, out var tid) && tid is > 0)
            {
                continue;
            }

            allResolvedToTmdb = false;
        }

        return (
            tmdbIds.Order().ToList(),
            localIds.Order().ToList(),
            allResolvedToTmdb);
    }

    private async Task<PopularResponse> QueryCatalogFallbackAsync(
        ShowType type,
        string? genre,
        string? country,
        int page,
        string? watchRegion,
        IReadOnlyList<Guid> localPlatformIds,
        IReadOnlyList<AvailabilityType> availabilityTypes,
        IReadOnlyList<ProviderStatusDto> statuses,
        CancellationToken ct)
    {
        // Honest fallback: titles already in the EpisodeAlert catalogue, ranked deterministically.
        var catalog = db.Shows.AsNoTracking().Include(s => s.ExternalIds).Where(s => s.ShowType == type);
        if (!string.IsNullOrWhiteSpace(genre))
        {
            var trimmedGenre = genre.Trim();
            string[]? mappedNames = null;
            if (TmdbGenreIdToCatalogNames.TryGetValue(trimmedGenre, out var directNames))
            {
                mappedNames = directNames;
            }
            else if (AnimeGenreToTmdbGenreId.TryGetValue(trimmedGenre, out var mappedTmdbId) &&
                     TmdbGenreIdToCatalogNames.TryGetValue(mappedTmdbId, out var aliasNames))
            {
                mappedNames = aliasNames;
            }

            if (mappedNames is not null)
            {
                catalog = mappedNames.Length switch
                {
                    1 => catalog.Where(s => s.Genres.Contains(mappedNames[0])),
                    2 => catalog.Where(s => s.Genres.Contains(mappedNames[0]) || s.Genres.Contains(mappedNames[1])),
                    3 => catalog.Where(s => s.Genres.Contains(mappedNames[0]) || s.Genres.Contains(mappedNames[1]) || s.Genres.Contains(mappedNames[2])),
                    _ => catalog.Where(s => s.Genres.Contains(mappedNames[0]) || s.Genres.Contains(mappedNames[1]) || s.Genres.Contains(mappedNames[2]) || s.Genres.Contains(mappedNames[3])),
                };
            }
            else
            {
                catalog = catalog.Where(s => s.Genres.Contains(trimmedGenre));
            }
        }
        if (!string.IsNullOrWhiteSpace(country)) catalog = catalog.Where(s => s.OriginCountry == country);
        if (!string.IsNullOrWhiteSpace(watchRegion))
        {
            catalog = catalog.Where(s => db.PlatformAvailability.Any(a =>
                a.ShowId == s.Id &&
                a.CountryCode == watchRegion &&
                (localPlatformIds.Count == 0 || localPlatformIds.Contains(a.StreamingPlatformId)) &&
                (availabilityTypes.Count == 0 || availabilityTypes.Contains(a.AvailabilityType))));
        }

        var shows = await catalog
            .OrderByDescending(s => db.UserShows.Count(us => us.ShowId == s.Id))
            .ThenByDescending(s => s.Popularity)
            .ThenBy(s => s.Title)
            .ThenBy(s => s.Id)
            .Skip((page - 1) * 20).Take(20)
            .ToListAsync(ct);
        var followed = await FollowedSetAsync(shows.Select(s => s.Id).ToList(), ct);
        return new PopularResponse(shows.Select(s => s.ToSummary(followed.Contains(s.Id))).ToList(), statuses, "catalog");
    }

    public async Task<IReadOnlyList<GenreDto>> GetGenresAsync(ShowType type, CancellationToken ct)
    {
        if (type == ShowType.Anime) return providers.AniList.Genres.Select(g => new GenreDto(g.Id, g.Name)).ToList();
        if (providers.Tmdb.IsConfigured)
        {
            try { return (await providers.Tmdb.GetGenresAsync(ct)).Select(g => new GenreDto(g.Id, g.Name)).ToList(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning(ex, "TMDB genres unavailable"); }
        }
        return CatalogGenres.Select(g => new GenreDto(g, g)).ToList();
    }

    private async Task<IReadOnlyList<ShowSummaryDto>> AttachInternalStateAsync(IReadOnlyList<ProviderShowSummary> items, CancellationToken ct)
    {
        if (items.Count == 0) return [];
        var keySet = items.Select(i => i.Provider + ":" + i.ExternalId).ToHashSet(StringComparer.Ordinal);
        var providers = items.Select(i => i.Provider).Distinct().ToList();
        var externals = items.Select(i => i.ExternalId).Distinct().ToList();
        var matches = await db.ShowExternalIds.AsNoTracking()
            .Where(e => providers.Contains(e.Provider) && externals.Contains(e.ExternalId))
            .Select(e => new { e.Provider, e.ExternalId, e.ShowId })
            .ToListAsync(ct);
        var map = matches.Where(m => keySet.Contains(m.Provider + ":" + m.ExternalId))
            .ToDictionary(m => m.Provider + ":" + m.ExternalId, m => m.ShowId);
        var followed = await FollowedSetAsync(map.Values.ToList(), ct);
        return items.Select(i =>
        {
            Guid? id = map.TryGetValue(i.Provider + ":" + i.ExternalId, out var sid) ? sid : null;
            return i.ToSummary(id, id is { } x && followed.Contains(x));
        }).ToList();
    }

    private async Task<HashSet<Guid>> FollowedSetAsync(List<Guid> showIds, CancellationToken ct)
    {
        if (showIds.Count == 0 || currentUser.UserIdOrNull is not { } userId) return [];
        return (await db.UserShows.AsNoTracking().Where(us => us.UserId == userId && showIds.Contains(us.ShowId))
            .Select(us => us.ShowId).ToListAsync(ct)).ToHashSet();
    }
}
