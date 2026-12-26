namespace EpisodeAlert.Application.Contracts;

public sealed record ShowAvailabilitySummaryDto(Guid ShowId, IReadOnlyList<AvailabilityPlatformDto> Platforms);
