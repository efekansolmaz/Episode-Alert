using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record TrackingDto(bool IsFavorite, TrackingStatus TrackingStatus, DateTimeOffset AddedAt, int WatchedCount, int TotalEpisodes, bool NotificationsMuted = false);
