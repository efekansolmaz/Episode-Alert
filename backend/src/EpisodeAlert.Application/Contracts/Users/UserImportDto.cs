using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record UserImportRequest(
    int SchemaVersion,
    IReadOnlyList<ImportShowItemDto> Watchlist,
    IReadOnlyList<ImportWatchedEpisodeDto> WatchedEpisodes);

public sealed record ImportShowItemDto(
    Guid? ShowId,
    string? Title,
    TrackingStatus TrackingStatus,
    bool IsFavorite,
    bool NotificationsMuted,
    DateTimeOffset? AddedAt,
    IReadOnlyList<ExternalIdDto>? ExternalIds);

public sealed record ImportWatchedEpisodeDto(
    Guid? EpisodeId,
    Guid? ShowId,
    int SeasonNumber,
    int EpisodeNumber,
    DateTimeOffset? WatchedAt);

public sealed record ImportSkippedShowDto(
    string Title,
    string Reason);

public sealed record UserImportResultDto(
    bool DryRun,
    int WatchlistAdded,
    int WatchlistUpdated,
    int WatchlistUnchanged,
    int WatchlistSkipped,
    int EpisodesImported,
    int EpisodesAlreadyWatched,
    int EpisodesSkipped,
    IReadOnlyList<ImportSkippedShowDto> UnmatchedShows);
