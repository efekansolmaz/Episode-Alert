namespace EpisodeAlert.Application.Contracts;

public sealed record CalendarFeedRotatedDto(
    string FeedPath,
    DateTimeOffset CreatedAt);
