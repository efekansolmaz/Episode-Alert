using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record ReminderRuleRequest(int OffsetMinutes, bool IsEnabled, NotificationChannel Channel);
