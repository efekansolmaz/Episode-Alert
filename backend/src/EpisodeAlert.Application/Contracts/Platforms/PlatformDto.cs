namespace EpisodeAlert.Application.Contracts;

public sealed record PlatformDto(Guid Id, string Name, string? LogoUrl, string? WebsiteUrl, int? TmdbProviderId = null);
