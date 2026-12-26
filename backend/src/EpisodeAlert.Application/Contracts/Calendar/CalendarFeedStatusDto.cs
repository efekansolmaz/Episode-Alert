namespace EpisodeAlert.Application.Contracts;

public sealed record CalendarFeedStatusDto(
    bool HasActiveFeed,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? LastAccessedAt);
