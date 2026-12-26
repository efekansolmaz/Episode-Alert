using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ShowRecommendationItemDto(
    Guid? Id,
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
    RecommendationRelationType RelationType);
