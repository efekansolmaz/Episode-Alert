using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Worker;

/// <summary>
/// Isolated background worker polling only <c>notification_outbox</c> email rows.
/// Uses a fresh DI scope per iteration and never shares threads or readiness state with
/// <see cref="WorkerCoordinatorService"/> or InApp/WebPush delivery.
/// </summary>
public sealed class EmailOutboxWorkerService(
    IServiceScopeFactory scopes,
    IEmailNotificationRuntimeOptions runtimeOptions,
    ILogger<EmailOutboxWorkerService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WaitForSchemaAsync(stoppingToken);
        if (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                await dispatcher.DispatchOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Email outbox worker poll iteration failed.");
            }

            var delay = runtimeOptions.EmailWorkerPollInterval;
            try
            {
                await Task.Delay(delay, _clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task WaitForSchemaAsync(CancellationToken ct)
    {
        for (var attempt = 1; !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                _ = await db.NotificationOutbox.AnyAsync(ct);
                _ = await db.SmtpCircuitBreakerStates.AnyAsync(ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var delay = WorkerCoordinatorService.ComputeBackoffDelay(attempt);
                if (attempt % 5 == 1)
                {
                    logger.LogInformation("Waiting for email notification database migrations ({Message})...", ex.Message);
                }

                await Task.Delay(delay, _clock, ct);
            }
        }
    }
}
