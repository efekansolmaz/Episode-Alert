using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record CalendarItemDto(
    Guid ReleaseId, Guid EpisodeId, Guid ShowId,
    string ShowTitle, ShowType ShowType, string? PosterUrl,
    int SeasonNumber, int EpisodeNumber, string? EpisodeName,
    DateTimeOffset ScheduledAtUtc, bool IsTimeKnown,
    string CountryCode, bool IsRegionalMatch,
    ReleaseStatus Status, Confidence Confidence, string Source,
    string? Network, PlatformDto? Platform,
    bool IsFollowed, bool IsWatched, DateTimeOffset? LastVerifiedAt, bool IsDemo);
