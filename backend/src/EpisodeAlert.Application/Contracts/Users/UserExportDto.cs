using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Contracts;

public sealed record UserExportDto(
    int SchemaVersion,
    DateTimeOffset ExportedAtUtc,
    PreferencesDto Preferences,
    IReadOnlyList<UserRegionDto> Regions,
    IReadOnlyList<ExportShowItemDto> Watchlist,
    IReadOnlyList<ExportWatchedEpisodeDto> WatchedEpisodes,
    IReadOnlyList<ExportReminderRuleDto> ReminderRules);

public sealed record ExportShowItemDto(
    Guid ShowId,
    string Title,
    string? OriginalTitle,
    ShowType ShowType,
    string? Status,
    DateOnly? FirstAirDate,
    TrackingStatus TrackingStatus,
    bool IsFavorite,
    bool NotificationsMuted,
    DateTimeOffset AddedAt,
    IReadOnlyList<ExternalIdDto> ExternalIds);

public sealed record ExportWatchedEpisodeDto(
    Guid EpisodeId,
    Guid ShowId,
    string ShowTitle,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeTitle,
    int? Runtime,
    DateTimeOffset WatchedAt);

public sealed record ExportReminderRuleDto(
    int OffsetMinutes,
    NotificationChannel NotificationChannel,
    bool IsEnabled);
