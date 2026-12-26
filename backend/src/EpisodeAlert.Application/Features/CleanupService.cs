using EpisodeAlert.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features;

public sealed record CleanupResult(
    int RefreshTokensDeleted,
    int OutboxMessagesDeleted,
    int ScheduledNotificationsDeleted,
    int SourceObservationsDeleted,
    int InactiveDevicesDeleted,
    int NotificationHistoryDeleted,
    IReadOnlyList<string> FailedSteps,
    int ReleaseEventsDeleted = 0)
{
    public int TotalDeleted =>
        RefreshTokensDeleted
        + OutboxMessagesDeleted
        + ScheduledNotificationsDeleted
        + SourceObservationsDeleted
        + InactiveDevicesDeleted
        + NotificationHistoryDeleted
        + ReleaseEventsDeleted;
}

public sealed class CleanupService(ICleanupStore store, TimeProvider clock, ILogger<CleanupService> logger)
{
    public async Task<CleanupResult> CleanupAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var failedSteps = new List<string>();

        var tokens = await RunStepAsync("refresh_tokens", () => store.DeleteExpiredRefreshTokensAsync(now.AddDays(-7), ct));
        var outbox = await RunStepAsync("notification_outbox", () => store.DeleteProcessedOutboxAsync(now.AddDays(-30), ct));
        var scheduled = await RunStepAsync("scheduled_notifications", () => store.DeleteTerminalScheduledNotificationsAsync(now.AddDays(-90), ct));
        var observations = await RunStepAsync("episode_source_observations", () => store.DeleteOldSourceObservationsAsync(now.AddDays(-365), ct));
        var devices = await RunStepAsync("notification_devices", () => store.DeleteInactiveDevicesAsync(now.AddDays(-30), ct));
        var history = await RunStepAsync("notification_history", () => store.DeleteOldNotificationHistoryAsync(now.AddDays(-180), ct));
        var releaseEvents = await RunStepAsync("release_events", () => store.DeleteProcessedReleaseEventsAsync(now.AddDays(-30), ct));

        if (failedSteps.Count > 0)
        {
            logger.LogWarning(
                "Cleanup completed with failures failedSteps={FailedSteps} tokens={Tokens} outbox={Outbox} scheduled={Scheduled} observations={Obs} devices={Devices} history={History} releaseEvents={ReleaseEvents}",
                string.Join(',', failedSteps), tokens, outbox, scheduled, observations, devices, history, releaseEvents);
        }
        else
        {
            logger.LogInformation(
                "Cleanup removed tokens={Tokens} outbox={Outbox} scheduled={Scheduled} observations={Obs} devices={Devices} history={History} releaseEvents={ReleaseEvents}",
                tokens, outbox, scheduled, observations, devices, history, releaseEvents);
        }

        return new CleanupResult(tokens, outbox, scheduled, observations, devices, history, failedSteps, releaseEvents);

        async Task<int> RunStepAsync(string stepName, Func<Task<int>> action)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await action();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedSteps.Add(stepName);
                logger.LogError(ex, "Cleanup step {StepName} failed; continuing remaining steps", stepName);
                return 0;
            }
        }
    }
}
