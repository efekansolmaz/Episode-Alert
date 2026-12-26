using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record NotificationHistoryDto(
    Guid Id, NotificationType Type, NotificationChannel Channel, string Title, string Body, string? Url,
    Guid? ShowId, Guid? EpisodeReleaseId, DateTimeOffset SentAt, DeliveryStatus DeliveryStatus, DateTimeOffset? ReadAt);
