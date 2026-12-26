using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ShowDetailDto(
    Guid Id,
    string SourceKey,
    string Title,
    string? OriginalTitle,
    string? Overview,
    string? PosterUrl,
    string? BackdropUrl,
    ShowType ShowType,
    string? Status,
    DateOnly? FirstAirDate,
    int? Year,
    IReadOnlyList<string> Genres,
    string? OriginCountry,
    bool IsFollowed,
    bool IsDemo,
    IReadOnlyList<string> Sources,
    DateOnly? EndDate,
    string? OriginalLanguage,
    string? Network,
    IReadOnlyList<SeasonDto> Seasons,
    IReadOnlyList<ExternalIdDto> ExternalIds,
    TrackingDto? Tracking,
    CalendarItemDto? NextRelease,
    DateTimeOffset? LastSyncedAt,
    IReadOnlyList<string> Attribution);
