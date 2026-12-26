namespace EpisodeAlert.Application.Contracts;

public sealed record PushConfigDto(bool Enabled, string? PublicKey);
