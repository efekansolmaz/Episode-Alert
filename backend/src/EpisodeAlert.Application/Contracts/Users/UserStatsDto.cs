using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record UserStatsDto(
    int TotalShows,
    int FavoriteShows,
    int MutedShows,
    UserShowStatusCountsDto ByStatus,
    UserShowTypeCountsDto ByType,
    int TotalWatchedEpisodes,
    int TotalTrackedEpisodes,
    int WatchedTrackedEpisodes,
    int WatchedEpisodesWithRuntime,
    int WatchedEpisodesWithoutRuntime,
    int? EstimatedWatchTimeMinutes,
    int UpcomingNext7Days,
    int UpcomingNext30Days,
    IReadOnlyList<RecentlyWatchedEpisodeDto> RecentlyWatched);

public sealed record UserShowStatusCountsDto(
    int Watching,
    int PlanToWatch,
    int Completed,
    int Paused,
    int Dropped);

public sealed record UserShowTypeCountsDto(
    int Tv,
    int Anime);

public sealed record RecentlyWatchedEpisodeDto(
    Guid EpisodeId,
    Guid ShowId,
    string ShowTitle,
    ShowType ShowType,
    string? PosterUrl,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeTitle,
    int? Runtime,
    DateTimeOffset WatchedAt);
