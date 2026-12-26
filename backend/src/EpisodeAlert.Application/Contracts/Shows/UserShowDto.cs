using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record UserShowDto(
    ShowSummaryDto Show,
    DateTimeOffset AddedAt,
    bool IsFavorite,
    TrackingStatus TrackingStatus,
    CalendarItemDto? NextRelease,
    int WatchedCount,
    int TotalEpisodes,
    bool NotificationsMuted = false,
    int AiredUnwatchedCount = 0,
    NextUnwatchedEpisodeDto? NextUnwatchedEpisode = null);
