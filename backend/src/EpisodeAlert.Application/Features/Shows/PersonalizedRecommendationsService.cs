using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Shows;

/// <summary>
/// Builds deterministic, privacy-isolated, bounded personalized recommendations from the caller's
/// watchlist, favorites, tracking status, viewing progress, and TMDB/AniList provider data.
/// </summary>
public sealed class PersonalizedRecommendationsService(
    IAppDbContext db,
    ICurrentUser currentUser,
    ProviderRegistry providers,
    TimeProvider clock,
    ILogger<PersonalizedRecommendationsService> logger)
{
    public const int DefaultLimit = 12;
    public const int MinLimit = 1;
    public const int MaxLimit = 20;

    public const int MaxTotalProviderCalls = 4;
    public const int MaxTmdbCalls = 3;
    public const int MaxAniListCalls = 2;
    public const int MaxCandidatesPerSeed = 12;
    public const int MaxCatalogFallbackCandidates = 100;

    public static readonly TimeSpan ProviderPhaseTimeout = TimeSpan.FromSeconds(12);

    private static readonly Dictionary<string, (string Key, string Display)> GenreSynonyms =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["science-fiction"] = ("sci-fi", "Sci-Fi"),
            ["science fiction"] = ("sci-fi", "Sci-Fi"),
            ["sci-fi"] = ("sci-fi", "Sci-Fi"),
            ["scifi"] = ("sci-fi", "Sci-Fi"),
        };

    public async Task<PersonalizedRecommendationsResponse> GetRecommendationsAsync(
        int limit = DefaultLimit,
        CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, MinLimit, MaxLimit);
        var userId = currentUser.UserId;

        // Query 1: Watchlist signals (scalar projection only, omitting Show.Overview).
        var userShows = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId)
            .Select(us => new UserShowSignal(
                us.ShowId,
                us.TrackingStatus,
                us.IsFavorite,
                us.AddedAt,
                us.Show!.Title,
                us.Show.ShowType,
                us.Show.Genres,
                us.Show.FirstAirDate,
                us.Show.DataOrigin))
            .ToListAsync(ct);

        if (userShows.Count == 0)
        {
            return new PersonalizedRecommendationsResponse(PersonalizedRecommendationMode.EmptyWatchlist, [], []);
        }

        var positiveShows = userShows
            .Where(s => s.TrackingStatus != TrackingStatus.Dropped && s.DataOrigin != DataOrigin.DevSeed)
            .ToList();

        if (positiveShows.Count == 0)
        {
            return new PersonalizedRecommendationsResponse(PersonalizedRecommendationMode.Personalized, [], []);
        }

        // Query 2: External identifiers for ALL followed shows (including Dropped) via correlated semi-join.
        var followedExternalRows = await db.ShowExternalIds.AsNoTracking()
            .Where(e => db.UserShows.Any(us => us.UserId == userId && us.ShowId == e.ShowId))
            .Select(e => new { e.ShowId, e.Provider, e.ExternalId })
            .ToListAsync(ct);

        var excludedShowIds = userShows.Select(s => s.ShowId).ToHashSet();
        var excludedExternalKeys = new HashSet<(ProviderKind Provider, string ExternalId)>(ExternalKeyComparer.Instance);
        var externalIdsByShow = new Dictionary<Guid, Dictionary<ProviderKind, string>>();

        foreach (var row in followedExternalRows)
        {
            if (string.IsNullOrWhiteSpace(row.ExternalId))
            {
                continue;
            }

            var trimmed = row.ExternalId.Trim();
            excludedExternalKeys.Add((row.Provider, trimmed));
            if (!externalIdsByShow.TryGetValue(row.ShowId, out var map))
            {
                map = [];
                externalIdsByShow[row.ShowId] = map;
            }
            map.TryAdd(row.Provider, trimmed);
        }

        var exclusionContext = BuildExclusionContext(userShows, excludedShowIds, excludedExternalKeys, externalIdsByShow);

        // Infer canonical genre affinities strictly from positive (non-Dropped, non-DevSeed) shows.
        var overallGenres = new GenreAffinityAccumulator();
        var tvGenres = new GenreAffinityAccumulator();
        var animeGenres = new GenreAffinityAccumulator();

        foreach (var show in positiveShows)
        {
            var weight = (show.IsFavorite ? 3.0 : 1.0) + GetGenreStatusWeight(show.TrackingStatus);
            overallGenres.AddShowGenres(show.Genres, weight);
            if (show.ShowType == ShowType.Anime)
            {
                animeGenres.AddShowGenres(show.Genres, weight);
            }
            else
            {
                tvGenres.AddShowGenres(show.Genres, weight);
            }
        }

        var overallGenreMap = overallGenres.ToNormalizedMap();
        var orderedTvGenres = tvGenres.ToOrderedList();
        var orderedAnimeGenres = animeGenres.ToOrderedList();

        // Determine eligible recommendation seeds and needed providers.
        var eligibleSeeds = new List<SeedCandidate>();
        var tmdbNeeded = false;
        var aniListNeeded = false;

        foreach (var show in positiveShows)
        {
            externalIdsByShow.TryGetValue(show.ShowId, out var extMap);
            var resolved = ResolveSeedProvider(show.ShowType, extMap, providers);
            if (resolved is { } match)
            {
                eligibleSeeds.Add(new SeedCandidate(show, match.Kind, match.ExternalId));
                if (match.Kind == ProviderKind.Tmdb) tmdbNeeded = true;
                else if (match.Kind == ProviderKind.Anilist) aniListNeeded = true;
            }
            else
            {
                // Still mark provider as needed if show has an unconfigured TMDB/AniList ID or genres for backfill.
                var hasTmdbId = extMap?.ContainsKey(ProviderKind.Tmdb) == true;
                var hasAniListId = extMap?.ContainsKey(ProviderKind.Anilist) == true;
                if (show.ShowType == ShowType.Anime)
                {
                    if (hasAniListId || orderedAnimeGenres.Count > 0) aniListNeeded = true;
                    else if (hasTmdbId) tmdbNeeded = true;
                }
                else
                {
                    if (hasTmdbId || orderedTvGenres.Count > 0) tmdbNeeded = true;
                    else if (hasAniListId) aniListNeeded = true;
                }
            }
        }

        if (positiveShows.Any(s => s.ShowType == ShowType.Tv) && orderedTvGenres.Count > 0)
        {
            tmdbNeeded = true;
        }
        if (positiveShows.Any(s => s.ShowType == ShowType.Anime) && orderedAnimeGenres.Count > 0)
        {
            aniListNeeded = true;
        }

        if (eligibleSeeds.Count == 0 && overallGenreMap.Count == 0)
        {
            return new PersonalizedRecommendationsResponse(PersonalizedRecommendationMode.Personalized, [], []);
        }

        // Query 3: Viewing progress aggregation (correlated semi-join), skipped when <= 1 eligible seed.
        Dictionary<Guid, (int WatchedCount, DateTimeOffset LastWatchedAt)> progressByShow = [];
        if (eligibleSeeds.Count > 1)
        {
            var progressRows = await db.UserEpisodeProgress.AsNoTracking()
                .Where(p => p.UserId == userId &&
                            p.IsWatched &&
                            db.UserShows.Any(us => us.UserId == userId &&
                                                   us.ShowId == p.Episode!.ShowId &&
                                                   us.TrackingStatus != TrackingStatus.Dropped))
                .GroupBy(p => p.Episode!.ShowId)
                .Select(g => new { ShowId = g.Key, WatchedCount = g.Count(), LastWatchedAt = g.Max(x => x.WatchedAt) })
                .ToListAsync(ct);

            progressByShow = progressRows.ToDictionary(x => x.ShowId, x => (x.WatchedCount, x.LastWatchedAt));
        }

        var now = clock.GetUtcNow();
        var scoredSeeds = eligibleSeeds
            .Select(s =>
            {
                var (watchedCount, lastWatchedAt) = progressByShow.TryGetValue(s.Show.ShowId, out var p)
                    ? (p.WatchedCount, (DateTimeOffset?)p.LastWatchedAt)
                    : (0, null);
                var score = ScoreSeed(s.Show, watchedCount, lastWatchedAt, now);
                var activityAt = lastWatchedAt ?? s.Show.AddedAt;
                return new ScoredSeed(s.Show.ShowId, s.Show.Title, s.Show.ShowType, s.Provider, s.ExternalId, score, activityAt);
            })
            .OrderByDescending(s => s.Score)
            .ThenByDescending(s => s.ActivityAt)
            .ThenBy(s => s.ShowId)
            .ToList();

        var tmdbSeedsAll = scoredSeeds.Where(s => s.Provider == ProviderKind.Tmdb).ToList();
        var aniListSeedsAll = scoredSeeds.Where(s => s.Provider == ProviderKind.Anilist).ToList();

        var tmdbConfigured = tmdbNeeded && providers.Tmdb.IsConfigured;
        var aniListConfigured = aniListNeeded && providers.AniList.IsConfigured;

        var (tmdbBudget, aniListBudget) = AllocateBudgets(
            tmdbConfigured,
            aniListConfigured,
            tmdbSeedsAll.Count,
            aniListSeedsAll.Count,
            orderedTvGenres.Count > 0,
            orderedAnimeGenres.Count > 0);

        var selectedTmdbSeeds = tmdbSeedsAll.Take(tmdbBudget).ToList();
        var selectedAniListSeeds = aniListSeedsAll.Take(aniListBudget).ToList();

        var bothProvidersActive = tmdbBudget > 0 && aniListBudget > 0;
        var tmdbBackfillTarget = bothProvidersActive ? (safeLimit + 1) / 2 : safeLimit;
        var aniListBackfillTarget = bothProvidersActive ? (safeLimit + 1) / 2 : safeLimit;

        // Provider orchestration: linked 12s timeout, parallel across providers, sequential within each provider.
        using var timeoutCts = new CancellationTokenSource(ProviderPhaseTimeout, clock);
        using var providerCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var chainTasks = new List<Task<ProviderChainResult>>(2);
        if (tmdbBudget > 0)
        {
            chainTasks.Add(RunTmdbChainAsync(
                selectedTmdbSeeds,
                tmdbBudget,
                tmdbBackfillTarget,
                orderedTvGenres,
                exclusionContext,
                ct,
                providerCts.Token));
        }
        if (aniListBudget > 0)
        {
            chainTasks.Add(RunAniListChainAsync(
                selectedAniListSeeds,
                aniListBudget,
                aniListBackfillTarget,
                orderedAnimeGenres,
                exclusionContext,
                ct,
                providerCts.Token));
        }

        var chainResults = chainTasks.Count > 0 ? await Task.WhenAll(chainTasks) : [];

        // Never return partial results if the caller explicitly aborted the request.
        ct.ThrowIfCancellationRequested();

        var statuses = new List<ProviderStatusDto>(2);
        if (tmdbNeeded && !providers.Tmdb.IsConfigured)
        {
            statuses.Add(new ProviderStatusDto(ProviderNames.ToApi(ProviderKind.Tmdb), "not_configured", null));
        }
        if (aniListNeeded && !providers.AniList.IsConfigured)
        {
            statuses.Add(new ProviderStatusDto(ProviderNames.ToApi(ProviderKind.Anilist), "not_configured", null));
        }

        var anyProviderHealthy = false;
        ProviderUnavailableException? lastOutageFailure = null;
        var rawTier1 = new List<RawTier1Candidate>();
        var rawTier2 = new List<RawTier2Candidate>();

        foreach (var result in chainResults)
        {
            if (result.CallsSucceeded > 0 || result.NotFoundFailures > 0 || result.GenreListSucceeded)
            {
                anyProviderHealthy = true;
                statuses.Add(new ProviderStatusDto(ProviderNames.ToApi(result.Provider), "ok", null));
            }
            else if (result.OutageFailures > 0)
            {
                statuses.Add(new ProviderStatusDto(
                    ProviderNames.ToApi(result.Provider),
                    "unavailable",
                    "The provider is temporarily unavailable."));
                lastOutageFailure ??= result.LastOutageFailure;
            }

            rawTier1.AddRange(result.Tier1);
            rawTier2.AddRange(result.Tier2);
        }

        // Pre-filter invalid/excluded candidates before batch DB hydration.
        var preFilteredTier1 = rawTier1
            .Where(c => IsValidAndNotExcluded(c.Summary, exclusionContext))
            .Select(c => c with { Summary = NormalizeExternalId(c.Summary) })
            .ToList();

        var preFilteredTier2 = rawTier2
            .Where(c => IsValidAndNotExcluded(c.Summary, exclusionContext))
            .Select(c => c with { Summary = NormalizeExternalId(c.Summary) })
            .ToList();

        // Query 4: Batch candidate local catalog hydration with exact in-memory intersection.
        var localMap = await HydrateLocalShowIdsAsync(
            preFilteredTier1.Select(c => c.Summary).Concat(preFilteredTier2.Select(c => c.Summary)),
            ct);

        var hydratedTier1 = HydrateAndExclude(preFilteredTier1, c => c.Summary, localMap, excludedShowIds)
            .Select(x => new HydratedTier1(x.Candidate, x.LocalShowId, ShowCatalogService.NormalizeTitle(x.Candidate.Summary.Title)))
            .ToList();

        var hydratedTier2 = HydrateAndExclude(preFilteredTier2, c => c.Summary, localMap, excludedShowIds)
            .Select(x => new HydratedTier2(x.Candidate, x.LocalShowId, ShowCatalogService.NormalizeTitle(x.Candidate.Summary.Title)))
            .ToList();

        // Merge & score Tier 1 (direct seed recommendations).
        var mergedTier1 = MergeAndScoreTier1(hydratedTier1, overallGenreMap);

        // Merge & score Tier 2 (inferred genre backfill), excluding anything already represented in Tier 1.
        var mergedTier2 = MergeAndScoreTier2(hydratedTier2, mergedTier1, overallGenreMap);

        // Two-pass diversity + TV/Anime balancing (Tier 1 always precedes Tier 2).
        var wantBothTypes = positiveShows.Any(s => s.ShowType == ShowType.Tv) &&
                            positiveShows.Any(s => s.ShowType == ShowType.Anime);
        var selected = SelectBalancedItems(mergedTier1, mergedTier2, safeLimit, wantBothTypes);

        if (selected.Count > 0)
        {
            return new PersonalizedRecommendationsResponse(PersonalizedRecommendationMode.Personalized, selected, statuses);
        }

        // Total provider outage: return local catalog fallback if available, otherwise propagate 503.
        if (!anyProviderHealthy && lastOutageFailure is not null)
        {
            var fallbackItems = await LoadCatalogFallbackAsync(userId, positiveShows, overallGenreMap, exclusionContext, safeLimit, wantBothTypes, ct);
            if (fallbackItems.Count > 0)
            {
                return new PersonalizedRecommendationsResponse(PersonalizedRecommendationMode.FallbackCatalog, fallbackItems, statuses);
            }

            throw lastOutageFailure;
        }

        // All needed providers unconfigured (zero outages): return catalog fallback if available, else empty personalized.
        if (!anyProviderHealthy)
        {
            var fallbackItems = await LoadCatalogFallbackAsync(userId, positiveShows, overallGenreMap, exclusionContext, safeLimit, wantBothTypes, ct);
            var mode = fallbackItems.Count > 0
                ? PersonalizedRecommendationMode.FallbackCatalog
                : PersonalizedRecommendationMode.Personalized;
            return new PersonalizedRecommendationsResponse(mode, fallbackItems, statuses);
        }

        // At least one provider was healthy (including all-404 seeds or unmatched genres) with zero unfollowed matches:
        // NEVER 503 and NEVER mislabel as fallback_catalog.
        var catalogMatches = await LoadCatalogFallbackAsync(userId, positiveShows, overallGenreMap, exclusionContext, safeLimit, wantBothTypes, ct);
        return new PersonalizedRecommendationsResponse(PersonalizedRecommendationMode.Personalized, catalogMatches, statuses);
    }

    private async Task<ProviderChainResult> RunTmdbChainAsync(
        IReadOnlyList<ScoredSeed> seeds,
        int budget,
        int backfillTarget,
        IReadOnlyList<GenreAffinityEntry> orderedTvGenres,
        ExclusionContext exclusionContext,
        CancellationToken callerCt,
        CancellationToken providerCt)
    {
        var tier1 = new List<RawTier1Candidate>();
        var tier2 = new List<RawTier2Candidate>();
        var callsUsed = 0;
        var callsSucceeded = 0;
        var notFoundFailures = 0;
        var outageFailures = 0;
        var genreListSucceeded = false;
        var shortCircuited = false;
        ProviderUnavailableException? lastOutageFailure = null;

        foreach (var seed in seeds)
        {
            if (callsUsed >= budget) break;
            callerCt.ThrowIfCancellationRequested();
            if (providerCt.IsCancellationRequested)
            {
                outageFailures++;
                lastOutageFailure ??= new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB recommendations timed out.");
                shortCircuited = true;
                break;
            }

            callsUsed++;
            try
            {
                var recs = await providers.Tmdb.GetRecommendationsAsync(seed.ExternalId, MaxCandidatesPerSeed, providerCt);
                callsSucceeded++;
                for (var i = 0; i < Math.Min(recs.Count, MaxCandidatesPerSeed); i++)
                {
                    tier1.Add(new RawTier1Candidate(seed, i, recs[i].Summary, recs[i].RelationType));
                }
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                logger.LogWarning("Personalized TMDB recommendations timed out for seed {ShowId}", seed.ShowId);
                outageFailures++;
                lastOutageFailure = new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB recommendations timed out.", ex);
                shortCircuited = true;
                break;
            }
            catch (ProviderUnavailableException ex)
            {
                if (IsPerShowNotFound(ex))
                {
                    logger.LogWarning("TMDB seed {ShowId} returned not found while building personalized recommendations", seed.ShowId);
                    notFoundFailures++;
                }
                else
                {
                    logger.LogWarning("TMDB unavailable while building personalized recommendations: {ExceptionType}", ex.GetType().Name);
                    outageFailures++;
                    lastOutageFailure = ex;
                    shortCircuited = true;
                    break;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected TMDB error while building personalized recommendations for seed {ShowId}", seed.ShowId);
                outageFailures++;
                lastOutageFailure = new ProviderUnavailableException(ProviderKind.Tmdb, "Recommendations temporarily unavailable.", ex);
                shortCircuited = true;
                break;
            }
        }

        // Optional genre backfill only if provider stayed healthy and budget remains.
        if (!shortCircuited && !providerCt.IsCancellationRequested && callsUsed < budget && orderedTvGenres.Count > 0)
        {
            var uniqueCount = CountUniqueUnfollowed(tier1.Select(c => c.Summary), exclusionContext);
            if (uniqueCount < backfillTarget)
            {
                callerCt.ThrowIfCancellationRequested();
                try
                {
                    var tmdbGenreList = await providers.Tmdb.GetGenresAsync(providerCt);
                    genreListSucceeded = true;
                    var matched = MatchTmdbGenre(orderedTvGenres, tmdbGenreList);
                    if (matched is { } genreMatch)
                    {
                        callsUsed++;
                        var discovered = await providers.Tmdb.DiscoverAsync(
                            new DiscoverQuery(ShowType.Tv, "popular", genreMatch.ProviderGenreId, null, 1),
                            providerCt);
                        callsSucceeded++;
                        foreach (var item in discovered.Take(MaxCandidatesPerSeed))
                        {
                            tier2.Add(new RawTier2Candidate(item, genreMatch.DisplayName));
                        }
                    }
                }
                catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    logger.LogWarning("Personalized TMDB genre backfill timed out");
                    outageFailures++;
                    lastOutageFailure ??= new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB genre backfill timed out.", ex);
                }
                catch (ProviderUnavailableException ex)
                {
                    logger.LogWarning("TMDB genre backfill unavailable: {ExceptionType}", ex.GetType().Name);
                    outageFailures++;
                    lastOutageFailure ??= ex;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Unexpected TMDB error during genre backfill");
                    outageFailures++;
                    lastOutageFailure ??= new ProviderUnavailableException(ProviderKind.Tmdb, "Genre backfill temporarily unavailable.", ex);
                }
            }
        }

        return new ProviderChainResult(
            ProviderKind.Tmdb,
            callsSucceeded,
            notFoundFailures,
            outageFailures,
            genreListSucceeded,
            lastOutageFailure,
            tier1,
            tier2);
    }

    private async Task<ProviderChainResult> RunAniListChainAsync(
        IReadOnlyList<ScoredSeed> seeds,
        int budget,
        int backfillTarget,
        IReadOnlyList<GenreAffinityEntry> orderedAnimeGenres,
        ExclusionContext exclusionContext,
        CancellationToken callerCt,
        CancellationToken providerCt)
    {
        var tier1 = new List<RawTier1Candidate>();
        var tier2 = new List<RawTier2Candidate>();
        var callsUsed = 0;
        var callsSucceeded = 0;
        var notFoundFailures = 0;
        var outageFailures = 0;
        var shortCircuited = false;
        ProviderUnavailableException? lastOutageFailure = null;

        foreach (var seed in seeds)
        {
            if (callsUsed >= budget) break;
            callerCt.ThrowIfCancellationRequested();
            if (providerCt.IsCancellationRequested)
            {
                outageFailures++;
                lastOutageFailure ??= new ProviderUnavailableException(ProviderKind.Anilist, "AniList recommendations timed out.");
                shortCircuited = true;
                break;
            }

            callsUsed++;
            try
            {
                var recs = await providers.AniList.GetRecommendationsAsync(seed.ExternalId, MaxCandidatesPerSeed, providerCt);
                callsSucceeded++;
                for (var i = 0; i < Math.Min(recs.Count, MaxCandidatesPerSeed); i++)
                {
                    tier1.Add(new RawTier1Candidate(seed, i, recs[i].Summary, recs[i].RelationType));
                }
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                logger.LogWarning("Personalized AniList recommendations timed out for seed {ShowId}", seed.ShowId);
                outageFailures++;
                lastOutageFailure = new ProviderUnavailableException(ProviderKind.Anilist, "AniList recommendations timed out.", ex);
                shortCircuited = true;
                break;
            }
            catch (ProviderUnavailableException ex)
            {
                if (IsPerShowNotFound(ex))
                {
                    logger.LogWarning("AniList seed {ShowId} returned not found while building personalized recommendations", seed.ShowId);
                    notFoundFailures++;
                }
                else
                {
                    logger.LogWarning("AniList unavailable while building personalized recommendations: {ExceptionType}", ex.GetType().Name);
                    outageFailures++;
                    lastOutageFailure = ex;
                    shortCircuited = true;
                    break;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unexpected AniList error while building personalized recommendations for seed {ShowId}", seed.ShowId);
                outageFailures++;
                lastOutageFailure = new ProviderUnavailableException(ProviderKind.Anilist, "Recommendations temporarily unavailable.", ex);
                shortCircuited = true;
                break;
            }
        }

        // Optional genre backfill strictly capped inside AniList's combined MaxAniListCalls budget.
        if (!shortCircuited && !providerCt.IsCancellationRequested && callsUsed < budget && orderedAnimeGenres.Count > 0)
        {
            var uniqueCount = CountUniqueUnfollowed(tier1.Select(c => c.Summary), exclusionContext);
            if (uniqueCount < backfillTarget)
            {
                callerCt.ThrowIfCancellationRequested();
                var matched = MatchAniListGenre(orderedAnimeGenres, providers.AniList.Genres);
                if (matched is { } genreMatch)
                {
                    callsUsed++;
                    try
                    {
                        var browsed = await providers.AniList.BrowseAsync(
                            new DiscoverQuery(ShowType.Anime, "popular", genreMatch.ProviderGenreId, null, 1),
                            providerCt);
                        callsSucceeded++;
                        foreach (var item in browsed.Take(MaxCandidatesPerSeed))
                        {
                            tier2.Add(new RawTier2Candidate(item, genreMatch.DisplayName));
                        }
                    }
                    catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException ex)
                    {
                        logger.LogWarning("Personalized AniList genre backfill timed out");
                        outageFailures++;
                        lastOutageFailure ??= new ProviderUnavailableException(ProviderKind.Anilist, "AniList genre backfill timed out.", ex);
                    }
                    catch (ProviderUnavailableException ex)
                    {
                        logger.LogWarning("AniList genre backfill unavailable: {ExceptionType}", ex.GetType().Name);
                        outageFailures++;
                        lastOutageFailure ??= ex;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Unexpected AniList error during genre backfill");
                        outageFailures++;
                        lastOutageFailure ??= new ProviderUnavailableException(ProviderKind.Anilist, "Genre backfill temporarily unavailable.", ex);
                    }
                }
            }
        }

        return new ProviderChainResult(
            ProviderKind.Anilist,
            callsSucceeded,
            notFoundFailures,
            outageFailures,
            false,
            lastOutageFailure,
            tier1,
            tier2);
    }

    private async Task<Dictionary<(ProviderKind Provider, string ExternalId), Guid>> HydrateLocalShowIdsAsync(
        IEnumerable<ProviderShowSummary> summaries,
        CancellationToken ct)
    {
        var requestedKeys = new HashSet<(ProviderKind Provider, string ExternalId)>(ExternalKeyComparer.Instance);
        var lookupProviders = new HashSet<ProviderKind>();
        var lookupIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var summary in summaries)
        {
            if (!string.IsNullOrWhiteSpace(summary.ExternalId))
            {
                var trimmed = summary.ExternalId.Trim();
                requestedKeys.Add((summary.Provider, trimmed));
                lookupProviders.Add(summary.Provider);
                lookupIds.Add(trimmed);
            }

            foreach (var (refKind, refId) in summary.CrossReferences)
            {
                if (string.IsNullOrWhiteSpace(refId)) continue;
                var trimmedRef = refId.Trim();
                requestedKeys.Add((refKind, trimmedRef));
                lookupProviders.Add(refKind);
                lookupIds.Add(trimmedRef);
            }
        }

        if (requestedKeys.Count == 0)
        {
            return [];
        }

        var providerList = lookupProviders.ToList();
        var idList = lookupIds.ToList();
        var matches = await db.ShowExternalIds.AsNoTracking()
            .Where(e => providerList.Contains(e.Provider) &&
                        idList.Contains(e.ExternalId) &&
                        e.Show!.DataOrigin != DataOrigin.DevSeed)
            .Select(e => new { e.Provider, e.ExternalId, e.ShowId })
            .ToListAsync(ct);

        var localMap = new Dictionary<(ProviderKind Provider, string ExternalId), Guid>(ExternalKeyComparer.Instance);
        foreach (var match in matches)
        {
            var key = (match.Provider, match.ExternalId.Trim());
            // Exact in-memory intersection eliminates cross-product false hits from combined IN clauses.
            if (requestedKeys.Contains(key))
            {
                localMap.TryAdd(key, match.ShowId);
            }
        }

        return localMap;
    }

    private async Task<IReadOnlyList<PersonalizedRecommendationItemDto>> LoadCatalogFallbackAsync(
        Guid userId,
        IReadOnlyList<UserShowSignal> positiveShows,
        IReadOnlyDictionary<string, GenreAffinityEntry> overallGenreMap,
        ExclusionContext exclusionContext,
        int limit,
        bool wantBothTypes,
        CancellationToken ct)
    {
        var preferredTypes = positiveShows.Select(s => s.ShowType).Distinct().ToList();
        if (preferredTypes.Count == 0)
        {
            return [];
        }

        // Step 1: Bounded lightweight SQL projection excluding all followed shows and DevSeed entries.
        var candidates = await db.Shows.AsNoTracking()
            .Where(s => s.DataOrigin != DataOrigin.DevSeed &&
                        preferredTypes.Contains(s.ShowType) &&
                        !db.UserShows.Any(us => us.UserId == userId && us.ShowId == s.Id))
            .OrderByDescending(s => s.Popularity ?? -1.0)
            .ThenBy(s => s.Title)
            .ThenBy(s => s.Id)
            .Take(MaxCatalogFallbackCandidates)
            .Select(s => new
            {
                s.Id,
                s.ShowType,
                s.Genres,
                s.Popularity,
                s.Title,
                s.FirstAirDate,
            })
            .ToListAsync(ct);

        if (candidates.Count == 0)
        {
            return [];
        }

        var scored = candidates
            .Where(c => !IsCatalogTitleExcluded(c.ShowType, c.Title, c.FirstAirDate, exclusionContext))
            .Select(c =>
            {
                var (overlapScore, bestGenre) = ComputeGenreOverlap(c.Genres, overallGenreMap);
                return new CatalogCandidate(c.Id, c.ShowType, overlapScore, bestGenre, c.Popularity ?? 0.0, c.Title);
            })
            .OrderByDescending(c => c.GenreOverlap)
            .ThenByDescending(c => c.Popularity)
            .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Id)
            .ToList();

        var winningCandidates = InterleaveCatalogCandidates(scored, limit, wantBothTypes);
        var winningIds = winningCandidates.Select(c => c.Id).ToList();

        // Step 2: Hydrate ONLY the final <= 20 winners.
        var hydratedShows = await db.Shows.AsNoTracking()
            .Include(s => s.ExternalIds)
            .Where(s => winningIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

        var items = new List<PersonalizedRecommendationItemDto>(winningCandidates.Count);
        foreach (var winner in winningCandidates)
        {
            if (!hydratedShows.TryGetValue(winner.Id, out var show))
            {
                continue;
            }

            var summary = show.ToSummary(isFollowed: false);
            var reason = winner.BestGenre is not null
                ? new PersonalizedRecommendationReasonDto(PersonalizedRecommendationReasonType.GenreMatch, null, null, null, winner.BestGenre)
                : new PersonalizedRecommendationReasonDto(PersonalizedRecommendationReasonType.CatalogPopular, null, null, null, null);

            items.Add(new PersonalizedRecommendationItemDto(
                summary.Id,
                summary.SourceKey,
                summary.Title,
                summary.OriginalTitle,
                summary.Overview,
                summary.PosterUrl,
                summary.BackdropUrl,
                summary.ShowType,
                summary.Status,
                summary.FirstAirDate,
                summary.Year,
                summary.Genres,
                summary.OriginCountry,
                false,
                summary.IsDemo,
                summary.Sources,
                reason));
        }

        return items;
    }

    private static List<MergedItem> MergeAndScoreTier1(
        IReadOnlyList<HydratedTier1> hydrated,
        IReadOnlyDictionary<string, GenreAffinityEntry> overallGenreMap)
    {
        if (hydrated.Count == 0)
        {
            return [];
        }

        var groups = GroupCandidatesSafely(
            hydrated,
            x => x.Candidate.Summary,
            x => x.LocalShowId,
            x => x.NormalizedTitle);

        var results = new List<MergedItem>(groups.Count);
        foreach (var group in groups)
        {
            var canonical = PickCanonicalEntry(group.Select(x => (x.Candidate.Summary, x.LocalShowId, x.NormalizedTitle)));
            var sources = BuildMergedSources(group.Select(x => x.Candidate.Summary.Provider));

            // Deduplicate supporting edges per SourceShowId (keep strongest relation / best rank for each seed).
            var supportingBySeed = group
                .GroupBy(x => x.Candidate.Seed.ShowId)
                .Select(g => g
                    .OrderByDescending(x => RelationPriority(x.Candidate.RelationType))
                    .ThenBy(x => x.Candidate.RankIndex)
                    .First())
                .ToList();

            var bestEdge = supportingBySeed
                .OrderByDescending(x => RelationPriority(x.Candidate.RelationType))
                .ThenByDescending(x => x.Candidate.Seed.Score)
                .ThenBy(x => x.Candidate.RankIndex)
                .ThenBy(x => x.Candidate.Seed.ShowId)
                .First();

            var bestRankIndex = supportingBySeed.Min(x => x.Candidate.RankIndex);
            var bestSeedScore = supportingBySeed.Max(x => x.Candidate.Seed.Score);
            var bestRelation = bestEdge.Candidate.RelationType;

            var seedRankScore = Math.Clamp(12 - bestRankIndex, 1, 12);
            var seedStrengthBonus = Math.Clamp(bestSeedScore / 10.0, 0.0, 10.0);
            var consensusBonus = Math.Min(20.0 * (supportingBySeed.Count - 1), 60.0);
            var relationBonus = RelationBonus(bestRelation);
            var (genreAffinityBonus, _) = ComputeGenreOverlap(canonical.Summary.Genres, overallGenreMap);
            var popularityTieBreak = ComputePopularityTieBreak(canonical.Summary.Popularity);
            var score = seedRankScore + seedStrengthBonus + consensusBonus + relationBonus + genreAffinityBonus + popularityTieBreak;

            var reason = bestEdge.Candidate.RelationType != RecommendationRelationType.Similar
                ? new PersonalizedRecommendationReasonDto(
                    PersonalizedRecommendationReasonType.RelatedToFollowed,
                    bestEdge.Candidate.Seed.ShowId,
                    bestEdge.Candidate.Seed.Title,
                    bestEdge.Candidate.RelationType,
                    null)
                : new PersonalizedRecommendationReasonDto(
                    PersonalizedRecommendationReasonType.BecauseYouFollow,
                    bestEdge.Candidate.Seed.ShowId,
                    bestEdge.Candidate.Seed.Title,
                    null,
                    null);

            results.Add(new MergedItem(
                Tier: 1,
                LocalShowId: canonical.LocalShowId,
                Summary: canonical.Summary,
                NormalizedTitle: canonical.NormalizedTitle,
                Sources: sources,
                AllKeys: CollectAllKeys(group.Select(x => x.Candidate.Summary)),
                PrimarySeedId: bestEdge.Candidate.Seed.ShowId,
                Score: score,
                Popularity: canonical.Summary.Popularity ?? 0.0,
                Reason: reason));
        }

        return results
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Popularity)
            .ThenBy(x => x.Summary.SourceKey, StringComparer.Ordinal)
            .ToList();
    }

    private static List<MergedItem> MergeAndScoreTier2(
        IReadOnlyList<HydratedTier2> hydrated,
        IReadOnlyList<MergedItem> tier1Items,
        IReadOnlyDictionary<string, GenreAffinityEntry> overallGenreMap)
    {
        if (hydrated.Count == 0)
        {
            return [];
        }

        // Drop any Tier 2 candidate already present in Tier 1.
        var filtered = hydrated
            .Where(t2 => !tier1Items.Any(t1 => MatchesMergedItem(t2.Candidate.Summary, t2.LocalShowId, t2.NormalizedTitle, t1)))
            .ToList();

        if (filtered.Count == 0)
        {
            return [];
        }

        var groups = GroupCandidatesSafely(
            filtered,
            x => x.Candidate.Summary,
            x => x.LocalShowId,
            x => x.NormalizedTitle);

        var results = new List<MergedItem>(groups.Count);
        foreach (var group in groups)
        {
            var canonical = PickCanonicalEntry(group.Select(x => (x.Candidate.Summary, x.LocalShowId, x.NormalizedTitle)));
            var sources = BuildMergedSources(group.Select(x => x.Candidate.Summary.Provider));
            var (genreAffinityBonus, bestOverlapGenre) = ComputeGenreOverlap(canonical.Summary.Genres, overallGenreMap);
            var matchedGenre = bestOverlapGenre ?? group[0].Candidate.MatchedGenre;
            var popularityTieBreak = ComputePopularityTieBreak(canonical.Summary.Popularity);
            var score = genreAffinityBonus + popularityTieBreak;

            results.Add(new MergedItem(
                Tier: 2,
                LocalShowId: canonical.LocalShowId,
                Summary: canonical.Summary,
                NormalizedTitle: canonical.NormalizedTitle,
                Sources: sources,
                AllKeys: CollectAllKeys(group.Select(x => x.Candidate.Summary)),
                PrimarySeedId: null,
                Score: score,
                Popularity: canonical.Summary.Popularity ?? 0.0,
                Reason: new PersonalizedRecommendationReasonDto(
                    PersonalizedRecommendationReasonType.GenreMatch,
                    null,
                    null,
                    null,
                    matchedGenre)));
        }

        return results
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Popularity)
            .ThenBy(x => x.Summary.SourceKey, StringComparer.Ordinal)
            .ToList();
    }

    private static List<PersonalizedRecommendationItemDto> SelectBalancedItems(
        IReadOnlyList<MergedItem> tier1,
        IReadOnlyList<MergedItem> tier2,
        int limit,
        bool wantBothTypes)
    {
        var chosen = new List<MergedItem>(limit);

        if (tier1.Count > 0)
        {
            var productiveSeedCount = tier1
                .Where(x => x.PrimarySeedId.HasValue)
                .Select(x => x.PrimarySeedId!.Value)
                .Distinct()
                .Count();

            var perSeedCap = productiveSeedCount >= 2
                ? Math.Max(4, (int)Math.Ceiling(limit / (double)productiveSeedCount) + 1)
                : limit;

            var seedCounts = new Dictionary<Guid, int>();
            var deferred = new List<MergedItem>();

            // Pass 1: diversify per seed and balance TV/Anime when both are present.
            var orderedPass1 = wantBothTypes
                ? InterleaveByShowType(tier1, limit)
                : tier1;

            foreach (var item in orderedPass1)
            {
                if (chosen.Count >= limit)
                {
                    break;
                }

                if (item.PrimarySeedId is { } sid)
                {
                    var current = seedCounts.GetValueOrDefault(sid);
                    if (current >= perSeedCap)
                    {
                        deferred.Add(item);
                        continue;
                    }
                    seedCounts[sid] = current + 1;
                }

                chosen.Add(item);
            }

            // Pass 2: fill any remaining slots from deferred Tier 1 candidates (score order) before considering Tier 2.
            if (chosen.Count < limit && deferred.Count > 0)
            {
                foreach (var item in deferred
                             .OrderByDescending(x => x.Score)
                             .ThenByDescending(x => x.Popularity)
                             .ThenBy(x => x.Summary.SourceKey, StringComparer.Ordinal))
                {
                    if (chosen.Count >= limit) break;
                    chosen.Add(item);
                }
            }
        }

        // Only fill remaining slots from Tier 2 after exhausting all eligible Tier 1 items.
        if (chosen.Count < limit && tier2.Count > 0)
        {
            var remaining = limit - chosen.Count;
            var orderedTier2 = wantBothTypes ? InterleaveByShowType(tier2, remaining) : tier2;
            foreach (var item in orderedTier2)
            {
                if (chosen.Count >= limit) break;
                chosen.Add(item);
            }
        }

        return chosen.Select(ToDto).ToList();
    }

    private static List<MergedItem> InterleaveByShowType(IReadOnlyList<MergedItem> items, int targetCount)
    {
        var tv = items.Where(x => x.Summary.ShowType == ShowType.Tv).ToList();
        var anime = items.Where(x => x.Summary.ShowType == ShowType.Anime).ToList();
        if (tv.Count == 0 || anime.Count == 0)
        {
            return items.ToList();
        }

        var result = new List<MergedItem>(items.Count);
        var tvFirst = items[0].Summary.ShowType == ShowType.Tv;
        var ti = 0;
        var ai = 0;

        // Alternate smoothly so both types appear early (top 6 / top limit).
        while (ti < tv.Count || ai < anime.Count)
        {
            if (tvFirst)
            {
                if (ti < tv.Count) result.Add(tv[ti++]);
                if (ai < anime.Count) result.Add(anime[ai++]);
            }
            else
            {
                if (ai < anime.Count) result.Add(anime[ai++]);
                if (ti < tv.Count) result.Add(tv[ti++]);
            }

            if (result.Count >= targetCount && (ti >= tv.Count || ai >= anime.Count))
            {
                break;
            }
        }

        while (ti < tv.Count) result.Add(tv[ti++]);
        while (ai < anime.Count) result.Add(anime[ai++]);
        return result;
    }

    private static List<CatalogCandidate> InterleaveCatalogCandidates(
        IReadOnlyList<CatalogCandidate> sorted,
        int limit,
        bool wantBothTypes)
    {
        if (!wantBothTypes)
        {
            return sorted.Take(limit).ToList();
        }

        var tv = sorted.Where(x => x.ShowType == ShowType.Tv).ToList();
        var anime = sorted.Where(x => x.ShowType == ShowType.Anime).ToList();
        if (tv.Count == 0 || anime.Count == 0)
        {
            return sorted.Take(limit).ToList();
        }

        var result = new List<CatalogCandidate>(limit);
        var tvFirst = sorted[0].ShowType == ShowType.Tv;
        var ti = 0;
        var ai = 0;
        while (result.Count < limit && (ti < tv.Count || ai < anime.Count))
        {
            if (tvFirst)
            {
                if (ti < tv.Count && result.Count < limit) result.Add(tv[ti++]);
                if (ai < anime.Count && result.Count < limit) result.Add(anime[ai++]);
            }
            else
            {
                if (ai < anime.Count && result.Count < limit) result.Add(anime[ai++]);
                if (ti < tv.Count && result.Count < limit) result.Add(tv[ti++]);
            }
        }

        return result;
    }

    private static List<List<TCandidate>> GroupCandidatesSafely<TCandidate>(
        IReadOnlyList<TCandidate> items,
        Func<TCandidate, ProviderShowSummary> summarySelector,
        Func<TCandidate, Guid?> localIdSelector,
        Func<TCandidate, string> normalizedTitleSelector)
    {
        var count = items.Count;
        var dsu = new DisjointSet(count);

        // Pass 1: union strictly by exact identity (same LocalShowId or shared primary/cross-ref external key).
        for (var i = 0; i < count; i++)
        {
            var si = summarySelector(items[i]);
            var li = localIdSelector(items[i]);
            for (var j = i + 1; j < count; j++)
            {
                var sj = summarySelector(items[j]);
                var lj = localIdSelector(items[j]);
                if ((li.HasValue && li == lj) || ShareExternalOrCrossRef(si, sj))
                {
                    dsu.Union(i, j);
                }
            }
        }

        // Track per-component provider->externalIds and ShowTypes so Pass 2 cannot transitively collapse
        // distinct external IDs from the same provider or mix TV and Anime.
        var compProviders = new Dictionary<int, Dictionary<ProviderKind, HashSet<string>>>();
        var compTypes = new Dictionary<int, HashSet<ShowType>>();

        for (var i = 0; i < count; i++)
        {
            var root = dsu.Find(i);
            var s = summarySelector(items[i]);

            if (!compProviders.TryGetValue(root, out var pMap))
            {
                pMap = [];
                compProviders[root] = pMap;
            }
            if (!pMap.TryGetValue(s.Provider, out var idSet))
            {
                idSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                pMap[s.Provider] = idSet;
            }
            if (!string.IsNullOrWhiteSpace(s.ExternalId))
            {
                idSet.Add(s.ExternalId.Trim());
            }

            if (!compTypes.TryGetValue(root, out var types))
            {
                types = [];
                compTypes[root] = types;
            }
            types.Add(s.ShowType);
        }

        // Pass 2: cross-provider (ShowType, NormalizedTitle, Year) merges with component-level safety guards.
        for (var i = 0; i < count; i++)
        {
            var si = summarySelector(items[i]);
            var ti = normalizedTitleSelector(items[i]);
            var yi = si.FirstAirDate?.Year;
            if (!yi.HasValue || ti.Length == 0) continue;

            for (var j = i + 1; j < count; j++)
            {
                var ri = dsu.Find(i);
                var rj = dsu.Find(j);
                if (ri == rj) continue;

                var sj = summarySelector(items[j]);
                if (si.Provider == sj.Provider || si.ShowType != sj.ShowType) continue;

                var yj = sj.FirstAirDate?.Year;
                if (!yj.HasValue || yi.Value != yj.Value) continue;

                var tj = normalizedTitleSelector(items[j]);
                if (!string.Equals(ti, tj, StringComparison.Ordinal)) continue;

                if (!CanMergeComponentsSafely(compProviders[ri], compTypes[ri], compProviders[rj], compTypes[rj]))
                {
                    continue;
                }

                dsu.Union(ri, rj);
                var newRoot = dsu.Find(ri);
                var oldRoot = newRoot == ri ? rj : ri;

                foreach (var (pk, ids) in compProviders[oldRoot])
                {
                    if (!compProviders[newRoot].TryGetValue(pk, out var targetSet))
                    {
                        targetSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        compProviders[newRoot][pk] = targetSet;
                    }
                    targetSet.UnionWith(ids);
                }
                compTypes[newRoot].UnionWith(compTypes[oldRoot]);
                compProviders.Remove(oldRoot);
                compTypes.Remove(oldRoot);
            }
        }

        return Enumerable.Range(0, count)
            .GroupBy(dsu.Find)
            .Select(g => g.Select(idx => items[idx]).ToList())
            .ToList();
    }

    private static bool CanMergeComponentsSafely(
        Dictionary<ProviderKind, HashSet<string>> providersA,
        HashSet<ShowType> typesA,
        Dictionary<ProviderKind, HashSet<string>> providersB,
        HashSet<ShowType> typesB)
    {
        if (typesA.Count != 1 || typesB.Count != 1 || !typesA.SetEquals(typesB))
        {
            return false;
        }

        foreach (var (provider, idsA) in providersA)
        {
            if (providersB.TryGetValue(provider, out var idsB) && !idsA.SetEquals(idsB))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCatalogTitleExcluded(
        ShowType showType,
        string title,
        DateOnly? firstAirDate,
        ExclusionContext exclusion)
    {
        var normalized = ShowCatalogService.NormalizeTitle(title);
        if (normalized.Length == 0)
        {
            return false;
        }

        if (firstAirDate?.Year is { } year)
        {
            return exclusion.TitleYearKeys.Contains((showType, normalized, year));
        }

        return exclusion.NullYearNoPrimaryKeys.Contains((showType, normalized));
    }

    private static bool MatchesMergedItem(
        ProviderShowSummary summary,
        Guid? localShowId,
        string normalizedTitle,
        MergedItem existing)
    {
        if (localShowId.HasValue && existing.LocalShowId == localShowId)
        {
            return true;
        }

        if (HasKeyOverlap(summary, existing.AllKeys))
        {
            return true;
        }

        if (summary.Provider == existing.Summary.Provider)
        {
            return false;
        }

        if (summary.ShowType != existing.Summary.ShowType)
        {
            return false;
        }

        var year = summary.FirstAirDate?.Year;
        var existingYear = existing.Summary.FirstAirDate?.Year;
        if (!year.HasValue || !existingYear.HasValue || year.Value != existingYear.Value)
        {
            return false;
        }

        return normalizedTitle.Length > 0 &&
               string.Equals(normalizedTitle, existing.NormalizedTitle, StringComparison.Ordinal);
    }

    private static bool ShareExternalOrCrossRef(ProviderShowSummary a, ProviderShowSummary b)
    {
        var aKeys = CollectAllKeys([a]);
        return HasKeyOverlap(b, aKeys);
    }

    private static bool HasKeyOverlap(
        ProviderShowSummary summary,
        HashSet<(ProviderKind Provider, string ExternalId)> existingKeys)
    {
        if (!string.IsNullOrWhiteSpace(summary.ExternalId) &&
            existingKeys.Contains((summary.Provider, summary.ExternalId.Trim())))
        {
            return true;
        }

        foreach (var (refKind, refId) in summary.CrossReferences)
        {
            if (!string.IsNullOrWhiteSpace(refId) && existingKeys.Contains((refKind, refId.Trim())))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<(ProviderKind Provider, string ExternalId)> CollectAllKeys(IEnumerable<ProviderShowSummary> summaries)
    {
        var set = new HashSet<(ProviderKind Provider, string ExternalId)>(ExternalKeyComparer.Instance);
        foreach (var s in summaries)
        {
            if (!string.IsNullOrWhiteSpace(s.ExternalId))
            {
                set.Add((s.Provider, s.ExternalId.Trim()));
            }
            foreach (var (refKind, refId) in s.CrossReferences)
            {
                if (!string.IsNullOrWhiteSpace(refId))
                {
                    set.Add((refKind, refId.Trim()));
                }
            }
        }
        return set;
    }

    private static (ProviderShowSummary Summary, Guid? LocalShowId, string NormalizedTitle) PickCanonicalEntry(
        IEnumerable<(ProviderShowSummary Summary, Guid? LocalShowId, string NormalizedTitle)> entries) =>
        entries
            .OrderBy(e => e.Summary.ShowType == ShowType.Anime
                ? (e.Summary.Provider == ProviderKind.Anilist ? 0 : 1)
                : (e.Summary.Provider == ProviderKind.Tmdb ? 0 : 1))
            .ThenBy(e => e.LocalShowId.HasValue ? 0 : 1)
            .ThenByDescending(e => e.Summary.Popularity ?? 0.0)
            .ThenBy(e => e.Summary.SourceKey, StringComparer.Ordinal)
            .First();

    private static List<string> BuildMergedSources(IEnumerable<ProviderKind> providerKinds) =>
        providerKinds
            .Distinct()
            .OrderBy(p => p)
            .Select(ProviderNames.ToApi)
            .ToList();

    private static List<(TCandidate Candidate, Guid? LocalShowId)> HydrateAndExclude<TCandidate>(
        IReadOnlyList<TCandidate> candidates,
        Func<TCandidate, ProviderShowSummary> summarySelector,
        IReadOnlyDictionary<(ProviderKind Provider, string ExternalId), Guid> localMap,
        HashSet<Guid> excludedShowIds)
    {
        var results = new List<(TCandidate, Guid?)>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var summary = summarySelector(candidate);
            var localId = ResolveLocalShowId(summary, localMap);
            if (localId is { } sid && excludedShowIds.Contains(sid))
            {
                continue;
            }

            results.Add((candidate, localId));
        }

        return results;
    }

    private static Guid? ResolveLocalShowId(
        ProviderShowSummary summary,
        IReadOnlyDictionary<(ProviderKind Provider, string ExternalId), Guid> localMap)
    {
        if (!string.IsNullOrWhiteSpace(summary.ExternalId) &&
            localMap.TryGetValue((summary.Provider, summary.ExternalId.Trim()), out var primaryId))
        {
            return primaryId;
        }

        foreach (var (refKind, refId) in summary.CrossReferences.OrderBy(kv => kv.Key))
        {
            if (!string.IsNullOrWhiteSpace(refId) &&
                localMap.TryGetValue((refKind, refId.Trim()), out var refShowId))
            {
                return refShowId;
            }
        }

        return null;
    }

    private static ExclusionContext BuildExclusionContext(
        IReadOnlyList<UserShowSignal> allUserShows,
        HashSet<Guid> excludedShowIds,
        HashSet<(ProviderKind Provider, string ExternalId)> excludedExternalKeys,
        IReadOnlyDictionary<Guid, Dictionary<ProviderKind, string>> externalIdsByShow)
    {
        var titleYearKeys = new HashSet<(ShowType ShowType, string NormalizedTitle, int Year)>();
        var nullYearNoPrimaryKeys = new HashSet<(ShowType ShowType, string NormalizedTitle)>();

        foreach (var show in allUserShows)
        {
            var normalized = ShowCatalogService.NormalizeTitle(show.Title);
            if (normalized.Length == 0)
            {
                continue;
            }

            if (show.FirstAirDate?.Year is { } year)
            {
                titleYearKeys.Add((show.ShowType, normalized, year));
            }
            else
            {
                var hasTmdbOrAniList = externalIdsByShow.TryGetValue(show.ShowId, out var extMap) &&
                                       (extMap.ContainsKey(ProviderKind.Tmdb) || extMap.ContainsKey(ProviderKind.Anilist));
                if (!hasTmdbOrAniList)
                {
                    nullYearNoPrimaryKeys.Add((show.ShowType, normalized));
                }
            }
        }

        return new ExclusionContext(excludedShowIds, excludedExternalKeys, titleYearKeys, nullYearNoPrimaryKeys);
    }

    private static bool IsValidAndNotExcluded(ProviderShowSummary summary, ExclusionContext exclusion)
    {
        if (string.IsNullOrWhiteSpace(summary.ExternalId) || string.IsNullOrWhiteSpace(summary.Title))
        {
            return false;
        }

        var trimmedId = summary.ExternalId.Trim();
        if (exclusion.ExcludedExternalKeys.Contains((summary.Provider, trimmedId)))
        {
            return false;
        }

        foreach (var (refKind, refId) in summary.CrossReferences)
        {
            if (!string.IsNullOrWhiteSpace(refId) && exclusion.ExcludedExternalKeys.Contains((refKind, refId.Trim())))
            {
                return false;
            }
        }

        var normalized = ShowCatalogService.NormalizeTitle(summary.Title);
        if (normalized.Length > 0)
        {
            if (summary.FirstAirDate?.Year is { } year)
            {
                if (exclusion.TitleYearKeys.Contains((summary.ShowType, normalized, year)))
                {
                    return false;
                }
            }
            else if (exclusion.NullYearNoPrimaryKeys.Contains((summary.ShowType, normalized)))
            {
                return false;
            }
        }

        return true;
    }

    private static int CountUniqueUnfollowed(IEnumerable<ProviderShowSummary> summaries, ExclusionContext exclusion)
    {
        var seen = new HashSet<(ProviderKind Provider, string ExternalId)>(ExternalKeyComparer.Instance);
        foreach (var s in summaries)
        {
            if (!IsValidAndNotExcluded(s, exclusion)) continue;
            seen.Add((s.Provider, s.ExternalId.Trim()));
        }
        return seen.Count;
    }

    private static ProviderShowSummary NormalizeExternalId(ProviderShowSummary summary)
    {
        var trimmed = summary.ExternalId.Trim();
        return trimmed == summary.ExternalId ? summary : summary with { ExternalId = trimmed };
    }

    private static (ProviderKind Kind, string ExternalId)? ResolveSeedProvider(
        ShowType showType,
        IReadOnlyDictionary<ProviderKind, string>? extMap,
        ProviderRegistry providers)
    {
        if (extMap is null || extMap.Count == 0)
        {
            return null;
        }

        ProviderKind[] order = showType == ShowType.Anime
            ? [ProviderKind.Anilist, ProviderKind.Tmdb]
            : [ProviderKind.Tmdb, ProviderKind.Anilist];

        foreach (var kind in order)
        {
            var provider = providers.Get(kind);
            if (provider is null || !provider.IsConfigured) continue;
            if (extMap.TryGetValue(kind, out var id) && !string.IsNullOrWhiteSpace(id))
            {
                return (kind, id.Trim());
            }
        }

        return null;
    }

    internal static (int TmdbBudget, int AniListBudget) AllocateBudgets(
        bool tmdbConfigured,
        bool aniListConfigured,
        int tmdbSeedCount,
        int aniListSeedCount,
        bool hasTvGenres,
        bool hasAnimeGenres)
    {
        if (tmdbConfigured && !aniListConfigured)
        {
            return (tmdbSeedCount > 0 || hasTvGenres ? MaxTmdbCalls : 0, 0);
        }

        if (!tmdbConfigured && aniListConfigured)
        {
            return (0, aniListSeedCount > 0 || hasAnimeGenres ? MaxAniListCalls : 0);
        }

        if (!tmdbConfigured && !aniListConfigured)
        {
            return (0, 0);
        }

        if (aniListSeedCount == 0)
        {
            var aniListBudget = hasAnimeGenres ? 1 : 0;
            var tmdbBudget = Math.Min(MaxTmdbCalls, MaxTotalProviderCalls - aniListBudget);
            return (tmdbBudget, aniListBudget);
        }

        if (tmdbSeedCount == 0)
        {
            var tmdbBudget = hasTvGenres ? 1 : 0;
            var aniListBudget = Math.Min(MaxAniListCalls, MaxTotalProviderCalls - tmdbBudget);
            return (tmdbBudget, aniListBudget);
        }

        return (2, 2);
    }

    internal static double ScoreSeed(
        UserShowSignal show,
        int watchedCount,
        DateTimeOffset? lastWatchedAt,
        DateTimeOffset now)
    {
        var favorite = show.IsFavorite ? 40.0 : 0.0;
        var status = show.TrackingStatus switch
        {
            TrackingStatus.Watching => 25.0,
            TrackingStatus.Completed => 20.0,
            TrackingStatus.Paused => 10.0,
            TrackingStatus.PlanToWatch => 8.0,
            _ => 0.0,
        };
        var progress = Math.Min(Math.Max(watchedCount, 0), 20);
        double recency;
        if (lastWatchedAt is { } watched)
        {
            var age = now - watched;
            recency = age <= TimeSpan.FromDays(14) ? 15.0 : age <= TimeSpan.FromDays(30) ? 8.0 : 0.0;
        }
        else
        {
            var age = now - show.AddedAt;
            recency = age <= TimeSpan.FromDays(14) ? 10.0 : age <= TimeSpan.FromDays(30) ? 5.0 : 0.0;
        }

        return favorite + status + progress + recency;
    }

    private static double GetGenreStatusWeight(TrackingStatus status) => status switch
    {
        TrackingStatus.Watching => 2.0,
        TrackingStatus.Completed => 1.5,
        TrackingStatus.Paused => 0.8,
        TrackingStatus.PlanToWatch => 0.6,
        _ => 0.0,
    };

    private static int RelationPriority(RecommendationRelationType relationType) => relationType switch
    {
        RecommendationRelationType.Sequel => 4,
        RecommendationRelationType.SpinOff => 3,
        RecommendationRelationType.SideStory => 2,
        RecommendationRelationType.Prequel => 1,
        _ => 0,
    };

    private static double RelationBonus(RecommendationRelationType relationType) => relationType switch
    {
        RecommendationRelationType.Sequel => 14.0,
        RecommendationRelationType.SpinOff => 6.0,
        RecommendationRelationType.SideStory => 6.0,
        RecommendationRelationType.Prequel => 4.0,
        _ => 0.0,
    };

    private static double ComputePopularityTieBreak(double? popularity) =>
        Math.Min(5.0, Math.Log10(Math.Max(1.0, popularity ?? 1.0)) * 1.5);

    private static (double Score, string? BestGenre) ComputeGenreOverlap(
        IReadOnlyList<string> showGenres,
        IReadOnlyDictionary<string, GenreAffinityEntry> userGenres)
    {
        if (showGenres.Count == 0 || userGenres.Count == 0)
        {
            return (0.0, null);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        double total = 0.0;
        double bestWeight = -1.0;
        string? bestGenre = null;

        foreach (var raw in showGenres)
        {
            foreach (var (key, _) in SplitAndCanonicalizeGenres(raw))
            {
                if (!seen.Add(key)) continue;
                if (!userGenres.TryGetValue(key, out var entry)) continue;
                total += entry.NormalizedWeight;
                if (entry.NormalizedWeight > bestWeight ||
                    (Math.Abs(entry.NormalizedWeight - bestWeight) < 1e-9 &&
                     string.Compare(entry.DisplayName, bestGenre, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    bestWeight = entry.NormalizedWeight;
                    bestGenre = entry.DisplayName;
                }
            }
        }

        return (Math.Min(10.0, total * 10.0), bestGenre);
    }

    private static (string ProviderGenreId, string DisplayName)? MatchTmdbGenre(
        IReadOnlyList<GenreAffinityEntry> orderedTvGenres,
        IReadOnlyList<ProviderGenre> tmdbGenres)
    {
        if (tmdbGenres.Count == 0)
        {
            return null;
        }

        foreach (var target in orderedTvGenres)
        {
            foreach (var providerGenre in tmdbGenres)
            {
                if (SplitAndCanonicalizeGenres(providerGenre.Name).Any(g => g.Key == target.Key))
                {
                    return (providerGenre.Id, target.DisplayName);
                }
            }
        }

        return null;
    }

    private static (string ProviderGenreId, string DisplayName)? MatchAniListGenre(
        IReadOnlyList<GenreAffinityEntry> orderedAnimeGenres,
        IReadOnlyList<ProviderGenre> aniListGenres)
    {
        if (aniListGenres.Count == 0)
        {
            return null;
        }

        foreach (var target in orderedAnimeGenres)
        {
            foreach (var providerGenre in aniListGenres)
            {
                if (SplitAndCanonicalizeGenres(providerGenre.Name).Any(g => g.Key == target.Key))
                {
                    return (providerGenre.Id, providerGenre.Name);
                }
            }
        }

        return null;
    }

    internal static IEnumerable<(string Key, string Display)> SplitAndCanonicalizeGenres(string? rawGenre)
    {
        if (string.IsNullOrWhiteSpace(rawGenre))
        {
            yield break;
        }

        var parts = rawGenre.Split(['&', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var collapsed = string.Join(' ', part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (collapsed.Length == 0) continue;
            if (GenreSynonyms.TryGetValue(collapsed, out var mapped))
            {
                yield return mapped;
            }
            else
            {
                yield return (collapsed.ToLowerInvariant(), collapsed);
            }
        }
    }

    private static bool IsPerShowNotFound(ProviderUnavailableException ex) => ex.IsNotFound;

    private static PersonalizedRecommendationItemDto ToDto(MergedItem item)
    {
        var s = item.Summary;
        return new PersonalizedRecommendationItemDto(
            item.LocalShowId,
            s.SourceKey,
            s.Title,
            s.OriginalTitle,
            s.Overview,
            s.PosterUrl,
            s.BackdropUrl,
            s.ShowType,
            s.Status,
            s.FirstAirDate,
            s.FirstAirDate?.Year,
            s.Genres,
            s.OriginCountry,
            false,
            false,
            item.Sources,
            item.Reason);
    }

    internal sealed record UserShowSignal(
        Guid ShowId,
        TrackingStatus TrackingStatus,
        bool IsFavorite,
        DateTimeOffset AddedAt,
        string Title,
        ShowType ShowType,
        List<string> Genres,
        DateOnly? FirstAirDate,
        DataOrigin DataOrigin);

    private sealed record SeedCandidate(UserShowSignal Show, ProviderKind Provider, string ExternalId);

    private sealed record ScoredSeed(
        Guid ShowId,
        string Title,
        ShowType ShowType,
        ProviderKind Provider,
        string ExternalId,
        double Score,
        DateTimeOffset ActivityAt);

    private sealed record RawTier1Candidate(
        ScoredSeed Seed,
        int RankIndex,
        ProviderShowSummary Summary,
        RecommendationRelationType RelationType);

    private sealed record RawTier2Candidate(ProviderShowSummary Summary, string MatchedGenre);

    private sealed record HydratedTier1(RawTier1Candidate Candidate, Guid? LocalShowId, string NormalizedTitle);

    private sealed record HydratedTier2(RawTier2Candidate Candidate, Guid? LocalShowId, string NormalizedTitle);

    private sealed record ProviderChainResult(
        ProviderKind Provider,
        int CallsSucceeded,
        int NotFoundFailures,
        int OutageFailures,
        bool GenreListSucceeded,
        ProviderUnavailableException? LastOutageFailure,
        List<RawTier1Candidate> Tier1,
        List<RawTier2Candidate> Tier2);

    private sealed record MergedItem(
        int Tier,
        Guid? LocalShowId,
        ProviderShowSummary Summary,
        string NormalizedTitle,
        IReadOnlyList<string> Sources,
        HashSet<(ProviderKind Provider, string ExternalId)> AllKeys,
        Guid? PrimarySeedId,
        double Score,
        double Popularity,
        PersonalizedRecommendationReasonDto Reason);

    private sealed record CatalogCandidate(
        Guid Id,
        ShowType ShowType,
        double GenreOverlap,
        string? BestGenre,
        double Popularity,
        string Title);

    private sealed record ExclusionContext(
        HashSet<Guid> ExcludedShowIds,
        HashSet<(ProviderKind Provider, string ExternalId)> ExcludedExternalKeys,
        HashSet<(ShowType ShowType, string NormalizedTitle, int Year)> TitleYearKeys,
        HashSet<(ShowType ShowType, string NormalizedTitle)> NullYearNoPrimaryKeys);

    private sealed record GenreAffinityEntry(string Key, string DisplayName, double Weight, double NormalizedWeight);

    private sealed class GenreAffinityAccumulator
    {
        private readonly Dictionary<string, (string Display, double Weight)> _totals = new(StringComparer.Ordinal);

        public void AddShowGenres(IReadOnlyList<string> genres, double weight)
        {
            if (weight <= 0 || genres.Count == 0) return;
            var seenInShow = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in genres)
            {
                foreach (var (key, display) in SplitAndCanonicalizeGenres(raw))
                {
                    if (!seenInShow.Add(key)) continue;
                    if (_totals.TryGetValue(key, out var existing))
                    {
                        _totals[key] = (existing.Display, existing.Weight + weight);
                    }
                    else
                    {
                        _totals[key] = (display, weight);
                    }
                }
            }
        }

        public Dictionary<string, GenreAffinityEntry> ToNormalizedMap()
        {
            var totalWeight = _totals.Values.Sum(v => v.Weight);
            if (totalWeight <= 0) return [];
            return _totals.ToDictionary(
                kv => kv.Key,
                kv => new GenreAffinityEntry(kv.Key, kv.Value.Display, kv.Value.Weight, kv.Value.Weight / totalWeight),
                StringComparer.Ordinal);
        }

        public List<GenreAffinityEntry> ToOrderedList() =>
            ToNormalizedMap().Values
                .OrderByDescending(x => x.Weight)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .ToList();
    }

    private sealed class ExternalKeyComparer : IEqualityComparer<(ProviderKind Provider, string ExternalId)>
    {
        public static readonly ExternalKeyComparer Instance = new();

        public bool Equals((ProviderKind Provider, string ExternalId) x, (ProviderKind Provider, string ExternalId) y) =>
            x.Provider == y.Provider && string.Equals(x.ExternalId, y.ExternalId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((ProviderKind Provider, string ExternalId) obj) =>
            HashCode.Combine(obj.Provider, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ExternalId));
    }

    private sealed class DisjointSet(int count)
    {
        private readonly int[] _parent = Enumerable.Range(0, count).ToArray();

        public int Find(int x)
        {
            while (_parent[x] != x)
            {
                _parent[x] = _parent[_parent[x]];
                x = _parent[x];
            }
            return x;
        }

        public void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra == rb) return;
            if (ra < rb) _parent[rb] = ra;
            else _parent[ra] = rb;
        }
    }
}
