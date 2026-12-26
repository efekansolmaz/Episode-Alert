using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ReminderRuleDto(Guid Id, int OffsetMinutes, bool IsEnabled, NotificationChannel Channel, DateTimeOffset CreatedAt);
