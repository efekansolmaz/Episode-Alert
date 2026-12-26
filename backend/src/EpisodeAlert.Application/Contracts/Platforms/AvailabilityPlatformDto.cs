using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record AvailabilityPlatformDto(PlatformDto Platform, AvailabilityType AvailabilityType, DateTimeOffset LastCheckedAt);
