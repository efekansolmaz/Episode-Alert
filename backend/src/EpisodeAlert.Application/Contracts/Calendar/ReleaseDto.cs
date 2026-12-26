using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ReleaseDto(
    Guid Id,
    string CountryCode,
    DateTimeOffset ScheduledAtUtc,
    bool IsTimeKnown,
    ReleaseStatus Status,
    Confidence Confidence,
    string Source,
    string? Network,
    PlatformDto? Platform,
    DateTimeOffset? LastVerifiedAt);
