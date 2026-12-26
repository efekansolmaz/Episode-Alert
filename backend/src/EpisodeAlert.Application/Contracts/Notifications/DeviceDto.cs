using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record DeviceDto(Guid Id, DeviceType DeviceType, bool IsActive, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, string? UserAgent);
