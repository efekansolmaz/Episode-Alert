namespace EpisodeAlert.Application.Contracts;

public sealed record MarkWatchedUpToRequest(Guid EpisodeId, DateTimeOffset? WatchedAt = null);
