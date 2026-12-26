namespace EpisodeAlert.Application.Abstractions;

/// <summary>Executes retention-based bulk cleanup deletions across persisted entities.</summary>
public interface ICleanupStore
{
    Task<int> DeleteExpiredRefreshTokensAsync(DateTimeOffset cutoff, CancellationToken ct);
    Task<int> DeleteProcessedOutboxAsync(DateTimeOffset cutoff, CancellationToken ct);
    Task<int> DeleteTerminalScheduledNotificationsAsync(DateTimeOffset cutoff, CancellationToken ct);
    Task<int> DeleteOldSourceObservationsAsync(DateTimeOffset cutoff, CancellationToken ct);
    Task<int> DeleteInactiveDevicesAsync(DateTimeOffset cutoff, CancellationToken ct);
    Task<int> DeleteOldNotificationHistoryAsync(DateTimeOffset cutoff, CancellationToken ct);
    Task<int> DeleteProcessedReleaseEventsAsync(DateTimeOffset cutoff, CancellationToken ct) => Task.FromResult(0);
}
