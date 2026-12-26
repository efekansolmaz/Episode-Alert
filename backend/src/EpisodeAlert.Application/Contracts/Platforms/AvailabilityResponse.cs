namespace EpisodeAlert.Application.Contracts;

public sealed record AvailabilityResponse(Guid ShowId, string CountryCode, string Status, IReadOnlyList<AvailabilityPlatformDto> Platforms, string? Attribution);
