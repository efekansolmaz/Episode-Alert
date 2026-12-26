using EpisodeAlert.Domain.Common;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;

namespace EpisodeAlert.Domain.Entities;

public class UserPreferences
{
    public Guid UserId { get; set; }
    public string Language { get; set; } = "en";
    public string TimeZone { get; set; } = "UTC";
    public string DefaultCountryCode { get; set; } = "US";
    public ThemePreference Theme { get; set; } = ThemePreference.Dark;
    public bool QuietHoursEnabled { get; set; }
    public TimeOnly QuietHoursStart { get; set; } = new(22, 0);
    public TimeOnly QuietHoursEnd { get; set; } = new(8, 0);
    public DateTimeOffset UpdatedAt { get; set; }

    public QuietHours? GetQuietHours() => QuietHoursEnabled ? new QuietHours(QuietHoursStart, QuietHoursEnd) : null;
}

public class UserRegion : Entity
{
    public Guid UserId { get; set; }
    public string CountryCode { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }
}

public class UserShow : Entity
{
    public Guid UserId { get; set; }
    public Guid ShowId { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public bool IsFavorite { get; set; }
    public TrackingStatus TrackingStatus { get; set; } = TrackingStatus.Watching;
    public bool NotificationsMuted { get; set; }
    public Show? Show { get; set; }

    public static UserShow Create(
        Guid id,
        Guid userId,
        Guid showId,
        TrackingStatus trackingStatus,
        bool isFavorite,
        bool notificationsMuted,
        DateTimeOffset addedAt) =>
        new()
        {
            Id = id,
            UserId = userId,
            ShowId = showId,
            TrackingStatus = trackingStatus,
            IsFavorite = isFavorite,
            NotificationsMuted = notificationsMuted,
            AddedAt = addedAt,
        };
}

public class UserEpisodeProgress : Entity
{
    public Guid UserId { get; set; }
    public Guid EpisodeId { get; set; }
    public DateTimeOffset WatchedAt { get; set; }
    public bool IsWatched { get; set; } = true;
    public Episode? Episode { get; set; }

    public static UserEpisodeProgress Create(Guid id, Guid userId, Guid episodeId, DateTimeOffset watchedAt, bool isWatched = true) =>
        new()
        {
            Id = id,
            UserId = userId,
            EpisodeId = episodeId,
            WatchedAt = watchedAt,
            IsWatched = isWatched,
        };
}

public class RefreshToken : Entity
{
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public Guid FamilyId { get; set; }
    public string? SecurityStamp { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedByTokenId { get; set; }
    public string? CreatedByIp { get; set; }
    public string? UserAgent { get; set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;
}

public class UserCalendarFeed : Entity
{
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastAccessedAt { get; set; }
}

public class UserStreamingService : Entity
{
    public const int MaxPerUser = 30;

    public Guid UserId { get; set; }
    public string PlatformKey { get; set; } = string.Empty;
    public Guid? StreamingPlatformId { get; set; }
    public int? TmdbProviderId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string? LogoPath { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public StreamingPlatform? StreamingPlatform { get; set; }
}
