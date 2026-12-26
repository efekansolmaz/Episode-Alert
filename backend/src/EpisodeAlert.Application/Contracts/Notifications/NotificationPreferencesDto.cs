using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record NotificationPreferencesDto(
    bool Enabled,
    IReadOnlyList<NotificationChannel> Channels,
    bool AiredNotificationsEnabled,
    bool ReleaseChangeNotificationsEnabled,
    bool QuietHoursEnabled,
    string QuietHoursStart,
    string QuietHoursEnd);
