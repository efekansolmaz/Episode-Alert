namespace EpisodeAlert.Application.Contracts;

public sealed record PopularResponse(IReadOnlyList<ShowSummaryDto> Items, IReadOnlyList<ProviderStatusDto> Providers, string Source);
