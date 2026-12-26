namespace EpisodeAlert.Application.Contracts;

public sealed record EpisodeDto(
    Guid Id, int SeasonNumber, int EpisodeNumber, string? Name, string? Overview,
    int? Runtime, DateOnly? AirDate, bool IsWatched, IReadOnlyList<ReleaseDto> Releases);
