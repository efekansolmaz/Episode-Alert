namespace EpisodeAlert.Application.Contracts;

public sealed record ProviderStatusDto(string Provider, string Status, string? Message);
