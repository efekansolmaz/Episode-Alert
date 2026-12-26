using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Infrastructure.Providers.AniList;

/// <summary>AniList GraphQL adapter. https://docs.anilist.co/</summary>
public sealed class AniListProvider(HttpClient http, IMemoryCache cache, ILogger<AniListProvider> logger) : IAniListProvider
{
    public const string ClientName = "anilist";

    private static readonly ProviderGenre[] KnownGenres =
        new[] { "Action", "Adventure", "Comedy", "Drama", "Ecchi", "Fantasy", "Horror", "Mahou Shoujo", "Mecha", "Music",
         "Mystery", "Psychological", "Romance", "Sci-Fi", "Slice of Life", "Sports", "Supernatural", "Thriller" }
        .Select(g => new ProviderGenre(g, g)).ToArray();

    private const string MediaFields = """
        id
        idMal
        title { romaji english native }
        description(asHtml: false)
        coverImage { extraLarge large }
        bannerImage
        status
        startDate { year month day }
        endDate { year month day }
        episodes
        duration
        genres
        countryOfOrigin
        popularity
        nextAiringEpisode { episode airingAt }
        """;

    private const string SearchGql = $$"""
        query ($search: String, $page: Int) {
          Page(page: $page, perPage: 20) {
            media(search: $search, type: ANIME, isAdult: false, sort: [SEARCH_MATCH, POPULARITY_DESC]) {
              {{MediaFields}}
            }
          }
        }
        """;

    private const string BrowseGql = $$"""
        query ($page: Int, $sort: [MediaSort], $genre: String, $country: CountryCode) {
          Page(page: $page, perPage: 20) {
            media(type: ANIME, isAdult: false, sort: $sort, genre: $genre, countryOfOrigin: $country) {
              {{MediaFields}}
            }
          }
        }
        """;

    private const int HistoryPageSize = 100;
    private const int UpcomingPageSize = 50;
    private const int MaxAdditionalHistoryPages = 2;
    private const int MaxAdditionalUpcomingPages = 1;
    private const int MaxValidEpisodeNumber = 100_000;
    private const long MaxValidUnixSeconds = 4_102_444_800; // 2100-01-01T00:00:00Z

    private const string DetailGql = $$"""
        query ($id: Int) {
          Media(id: $id, type: ANIME) {
            {{MediaFields}}
            studios(isMain: true) { nodes { name } }
            airingSchedule(perPage: 100, page: 1) {
              pageInfo { total perPage currentPage lastPage hasNextPage }
              nodes { id episode airingAt }
            }
            upcomingSchedule: airingSchedule(notYetAired: true, perPage: 50, page: 1) {
              pageInfo { total perPage currentPage lastPage hasNextPage }
              nodes { id episode airingAt }
            }
          }
        }
        """;

    private const string SchedulePageGql = """
        query ($id: Int, $page: Int, $perPage: Int, $notYetAired: Boolean) {
          Media(id: $id, type: ANIME) {
            airingSchedule(notYetAired: $notYetAired, page: $page, perPage: $perPage) {
              pageInfo { total perPage currentPage lastPage hasNextPage }
              nodes { id episode airingAt }
            }
          }
        }
        """;

    private const string RecommendationsGql = """
        query ($id: Int) {
          Media(id: $id, type: ANIME) {
            id
            relations {
              edges {
                relationType(version: 2)
                node {
                  id
                  idMal
                  type
                  isAdult
                  title { romaji english native }
                  coverImage { extraLarge large }
                  bannerImage
                  status
                  startDate { year month day }
                  genres
                  countryOfOrigin
                  popularity
                }
              }
            }
            recommendations(page: 1, perPage: 20, sort: [RATING_DESC, ID]) {
              edges {
                node {
                  rating
                  mediaRecommendation {
                    id
                    idMal
                    type
                    isAdult
                    title { romaji english native }
                    coverImage { extraLarge large }
                    bannerImage
                    status
                    startDate { year month day }
                    genres
                    countryOfOrigin
                    popularity
                  }
                }
              }
            }
          }
        }
        """;

    public ProviderKind Kind => ProviderKind.Anilist;
    public bool IsConfigured => true;
    public IReadOnlyList<ProviderGenre> Genres => KnownGenres;

    public async Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct)
    {
        var data = await QueryAsync<AniListPageData>($"anilist:search:{query}", SearchGql,
            new { search = query, page = 1 }, TimeSpan.FromMinutes(10), ct);
        return (data?.Page?.Media ?? []).Select(MapSummary).ToList();
    }

    public async Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery q, CancellationToken ct)
    {
        var sort = q.Sort == "trending" ? new[] { "TRENDING_DESC", "POPULARITY_DESC" } : new[] { "POPULARITY_DESC" };
        var data = await QueryAsync<AniListPageData>($"anilist:browse:{q.Sort}:{q.Genre}:{q.Country}:{q.Page}", BrowseGql,
            new { page = q.Page, sort, genre = q.Genre, country = q.Country }, TimeSpan.FromHours(1), ct);
        return (data?.Page?.Media ?? []).Select(MapSummary).ToList();
    }

    public async Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
    {
        if (!int.TryParse(externalId, out var id)) return null;
        var data = await QueryAsync<AniListMediaData>($"anilist:media:{id}", DetailGql, new { id }, TimeSpan.FromMinutes(30), ct);
        var m = data?.Media;
        if (m is null) return null;

        var summary = MapSummary(m);
        var studio = m.Studios?.Nodes?.FirstOrDefault()?.Name;
        var country = string.IsNullOrWhiteSpace(m.CountryOfOrigin) ? "JP" : m.CountryOfOrigin!;
        var lang = country switch { "JP" => "ja", "KR" => "ko", "CN" => "zh", _ => "ja" };
        var scheduleNodes = new List<AniListAiringNode>();
        if (m.AiringSchedule?.Nodes is { } initialNodes)
        {
            scheduleNodes.AddRange(initialNodes);
        }

        // For long-running anime (>100 episodes), fetch bounded tail pages of aired/schedule history without re-reading page 1.
        if (m.AiringSchedule?.PageInfo is { LastPage: > 1 } histPageInfo)
        {
            var lastPage = Math.Min(histPageInfo.LastPage, 200);
            var earliestTailPage = Math.Max(2, lastPage - MaxAdditionalHistoryPages + 1);
            for (var page = lastPage; page >= earliestTailPage; page--)
            {
                var pageData = await QueryAsync<AniListMediaData>(
                    $"anilist:media:{id}:sched:all:p{page}",
                    SchedulePageGql,
                    new { id, page, perPage = HistoryPageSize, notYetAired = (bool?)null },
                    TimeSpan.FromMinutes(30),
                    ct);
                if (pageData?.Media?.AiringSchedule?.Nodes is { } pageNodes)
                {
                    scheduleNodes.AddRange(pageNodes);
                }
            }
        }

        if (m.UpcomingSchedule?.Nodes is { } upcomingNodes)
        {
            scheduleNodes.AddRange(upcomingNodes);
        }

        if (m.UpcomingSchedule?.PageInfo?.HasNextPage == true)
        {
            for (var page = 2; page < 2 + MaxAdditionalUpcomingPages; page++)
            {
                var pageData = await QueryAsync<AniListMediaData>(
                    $"anilist:media:{id}:sched:upcoming:p{page}",
                    SchedulePageGql,
                    new { id, page, perPage = UpcomingPageSize, notYetAired = true },
                    TimeSpan.FromMinutes(15),
                    ct);
                var schedule = pageData?.Media?.AiringSchedule;
                if (schedule?.Nodes is { } pageNodes)
                {
                    scheduleNodes.AddRange(pageNodes);
                }
                if (schedule?.PageInfo?.HasNextPage != true)
                {
                    break;
                }
            }
        }

        if (m.NextAiringEpisode is not null)
        {
            scheduleNodes.Add(m.NextAiringEpisode);
        }

        var scheduleByEp = MergeScheduleNodes(scheduleNodes);

        var reportedEpisodes = m.Episodes is > 0 and <= MaxValidEpisodeNumber ? m.Episodes.Value : 0;
        var maxEp = Math.Max(reportedEpisodes, scheduleByEp.Keys.DefaultIfEmpty(0).Max());
        var nextEp = m.NextAiringEpisode is { Episode: > 0 and <= MaxValidEpisodeNumber } validNext
            ? validNext.Episode
            : (int?)null;
        var finished = m.Status == "FINISHED";

        var episodes = new List<ProviderEpisode>();
        for (var ep = 1; ep <= Math.Min(maxEp, 500); ep++)
        {
            scheduleByEp.TryGetValue(ep, out var node);
            var hasRelease = TryBuildRelease(node, country, studio, out var airDate, out var release);
            var hasPostAirEvidence = finished || (nextEp is { } n && n > ep);
            episodes.Add(new ProviderEpisode(
                1,
                ep,
                $"Episode {ep}",
                null,
                m.Duration,
                airDate,
                release,
                hasRelease && node!.Id > 0 ? $"anilist:airing:{node.Id}" : $"anilist:media:{m.Id}:ep:{ep}",
                hasPostAirEvidence,
                m.Status));
        }

        // Preserve deduplicated schedule/upcoming nodes above 500 (e.g. long-running series like One Piece) in ascending order.
        foreach (var (ep, node) in scheduleByEp.Where(kv => kv.Key > 500).OrderBy(kv => kv.Key))
        {
            TryBuildRelease(node, country, studio, out var airDate, out var release);
            var hasPostAirEvidence = finished || (nextEp is { } n && n > ep);
            episodes.Add(new ProviderEpisode(
                1,
                ep,
                $"Episode {ep}",
                null,
                m.Duration,
                airDate,
                release,
                node.Id > 0 ? $"anilist:airing:{node.Id}" : $"anilist:media:{m.Id}:ep:{ep}",
                hasPostAirEvidence,
                m.Status));
        }

        var seasons = new List<ProviderSeason> { new(1, "Season 1", null, summary.FirstAirDate) };
        return new ProviderShowDetails(summary, ParseDate(m.EndDate), lang, studio, seasons, episodes);
    }

    public async Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string externalId, int limit, CancellationToken ct)
    {
        var maxResults = Math.Clamp(limit, 1, 12);
        if (!int.TryParse(externalId, NumberStyles.None, CultureInfo.InvariantCulture, out var sourceId) || sourceId <= 0)
        {
            return [];
        }

        var data = await QueryAsync<AniListMediaData>(
            $"anilist:recommendations:{sourceId}",
            RecommendationsGql,
            new { id = sourceId },
            TimeSpan.FromHours(6),
            ct,
            throwOnNotFound: true);
        var media = data?.Media;
        if (media is null)
        {
            throw new ProviderUnavailableException(
                ProviderKind.Anilist,
                $"AniList media {sourceId} was not returned when loading recommendations.");
        }

        var orderedRelations = new List<(ProviderRecommendation Item, int Priority, int Index)>();
        var relationIndex = 0;
        foreach (var edge in media.Relations?.Edges ?? [])
        {
            if (edge is null || !TryMapRelationType(edge.RelationType, out var relationType)) continue;
            if (!TryMapCandidate(edge.Node, sourceId, out var summary)) continue;
            orderedRelations.Add((new ProviderRecommendation(summary!, relationType), RelationPriority(relationType), relationIndex++));
        }

        var seenIds = new HashSet<int>();
        var relations = new List<ProviderRecommendation>();
        foreach (var (item, _, _) in orderedRelations.OrderBy(x => x.Priority).ThenBy(x => x.Index))
        {
            if (int.TryParse(item.Summary.ExternalId, out var candidateId) && seenIds.Add(candidateId))
            {
                relations.Add(item);
            }
        }

        var similar = new List<ProviderRecommendation>();
        foreach (var edge in media.Recommendations?.Edges ?? [])
        {
            var recommended = edge?.Node?.MediaRecommendation;
            if (!TryMapCandidate(recommended, sourceId, out var summary)) continue;
            if (!seenIds.Add(recommended!.Id)) continue;
            similar.Add(new ProviderRecommendation(summary!, RecommendationRelationType.Similar));
        }

        if (relations.Count + similar.Count <= maxResults)
        {
            return [.. relations, .. similar];
        }

        var maxRelationQuota = Math.Min(relations.Count, (maxResults + 1) / 2);
        var relationQuota = Math.Min(maxResults, Math.Max(maxResults - similar.Count, maxRelationQuota));
        var combined = new List<ProviderRecommendation>(maxResults);
        combined.AddRange(relations.Take(relationQuota));
        combined.AddRange(similar.Take(maxResults - combined.Count));
        return combined;
    }

    private static bool TryMapRelationType(string? raw, out RecommendationRelationType relationType)
    {
        switch (raw?.ToUpperInvariant())
        {
            case "SEQUEL":
                relationType = RecommendationRelationType.Sequel;
                return true;
            case "PREQUEL":
                relationType = RecommendationRelationType.Prequel;
                return true;
            case "SIDE_STORY":
                relationType = RecommendationRelationType.SideStory;
                return true;
            case "SPIN_OFF":
                relationType = RecommendationRelationType.SpinOff;
                return true;
            default:
                relationType = default;
                return false;
        }
    }

    private static int RelationPriority(RecommendationRelationType relationType) => relationType switch
    {
        RecommendationRelationType.Sequel => 0,
        RecommendationRelationType.Prequel => 1,
        RecommendationRelationType.SideStory => 2,
        RecommendationRelationType.SpinOff => 3,
        _ => 4,
    };

    private static bool TryMapCandidate(AniListMedia? m, int sourceId, out ProviderShowSummary? summary)
    {
        summary = null;
        if (m is null || m.Id <= 0 || m.Id == sourceId) return false;
        if (m.IsAdult != false) return false;
        if (m.Genres?.Any(g => string.Equals(g, "Hentai", StringComparison.OrdinalIgnoreCase)) == true) return false;
        if (!string.IsNullOrWhiteSpace(m.Type) && !string.Equals(m.Type, "ANIME", StringComparison.OrdinalIgnoreCase)) return false;
        if (FirstNonEmpty(m.Title?.English, m.Title?.Romaji, m.Title?.Native) is null) return false;

        summary = MapSummary(m);
        return true;
    }

    internal static Dictionary<int, AniListAiringNode> MergeScheduleNodes(IEnumerable<AniListAiringNode> nodes)
    {
        var merged = new Dictionary<int, AniListAiringNode>();
        foreach (var node in nodes)
        {
            if (node.Episode is <= 0 or > MaxValidEpisodeNumber)
            {
                continue;
            }

            if (!merged.TryGetValue(node.Episode, out var existing) || IsBetterScheduleNode(node, existing))
            {
                merged[node.Episode] = node;
            }
        }
        return merged;
    }

    private static bool IsBetterScheduleNode(AniListAiringNode candidate, AniListAiringNode existing)
    {
        var candidateValidTs = IsValidUnixTimestamp(candidate.AiringAt);
        var existingValidTs = IsValidUnixTimestamp(existing.AiringAt);
        if (candidateValidTs != existingValidTs)
        {
            return candidateValidTs;
        }
        if (candidateValidTs && candidate.AiringAt != existing.AiringAt)
        {
            return candidate.AiringAt > existing.AiringAt;
        }
        return candidate.Id > existing.Id;
    }

    private static bool IsValidUnixTimestamp(long unixSeconds) =>
        unixSeconds is > 0 and <= MaxValidUnixSeconds;

    private static bool TryBuildRelease(
        AniListAiringNode? node,
        string country,
        string? studio,
        out DateOnly? airDate,
        out ProviderReleaseInfo? release)
    {
        if (node is not null && IsValidUnixTimestamp(node.AiringAt))
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(node.AiringAt);
            airDate = DateOnly.FromDateTime(at.UtcDateTime);
            release = new ProviderReleaseInfo(country, at, true, Confidence.High, studio, null);
            return true;
        }

        airDate = null;
        release = null;
        return false;
    }

    private async Task<T?> QueryAsync<T>(string cacheKey, string query, object variables, TimeSpan ttl, CancellationToken ct, bool throwOnNotFound = false) where T : class
    {
        if (!ProviderCacheControl.ShouldBypassRead && cache.TryGetValue(cacheKey, out T? cached)) return cached;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "")
            {
                Content = JsonContent.Create(new { query, variables }),
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var (envelope, bytesRead) = await ProviderHttpHelper.ReadJsonBoundedAsync<GraphQlEnvelope<T>>(
                response,
                ProviderHttpHelper.ResolveMaxResponseBytes(http),
                ct);
            if (envelope?.Errors is { Count: > 0 } errs)
            {
                if (errs.Any(e => e.Status == 404))
                {
                    if (throwOnNotFound)
                    {
                        throw new ProviderUnavailableException(ProviderKind.Anilist, "AniList media not found (404).", isNotFound: true);
                    }
                    return null;
                }
                throw new HttpRequestException($"AniList GraphQL error: {errs[0].Message}");
            }
            if (envelope?.Data is not null)
            {
                cache.Set(cacheKey, envelope.Data, ProviderHttpHelper.CreateCacheEntryOptions(ttl, bytesRead));
            }
            return envelope?.Data;
        }
        catch (ProviderUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException
                                       or Polly.CircuitBreaker.BrokenCircuitException or Polly.Timeout.TimeoutRejectedException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "AniList request failed: {Key}", cacheKey);
            throw new ProviderUnavailableException(ProviderKind.Anilist, ex.Message, ex);
        }
    }

    internal static ProviderShowSummary MapSummary(AniListMedia m)
    {
        var title = FirstNonEmpty(m.Title?.English, m.Title?.Romaji, m.Title?.Native) ?? $"Anime #{m.Id}";
        var original = FirstNonEmpty(m.Title?.Native, m.Title?.Romaji);
        if (original == title) original = null;
        var crossRefs = new Dictionary<ProviderKind, string>();
        if (m.IdMal is { } mal) crossRefs[ProviderKind.Mal] = mal.ToString();
        return new ProviderShowSummary(ProviderKind.Anilist, m.Id.ToString(), title, original, Text.StripHtml(m.Description),
            m.CoverImage?.ExtraLarge ?? m.CoverImage?.Large, m.BannerImage, ShowType.Anime, MapStatus(m.Status),
            ParseDate(m.StartDate), m.Genres ?? [], string.IsNullOrWhiteSpace(m.CountryOfOrigin) ? "JP" : m.CountryOfOrigin,
            m.Popularity, crossRefs);
    }

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static DateOnly? ParseDate(AniListDate? d) =>
        d?.Year is { } y && d.Month is { } m && d.Day is { } day && y is >= 1900 and <= 9999
            ? new DateOnly(y, Math.Clamp(m, 1, 12), Math.Clamp(day, 1, DateTime.DaysInMonth(y, Math.Clamp(m, 1, 12))))
            : null;

    private static string? MapStatus(string? status) => status switch
    {
        "RELEASING" => "running",
        "FINISHED" => "ended",
        "NOT_YET_RELEASED" => "upcoming",
        "CANCELLED" => "canceled",
        "HIATUS" => "running",
        null => null,
        _ => "unknown",
    };
}

#pragma warning disable CA1812
internal sealed class GraphQlEnvelope<T>
{
    public T? Data { get; set; }
    public List<GraphQlError>? Errors { get; set; }
}

internal sealed class GraphQlError { public string Message { get; set; } = ""; public int? Status { get; set; } }
internal sealed class AniListPageData { [JsonPropertyName("Page")] public AniListPage? Page { get; set; } }
internal sealed class AniListPage { public List<AniListMedia>? Media { get; set; } }
internal sealed class AniListMediaData { [JsonPropertyName("Media")] public AniListMedia? Media { get; set; } }

internal sealed class AniListMedia
{
    public int Id { get; set; }
    public int? IdMal { get; set; }
    public string? Type { get; set; }
    public bool? IsAdult { get; set; }
    public AniListTitle? Title { get; set; }
    public string? Description { get; set; }
    public AniListCover? CoverImage { get; set; }
    public string? BannerImage { get; set; }
    public string? Status { get; set; }
    public AniListDate? StartDate { get; set; }
    public AniListDate? EndDate { get; set; }
    public int? Episodes { get; set; }
    public int? Duration { get; set; }
    public List<string>? Genres { get; set; }
    public string? CountryOfOrigin { get; set; }
    public double? Popularity { get; set; }
    public AniListAiringNode? NextAiringEpisode { get; set; }
    public AniListStudios? Studios { get; set; }
    public AniListAiringSchedule? AiringSchedule { get; set; }
    public AniListAiringSchedule? UpcomingSchedule { get; set; }
    public AniListRelationConnection? Relations { get; set; }
    public AniListRecommendationConnection? Recommendations { get; set; }
}

internal sealed class AniListTitle { public string? Romaji { get; set; } public string? English { get; set; } public string? Native { get; set; } }
internal sealed class AniListCover { public string? ExtraLarge { get; set; } public string? Large { get; set; } }
internal sealed class AniListDate { public int? Year { get; set; } public int? Month { get; set; } public int? Day { get; set; } }
internal sealed class AniListStudios { public List<AniListStudio>? Nodes { get; set; } }
internal sealed class AniListStudio { public string Name { get; set; } = ""; }
internal sealed class AniListAiringPageInfo
{
    public int Total { get; set; }
    public int PerPage { get; set; }
    public int CurrentPage { get; set; }
    public int LastPage { get; set; }
    public bool HasNextPage { get; set; }
}
internal sealed class AniListAiringSchedule
{
    public AniListAiringPageInfo? PageInfo { get; set; }
    public List<AniListAiringNode>? Nodes { get; set; }
}
internal sealed class AniListAiringNode { public int Id { get; set; } public int Episode { get; set; } public long AiringAt { get; set; } }
internal sealed class AniListRelationConnection { public List<AniListRelationEdge?>? Edges { get; set; } }
internal sealed class AniListRelationEdge { public string? RelationType { get; set; } public AniListMedia? Node { get; set; } }
internal sealed class AniListRecommendationConnection { public List<AniListRecommendationEdge?>? Edges { get; set; } }
internal sealed class AniListRecommendationEdge { public AniListRecommendationNode? Node { get; set; } }
internal sealed class AniListRecommendationNode { public int? Rating { get; set; } public AniListMedia? MediaRecommendation { get; set; } }
#pragma warning restore CA1812
