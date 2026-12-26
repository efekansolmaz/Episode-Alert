using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record RegisterDeviceRequest(DeviceType DeviceType, string Endpoint, PushKeysDto Keys, string? UserAgent);
