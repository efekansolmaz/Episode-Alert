using System.Text.Json;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Notifications;

public sealed record TerminalHistoryConvergenceResult(
    bool Inserted,
    DeliveryStatus AuthoritativeStatus,
    string? AuthoritativeError);

/// <summary>
/// Shared internal convergence helper guaranteeing that both normal email finalization and
/// dead-letter sweeps converge atomically on the single authoritative terminal history row
/// for <c>(outbox_id, channel = 'email', device_id IS NULL)</c>.
/// </summary>
public static class EmailTerminalConvergence
{
    public const string NotificationHistoryUniqueIndex = "ix_notification_history_outbox_id_channel_device_id";

    /// <summary>
    /// Attempts to insert a terminal email <see cref="NotificationHistoryEntry"/> inside the caller's active transaction.
    /// Preconditions: caller holds Tier 1 (<c>users FOR SHARE</c>) and Tier 3a (<c>notification_outbox</c> lock),
    /// and all tracked <see cref="NotificationOutboxMessage"/> and <see cref="ScheduledNotification"/> entities remain
    /// <see cref="EntityState.Unchanged"/> until every call in the transaction completes.
    /// </summary>
    public static async Task<TerminalHistoryConvergenceResult> EnsureTerminalHistoryAsync(
        IAppDbContext db,
        NotificationOutboxMessage outbox,
        DeliveryStatus desiredStatus,
        string? safeError,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var isRelational = db.Database.IsRelational();
        if (!isRelational)
        {
            var existingInMem = await db.NotificationHistory.AsNoTracking()
                .Where(h => h.OutboxId == outbox.Id && h.Channel == NotificationChannel.Email && h.DeviceId == null)
                .Select(h => new { h.DeliveryStatus, h.Error })
                .FirstOrDefaultAsync(ct);
            if (existingInMem is not null)
            {
                return new TerminalHistoryConvergenceResult(false, existingInMem.DeliveryStatus, existingInMem.Error);
            }
        }

        var payload = TryDeserializeOrFallback(outbox.Payload);
        var truncatedError = string.IsNullOrWhiteSpace(safeError)
            ? null
            : NotificationOutboxMessage.SafeTruncate(safeError, 2000);

        var entry = new NotificationHistoryEntry
        {
            UserId = outbox.UserId,
            OutboxId = outbox.Id,
            EpisodeReleaseId = outbox.EpisodeReleaseId,
            ShowId = outbox.ShowId,
            NotificationType = outbox.NotificationType,
            Channel = NotificationChannel.Email,
            DeviceId = null,
            Title = NotificationOutboxMessage.SafeTruncate(
                string.IsNullOrWhiteSpace(payload.Title) ? "EpisodeAlert" : payload.Title,
                NotificationComposer.MaxTitleLength),
            Body = NotificationOutboxMessage.SafeTruncate(payload.Body ?? string.Empty, NotificationComposer.MaxBodyLength),
            Url = payload.Url is null ? null : NotificationOutboxMessage.SafeTruncate(payload.Url, 1000),
            SentAt = now,
            DeliveryStatus = desiredStatus,
            Error = truncatedError,
            ReadAt = now,
        };

        var tx = isRelational ? db.Database.CurrentTransaction : null;
        var savepointName = tx is not null ? $"sp_email_hist_{Guid.NewGuid():N}" : null;
        if (savepointName is not null)
        {
            await tx!.CreateSavepointAsync(savepointName, ct);
        }

        db.NotificationHistory.Add(entry);
        try
        {
            await db.SaveChangesAsync(ct);
            if (savepointName is not null)
            {
                await tx!.ReleaseSavepointAsync(savepointName, ct);
            }

            return new TerminalHistoryConvergenceResult(true, desiredStatus, truncatedError);
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, NotificationHistoryUniqueIndex))
        {
            if (savepointName is not null)
            {
                await tx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                await tx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
            }

            db.Detach(entry);
            var existing = await db.NotificationHistory.AsNoTracking()
                .Where(h => h.OutboxId == outbox.Id && h.Channel == NotificationChannel.Email && h.DeviceId == null)
                .Select(h => new { h.DeliveryStatus, h.Error })
                .FirstOrDefaultAsync(ct);
            if (existing is null)
            {
                throw;
            }

            return new TerminalHistoryConvergenceResult(false, existing.DeliveryStatus, existing.Error);
        }
        catch
        {
            if (savepointName is not null)
            {
                await tx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                await tx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
            }

            db.Detach(entry);
            throw;
        }
    }

    /// <summary>
    /// Converges locked outbox and optional linked scheduled notification to the authoritative terminal history row.
    /// Never overwrites an already-terminal scheduled notification.
    /// </summary>
    public static void ApplyConvergedState(
        NotificationOutboxMessage outbox,
        ScheduledNotification? sn,
        TerminalHistoryConvergenceResult convergence,
        DateTimeOffset now)
    {
        if (convergence.AuthoritativeStatus == DeliveryStatus.Delivered)
        {
            outbox.Status = OutboxStatus.Processed;
            outbox.ProcessedAt = now;
            outbox.LastError = null;

            if (sn is not null && sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
            {
                sn.Status = ScheduledNotificationStatus.Sent;
                sn.ProcessedAt = now;
                sn.UpdatedAt = now;
            }
        }
        else
        {
            outbox.Status = OutboxStatus.Failed;
            outbox.ProcessedAt = now;
            outbox.LastError = convergence.AuthoritativeError;

            if (sn is not null && sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
            {
                sn.MarkFailed("outbox_failed", convergence.AuthoritativeError, now);
            }
        }
    }

    private static NotificationPayload TryDeserializeOrFallback(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new NotificationPayload("EpisodeAlert", string.Empty, null, "ea", "en");
        }

        try
        {
            return NotificationPayload.Deserialize(json);
        }
        catch (JsonException)
        {
            return new NotificationPayload("EpisodeAlert", string.Empty, null, "ea", "en");
        }
    }
}
