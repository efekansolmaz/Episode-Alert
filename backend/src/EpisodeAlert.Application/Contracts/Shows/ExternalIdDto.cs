namespace EpisodeAlert.Application.Contracts;

public sealed record ExternalIdDto(string Provider, string ExternalId, string? Url);
