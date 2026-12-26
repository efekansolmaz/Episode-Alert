using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record SeasonProgressDto(
    Guid ShowId,
    int SeasonNumber,
    int AffectedCount,
    int WatchedCount,
    int TotalCount,
    TrackingStatus? PreviousTrackingStatus = null,
    TrackingStatus? CurrentTrackingStatus = null,
    bool TrackingStatusChanged = false);
