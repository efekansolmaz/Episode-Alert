using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Providers;

public sealed record ProviderShowSummary(
    ProviderKind Provider,
    string ExternalId,
    string Title,
    string? OriginalTitle,
    string? Overview,
    string? PosterUrl,
    string? BackdropUrl,
    ShowType ShowType,
    string? Status,
    DateOnly? FirstAirDate,
    IReadOnlyList<string> Genres,
    string? OriginCountry,
    double? Popularity,
    IReadOnlyDictionary<ProviderKind, string> CrossReferences)
{
    public string SourceKey => SourceKeys.Format(Provider, ExternalId);
}

public sealed record ProviderSeason(int SeasonNumber, string? Name, string? Overview, DateOnly? AirDate);

public sealed record ProviderReleaseInfo(
    string CountryCode,
    DateTimeOffset ScheduledAtUtc,
    bool IsTimeKnown,
    Confidence Confidence,
    string? Network,
    string? PlatformName);

public sealed record ProviderEpisode(
    int SeasonNumber,
    int EpisodeNumber,
    string? Name,
    string? Overview,
    int? Runtime,
    DateOnly? AirDate,
    ProviderReleaseInfo? Release,
    string RawReference,
    bool HasPostAirEvidence,
    string? SourceStatus = null,
    IReadOnlyList<ProviderReleaseInfo>? AdditionalReleases = null);

public sealed record ProviderShowDetails(
    ProviderShowSummary Summary,
    DateOnly? EndDate,
    string? OriginalLanguage,
    string? Network,
    IReadOnlyList<ProviderSeason> Seasons,
    IReadOnlyList<ProviderEpisode> Episodes);

public sealed record ProviderScheduleEntry(ProviderShowSummary Show, ProviderEpisode Episode);

public sealed record ProviderAvailability(
    string CountryCode,
    int TmdbProviderId,
    string ProviderName,
    string? LogoUrl,
    AvailabilityType Type);

public sealed record ProviderGenre(string Id, string Name);

public sealed record ProviderWatchProvider(int TmdbProviderId, string Name, string? LogoUrl, int DisplayPriority);

public sealed record DiscoverPlatformFilterKey(string CanonicalKey, int? TmdbProviderId, Guid? LocalPlatformId);

public sealed record ProviderRecommendation(ProviderShowSummary Summary, RecommendationRelationType RelationType);

public sealed record DiscoverQuery(
    ShowType Type,
    string Sort = "popular",
    string? Genre = null,
    string? Country = null,
    int Page = 1,
    string? WatchRegion = null,
    IReadOnlyList<int>? TmdbWatchProviderIds = null,
    IReadOnlyList<AvailabilityType>? AvailabilityTypes = null);

public static class SourceKeys
{
    public static string Format(ProviderKind provider, string externalId) => $"{ProviderNames.ToApi(provider)}:{externalId}";

    public static bool TryParse(string? key, out ProviderKind provider, out string externalId)
    {
        provider = default;
        externalId = string.Empty;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var idx = key.IndexOf(':');
        if (idx <= 0 || idx == key.Length - 1) return false;
        if (!ProviderNames.TryParse(key[..idx], out provider)) return false;
        externalId = key[(idx + 1)..].Trim();
        return externalId.Length is > 0 and <= 64 && externalId.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
    }
}

public static class ProviderNames
{
    public static string ToApi(ProviderKind p) => p switch
    {
        ProviderKind.Tvmaze => "tvmaze",
        ProviderKind.Tmdb => "tmdb",
        ProviderKind.Anilist => "anilist",
        ProviderKind.Imdb => "imdb",
        ProviderKind.Thetvdb => "thetvdb",
        ProviderKind.Mal => "mal",
        ProviderKind.DevSeed => "dev_seed",
        _ => p.ToString().ToLowerInvariant(),
    };

    public static bool TryParse(string value, out ProviderKind provider)
    {
        foreach (var p in Enum.GetValues<ProviderKind>())
        {
            if (string.Equals(ToApi(p), value, StringComparison.OrdinalIgnoreCase)) { provider = p; return true; }
        }
        provider = default;
        return false;
    }
}
