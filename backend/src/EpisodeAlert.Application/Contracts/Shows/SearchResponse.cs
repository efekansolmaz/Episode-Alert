namespace EpisodeAlert.Application.Contracts;

public sealed record SearchResponse(IReadOnlyList<ShowSummaryDto> Items, IReadOnlyList<ProviderStatusDto> Providers);
