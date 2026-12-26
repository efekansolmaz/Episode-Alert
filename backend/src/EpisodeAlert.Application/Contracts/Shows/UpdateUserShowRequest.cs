using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record UpdateUserShowRequest(bool? IsFavorite, TrackingStatus? TrackingStatus, bool? NotificationsMuted = null);
