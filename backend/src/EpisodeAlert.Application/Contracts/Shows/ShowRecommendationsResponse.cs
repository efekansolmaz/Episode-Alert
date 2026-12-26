namespace EpisodeAlert.Application.Contracts;

public sealed record ShowRecommendationsResponse(
    Guid ShowId,
    IReadOnlyList<ShowRecommendationItemDto> Items,
    IReadOnlyList<ProviderStatusDto> Providers);
