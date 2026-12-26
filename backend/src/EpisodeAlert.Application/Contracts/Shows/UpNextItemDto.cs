using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record UpNextItemDto(
    Guid ShowId,
    string ShowTitle,
    ShowType ShowType,
    string? PosterUrl,
    Guid EpisodeId,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeName,
    DateOnly? AirDate,
    DateTimeOffset? ScheduledAtUtc,
    bool IsTimeKnown,
    string? CountryCode,
    ReleaseStatus? ReleaseStatus,
    int RemainingAiredUnwatchedCount,
    DateTimeOffset? LastWatchedAt);
