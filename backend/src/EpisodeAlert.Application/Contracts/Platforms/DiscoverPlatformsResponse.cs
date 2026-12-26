namespace EpisodeAlert.Application.Contracts;

public sealed record DiscoverPlatformDto(
    string Key,
    Guid? Id,
    int? TmdbProviderId,
    string Name,
    string? LogoUrl,
    string? WebsiteUrl,
    int DisplayPriority);

public sealed record DiscoverPlatformsResponse(
    string CountryCode,
    string Source,
    IReadOnlyList<DiscoverPlatformDto> Items,
    IReadOnlyList<ProviderStatusDto> Providers);
