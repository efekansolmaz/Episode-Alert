namespace EpisodeAlert.Application.Contracts;

public sealed record SessionDto(
    Guid FamilyId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? CreatedByIp,
    string? UserAgent,
    bool IsCurrent);
