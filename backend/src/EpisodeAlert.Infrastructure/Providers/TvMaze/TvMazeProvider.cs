using System.Net;
using System.Text.Json.Serialization;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Infrastructure.Providers.TvMaze;

/// <summary>TVmaze REST adapter. https://www.tvmaze.com/api</summary>
public sealed class TvMazeProvider(HttpClient http, IMemoryCache cache, ILogger<TvMazeProvider> logger) : ITvMazeProvider
{
    public const string ClientName = "tvmaze";
    public ProviderKind Kind => ProviderKind.Tvmaze;
    public bool IsConfigured => true;

    public async Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct)
    {
        var results = await GetCachedAsync<List<TvMazeSearchResult>>($"search/shows?q={Uri.EscapeDataString(query)}", TimeSpan.FromMinutes(10), ct);
        return (results ?? []).Where(r => r.Show is not null).Select(r => MapSummary(r.Show!)).ToList();
    }

    public async Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
    {
        var show = await GetCachedAsync<TvMazeShow>(
            $"shows/{Uri.EscapeDataString(externalId)}?embed[]=episodes&embed[]=seasons",
            TimeSpan.FromMinutes(30),
            ct);
        if (show is null) return null;
        var summary = MapSummary(show);
        var seasons = (show.Embedded?.Seasons ?? []).Select(s => new ProviderSeason(s.Number, string.IsNullOrWhiteSpace(s.Name) ? null : s.Name,
            Text.StripHtml(s.Summary), Text.ParseDate(s.PremiereDate))).ToList();
        var episodes = (show.Embedded?.Episodes ?? []).Where(e => e.Season is not null && e.Number is not null)
            .Select(e =>
            {
                var primary = MapEpisode(e, show);
                if (show.Network is not null && show.WebChannel is not null)
                {
                    var webRelease = MapEpisode(e, show, isWebSchedule: true).Release;
                    if (webRelease is not null &&
                        (primary.Release is null ||
                         !string.Equals(webRelease.CountryCode, primary.Release.CountryCode, StringComparison.OrdinalIgnoreCase) ||
                         !string.Equals(webRelease.PlatformName, primary.Release.PlatformName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return primary with { AdditionalReleases = [webRelease] };
                    }
                }
                return primary;
            }).ToList();
        return new ProviderShowDetails(summary, Text.ParseDate(show.Ended), LanguageCode(show.Language),
            show.Network?.Name ?? show.WebChannel?.Name, seasons, episodes);
    }

    public async Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct)
    {
        var items = await GetCachedAsync<List<TvMazeEpisode>>(
            $"schedule?country={Uri.EscapeDataString(countryCode)}&date={date:yyyy-MM-dd}",
            TimeSpan.FromHours(1),
            ct);
        return (items ?? []).Where(e => e.Show is not null && e.Season is not null && e.Number is not null)
            .Select(e => new ProviderScheduleEntry(
                MapSummary(e.Show!),
                MapEpisode(e, e.Show!, isWebSchedule: false, requestedCountryCode: countryCode)))
            .ToList();
    }

    public async Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct)
    {
        var path = $"schedule/web?date={date:yyyy-MM-dd}"
            + (countryCode is null ? "" : $"&country={Uri.EscapeDataString(countryCode)}");
        var items = await GetCachedAsync<List<TvMazeEpisode>>(path, TimeSpan.FromHours(1), ct);
        return (items ?? []).Where(e => e.Embedded?.Show is not null && e.Season is not null && e.Number is not null)
            .Select(e => new ProviderScheduleEntry(
                MapSummary(e.Embedded!.Show!),
                MapEpisode(e, e.Embedded!.Show!, isWebSchedule: true, requestedCountryCode: countryCode)))
            .ToList();
    }

    public async Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct)
    {
        var param = externalProvider switch { ProviderKind.Imdb => "imdb", ProviderKind.Thetvdb => "thetvdb", _ => null };
        if (param is null) return null;
        var show = await GetCachedAsync<TvMazeShow>($"lookup/shows?{param}={Uri.EscapeDataString(externalId)}", TimeSpan.FromHours(12), ct);
        return show?.Id.ToString();
    }

    private async Task<T?> GetCachedAsync<T>(string path, TimeSpan ttl, CancellationToken ct) where T : class
    {
        var key = $"tvmaze:{path}";
        if (!ProviderCacheControl.ShouldBypassRead && cache.TryGetValue(key, out T? cached)) return cached;
        try
        {
            using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                cache.Set<T?>(key, null, ProviderHttpHelper.CreateMinimalCacheEntryOptions(TimeSpan.FromMinutes(10)));
                return null;
            }
            response.EnsureSuccessStatusCode();
            var (value, bytesRead) = await ProviderHttpHelper.ReadJsonBoundedAsync<T>(
                response,
                ProviderHttpHelper.ResolveMaxResponseBytes(http),
                ct);
            if (value is not null)
            {
                cache.Set(key, value, ProviderHttpHelper.CreateCacheEntryOptions(ttl, bytesRead));
            }
            return value;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException
                                       or Polly.CircuitBreaker.BrokenCircuitException or Polly.Timeout.TimeoutRejectedException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "TVmaze request failed: {Path}", path);
            throw new ProviderUnavailableException(ProviderKind.Tvmaze, ex.Message, ex);
        }
    }

    internal static ProviderShowSummary MapSummary(TvMazeShow s)
    {
        var crossRefs = new Dictionary<ProviderKind, string>();
        if (!string.IsNullOrWhiteSpace(s.Externals?.Imdb)) crossRefs[ProviderKind.Imdb] = s.Externals!.Imdb!;
        if (s.Externals?.TheTvdb is { } tvdb) crossRefs[ProviderKind.Thetvdb] = tvdb.ToString();
        var isAnime = s.Type == "Animation" && s.Language == "Japanese";
        var originCountry = RegionCodes.NormalizeOrNull(s.Network?.Country?.Code)
            ?? RegionCodes.NormalizeOrNull(s.WebChannel?.Country?.Code);
        return new ProviderShowSummary(ProviderKind.Tvmaze, s.Id.ToString(), s.Name, null, Text.StripHtml(s.Summary),
            s.Image?.Original ?? s.Image?.Medium, null, isAnime ? ShowType.Anime : ShowType.Tv, MapStatus(s.Status),
            Text.ParseDate(s.Premiered), s.Genres ?? [], originCountry,
            s.Weight, crossRefs);
    }

    internal static ProviderEpisode MapEpisode(
        TvMazeEpisode e,
        TvMazeShow show,
        bool isWebSchedule = false,
        string? requestedCountryCode = null)
    {
        ProviderReleaseInfo? release = null;
        var airDate = Text.ParseDate(e.Airdate);
        if (airDate is not null)
        {
            string? rawCountry;
            string? networkName;
            string? platformName;
            if (isWebSchedule)
            {
                if (show.WebChannel is not null)
                {
                    rawCountry = RegionCodes.NormalizeOrNull(show.WebChannel.Country?.Code)
                        ?? RegionCodes.NormalizeOrNull(requestedCountryCode);
                    networkName = string.IsNullOrWhiteSpace(show.WebChannel.Name) ? null : show.WebChannel.Name;
                    platformName = networkName;
                }
                else
                {
                    rawCountry = RegionCodes.NormalizeOrNull(requestedCountryCode)
                        ?? RegionCodes.NormalizeOrNull(show.Network?.Country?.Code);
                    networkName = show.Network?.Name;
                    platformName = null;
                }
            }
            else
            {
                var webOnly = show.Network is null && show.WebChannel is not null;
                rawCountry = RegionCodes.NormalizeOrNull(show.Network?.Country?.Code)
                    ?? RegionCodes.NormalizeOrNull(requestedCountryCode)
                    ?? RegionCodes.NormalizeOrNull(show.WebChannel?.Country?.Code);
                networkName = show.Network?.Name ?? show.WebChannel?.Name;
                platformName = webOnly && !string.IsNullOrWhiteSpace(show.WebChannel!.Name) ? show.WebChannel.Name : null;
            }

            var country = RegionCodes.Normalize(rawCountry);
            var timeKnown = !string.IsNullOrWhiteSpace(e.Airtime) && e.Airstamp is not null;
            var at = timeKnown ? e.Airstamp!.Value : new DateTimeOffset(airDate.Value.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            release = new ProviderReleaseInfo(country, at, timeKnown, timeKnown ? Confidence.High : Confidence.Medium,
                networkName, platformName);
        }
        return new ProviderEpisode(e.Season!.Value, e.Number!.Value, e.Name, Text.StripHtml(e.Summary), e.Runtime, airDate, release,
            $"tvmaze:episode:{e.Id}", false, show.Status);
    }

    private static string? MapStatus(string? status) => status switch
    {
        "Running" => "running",
        "Ended" => "ended",
        "In Development" => "in_production",
        "To Be Determined" => "unknown",
        null => null,
        _ => "unknown",
    };

    private static string? LanguageCode(string? language) => language switch
    {
        "English" => "en",
        "Japanese" => "ja",
        "Turkish" => "tr",
        "Korean" => "ko",
        "Spanish" => "es",
        "German" => "de",
        "French" => "fr",
        "Italian" => "it",
        "Chinese" => "zh",
        "Portuguese" => "pt",
        "Russian" => "ru",
        "Hindi" => "hi",
        null => null,
        _ => language,
    };
}

#pragma warning disable CA1812
internal sealed class TvMazeSearchResult { public TvMazeShow? Show { get; set; } }

internal sealed class TvMazeShow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Type { get; set; }
    public string? Language { get; set; }
    public List<string>? Genres { get; set; }
    public string? Status { get; set; }
    public string? Premiered { get; set; }
    public string? Ended { get; set; }
    public double? Weight { get; set; }
    public TvMazeChannel? Network { get; set; }
    public TvMazeChannel? WebChannel { get; set; }
    public TvMazeExternals? Externals { get; set; }
    public TvMazeImage? Image { get; set; }
    public string? Summary { get; set; }
    [JsonPropertyName("_embedded")] public TvMazeShowEmbedded? Embedded { get; set; }
}

internal sealed class TvMazeShowEmbedded
{
    public List<TvMazeEpisode>? Episodes { get; set; }
    public List<TvMazeSeason>? Seasons { get; set; }
}

internal sealed class TvMazeChannel
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public TvMazeCountry? Country { get; set; }
}

internal sealed class TvMazeCountry { public string? Code { get; set; } }

internal sealed class TvMazeExternals
{
    public string? Imdb { get; set; }
    public int? TheTvdb { get; set; }
}

internal sealed class TvMazeImage
{
    public string? Medium { get; set; }
    public string? Original { get; set; }
}

internal sealed class TvMazeSeason
{
    public int Number { get; set; }
    public string? Name { get; set; }
    public string? PremiereDate { get; set; }
    public string? Summary { get; set; }
}

internal sealed class TvMazeEpisode
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public int? Season { get; set; }
    public int? Number { get; set; }
    public string? Airdate { get; set; }
    public string? Airtime { get; set; }
    public DateTimeOffset? Airstamp { get; set; }
    public int? Runtime { get; set; }
    public string? Summary { get; set; }
    public TvMazeShow? Show { get; set; }
    [JsonPropertyName("_embedded")] public TvMazeEpisodeEmbedded? Embedded { get; set; }
}

internal sealed class TvMazeEpisodeEmbedded { public TvMazeShow? Show { get; set; } }
#pragma warning restore CA1812
