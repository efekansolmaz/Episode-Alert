using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ShowProgressUpToDto(
    Guid ShowId,
    Guid UpToEpisodeId,
    int SeasonNumber,
    int EpisodeNumber,
    int AffectedCount,
    int WatchedCount,
    int TotalCount,
    TrackingStatus? PreviousTrackingStatus = null,
    TrackingStatus? CurrentTrackingStatus = null,
    bool TrackingStatusChanged = false);
