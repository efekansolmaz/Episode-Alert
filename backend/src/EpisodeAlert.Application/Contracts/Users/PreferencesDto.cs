using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record PreferencesDto(
    string Language,
    string TimeZone,
    string DefaultCountryCode,
    ThemePreference Theme,
    bool QuietHoursEnabled,
    string QuietHoursStart,
    string QuietHoursEnd);
