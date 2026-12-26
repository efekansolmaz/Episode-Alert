using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record PersonalizedRecommendationReasonDto(
    PersonalizedRecommendationReasonType Type,
    Guid? SourceShowId,
    string? SourceShowTitle,
    RecommendationRelationType? RelationType,
    string? Genre);

public sealed record PersonalizedRecommendationItemDto(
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
    PersonalizedRecommendationReasonDto Reason);

public sealed record PersonalizedRecommendationsResponse(
    PersonalizedRecommendationMode Mode,
    IReadOnlyList<PersonalizedRecommendationItemDto> Items,
    IReadOnlyList<ProviderStatusDto> Providers);
