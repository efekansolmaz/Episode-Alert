using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Infrastructure.Sync;

/// <summary>
/// Drains <see cref="AvailabilitySyncQueue"/> in the background using isolated DI scopes so
/// newly imported or followed TMDB-linked shows receive regional streaming availability promptly
/// without blocking user-facing requests or holding database transactions during provider HTTP I/O.
/// </summary>
public sealed class AvailabilitySyncBackgroundService(
    AvailabilitySyncQueue queue,
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<AvailabilitySyncBackgroundService> logger) : BackgroundService
{
    public const int DefaultConsumerCount = 2;
    public const int MaxTransientAttempts = 2;
    public static readonly TimeSpan PerShowTimeout = TimeSpan.FromSeconds(25);
    internal static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(250);

    internal int ConsumerCount { get; init; } = DefaultConsumerCount;
    internal TimeSpan RetryBaseDelay { get; init; } = InitialRetryDelay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = Math.Max(1, ConsumerCount);
        var workers = Enumerable.Range(0, consumers)
            .Select(_ => ConsumeAsync(stoppingToken))
            .ToArray();

        try
        {
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var showId in queue.ReadAllAsync(stoppingToken))
            {
                await ProcessShowAsync(showId, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    internal async Task ProcessShowAsync(Guid showId, CancellationToken stoppingToken)
    {
        var recordCooldown = false;
        try
        {
            for (var attempt = 1; attempt <= MaxTransientAttempts; attempt++)
            {
                stoppingToken.ThrowIfCancellationRequested();
                using var attemptTimeoutCts = new CancellationTokenSource(PerShowTimeout, clock);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, attemptTimeoutCts.Token);

                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var syncService = scope.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
                    var result = await syncService.SyncShowDetailedAsync(showId, linkedCts.Token);

                    if (result.Outcome is AvailabilitySyncOutcome.SyncedWithProviders or AvailabilitySyncOutcome.SyncedEmpty)
                    {
                        recordCooldown = true;
                        logger.LogInformation(
                            "Immediate availability sync completed for show {ShowId} (outcome={Outcome}, rows={RowCount}, attempt={Attempt})",
                            showId,
                            result.Outcome,
                            result.RowCount,
                            attempt);
                    }
                    else
                    {
                        logger.LogDebug(
                            "Immediate availability sync skipped ineligible show {ShowId}",
                            showId);
                    }

                    return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    logger.LogDebug("Immediate availability sync cancelled during shutdown for show {ShowId}", showId);
                    return;
                }
                catch (Exception ex) when (ex is ProviderUnavailableException ||
                                           (ex is OperationCanceledException && attemptTimeoutCts.IsCancellationRequested))
                {
                    if (attempt < MaxTransientAttempts && !stoppingToken.IsCancellationRequested)
                    {
                        var delay = TimeSpan.FromMilliseconds(RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
                        logger.LogWarning(
                            ex,
                            "Transient failure during immediate availability sync for show {ShowId} (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs:F0} ms",
                            showId,
                            attempt,
                            MaxTransientAttempts,
                            delay.TotalMilliseconds);
                        if (delay > TimeSpan.Zero)
                        {
                            await Task.Delay(delay, clock, stoppingToken);
                        }
                        continue;
                    }

                    logger.LogWarning(
                        ex,
                        "Immediate availability sync failed for show {ShowId} after {Attempts} attempt(s); existing availability preserved and show remains eligible for retry",
                        showId,
                        attempt);
                    return;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(
                        ex,
                        "Unexpected error during immediate availability sync for show {ShowId}; existing availability preserved",
                        showId);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogDebug("Immediate availability sync interrupted by shutdown for show {ShowId}", showId);
        }
        finally
        {
            queue.CompleteShow(showId, recordCooldown);
        }
    }
}
