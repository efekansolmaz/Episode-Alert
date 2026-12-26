using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ProgressDto(
    Guid EpisodeId,
    Guid ShowId,
    DateTimeOffset WatchedAt,
    TrackingStatus? PreviousTrackingStatus = null,
    TrackingStatus? CurrentTrackingStatus = null,
    bool TrackingStatusChanged = false);
