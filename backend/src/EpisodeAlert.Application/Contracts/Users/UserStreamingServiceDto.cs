namespace EpisodeAlert.Application.Contracts;

public sealed record UserStreamingServiceDto(
    string PlatformKey,
    Guid? StreamingPlatformId,
    int? TmdbProviderId,
    string DisplayName,
    string? LogoPath,
    string? WebsiteUrl,
    DateTimeOffset CreatedAt);

public sealed record UserStreamingServicesResponse(
    IReadOnlyList<UserStreamingServiceDto> Items);

public sealed record UpdateUserStreamingServicesRequest(
    IReadOnlyList<string>? PlatformKeys,
    string? CountryCode = null);
