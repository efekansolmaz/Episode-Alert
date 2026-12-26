namespace EpisodeAlert.Application.Contracts;

public sealed record SeasonDto(
    Guid Id,
    int SeasonNumber,
    string? Name,
    string? Overview,
    DateOnly? AirDate,
    int EpisodeCount,
    int WatchedCount = 0);
