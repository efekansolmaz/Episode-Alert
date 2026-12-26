namespace EpisodeAlert.Application.Contracts;

public sealed record UpdateRegionsRequest(string Primary, IReadOnlyList<string>? Additional);
