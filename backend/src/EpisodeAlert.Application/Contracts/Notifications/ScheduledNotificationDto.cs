using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ScheduledNotificationDto(
    Guid Id, NotificationType Type, NotificationChannel Channel, DateTimeOffset DueAtUtc, ScheduledNotificationStatus Status,
    Guid ShowId, string ShowTitle, int SeasonNumber, int EpisodeNumber, string? EpisodeName,
    DateTimeOffset ReleaseAtUtc, string CountryCode, int? OffsetMinutes);
