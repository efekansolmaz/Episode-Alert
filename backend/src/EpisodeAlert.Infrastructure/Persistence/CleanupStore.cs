using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Infrastructure.Persistence;

/// <summary>
/// EF Core implementation of <see cref="ICleanupStore"/> using Tier 1 -> Tier 3 locked set-based deletes on PostgreSQL.
/// </summary>
public sealed class CleanupStore(AppDbContext db) : ICleanupStore
{
    private const int UserOwnedCleanupBatchSize = 500;

    public Task<int> DeleteExpiredRefreshTokensAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? DeleteUserOwnedBatchesAsync(
                (lastId, take, token) => db.RefreshTokens.AsNoTracking()
                    .Where(t => t.Id > lastId && (t.ExpiresAt < cutoff || (t.RevokedAt != null && t.RevokedAt < cutoff)))
                    .OrderBy(t => t.Id)
                    .Take(take)
                    .Select(t => new UserOwnedCleanupRow(t.Id, t.UserId))
                    .ToListAsync(token),
                async (liveIds, token) =>
                {
                    var lockedIds = await db.Database.SqlQuery<Guid>(
                        $"""
                        SELECT id AS "Value"
                        FROM refresh_tokens
                        WHERE id = ANY({liveIds})
                          AND (expires_at < {cutoff} OR (revoked_at IS NOT NULL AND revoked_at < {cutoff}))
                        ORDER BY id
                        FOR UPDATE
                        """).ToListAsync(token);
                    return lockedIds.Count == 0
                        ? 0
                        : await db.RefreshTokens
                            .Where(t => lockedIds.Contains(t.Id) && (t.ExpiresAt < cutoff || (t.RevokedAt != null && t.RevokedAt < cutoff)))
                            .ExecuteDeleteAsync(token);
                },
                ct)
            : ExecuteBulkDeleteAsync(
                db.RefreshTokens.Where(t => t.ExpiresAt < cutoff || (t.RevokedAt != null && t.RevokedAt < cutoff)),
                ct);

    public Task<int> DeleteProcessedOutboxAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? DeleteUserOwnedBatchesAsync(
                (lastId, take, token) => db.NotificationOutbox.AsNoTracking()
                    .Where(o => o.Id > lastId && (o.Status == OutboxStatus.Processed || o.Status == OutboxStatus.Failed) && o.CreatedAt < cutoff)
                    .OrderBy(o => o.Id)
                    .Take(take)
                    .Select(o => new UserOwnedCleanupRow(o.Id, o.UserId))
                    .ToListAsync(token),
                async (liveIds, token) =>
                {
                    var lockedIds = await db.Database.SqlQuery<Guid>(
                        $"""
                        SELECT id AS "Value"
                        FROM notification_outbox
                        WHERE id = ANY({liveIds})
                          AND status IN ('processed', 'failed')
                          AND created_at < {cutoff}
                        ORDER BY id
                        FOR UPDATE
                        """).ToListAsync(token);
                    return lockedIds.Count == 0
                        ? 0
                        : await db.NotificationOutbox
                            .Where(o => lockedIds.Contains(o.Id) && (o.Status == OutboxStatus.Processed || o.Status == OutboxStatus.Failed) && o.CreatedAt < cutoff)
                            .ExecuteDeleteAsync(token);
                },
                ct)
            : ExecuteBulkDeleteAsync(
                db.NotificationOutbox.Where(o =>
                    (o.Status == OutboxStatus.Processed || o.Status == OutboxStatus.Failed)
                    && o.CreatedAt < cutoff),
                ct);

    public Task<int> DeleteTerminalScheduledNotificationsAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? DeleteUserOwnedBatchesAsync(
                (lastId, take, token) => db.ScheduledNotifications.AsNoTracking()
                    .Where(s => s.Id > lastId && s.Status != ScheduledNotificationStatus.Pending && s.Status != ScheduledNotificationStatus.Enqueued && s.UpdatedAt < cutoff)
                    .OrderBy(s => s.Id)
                    .Take(take)
                    .Select(s => new UserOwnedCleanupRow(s.Id, s.UserId))
                    .ToListAsync(token),
                async (liveIds, token) =>
                {
                    var lockedIds = await db.Database.SqlQuery<Guid>(
                        $"""
                        SELECT id AS "Value"
                        FROM scheduled_notifications
                        WHERE id = ANY({liveIds})
                          AND status NOT IN ('pending', 'enqueued')
                          AND updated_at < {cutoff}
                        ORDER BY id
                        FOR UPDATE
                        """).ToListAsync(token);
                    return lockedIds.Count == 0
                        ? 0
                        : await db.ScheduledNotifications
                            .Where(s => lockedIds.Contains(s.Id) && s.Status != ScheduledNotificationStatus.Pending && s.Status != ScheduledNotificationStatus.Enqueued && s.UpdatedAt < cutoff)
                            .ExecuteDeleteAsync(token);
                },
                ct)
            : ExecuteBulkDeleteAsync(
                db.ScheduledNotifications.Where(s =>
                    s.Status != ScheduledNotificationStatus.Pending
                    && s.Status != ScheduledNotificationStatus.Enqueued
                    && s.UpdatedAt < cutoff),
                ct);

    public Task<int> DeleteOldSourceObservationsAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        ExecuteBulkDeleteAsync(
            db.EpisodeSourceObservations.Where(o => o.ObservedAt < cutoff),
            ct);

    public Task<int> DeleteInactiveDevicesAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? DeleteUserOwnedBatchesAsync(
                (lastId, take, token) => db.NotificationDevices.AsNoTracking()
                    .Where(d => d.Id > lastId && !d.IsActive && ((d.LastUsedAt != null && d.LastUsedAt < cutoff) || (d.LastUsedAt == null && d.CreatedAt < cutoff)))
                    .OrderBy(d => d.Id)
                    .Take(take)
                    .Select(d => new UserOwnedCleanupRow(d.Id, d.UserId))
                    .ToListAsync(token),
                async (liveIds, token) =>
                {
                    var lockedIds = await db.Database.SqlQuery<Guid>(
                        $"""
                        SELECT id AS "Value"
                        FROM notification_devices
                        WHERE id = ANY({liveIds})
                          AND NOT is_active
                          AND ((last_used_at IS NOT NULL AND last_used_at < {cutoff}) OR (last_used_at IS NULL AND created_at < {cutoff}))
                        ORDER BY id
                        FOR UPDATE
                        """).ToListAsync(token);
                    return lockedIds.Count == 0
                        ? 0
                        : await db.NotificationDevices
                            .Where(d => lockedIds.Contains(d.Id) && !d.IsActive && ((d.LastUsedAt != null && d.LastUsedAt < cutoff) || (d.LastUsedAt == null && d.CreatedAt < cutoff)))
                            .ExecuteDeleteAsync(token);
                },
                ct)
            : ExecuteBulkDeleteAsync(
                db.NotificationDevices.Where(d =>
                    !d.IsActive
                    && ((d.LastUsedAt != null && d.LastUsedAt < cutoff)
                        || (d.LastUsedAt == null && d.CreatedAt < cutoff))),
                ct);

    public Task<int> DeleteOldNotificationHistoryAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? DeleteUserOwnedBatchesAsync(
                (lastId, take, token) => db.NotificationHistory.AsNoTracking()
                    .Where(h => h.Id > lastId && h.SentAt < cutoff)
                    .OrderBy(h => h.Id)
                    .Take(take)
                    .Select(h => new UserOwnedCleanupRow(h.Id, h.UserId))
                    .ToListAsync(token),
                async (liveIds, token) =>
                {
                    var lockedIds = await db.Database.SqlQuery<Guid>(
                        $"""
                        SELECT id AS "Value"
                        FROM notification_history
                        WHERE id = ANY({liveIds})
                          AND sent_at < {cutoff}
                        ORDER BY id
                        FOR UPDATE
                        """).ToListAsync(token);
                    return lockedIds.Count == 0
                        ? 0
                        : await db.NotificationHistory
                            .Where(h => lockedIds.Contains(h.Id) && h.SentAt < cutoff)
                            .ExecuteDeleteAsync(token);
                },
                ct)
            : ExecuteBulkDeleteAsync(
                db.NotificationHistory.Where(h => h.SentAt < cutoff),
                ct);

    public Task<int> DeleteProcessedReleaseEventsAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        ExecuteBulkDeleteAsync(
            db.ReleaseEvents.Where(e =>
                (e.Status == ReleaseEventStatus.Processed || e.Status == ReleaseEventStatus.Failed)
                && e.CreatedAt < cutoff),
            ct);

    private async Task<int> DeleteUserOwnedBatchesAsync(
        Func<Guid, int, CancellationToken, Task<List<UserOwnedCleanupRow>>> fetchBatchAsync,
        Func<Guid[], CancellationToken, Task<int>> deleteLockedBatchAsync,
        CancellationToken ct)
    {
        var totalDeleted = 0;
        var lastId = Guid.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await fetchBatchAsync(lastId, UserOwnedCleanupBatchSize, ct);
            if (batch.Count == 0)
            {
                break;
            }

            lastId = batch[^1].Id;
            var ownsTx = db.Database.CurrentTransaction is null;
            var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var userIds = batch.Select(x => x.UserId).Distinct().ToList();
                var liveUsers = await db.AcquireUserRowLocksAsync(userIds, exclusive: false, ct);
                var liveIds = batch
                    .Where(x => liveUsers.Contains(x.UserId))
                    .Select(x => x.Id)
                    .OrderBy(id => id)
                    .ToArray();
                if (liveIds.Length > 0)
                {
                    totalDeleted += await deleteLockedBatchAsync(liveIds, ct);
                }

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }
            }
            finally
            {
                if (tx is not null)
                {
                    await tx.DisposeAsync();
                }
            }
        }

        return totalDeleted;
    }

    private sealed record UserOwnedCleanupRow(Guid Id, Guid UserId);

    private async Task<int> ExecuteBulkDeleteAsync<TEntity>(IQueryable<TEntity> query, CancellationToken ct)
        where TEntity : class
    {
        if (db.Database.IsRelational())
        {
            return await query.ExecuteDeleteAsync(ct);
        }

        var rows = await query.ToListAsync(ct);
        if (rows.Count == 0)
        {
            return 0;
        }

        db.Set<TEntity>().RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return rows.Count;
    }
}
