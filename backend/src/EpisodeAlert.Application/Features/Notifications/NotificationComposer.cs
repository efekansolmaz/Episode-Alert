using System.Text.Json;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;

namespace EpisodeAlert.Application.Features.Notifications;

public sealed record NotificationPayload(string Title, string Body, string? Url, string Tag, string Locale)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string Serialize()
    {
        var sanitized = new NotificationPayload(
            NotificationOutboxMessage.SanitizeForPersistence(Title),
            NotificationOutboxMessage.SanitizeForPersistence(Body),
            Url is null ? null : NotificationOutboxMessage.SanitizeForPersistence(Url),
            NotificationOutboxMessage.SanitizeForPersistence(Tag),
            NotificationOutboxMessage.SanitizeForPersistence(Locale));
        return JsonSerializer.Serialize(sanitized, Json);
    }
    public static NotificationPayload Deserialize(string json) =>
        JsonSerializer.Deserialize<NotificationPayload>(json, Json) ?? new NotificationPayload("EpisodeAlert", "", null, "ea", "en");
}

/// <summary>Builds localized (en/tr) notification texts.</summary>
public static class NotificationComposer
{
    public const int MaxTitleLength = 500;
    public const int MaxBodyLength = 2000;

    public static NotificationPayload Compose(NotificationType type, string language, Show show, Episode episode,
        EpisodeRelease release, TimeZoneInfo tz, int? offsetMinutes)
    {
        var tr = language == "tr";
        var code = $"S{episode.SeasonNumber:00}E{episode.EpisodeNumber:00}";
        var title = FormatEpisodeTitle(show.Title, code);
        var local = TimeZones.ToLocal(release.ScheduledAtUtc, tz);
        var culture = System.Globalization.CultureInfo.GetCultureInfo(tr ? "tr-TR" : "en-US");
        var when = release.IsTimeKnown
            ? local.ToString(tr ? "d MMMM ddd HH:mm" : "ddd, MMM d, HH:mm", culture)
            : release.ReleaseDateUtc.ToString(tr ? "d MMMM ddd" : "ddd, MMM d", culture);
        var where = release.CountryCode == RegionCodes.Worldwide ? (tr ? "dünya genelinde" : "worldwide") : release.CountryCode;
        var url = $"/shows/{show.Id}";
        var tag = $"ep-{episode.Id:N}";

        return type switch
        {
            NotificationType.UpcomingReminder => new NotificationPayload(
                title,
                Truncate(tr ? $"{FormatOffset(offsetMinutes ?? 0, true)} sonra yayında · {when} ({where})"
                            : $"Releases in {FormatOffset(offsetMinutes ?? 0, false)} · {when} ({where})", MaxBodyLength),
                url, tag, language),
            NotificationType.Aired => new NotificationPayload(
                title,
                Truncate(tr ? $"Sezon {episode.SeasonNumber}, Bölüm {episode.EpisodeNumber} artık yayınlandı olarak işaretlendi."
                            : $"Season {episode.SeasonNumber}, Episode {episode.EpisodeNumber} is now marked as aired.", MaxBodyLength),
                url, tag, language),
            NotificationType.ReleaseChanged => new NotificationPayload(
                title,
                Truncate(tr ? $"Yayın zamanı değişti: {when} ({where})" : $"Release time changed: {when} ({where})", MaxBodyLength),
                url, tag + "-chg", language),
            _ => Test(language),
        };
    }

    public static string FormatEpisodeTitle(string showTitle, string episodeCode)
    {
        var cleanTitle = NotificationOutboxMessage.SanitizeForPersistence(showTitle);
        var cleanCode = NotificationOutboxMessage.SanitizeForPersistence(episodeCode);
        var suffix = $" — {cleanCode}";
        if (suffix.Length >= MaxTitleLength)
        {
            return NotificationOutboxMessage.SafeTruncate(suffix, MaxTitleLength);
        }

        var full = cleanTitle + suffix;
        if (full.Length <= MaxTitleLength)
        {
            return full;
        }

        var maxShowLen = MaxTitleLength - suffix.Length - 1;
        return maxShowLen <= 0
            ? NotificationOutboxMessage.SafeTruncate(suffix, MaxTitleLength)
            : $"{NotificationOutboxMessage.SafeTruncate(cleanTitle, maxShowLen)}…{suffix}";
    }

    private static string Truncate(string value, int maxLength) =>
        NotificationOutboxMessage.SafeTruncate(value, maxLength);

    public static NotificationPayload Test(string language) => language == "tr"
        ? new NotificationPayload("EpisodeAlert", "Bildirimler çalışıyor! 🎉", "/notifications", "ea-test", language)
        : new NotificationPayload("EpisodeAlert", "Notifications are working! 🎉", "/notifications", "ea-test", language);

    public static string FormatOffset(int minutes, bool turkish)
    {
        if (minutes % 1440 == 0) { var d = minutes / 1440; return turkish ? $"{d} gün" : d == 1 ? "1 day" : $"{d} days"; }
        if (minutes % 60 == 0) { var h = minutes / 60; return turkish ? $"{h} saat" : h == 1 ? "1 hour" : $"{h} hours"; }
        return turkish ? $"{minutes} dakika" : minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}

public sealed record ChannelDeliveryResult(Guid? DeviceId, DeliveryStatus Status, bool IsTransientFailure, string? Error);

/// <summary>A delivery channel. New channels (email, FCM/APNs) are added by implementing this interface.</summary>
public interface INotificationChannel
{
    NotificationChannel Channel { get; }

    /// <summary>
    /// Streams delivery outcomes incrementally (one item per device/target) so callers can persist
    /// each device's outcome immediately before proceeding to the next device.
    /// </summary>
    IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(NotificationOutboxMessage message, NotificationPayload payload,
        IReadOnlySet<Guid> alreadyDeliveredDevices, CancellationToken ct);
}

/// <summary>Concurrency-safe outbox claiming (FOR UPDATE SKIP LOCKED in PostgreSQL).</summary>
public interface IOutboxStore
{
    /// <summary>
    /// True when <see cref="ClaimBatchAsync"/> transitions claimed rows to <see cref="OutboxStatus.Processing"/>;
    /// test stubs that return pre-seeded IDs without updating row status leave this as <c>false</c>.
    /// </summary>
    bool ClaimsSetProcessingStatus => false;

    Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct);

    /// <summary>
    /// Releases unprocessed claimed outbox rows back to <c>pending</c> so another worker can pick them up immediately,
    /// guarded by <paramref name="maxExpectedLeaseExpiry"/> so a superseded claim is never overwritten.
    /// </summary>
    Task ReleaseClaimsAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct) =>
        Task.CompletedTask;
}

/// <summary>Concurrency-safe claiming and conflict-safe bulk insertion of scheduled_notifications rows.</summary>
public interface IScheduledNotificationStore
{
    Task<IReadOnlyList<Guid>> ClaimDueBatchAsync(int batchSize, CancellationToken ct);
    Task<int> InsertIgnoreConflictsAsync(IReadOnlyList<ScheduledNotification> notifications, CancellationToken ct);
}

/// <summary>Concurrency-safe staging, claiming, and retry tracking for durable release fan-out events.</summary>
public interface IReleaseEventStore
{
    Task<IReadOnlyList<Guid>> InsertIgnoreConflictsAsync(IReadOnlyList<ReleaseEvent> events, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ClaimPendingBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ClaimSpecificAsync(IReadOnlyList<Guid> ids, TimeSpan lease, CancellationToken ct);
    Task ReleaseClaimsAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct);
    Task<ReleaseEvent?> FindByIdAsync(Guid id, CancellationToken ct);
    Task MarkProcessedAsync(Guid id, DateTimeOffset now, CancellationToken ct);
    Task<(bool RetryScheduled, ReleaseEventStatus FinalStatus)> RecordFailureAsync(Guid id, string error, DateTimeOffset now, CancellationToken ct);
}

public interface IPushConfiguration
{
    Task<string?> GetPublicKeyAsync(CancellationToken ct);
}
