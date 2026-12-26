using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure.Providers.Tmdb;

/// <summary>TMDB REST adapter. https://developer.themoviedb.org/</summary>
public sealed partial class TmdbProvider(HttpClient http, IMemoryCache cache, IOptions<TmdbOptions> options, ILogger<TmdbProvider> logger) : ITmdbProvider
{
    public const string ClientName = "tmdb";
    private const string ImageBase = "https://image.tmdb.org/t/p/";

    public ProviderKind Kind => ProviderKind.Tmdb;
    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct)
    {
        var page = await GetAsync<TmdbPage>($"search/tv?query={Uri.EscapeDataString(query)}&include_adult=false", TimeSpan.FromMinutes(10), ct);
        return await MapListAsync(page, ct);
    }

    public async Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery q, CancellationToken ct)
    {
        var hasWatchFilters = (q.TmdbWatchProviderIds is { Count: > 0 }) || (q.AvailabilityTypes is { Count: > 0 });
        string path;
        if (q.Sort == "trending" && q.Genre is null && q.Country is null && !hasWatchFilters)
            path = $"trending/tv/week?page={q.Page}";
        else
        {
            path = $"discover/tv?page={q.Page}&include_adult=false&sort_by=popularity.desc&vote_count.gte=20";
            if (q.Genre is not null) path += $"&with_genres={Uri.EscapeDataString(q.Genre)}";
            if (q.Country is not null) path += $"&with_origin_country={Uri.EscapeDataString(q.Country)}";
            if (q.Sort == "trending") path += $"&first_air_date.gte={DateTime.UtcNow.AddYears(-1):yyyy-MM-dd}";
            if (hasWatchFilters)
            {
                var watchRegion = string.IsNullOrWhiteSpace(q.WatchRegion) ? "US" : q.WatchRegion.Trim().ToUpperInvariant();
                path += $"&watch_region={Uri.EscapeDataString(watchRegion)}";
                if (q.TmdbWatchProviderIds is { Count: > 0 } providerIds)
                {
                    var canonicalProviders = string.Join('|', providerIds.Where(id => id > 0).Distinct().Order());
                    if (canonicalProviders.Length > 0)
                        path += $"&with_watch_providers={Uri.EscapeDataString(canonicalProviders)}";
                }
                if (q.AvailabilityTypes is { Count: > 0 } availabilityTypes)
                {
                    var canonicalTypes = string.Join('|', availabilityTypes.Distinct().Order().Select(ToTmdbMonetizationType));
                    if (canonicalTypes.Length > 0)
                        path += $"&with_watch_monetization_types={Uri.EscapeDataString(canonicalTypes)}";
                }
            }
        }
        return await MapListAsync(await GetAsync<TmdbPage>(path, TimeSpan.FromHours(1), ct), ct);
    }

    private static string ToTmdbMonetizationType(AvailabilityType type) => type switch
    {
        AvailabilityType.Flatrate => "flatrate",
        AvailabilityType.Free => "free",
        AvailabilityType.Ads => "ads",
        AvailabilityType.Rent => "rent",
        AvailabilityType.Buy => "buy",
        _ => type.ToString().ToLowerInvariant(),
    };

    public async Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct)
    {
        var list = await GetAsync<TmdbGenreList>("genre/tv/list", TimeSpan.FromHours(24), ct, validate: null, priority: CacheItemPriority.High);
        return (list?.Genres ?? []).Select(g => new ProviderGenre(g.Id.ToString(), g.Name)).ToList();
    }

    public async Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
    {
        var tv = await GetAsync<TmdbTv>(
            $"tv/{Uri.EscapeDataString(externalId)}?append_to_response=external_ids",
            TimeSpan.FromHours(6),
            ct,
            validate: static payload => payload.Id <= 0 || string.IsNullOrWhiteSpace(payload.Name)
                ? "TMDB show payload did not contain valid id and name fields."
                : null);
        if (tv is null) return null;

        var crossRefs = new Dictionary<ProviderKind, string>();
        if (!string.IsNullOrWhiteSpace(tv.ExternalIds?.ImdbId)) crossRefs[ProviderKind.Imdb] = tv.ExternalIds!.ImdbId!;
        if (tv.ExternalIds?.TvdbId is { } tvdb) crossRefs[ProviderKind.Thetvdb] = tvdb.ToString();

        var summary = new ProviderShowSummary(ProviderKind.Tmdb, tv.Id.ToString(), tv.Name, NullIfSame(tv.OriginalName, tv.Name),
            NullIfEmpty(tv.Overview), Image("w500", tv.PosterPath), Image("w1280", tv.BackdropPath), IsAnime(tv.GenreIdsFromGenres, tv.OriginCountry) ? ShowType.Anime : ShowType.Tv,
            MapStatus(tv.Status), Text.ParseDate(tv.FirstAirDate), (tv.Genres ?? []).Select(g => g.Name).ToList(),
            tv.OriginCountry?.FirstOrDefault(), tv.Popularity, crossRefs);

        var seasons = (tv.Seasons ?? []).Where(s => s.SeasonNumber > 0)
            .Select(s => new ProviderSeason(s.SeasonNumber, s.Name, NullIfEmpty(s.Overview), Text.ParseDate(s.AirDate))).ToList();

        var country = tv.OriginCountry?.FirstOrDefault() ?? "US";
        var network = tv.Networks?.FirstOrDefault()?.Name;
        var tmdbId = tv.Id.ToString();
        var episodes = new List<ProviderEpisode>();
        foreach (var season in seasons.DistinctBy(s => s.SeasonNumber).OrderByDescending(s => s.SeasonNumber).Take(ITmdbProvider.MaxSeasonsPerDetailsSync))
        {
            var detail = await GetSeasonPayloadAsync(tmdbId, season.SeasonNumber, ct);
            if (detail is not null)
            {
                episodes.AddRange(MapSeasonEpisodes(tmdbId, detail, country, network, tv.Status));
            }
        }
        return new ProviderShowDetails(summary, tv.InProduction ? null : Text.ParseDate(tv.LastAirDate), tv.OriginalLanguage,
            network, seasons, episodes);
    }

    public async Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
        string tmdbId,
        int seasonNumber,
        string? originCountry,
        string? network,
        string? showStatus,
        CancellationToken ct)
    {
        var detail = await GetSeasonPayloadAsync(tmdbId, seasonNumber, ct);
        if (detail is null) return null;
        return MapSeasonEpisodes(tmdbId, detail, originCountry ?? "US", network, showStatus);
    }

    private Task<TmdbSeason?> GetSeasonPayloadAsync(string tmdbId, int seasonNumber, CancellationToken ct) =>
        GetAsync<TmdbSeason>(
            $"tv/{Uri.EscapeDataString(tmdbId)}/season/{seasonNumber}",
            TimeSpan.FromHours(6),
            ct,
            validate: payload => payload.Episodes is null
                ? $"TMDB season payload for tv/{tmdbId}/season/{seasonNumber} did not contain an episodes array."
                : null);

    private static List<ProviderEpisode> MapSeasonEpisodes(
        string tmdbId,
        TmdbSeason detail,
        string country,
        string? network,
        string? showStatus)
    {
        var episodes = new List<ProviderEpisode>();
        foreach (var e in detail.Episodes ?? [])
        {
            var airDate = Text.ParseDate(e.AirDate);
            var release = airDate is null ? null : new ProviderReleaseInfo(country,
                new DateTimeOffset(airDate.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero), false, Domain.Enums.Confidence.Low,
                network, null);
            episodes.Add(new ProviderEpisode(e.SeasonNumber, e.EpisodeNumber, NullIfEmpty(e.Name), NullIfEmpty(e.Overview), e.Runtime,
                airDate, release, $"tmdb:tv:{tmdbId}:s{e.SeasonNumber}e{e.EpisodeNumber}", e.VoteCount > 0, showStatus));
        }
        return episodes;
    }

    public async Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct)
    {
        var result = await GetAsync<TmdbWatchProviders>(
            $"tv/{Uri.EscapeDataString(tmdbId)}/watch/providers",
            TimeSpan.FromHours(12),
            ct,
            validate: payload => ValidateWatchProvidersPayload(payload, tmdbId));
        if (result is null)
        {
            // A 404 on watch/providers is not confirmed empty availability (e.g. stale ID or routing glitch);
            // throw so callers preserve existing valid PlatformAvailability rows and remain eligible for retry.
            throw new ProviderUnavailableException(ProviderKind.Tmdb, $"TMDB watch-providers returned 404 for tv/{tmdbId}.");
        }

        var list = new List<ProviderAvailability>();
        foreach (var (country, entry) in result.Results ?? [])
        {
            if (country.Length != 2 || entry is null) continue;
            void Add(List<TmdbWatchProvider>? items, AvailabilityType type)
            {
                foreach (var p in items ?? [])
                {
                    if (p is null || p.ProviderId <= 0 || string.IsNullOrWhiteSpace(p.ProviderName)) continue;
                    list.Add(new ProviderAvailability(country, p.ProviderId, p.ProviderName, Image("w92", p.LogoPath), type));
                }
            }
            Add(entry.Flatrate, AvailabilityType.Flatrate);
            Add(entry.Free, AvailabilityType.Free);
            Add(entry.Ads, AvailabilityType.Ads);
            Add(entry.Rent, AvailabilityType.Rent);
            Add(entry.Buy, AvailabilityType.Buy);
        }
        return list;
    }

    internal static string? ValidateWatchProvidersPayload(TmdbWatchProviders payload, string tmdbId)
    {
        if (payload.Results is null)
        {
            return $"TMDB watch-providers payload for tv/{tmdbId} did not contain a results object.";
        }

        var malformedEntries = 0;
        var validEntries = 0;

        foreach (var (country, entry) in payload.Results)
        {
            if (country.Length != 2 || entry is null)
            {
                malformedEntries++;
                continue;
            }

            foreach (var group in new[] { entry.Flatrate, entry.Free, entry.Ads, entry.Rent, entry.Buy })
            {
                foreach (var p in group ?? [])
                {
                    if (p is null)
                    {
                        return $"TMDB watch-providers payload for tv/{tmdbId} contained a null provider entry.";
                    }

                    if (p.ProviderId <= 0 || string.IsNullOrWhiteSpace(p.ProviderName))
                    {
                        malformedEntries++;
                    }
                    else
                    {
                        validEntries++;
                    }
                }
            }
        }

        if (malformedEntries > 0 && validEntries == 0)
        {
            return $"TMDB watch-providers payload for tv/{tmdbId} contained only malformed entries.";
        }

        return null;
    }

    public async Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct)
    {
        var region = countryCode.Trim().ToUpperInvariant();
        var result = await GetAsync<TmdbWatchProviderCatalog>(
            $"watch/providers/tv?watch_region={Uri.EscapeDataString(region)}",
            TimeSpan.FromHours(24),
            ct,
            validate: payload => ValidateWatchProviderCatalogPayload(payload, region),
            priority: CacheItemPriority.High);
        if (result is null)
        {
            throw new ProviderUnavailableException(ProviderKind.Tmdb, $"TMDB watch-provider catalog returned 404 for region {region}.");
        }

        var byId = new Dictionary<int, ProviderWatchProvider>();
        foreach (var p in result.Results ?? [])
        {
            if (p is null || p.ProviderId <= 0 || string.IsNullOrWhiteSpace(p.ProviderName)) continue;
            var priority = ResolveDisplayPriority(p, region);
            var candidate = new ProviderWatchProvider(p.ProviderId, p.ProviderName.Trim(), Image("w92", p.LogoPath), priority);
            if (!byId.TryGetValue(p.ProviderId, out var existing) || candidate.DisplayPriority < existing.DisplayPriority)
            {
                byId[p.ProviderId] = candidate;
            }
        }

        return byId.Values
            .OrderBy(p => p.DisplayPriority)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.TmdbProviderId)
            .Take(50)
            .ToList();
    }

    internal static string? ValidateWatchProviderCatalogPayload(TmdbWatchProviderCatalog payload, string region)
    {
        if (payload.Results is null)
        {
            return $"TMDB watch-provider catalog payload for region {region} did not contain a results array.";
        }

        var malformedEntries = 0;
        var validEntries = 0;
        foreach (var item in payload.Results)
        {
            if (item is null || item.ProviderId <= 0 || string.IsNullOrWhiteSpace(item.ProviderName))
            {
                malformedEntries++;
            }
            else
            {
                validEntries++;
            }
        }

        if (malformedEntries > 0 && validEntries == 0)
        {
            return $"TMDB watch-provider catalog payload for region {region} contained only malformed entries.";
        }

        return null;
    }

    private static int ResolveDisplayPriority(TmdbWatchProviderCatalogItem item, string region)
    {
        if (item.DisplayPriorities is { Count: > 0 } priorities)
        {
            foreach (var (code, priority) in priorities)
            {
                if (string.Equals(code, region, StringComparison.OrdinalIgnoreCase) && priority >= 0)
                {
                    return priority;
                }
            }
        }

        return item.DisplayPriority is >= 0 ? item.DisplayPriority.Value : int.MaxValue;
    }

    public async Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct)
    {
        var source = externalProvider switch { ProviderKind.Imdb => "imdb_id", ProviderKind.Thetvdb => "tvdb_id", _ => null };
        if (source is null) return null;
        var result = await GetAsync<TmdbFind>($"find/{Uri.EscapeDataString(externalId)}?external_source={source}", TimeSpan.FromHours(12), ct);
        return result?.TvResults?.FirstOrDefault()?.Id.ToString();
    }

    public async Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct)
    {
        var maxResults = Math.Clamp(limit, 1, 12);
        if (!int.TryParse(tmdbId, NumberStyles.None, CultureInfo.InvariantCulture, out var sourceId) || sourceId <= 0)
        {
            return [];
        }

        var result = await GetAsync<TmdbPage>(
            $"tv/{Uri.EscapeDataString(tmdbId)}/recommendations?page=1",
            TimeSpan.FromHours(6),
            ct,
            validate: payload => ValidateRecommendationsPayload(payload, tmdbId));
        if (result is null)
        {
            // A 404 on recommendations is not confirmed empty data; surface failure instead of hiding it.
            throw new ProviderUnavailableException(ProviderKind.Tmdb, $"TMDB recommendations returned 404 for tv/{tmdbId}.", isNotFound: true);
        }

        var seenIds = new HashSet<int>();
        var filtered = new List<TmdbTvListItem>(maxResults);
        foreach (var r in result.Results ?? [])
        {
            if (r is null || r.Id <= 0 || string.IsNullOrWhiteSpace(r.Name)) continue;
            if (r.Adult) continue;
            if (!string.IsNullOrWhiteSpace(r.MediaType) && !string.Equals(r.MediaType, "tv", StringComparison.OrdinalIgnoreCase)) continue;
            if (r.Id == sourceId) continue;
            if (!seenIds.Add(r.Id)) continue;

            filtered.Add(r);
            if (filtered.Count >= maxResults) break;
        }

        if (filtered.Count == 0)
        {
            return [];
        }

        var genres = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var genre in await GetGenresAsync(ct))
            {
                genres.TryAdd(genre.Id, genre.Name);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TMDB genres unavailable while mapping recommendations for tv/{TmdbId}", tmdbId);
        }

        return filtered
            .Select(r => new ProviderRecommendation(MapSummary(r, genres), RecommendationRelationType.Similar))
            .ToList();
    }

    internal static string? ValidateRecommendationsPayload(TmdbPage payload, string tmdbId)
    {
        if (payload.Results is null)
        {
            return $"TMDB recommendations payload for tv/{tmdbId} did not contain a results array.";
        }

        var malformedEntries = 0;
        var wellFormedEntries = 0;
        foreach (var item in payload.Results)
        {
            if (item is null || item.Id <= 0 || string.IsNullOrWhiteSpace(item.Name))
            {
                malformedEntries++;
            }
            else
            {
                wellFormedEntries++;
            }
        }

        if (malformedEntries > 0 && wellFormedEntries == 0)
        {
            return $"TMDB recommendations payload for tv/{tmdbId} contained only malformed entries.";
        }

        return null;
    }

    private async Task<IReadOnlyList<ProviderShowSummary>> MapListAsync(TmdbPage? page, CancellationToken ct)
    {
        if (page?.Results is null) return [];
        var genres = (await GetGenresAsync(ct)).ToDictionary(g => g.Id, g => g.Name);
        return page.Results.Where(r => !string.IsNullOrWhiteSpace(r.Name)).Select(r => MapSummary(r, genres)).ToList();
    }

    private static ProviderShowSummary MapSummary(TmdbTvListItem r, IReadOnlyDictionary<string, string> genres) => new(
        ProviderKind.Tmdb, r.Id.ToString(), r.Name!, NullIfSame(r.OriginalName, r.Name), NullIfEmpty(r.Overview),
        Image("w500", r.PosterPath), Image("w1280", r.BackdropPath),
        IsAnime(r.GenreIds, r.OriginCountry) ? ShowType.Anime : ShowType.Tv, null, Text.ParseDate(r.FirstAirDate),
        (r.GenreIds ?? []).Select(id => genres.GetValueOrDefault(id.ToString())).OfType<string>().ToList(),
        r.OriginCountry?.FirstOrDefault(), r.Popularity, new Dictionary<ProviderKind, string>());

    private static bool IsAnime(IEnumerable<int>? genreIds, IEnumerable<string>? countries) =>
        genreIds?.Contains(16) == true && countries?.Contains("JP") == true;

    private Task<T?> GetAsync<T>(string path, TimeSpan ttl, CancellationToken ct) where T : class =>
        GetAsync<T>(path, ttl, ct, validate: null, priority: CacheItemPriority.Normal);

    private async Task<T?> GetAsync<T>(
        string path,
        TimeSpan ttl,
        CancellationToken ct,
        Func<T, string?>? validate,
        CacheItemPriority priority = CacheItemPriority.Normal) where T : class
    {
        if (!IsConfigured) throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB is not configured.");
        var o = options.Value;
        var key = $"tmdb:{o.Language}:{path}";
        if (!ProviderCacheControl.ShouldBypassRead && cache.TryGetValue(key, out T? cached)) return cached;

        var url = path + (path.Contains('?') ? "&" : "?") + $"language={Uri.EscapeDataString(o.Language ?? string.Empty)}";
        var hasBearerToken = !string.IsNullOrWhiteSpace(o.ApiReadAccessToken);
        if (!hasBearerToken) url += $"&api_key={Uri.EscapeDataString(o.ApiKey ?? string.Empty)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (hasBearerToken)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.ApiReadAccessToken);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB rejected the configured credentials.");
            response.EnsureSuccessStatusCode();
            var (value, bytesRead) = await ProviderHttpHelper.ReadJsonBoundedAsync<T>(
                response,
                ProviderHttpHelper.ResolveMaxResponseBytes(http),
                ct);
            if (value is null)
            {
                throw new System.Text.Json.JsonException("TMDB returned a null JSON payload.");
            }

            if (validate?.Invoke(value) is { } validationError)
            {
                throw new System.Text.Json.JsonException(validationError);
            }

            var cacheEntryOptions = ProviderHttpHelper.CreateCacheEntryOptions(ttl, bytesRead);
            cacheEntryOptions.Priority = priority;
            cache.Set(key, value, cacheEntryOptions);
            return value;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException
                                       or Polly.CircuitBreaker.BrokenCircuitException or Polly.Timeout.TimeoutRejectedException
                                   && !ct.IsCancellationRequested)
        {
            var safeMessage = RedactApiKey(ex.Message, o.ApiKey);
            logger.LogWarning("TMDB request failed for {Path} ({ExceptionType}): {Error}", path, ex.GetType().Name, safeMessage);
            throw new ProviderUnavailableException(ProviderKind.Tmdb, safeMessage, hasBearerToken ? ex : null);
        }
    }

    internal static string RedactApiKey(string? text, string? apiKey)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sanitized = ApiKeyQueryRegex().Replace(text, "$1[REDACTED]");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            sanitized = sanitized.Replace(apiKey, "[REDACTED]", StringComparison.Ordinal);
            var escaped = Uri.EscapeDataString(apiKey);
            if (!string.IsNullOrEmpty(escaped))
                sanitized = sanitized.Replace(escaped, "[REDACTED]", StringComparison.Ordinal);
        }
        return sanitized;
    }

    [GeneratedRegex(@"([?&]api_key=)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyQueryRegex();

    private static string? Image(string size, string? path) => string.IsNullOrWhiteSpace(path) ? null : ImageBase + size + path;
    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static string? NullIfSame(string? a, string? b) => string.IsNullOrWhiteSpace(a) || a == b ? null : a;

    private static string? MapStatus(string? status) => status switch
    {
        "Returning Series" => "running",
        "Ended" => "ended",
        "Canceled" => "canceled",
        "In Production" => "in_production",
        "Planned" => "upcoming",
        "Pilot" => "in_production",
        null => null,
        _ => "unknown",
    };
}

internal sealed class TmdbApiKeyRedactingHandler(IOptions<TmdbOptions> options) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException(
                TmdbProvider.RedactApiKey(ex.Message, options.Value.ApiKey),
                inner: null,
                statusCode: ex.StatusCode);
        }
        catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException(
                TmdbProvider.RedactApiKey(ex.Message, options.Value.ApiKey));
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                TmdbProvider.RedactApiKey(ex.Message, options.Value.ApiKey));
        }
    }
}

#pragma warning disable CA1812
internal sealed class TmdbPage { public List<TmdbTvListItem>? Results { get; set; } }

internal sealed class TmdbTvListItem
{
    public int Id { get; set; }
    public string? Name { get; set; }
    [JsonPropertyName("original_name")] public string? OriginalName { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("poster_path")] public string? PosterPath { get; set; }
    [JsonPropertyName("backdrop_path")] public string? BackdropPath { get; set; }
    [JsonPropertyName("first_air_date")] public string? FirstAirDate { get; set; }
    [JsonPropertyName("genre_ids")] public List<int>? GenreIds { get; set; }
    [JsonPropertyName("origin_country")] public List<string>? OriginCountry { get; set; }
    public bool Adult { get; set; }
    [JsonPropertyName("media_type")] public string? MediaType { get; set; }
    public double? Popularity { get; set; }
}

internal sealed class TmdbGenreList { public List<TmdbGenre>? Genres { get; set; } }
internal sealed class TmdbGenre { public int Id { get; set; } public string Name { get; set; } = ""; }
internal sealed class TmdbNamed { public string Name { get; set; } = ""; }

internal sealed class TmdbTv
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    [JsonPropertyName("original_name")] public string? OriginalName { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("poster_path")] public string? PosterPath { get; set; }
    [JsonPropertyName("backdrop_path")] public string? BackdropPath { get; set; }
    [JsonPropertyName("first_air_date")] public string? FirstAirDate { get; set; }
    [JsonPropertyName("last_air_date")] public string? LastAirDate { get; set; }
    [JsonPropertyName("in_production")] public bool InProduction { get; set; }
    public string? Status { get; set; }
    public List<TmdbGenre>? Genres { get; set; }
    [JsonPropertyName("origin_country")] public List<string>? OriginCountry { get; set; }
    [JsonPropertyName("original_language")] public string? OriginalLanguage { get; set; }
    public List<TmdbNamed>? Networks { get; set; }
    public List<TmdbSeasonSummary>? Seasons { get; set; }
    [JsonPropertyName("external_ids")] public TmdbExternalIds? ExternalIds { get; set; }
    public double? Popularity { get; set; }
    [JsonIgnore] public IEnumerable<int> GenreIdsFromGenres => (Genres ?? []).Select(g => g.Id);
}

internal sealed class TmdbExternalIds
{
    [JsonPropertyName("imdb_id")] public string? ImdbId { get; set; }
    [JsonPropertyName("tvdb_id")] public int? TvdbId { get; set; }
}

internal sealed class TmdbSeasonSummary
{
    [JsonPropertyName("season_number")] public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("air_date")] public string? AirDate { get; set; }
}

internal sealed class TmdbSeason { public List<TmdbEpisode>? Episodes { get; set; } }

internal sealed class TmdbEpisode
{
    [JsonPropertyName("season_number")] public int SeasonNumber { get; set; }
    [JsonPropertyName("episode_number")] public int EpisodeNumber { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("air_date")] public string? AirDate { get; set; }
    public int? Runtime { get; set; }
    [JsonPropertyName("vote_count")] public int VoteCount { get; set; }
}

internal sealed class TmdbWatchProviders { public Dictionary<string, TmdbWatchCountry>? Results { get; set; } }

internal sealed class TmdbWatchCountry
{
    public List<TmdbWatchProvider>? Flatrate { get; set; }
    public List<TmdbWatchProvider>? Free { get; set; }
    public List<TmdbWatchProvider>? Ads { get; set; }
    public List<TmdbWatchProvider>? Rent { get; set; }
    public List<TmdbWatchProvider>? Buy { get; set; }
}

internal sealed class TmdbWatchProvider
{
    [JsonPropertyName("provider_id")] public int ProviderId { get; set; }
    [JsonPropertyName("provider_name")] public string ProviderName { get; set; } = "";
    [JsonPropertyName("logo_path")] public string? LogoPath { get; set; }
}

internal sealed class TmdbWatchProviderCatalog { public List<TmdbWatchProviderCatalogItem>? Results { get; set; } }

internal sealed class TmdbWatchProviderCatalogItem
{
    [JsonPropertyName("provider_id")] public int ProviderId { get; set; }
    [JsonPropertyName("provider_name")] public string ProviderName { get; set; } = "";
    [JsonPropertyName("logo_path")] public string? LogoPath { get; set; }
    [JsonPropertyName("display_priority")] public int? DisplayPriority { get; set; }
    [JsonPropertyName("display_priorities")] public Dictionary<string, int>? DisplayPriorities { get; set; }
}

internal sealed class TmdbFind { [JsonPropertyName("tv_results")] public List<TmdbTvListItem>? TvResults { get; set; } }
#pragma warning restore CA1812
