using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace EpisodeAlert.Infrastructure.Notifications;

public sealed class WebPushOptions
{
    public const string Section = "WebPush";
    public string? PublicKey { get; set; }
    public string? PrivateKey { get; set; }
    public string Subject { get; set; } = "mailto:admin@episodealert.local";
    public int MaxConsecutiveTransientFailures { get; set; } = 10;
    public int PerDeviceTimeoutSeconds { get; set; } = 8;
    public int PerMessageBudgetSeconds { get; set; } = 15;
    public int MaxConcurrentDeviceDeliveries { get; set; } = 4;

    public int GetMaxConsecutiveTransientFailures() => Math.Clamp(MaxConsecutiveTransientFailures, 1, 100);
    public TimeSpan GetPerDeviceTimeout() => TimeSpan.FromSeconds(Math.Clamp(PerDeviceTimeoutSeconds, 1, 60));
    public TimeSpan GetPerMessageBudget() => TimeSpan.FromSeconds(Math.Clamp(PerMessageBudgetSeconds, 2, 180));
    public int GetMaxConcurrentDeviceDeliveries() => Math.Clamp(MaxConcurrentDeviceDeliveries, 1, 10);
}

/// <summary>
/// Claims pending outbox rows with PostgreSQL FOR UPDATE SKIP LOCKED and dead-letters lease-expired exhausted rows.
/// Implements segregated <see cref="IOutboxStore"/> (excludes <c>email</c>) and <see cref="IEmailOutboxStore"/> (<c>email</c> only).
/// </summary>
public sealed class OutboxStore(AppDbContext db, TimeProvider clock) : IOutboxStore, IEmailOutboxStore
{
    private const string LeaseExpiryError = "Exceeded maximum delivery attempts after worker lease expiry.";
    private const string ExpiredWhileUnavailableReason = "email_expired_while_unavailable";

    public bool ClaimsSetProcessingStatus => true;

    public async Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var nextAttempt = now.Add(lease);
        var maxRetries = NotificationOutboxMessage.MaxRetries;
        if (!db.Database.IsRelational())
        {
            var exhaustedRows = await db.NotificationOutbox
                .Where(o =>
                    o.Channel != NotificationChannel.Email &&
                    ((o.Status == OutboxStatus.Processing && o.RetryCount >= maxRetries) ||
                     (o.Status == OutboxStatus.Pending && o.RetryCount > maxRetries)) &&
                    o.NextAttemptAt <= now)
                .OrderBy(o => o.Id)
                .Take(batchSize)
                .ToListAsync(ct);
            if (exhaustedRows.Count > 0)
            {
                foreach (var exhausted in exhaustedRows)
                {
                    exhausted.Status = OutboxStatus.Failed;
                    exhausted.LastError = string.IsNullOrWhiteSpace(exhausted.LastError)
                        ? LeaseExpiryError
                        : exhausted.LastError;
                    exhausted.ProcessedAt = now;
                }

                var linkedSnById = await LoadLinkedScheduledNotificationsAsync(exhaustedRows, ct);
                foreach (var exhausted in exhaustedRows)
                {
                    if (exhausted.ScheduledNotificationId is { } snId &&
                        linkedSnById.TryGetValue(snId, out var sn) &&
                        sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
                    {
                        sn.MarkFailed("outbox_failed", exhausted.LastError, now);
                    }
                }

                await db.SaveChangesAsync(ct);
            }

            var rows = await db.NotificationOutbox
                .Where(o =>
                    o.Channel != NotificationChannel.Email &&
                    ((o.Status == OutboxStatus.Pending && o.RetryCount <= maxRetries) ||
                     (o.Status == OutboxStatus.Processing && o.RetryCount < maxRetries)) &&
                    o.NextAttemptAt <= now)
                .OrderBy(o => o.NextAttemptAt)
                .ThenBy(o => o.Id)
                .Take(batchSize)
                .ToListAsync(ct);
            foreach (var r in rows)
            {
                if (r.Status == OutboxStatus.Processing)
                {
                    r.RetryCount++;
                }
                r.Status = OutboxStatus.Processing;
                r.NextAttemptAt = nextAttempt;
            }
            if (rows.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }
            return rows.Select(r => r.Id).ToList();
        }

        // First dead-letter expired 'processing' rows (e.g., repeated worker OOM/SIGKILL crashes) whose retry budget is exhausted,
        // following Tier 1 (users FOR SHARE) -> Tier 3 (outbox + scheduled_notifications ORDER BY id FOR UPDATE).
        var deadLetterCandidates = await db.NotificationOutbox.AsNoTracking()
            .Where(o =>
                o.Channel != NotificationChannel.Email &&
                ((o.Status == OutboxStatus.Processing && o.RetryCount >= maxRetries) ||
                 (o.Status == OutboxStatus.Pending && o.RetryCount > maxRetries)) &&
                o.NextAttemptAt <= now)
            .OrderBy(o => o.Id)
            .Take(batchSize)
            .Select(o => new { o.Id, o.UserId, o.ScheduledNotificationId })
            .ToListAsync(ct);

        if (deadLetterCandidates.Count > 0)
        {
            var ownsTx = db.Database.CurrentTransaction is null;
            var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var candidateUserIds = deadLetterCandidates.Select(c => c.UserId).Distinct().ToList();
                var liveUsers = await db.AcquireUserRowLocksAsync(candidateUserIds, exclusive: false, ct);
                var liveCandidates = deadLetterCandidates.Where(c => liveUsers.Contains(c.UserId)).ToList();
                if (liveCandidates.Count > 0)
                {
                    var liveIds = liveCandidates.Select(c => c.Id).OrderBy(id => id).ToArray();
                    FormattableString deadLetterSql = $"""
                        UPDATE notification_outbox
                        SET status = 'failed',
                            last_error = COALESCE(NULLIF(last_error, ''), {LeaseExpiryError}),
                            processed_at = {now}
                        WHERE id IN (
                            SELECT id FROM notification_outbox
                            WHERE id = ANY({liveIds})
                              AND channel <> 'email'
                              AND (
                                  (status = 'processing' AND retry_count >= {maxRetries})
                                  OR (status = 'pending' AND retry_count > {maxRetries})
                              )
                              AND next_attempt_at <= {now}
                            ORDER BY id
                            FOR UPDATE SKIP LOCKED
                        )
                        RETURNING id AS "Value"
                        """;
                    var deadLetteredOutboxIds = (await db.Database.SqlQuery<Guid>(deadLetterSql).ToListAsync(ct)).ToHashSet();
                    if (deadLetteredOutboxIds.Count > 0)
                    {
                        var linkedSnIds = liveCandidates
                            .Where(c => deadLetteredOutboxIds.Contains(c.Id) && c.ScheduledNotificationId.HasValue)
                            .Select(c => c.ScheduledNotificationId!.Value)
                            .Distinct()
                            .OrderBy(id => id)
                            .ToArray();
                        if (linkedSnIds.Length > 0)
                        {
                            var lockedSnIds = await db.LockScheduledNotificationIdsByIdsAsync(linkedSnIds, ct);
                            if (lockedSnIds is { Count: > 0 })
                            {
                                await db.ScheduledNotifications
                                    .Where(s => lockedSnIds.Contains(s.Id) &&
                                                (s.Status == ScheduledNotificationStatus.Pending ||
                                                 s.Status == ScheduledNotificationStatus.Enqueued))
                                    .ExecuteUpdateAsync(
                                        s => s
                                            .SetProperty(x => x.Status, ScheduledNotificationStatus.Failed)
                                            .SetProperty(x => x.CancelReason, "outbox_failed")
                                            .SetProperty(x => x.LastError, x => x.LastError ?? LeaseExpiryError)
                                            .SetProperty(x => x.ProcessedAt, now)
                                            .SetProperty(x => x.UpdatedAt, now),
                                        ct);
                            }
                        }
                    }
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

        FormattableString sql = $"""
            UPDATE notification_outbox
            SET status = 'processing',
                retry_count = CASE WHEN status = 'processing' THEN retry_count + 1 ELSE retry_count END,
                next_attempt_at = {nextAttempt}
            WHERE id IN (
                SELECT id FROM notification_outbox
                WHERE channel <> 'email'
                  AND (
                    (status = 'pending' AND retry_count <= {maxRetries})
                    OR (status = 'processing' AND retry_count < {maxRetries})
                  )
                  AND next_attempt_at <= {now}
                ORDER BY next_attempt_at, id
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """;
        return await db.Database.SqlQuery<Guid>(sql).ToListAsync(ct);
    }

    private async Task<Dictionary<Guid, ScheduledNotification>> LoadLinkedScheduledNotificationsAsync(
        IReadOnlyList<NotificationOutboxMessage> outboxRows,
        CancellationToken ct)
    {
        var snIds = outboxRows
            .Where(o => o.ScheduledNotificationId.HasValue)
            .Select(o => o.ScheduledNotificationId!.Value)
            .Distinct()
            .ToList();
        return snIds.Count == 0
            ? []
            : await db.ScheduledNotifications
                .Where(s => snIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
    }

    public async Task ReleaseClaimsAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow();
        var orderedIds = ids.Distinct().OrderBy(id => id).ToArray();
        if (!db.Database.IsRelational())
        {
            var idSet = orderedIds.ToHashSet();
            var rows = await db.NotificationOutbox
                .Where(o => idSet.Contains(o.Id)
                            && o.Status == OutboxStatus.Processing
                            && o.NextAttemptAt > now
                            && o.NextAttemptAt <= maxExpectedLeaseExpiry)
                .ToListAsync(ct);
            if (rows.Count == 0)
            {
                return;
            }
            foreach (var r in rows)
            {
                r.Status = OutboxStatus.Pending;
                r.NextAttemptAt = now;
            }
            await db.SaveChangesAsync(ct);
            return;
        }

        FormattableString releaseSql = $"""
            UPDATE notification_outbox
            SET status = 'pending',
                next_attempt_at = {now}
            WHERE id IN (
                SELECT id FROM notification_outbox
                WHERE id = ANY({orderedIds})
                  AND status = 'processing'
                  AND next_attempt_at > {now}
                  AND next_attempt_at <= {maxExpectedLeaseExpiry}
                ORDER BY id
                FOR UPDATE SKIP LOCKED
            )
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(releaseSql, ct);
    }

    public async Task<bool> HasDueEmailOutboxAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var maxRetries = NotificationOutboxMessage.MaxRetries;
        return await db.NotificationOutbox.AsNoTracking()
            .AnyAsync(o =>
                o.Channel == NotificationChannel.Email &&
                ((o.Status == OutboxStatus.Pending && o.RetryCount <= maxRetries) ||
                 (o.Status == OutboxStatus.Processing && o.RetryCount < maxRetries)) &&
                o.NextAttemptAt <= now,
                ct);
    }

    public async Task<IReadOnlyList<ClaimedEmailOutboxItem>> ClaimEmailBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var nextAttempt = now.Add(lease);
        var maxRetries = NotificationOutboxMessage.MaxRetries;

        await DeadLetterExhaustedEmailRowsAsync(batchSize, now, ct);

        if (!db.Database.IsRelational())
        {
            var rows = await db.NotificationOutbox
                .Where(o =>
                    o.Channel == NotificationChannel.Email &&
                    ((o.Status == OutboxStatus.Pending && o.RetryCount <= maxRetries) ||
                     (o.Status == OutboxStatus.Processing && o.RetryCount < maxRetries)) &&
                    o.NextAttemptAt <= now)
                .OrderBy(o => o.NextAttemptAt)
                .ThenBy(o => o.Id)
                .Take(batchSize)
                .ToListAsync(ct);

            var claimed = new List<ClaimedEmailOutboxItem>(rows.Count);
            foreach (var r in rows)
            {
                if (r.Status == OutboxStatus.Processing)
                {
                    r.RetryCount++;
                }

                r.Status = OutboxStatus.Processing;
                r.NextAttemptAt = nextAttempt;
                claimed.Add(new ClaimedEmailOutboxItem(
                    r.Id,
                    r.UserId,
                    r.ScheduledNotificationId,
                    r.EpisodeReleaseId,
                    r.ShowId,
                    r.NotificationType,
                    r.Channel,
                    r.Payload,
                    r.IdempotencyKey,
                    r.RetryCount,
                    r.NextAttemptAt,
                    r.CreatedAt,
                    r.LastError));
            }

            if (rows.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }

            return claimed;
        }

        // Valid PostgreSQL 17 CTE pattern: SELECT ... FOR UPDATE OF o SKIP LOCKED inside candidate CTE,
        // joined to UPDATE ... FROM candidates ... RETURNING full 13-column ClaimedEmailOutboxItem projection.
        const string sql = """
            WITH candidates AS (
                SELECT o.id
                FROM notification_outbox o
                WHERE o.channel = 'email'
                  AND (
                      (o.status = 'pending' AND o.retry_count <= @maxRetries)
                      OR (o.status = 'processing' AND o.retry_count < @maxRetries)
                  )
                  AND o.next_attempt_at <= @now
                ORDER BY o.next_attempt_at, o.id
                LIMIT @batchSize
                FOR UPDATE OF o SKIP LOCKED
            )
            UPDATE notification_outbox o
            SET status = 'processing',
                retry_count = CASE WHEN o.status = 'processing' THEN o.retry_count + 1 ELSE o.retry_count END,
                next_attempt_at = @nextAttempt
            FROM candidates c
            WHERE o.id = c.id
            RETURNING
                o.id,
                o.user_id,
                o.scheduled_notification_id,
                o.episode_release_id,
                o.show_id,
                o.notification_type,
                o.channel,
                o.payload,
                o.idempotency_key,
                o.retry_count,
                o.next_attempt_at,
                o.created_at,
                o.last_error;
            """;

        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != System.Data.ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(ct);
        }

        var results = new List<ClaimedEmailOutboxItem>();
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.Add(new NpgsqlParameter("maxRetries", maxRetries));
            cmd.Parameters.Add(new NpgsqlParameter("now", now.ToUniversalTime()));
            cmd.Parameters.Add(new NpgsqlParameter("batchSize", batchSize));
            cmd.Parameters.Add(new NpgsqlParameter("nextAttempt", nextAttempt.ToUniversalTime()));

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                results.Add(new ClaimedEmailOutboxItem(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    ParseEnum<NotificationType>(reader.GetString(5)),
                    ParseEnum<NotificationChannel>(reader.GetString(6)),
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetInt32(9),
                    reader.GetFieldValue<DateTimeOffset>(10).ToUniversalTime(),
                    reader.GetFieldValue<DateTimeOffset>(11).ToUniversalTime(),
                    reader.IsDBNull(12) ? null : reader.GetString(12)));
            }
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }

        return results.OrderBy(x => x.NextAttemptAt).ThenBy(x => x.Id).ToList();
    }

    internal async Task<int> DeadLetterExhaustedEmailRowsAsync(int batchSize, DateTimeOffset now, CancellationToken ct)
    {
        var maxRetries = NotificationOutboxMessage.MaxRetries;
        if (!db.Database.IsRelational())
        {
            var exhaustedRows = await db.NotificationOutbox
                .Where(o =>
                    o.Channel == NotificationChannel.Email &&
                    ((o.Status == OutboxStatus.Processing && o.RetryCount >= maxRetries) ||
                     (o.Status == OutboxStatus.Pending && o.RetryCount > maxRetries)) &&
                    o.NextAttemptAt <= now)
                .OrderBy(o => o.Id)
                .Take(batchSize)
                .ToListAsync(ct);
            if (exhaustedRows.Count == 0)
            {
                return 0;
            }

            var convergences = new Dictionary<Guid, TerminalHistoryConvergenceResult>(exhaustedRows.Count);
            foreach (var exhausted in exhaustedRows)
            {
                var safeErr = string.IsNullOrWhiteSpace(exhausted.LastError) ? LeaseExpiryError : exhausted.LastError;
                convergences[exhausted.Id] = await EmailTerminalConvergence.EnsureTerminalHistoryAsync(
                    db, exhausted, DeliveryStatus.Failed, safeErr, now, ct);
            }

            var linkedSnById = await LoadLinkedScheduledNotificationsAsync(exhaustedRows, ct);
            foreach (var exhausted in exhaustedRows)
            {
                ScheduledNotification? sn = exhausted.ScheduledNotificationId is { } snId && linkedSnById.TryGetValue(snId, out var loaded)
                    ? loaded
                    : null;
                EmailTerminalConvergence.ApplyConvergedState(exhausted, sn, convergences[exhausted.Id], now);
            }

            await db.SaveChangesAsync(ct);
            return exhaustedRows.Count;
        }

        var candidates = await db.NotificationOutbox.AsNoTracking()
            .Where(o =>
                o.Channel == NotificationChannel.Email &&
                ((o.Status == OutboxStatus.Processing && o.RetryCount >= maxRetries) ||
                 (o.Status == OutboxStatus.Pending && o.RetryCount > maxRetries)) &&
                o.NextAttemptAt <= now)
            .OrderBy(o => o.Id)
            .Take(batchSize)
            .Select(o => new { o.Id, o.UserId })
            .ToListAsync(ct);
        if (candidates.Count == 0)
        {
            return 0;
        }

        var ownsTx = db.Database.CurrentTransaction is null;
        var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            // Tier 1: users FOR SHARE (ascending order).
            var userIds = candidates.Select(c => c.UserId).Distinct().ToList();
            var liveUsers = await db.AcquireUserRowLocksAsync(userIds, exclusive: false, ct);
            var liveIds = candidates
                .Where(c => liveUsers.Contains(c.UserId))
                .Select(c => c.Id)
                .OrderBy(id => id)
                .ToArray();
            if (liveIds.Length == 0)
            {
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }

                return 0;
            }

            // Tier 3a: lock notification_outbox rows first WITHOUT modifying them yet.
            FormattableString lockSql = $"""
                SELECT id AS "Value"
                FROM notification_outbox
                WHERE id = ANY({liveIds})
                  AND channel = 'email'
                  AND (
                      (status = 'processing' AND retry_count >= {maxRetries})
                      OR (status = 'pending' AND retry_count > {maxRetries})
                  )
                  AND next_attempt_at <= {now}
                ORDER BY id
                FOR UPDATE SKIP LOCKED
                """;
            var lockedIds = await db.Database.SqlQuery<Guid>(lockSql).ToListAsync(ct);
            if (lockedIds.Count == 0)
            {
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }

                return 0;
            }

            // Keep all tracked outbox & scheduled_notifications Unchanged until every Tier 3b savepoint completes!
            var lockedRows = await db.NotificationOutbox
                .Where(o => lockedIds.Contains(o.Id))
                .OrderBy(o => o.Id)
                .ToListAsync(ct);

            // Tier 3b: converge terminal history rows one by one via savepoints.
            var convergences = new Dictionary<Guid, TerminalHistoryConvergenceResult>(lockedRows.Count);
            foreach (var row in lockedRows)
            {
                var safeErr = string.IsNullOrWhiteSpace(row.LastError) ? LeaseExpiryError : row.LastError;
                convergences[row.Id] = await EmailTerminalConvergence.EnsureTerminalHistoryAsync(
                    db, row, DeliveryStatus.Failed, safeErr, now, ct);
            }

            // Tier 3d: lock all linked scheduled notifications in ascending id order.
            var linkedSnIds = lockedRows
                .Where(o => o.ScheduledNotificationId.HasValue)
                .Select(o => o.ScheduledNotificationId!.Value)
                .Distinct()
                .OrderBy(id => id)
                .ToArray();
            Dictionary<Guid, ScheduledNotification> linkedSnById = [];
            if (linkedSnIds.Length > 0)
            {
                var lockedSnIds = await db.LockScheduledNotificationIdsByIdsAsync(linkedSnIds, ct);
                if (lockedSnIds is { Count: > 0 })
                {
                    linkedSnById = await db.ScheduledNotifications
                        .Where(s => lockedSnIds.Contains(s.Id))
                        .ToDictionaryAsync(s => s.Id, ct);
                }
            }

            // Apply converged state to all outbox & linked scheduled_notification rows and save once.
            foreach (var row in lockedRows)
            {
                ScheduledNotification? sn = row.ScheduledNotificationId is { } snId && linkedSnById.TryGetValue(snId, out var loaded)
                    ? loaded
                    : null;
                EmailTerminalConvergence.ApplyConvergedState(row, sn, convergences[row.Id], now);
            }

            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }

            return lockedRows.Count;
        }
        catch
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            db.ClearChangeTracker();
            throw;
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    public async Task DeferClaimedEmailAsync(
        Guid id,
        DateTimeOffset expectedLeaseExpiry,
        DateTimeOffset nextAttemptAt,
        string reason,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var safeReason = NotificationOutboxMessage.SafeTruncate(
            string.IsNullOrWhiteSpace(reason) ? "smtp_deferred" : reason,
            2000);
        if (!db.Database.IsRelational())
        {
            var row = await db.NotificationOutbox.FirstOrDefaultAsync(o =>
                o.Id == id &&
                o.Channel == NotificationChannel.Email &&
                o.Status == OutboxStatus.Processing &&
                o.NextAttemptAt <= expectedLeaseExpiry, ct);
            if (row is null)
            {
                return;
            }

            row.Status = OutboxStatus.Pending;
            row.NextAttemptAt = nextAttemptAt > now ? nextAttemptAt : now;
            row.LastError = safeReason;
            await db.SaveChangesAsync(ct);
            return;
        }

        var targetTime = (nextAttemptAt > now ? nextAttemptAt : now).ToUniversalTime();
        FormattableString sql = $"""
            UPDATE notification_outbox
            SET status = 'pending',
                next_attempt_at = {targetTime},
                last_error = {safeReason}
            WHERE id = {id}
              AND channel = 'email'
              AND status = 'processing'
              AND next_attempt_at <= {expectedLeaseExpiry.ToUniversalTime()}
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(sql, ct);
    }

    public async Task ReleaseClaimedEmailAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow();
        var orderedIds = ids.Distinct().OrderBy(id => id).ToArray();
        if (!db.Database.IsRelational())
        {
            var idSet = orderedIds.ToHashSet();
            var rows = await db.NotificationOutbox
                .Where(o => idSet.Contains(o.Id)
                            && o.Channel == NotificationChannel.Email
                            && o.Status == OutboxStatus.Processing
                            && o.NextAttemptAt > now
                            && o.NextAttemptAt <= maxExpectedLeaseExpiry)
                .ToListAsync(ct);
            if (rows.Count == 0)
            {
                return;
            }

            foreach (var r in rows)
            {
                r.Status = OutboxStatus.Pending;
                r.NextAttemptAt = now;
            }

            await db.SaveChangesAsync(ct);
            return;
        }

        FormattableString sql = $"""
            UPDATE notification_outbox
            SET status = 'pending',
                next_attempt_at = {now.ToUniversalTime()}
            WHERE id IN (
                SELECT id FROM notification_outbox
                WHERE id = ANY({orderedIds})
                  AND channel = 'email'
                  AND status = 'processing'
                  AND next_attempt_at > {now.ToUniversalTime()}
                  AND next_attempt_at <= {maxExpectedLeaseExpiry.ToUniversalTime()}
                ORDER BY id
                FOR UPDATE SKIP LOCKED
            )
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(sql, ct);
    }

    public async Task<int> ExpireStalePendingEmailOutboxAsync(TimeSpan maxUnavailableDeferralWindow, int batchSize, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now.Subtract(maxUnavailableDeferralWindow);

        var candidateIds = await db.NotificationOutbox.AsNoTracking()
            .Where(o =>
                o.Channel == NotificationChannel.Email &&
                o.Status == OutboxStatus.Pending &&
                (
                    ((o.NotificationType == NotificationType.Aired || o.NotificationType == NotificationType.ReleaseChanged) &&
                     o.CreatedAt <= cutoff) ||
                    (o.NotificationType == NotificationType.UpcomingReminder &&
                     o.EpisodeReleaseId.HasValue &&
                     db.EpisodeReleases.Any(r => r.Id == o.EpisodeReleaseId.Value && r.ScheduledAtUtc <= now))
                ))
            .OrderBy(o => o.Id)
            .Take(batchSize)
            .Select(o => new { o.Id, o.UserId })
            .ToListAsync(ct);
        if (candidateIds.Count == 0)
        {
            return 0;
        }

        var isRelational = db.Database.IsRelational();
        var ownsTx = isRelational && db.Database.CurrentTransaction is null;
        var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            List<Guid> targetOutboxIds;
            if (isRelational)
            {
                var userIds = candidateIds.Select(c => c.UserId).Distinct().ToList();
                var liveUsers = await db.AcquireUserRowLocksAsync(userIds, exclusive: false, ct);
                var liveIds = candidateIds
                    .Where(c => liveUsers.Contains(c.UserId))
                    .Select(c => c.Id)
                    .OrderBy(id => id)
                    .ToArray();
                if (liveIds.Length == 0)
                {
                    if (tx is not null)
                    {
                        await tx.CommitAsync(ct);
                    }

                    return 0;
                }

                // Tier 3a: lock pending email outbox rows.
                FormattableString lockSql = $"""
                    SELECT id AS "Value"
                    FROM notification_outbox
                    WHERE id = ANY({liveIds})
                      AND channel = 'email'
                      AND status = 'pending'
                    ORDER BY id
                    FOR UPDATE SKIP LOCKED
                    """;
                targetOutboxIds = await db.Database.SqlQuery<Guid>(lockSql).ToListAsync(ct);
            }
            else
            {
                targetOutboxIds = candidateIds.Select(c => c.Id).ToList();
            }

            if (targetOutboxIds.Count == 0)
            {
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }

                return 0;
            }

            var rows = await db.NotificationOutbox
                .Where(o => targetOutboxIds.Contains(o.Id) && o.Status == OutboxStatus.Pending)
                .OrderBy(o => o.Id)
                .ToListAsync(ct);
            if (rows.Count == 0)
            {
                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                }

                return 0;
            }

            var rowIds = rows.Select(r => r.Id).ToList();
            var deliveredOutboxIds = (await db.NotificationHistory.AsNoTracking()
                    .Where(h => rowIds.Contains(h.OutboxId) && h.Channel == NotificationChannel.Email && h.DeviceId == null && h.DeliveryStatus == DeliveryStatus.Delivered)
                    .Select(h => h.OutboxId)
                    .Distinct()
                    .ToListAsync(ct))
                .ToHashSet();

            // Tier 3d: lock linked scheduled notifications in ascending id order.
            var snIds = rows
                .Where(o => o.ScheduledNotificationId.HasValue)
                .Select(o => o.ScheduledNotificationId!.Value)
                .Distinct()
                .OrderBy(id => id)
                .ToList();
            if (isRelational && snIds.Count > 0)
            {
                await db.LockScheduledNotificationIdsByIdsAsync(snIds, ct);
            }

            var snById = snIds.Count == 0
                ? []
                : await db.ScheduledNotifications
                    .Where(s => snIds.Contains(s.Id))
                    .ToDictionaryAsync(s => s.Id, ct);

            foreach (var row in rows)
            {
                row.Status = OutboxStatus.Processed;
                row.ProcessedAt = now;
                row.LastError = deliveredOutboxIds.Contains(row.Id) ? null : $"Suppressed ({ExpiredWhileUnavailableReason})";

                if (row.ScheduledNotificationId is { } snId &&
                    snById.TryGetValue(snId, out var sn) &&
                    sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
                {
                    if (deliveredOutboxIds.Contains(row.Id))
                    {
                        sn.Status = ScheduledNotificationStatus.Sent;
                        sn.ProcessedAt = now;
                        sn.UpdatedAt = now;
                    }
                    else
                    {
                        sn.Skip(ExpiredWhileUnavailableReason, now);
                    }
                }
            }

            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }

            return rows.Count;
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    private static TEnum ParseEnum<TEnum>(string snakeValue) where TEnum : struct, Enum =>
        Enum.Parse<TEnum>(snakeValue.Replace("_", string.Empty), ignoreCase: true);
}

/// <summary>
/// Claims pending scheduled notifications (or stale orphaned 'enqueued' rows whose lease expired before outbox persistence)
/// with PostgreSQL FOR UPDATE SKIP LOCKED so concurrent runners never collide and crashed claims recover automatically.
/// </summary>
public sealed class ScheduledNotificationStore(AppDbContext db, TimeProvider clock) : IScheduledNotificationStore
{
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<Guid>> ClaimDueBatchAsync(int batchSize, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var staleCutoff = now.Subtract(ClaimLease);
        var maxAttempts = ScheduledNotification.MaxProcessingAttempts;
        if (!db.Database.IsRelational())
        {
            // Transition stale orphaned rows that exhausted their attempt budget so they never loop forever.
            var exhaustedRows = await db.ScheduledNotifications
                .Where(s => s.Status == ScheduledNotificationStatus.Enqueued &&
                            s.UpdatedAt <= staleCutoff &&
                            s.AttemptCount >= maxAttempts &&
                            !db.NotificationOutbox.Any(o => o.ScheduledNotificationId == s.Id || o.IdempotencyKey == s.IdempotencyKey))
                .Take(batchSize)
                .ToListAsync(ct);
            foreach (var r in exhaustedRows)
            {
                r.MarkFailed("max_attempts_exceeded", r.LastError ?? "Exceeded maximum processing attempts after worker lease expiry.", now);
            }
            if (exhaustedRows.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }

            var rows = await db.ScheduledNotifications
                .Where(s =>
                    (s.Status == ScheduledNotificationStatus.Pending ||
                     (s.Status == ScheduledNotificationStatus.Enqueued &&
                      s.UpdatedAt <= staleCutoff &&
                      s.AttemptCount < maxAttempts &&
                      !db.NotificationOutbox.Any(o => o.ScheduledNotificationId == s.Id || o.IdempotencyKey == s.IdempotencyKey))) &&
                    s.DueAtUtc <= now)
                .OrderBy(s => s.DueAtUtc)
                .Take(batchSize)
                .ToListAsync(ct);
            foreach (var r in rows)
            {
                r.MarkClaimed(now);
            }
            await db.SaveChangesAsync(ct);
            return rows.Select(r => r.Id).ToList();
        }

        // First dead-letter stale orphaned 'enqueued' rows that already exhausted attempt budget,
        // following Tier 1 (users FOR SHARE) -> Tier 3 (scheduled_notifications ORDER BY id FOR UPDATE).
        var exhaustedCandidates = await db.ScheduledNotifications.AsNoTracking()
            .Where(s => s.Status == ScheduledNotificationStatus.Enqueued &&
                        s.UpdatedAt <= staleCutoff &&
                        s.AttemptCount >= maxAttempts &&
                        !db.NotificationOutbox.Any(o => o.ScheduledNotificationId == s.Id || o.IdempotencyKey == s.IdempotencyKey))
            .OrderBy(s => s.Id)
            .Take(batchSize)
            .Select(s => new { s.Id, s.UserId })
            .ToListAsync(ct);

        if (exhaustedCandidates.Count > 0)
        {
            var ownsTx = db.Database.CurrentTransaction is null;
            var tx = ownsTx ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                var candidateUserIds = exhaustedCandidates.Select(c => c.UserId).Distinct().ToList();
                var liveUsers = await db.AcquireUserRowLocksAsync(candidateUserIds, exclusive: false, ct);
                var liveIds = exhaustedCandidates
                    .Where(c => liveUsers.Contains(c.UserId))
                    .Select(c => c.Id)
                    .ToList();
                if (liveIds.Count > 0)
                {
                    var lockedIds = await db.LockScheduledNotificationIdsByIdsAsync(liveIds, ct);
                    if (lockedIds is { Count: > 0 })
                    {
                        await db.ScheduledNotifications
                            .Where(s => lockedIds.Contains(s.Id) &&
                                        s.Status == ScheduledNotificationStatus.Enqueued &&
                                        s.UpdatedAt <= staleCutoff &&
                                        s.AttemptCount >= maxAttempts &&
                                        !db.NotificationOutbox.Any(o => o.ScheduledNotificationId == s.Id || o.IdempotencyKey == s.IdempotencyKey))
                            .ExecuteUpdateAsync(
                                s => s
                                    .SetProperty(x => x.Status, ScheduledNotificationStatus.Failed)
                                    .SetProperty(x => x.CancelReason, "max_attempts_exceeded")
                                    .SetProperty(x => x.LastError, x => x.LastError ?? "Exceeded maximum processing attempts after worker lease expiry.")
                                    .SetProperty(x => x.ProcessedAt, now)
                                    .SetProperty(x => x.UpdatedAt, now),
                                ct);
                    }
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

        FormattableString sql = $"""
            UPDATE scheduled_notifications
            SET status = 'enqueued',
                attempt_count = attempt_count + 1,
                updated_at = {now}
            WHERE id IN (
                SELECT s.id FROM scheduled_notifications s
                WHERE (
                    s.status = 'pending'
                    OR (
                        s.status = 'enqueued'
                        AND s.updated_at <= {staleCutoff}
                        AND s.attempt_count < {maxAttempts}
                        AND NOT EXISTS (
                            SELECT 1 FROM notification_outbox o
                            WHERE o.scheduled_notification_id = s.id
                               OR o.idempotency_key = s.idempotency_key
                        )
                    )
                )
                AND s.due_at_utc <= {now}
                ORDER BY s.due_at_utc, s.id
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """;
        return await db.Database.SqlQuery<Guid>(sql).ToListAsync(ct);
    }

    public async Task<int> InsertIgnoreConflictsAsync(IReadOnlyList<ScheduledNotification> notifications, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (notifications.Count == 0)
        {
            return 0;
        }

        // Enforce deterministic global lock acquisition order across concurrent workers to prevent PostgreSQL 40P01 deadlocks
        // on ix_scheduled_notifications_idempotency_key when multi-row inserts overlap.
        var ordered = notifications
            .OrderBy(n => n.IdempotencyKey, StringComparer.Ordinal)
            .DistinctBy(n => n.IdempotencyKey, StringComparer.Ordinal)
            .ToList();

        if (!db.Database.IsRelational())
        {
            var candidateKeys = ordered.Select(n => n.IdempotencyKey).ToList();
            var existingKeys = (await db.ScheduledNotifications.AsNoTracking()
                    .Where(s => candidateKeys.Contains(s.IdempotencyKey))
                    .Select(s => s.IdempotencyKey)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var toInsert = ordered.Where(n => !existingKeys.Contains(n.IdempotencyKey)).ToList();
            if (toInsert.Count == 0)
            {
                return 0;
            }

            db.ScheduledNotifications.AddRange(toInsert);
            await db.SaveChangesAsync(ct);
            return toInsert.Count;
        }

        var count = ordered.Count;
        var ids = new Guid[count];
        var userIds = new Guid[count];
        var episodeReleaseIds = new Guid[count];
        var reminderRuleIds = new Guid?[count];
        var notificationTypes = new string[count];
        var channels = new string[count];
        var dueAtUtcs = new DateTimeOffset[count];
        var releaseScheduledAtUtcs = new DateTimeOffset[count];
        var offsetMinutes = new int?[count];
        var statuses = new string[count];
        var idempotencyKeys = new string[count];
        var cancelReasons = new string?[count];
        var createdAts = new DateTimeOffset[count];
        var updatedAts = new DateTimeOffset[count];
        var processedAts = new DateTimeOffset?[count];

        for (var i = 0; i < count; i++)
        {
            var n = ordered[i];
            ids[i] = n.Id;
            userIds[i] = n.UserId;
            episodeReleaseIds[i] = n.EpisodeReleaseId;
            reminderRuleIds[i] = n.ReminderRuleId;
            notificationTypes[i] = SnakeCaseEnumConverter<NotificationType>.ToSnake(n.NotificationType.ToString());
            channels[i] = SnakeCaseEnumConverter<NotificationChannel>.ToSnake(n.Channel.ToString());
            dueAtUtcs[i] = n.DueAtUtc.ToUniversalTime();
            releaseScheduledAtUtcs[i] = n.ReleaseScheduledAtUtc.ToUniversalTime();
            offsetMinutes[i] = n.OffsetMinutes;
            statuses[i] = SnakeCaseEnumConverter<ScheduledNotificationStatus>.ToSnake(n.Status.ToString());
            idempotencyKeys[i] = n.IdempotencyKey;
            cancelReasons[i] = n.CancelReason;
            createdAts[i] = n.CreatedAt.ToUniversalTime();
            updatedAts[i] = n.UpdatedAt.ToUniversalTime();
            processedAts[i] = n.ProcessedAt?.ToUniversalTime();
        }

        const string sql = """
            INSERT INTO scheduled_notifications (
                id, user_id, episode_release_id, reminder_rule_id,
                notification_type, channel, due_at_utc, release_scheduled_at_utc,
                offset_minutes, status, idempotency_key, cancel_reason,
                created_at, updated_at, processed_at
            )
            SELECT
                v.id, v.user_id, v.episode_release_id, v.reminder_rule_id,
                v.notification_type, v.channel, v.due_at_utc, v.release_scheduled_at_utc,
                v.offset_minutes, v.status, v.idempotency_key, v.cancel_reason,
                v.created_at, v.updated_at, v.processed_at
            FROM unnest(
                @ids, @user_ids, @episode_release_ids, @reminder_rule_ids,
                @notification_types, @channels, @due_at_utcs, @release_scheduled_at_utcs,
                @offset_minutes, @statuses, @idempotency_keys, @cancel_reasons,
                @created_ats, @updated_ats, @processed_ats
            ) AS v(
                id, user_id, episode_release_id, reminder_rule_id,
                notification_type, channel, due_at_utc, release_scheduled_at_utc,
                offset_minutes, status, idempotency_key, cancel_reason,
                created_at, updated_at, processed_at
            )
            ORDER BY v.idempotency_key COLLATE "C"
            ON CONFLICT (idempotency_key) DO NOTHING
            """;

        object[] parameters =
        [
            new NpgsqlParameter<Guid[]>("ids", ids) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<Guid[]>("user_ids", userIds) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<Guid[]>("episode_release_ids", episodeReleaseIds) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<Guid?[]>("reminder_rule_ids", reminderRuleIds) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<string[]>("notification_types", notificationTypes) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<string[]>("channels", channels) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<DateTimeOffset[]>("due_at_utcs", dueAtUtcs) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<DateTimeOffset[]>("release_scheduled_at_utcs", releaseScheduledAtUtcs) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<int?[]>("offset_minutes", offsetMinutes) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer },
            new NpgsqlParameter<string[]>("statuses", statuses) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<string[]>("idempotency_keys", idempotencyKeys) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<string?[]>("cancel_reasons", cancelReasons) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<DateTimeOffset[]>("created_ats", createdAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<DateTimeOffset[]>("updated_ats", updatedAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<DateTimeOffset?[]>("processed_ats", processedAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
        ];

        return await db.Database.ExecuteSqlRawAsync(sql, parameters, ct);
    }
}

/// <summary>Concurrency-safe PostgreSQL store for durable release fan-out events.</summary>
public sealed class ReleaseEventStore(AppDbContext db, TimeProvider clock) : IReleaseEventStore
{
    public async Task<IReadOnlyList<Guid>> InsertIgnoreConflictsAsync(IReadOnlyList<ReleaseEvent> events, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (events.Count == 0)
        {
            return [];
        }

        var ordered = events
            .OrderBy(e => e.IdempotencyKey, StringComparer.Ordinal)
            .DistinctBy(e => e.IdempotencyKey, StringComparer.Ordinal)
            .ToList();

        if (!db.Database.IsRelational())
        {
            var candidateKeys = ordered.Select(e => e.IdempotencyKey).ToList();
            var existingKeys = (await db.ReleaseEvents.AsNoTracking()
                    .Where(e => candidateKeys.Contains(e.IdempotencyKey))
                    .Select(e => e.IdempotencyKey)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var toInsert = ordered.Where(e => !existingKeys.Contains(e.IdempotencyKey)).ToList();
            if (toInsert.Count == 0)
            {
                return [];
            }

            db.ReleaseEvents.AddRange(toInsert);
            await db.SaveChangesAsync(ct);
            return toInsert.Select(e => e.Id).ToList();
        }

        var count = ordered.Count;
        var ids = new Guid[count];
        var episodeReleaseIds = new Guid[count];
        var eventTypes = new string[count];
        var releaseScheduledAtUtcs = new DateTimeOffset[count];
        var idempotencyKeys = new string[count];
        var statuses = new string[count];
        var attemptCounts = new int[count];
        var nextAttemptAts = new DateTimeOffset[count];
        var lastErrors = new string?[count];
        var createdAts = new DateTimeOffset[count];
        var updatedAts = new DateTimeOffset[count];
        var processedAts = new DateTimeOffset?[count];

        for (var i = 0; i < count; i++)
        {
            var e = ordered[i];
            ids[i] = e.Id;
            episodeReleaseIds[i] = e.EpisodeReleaseId;
            eventTypes[i] = SnakeCaseEnumConverter<NotificationType>.ToSnake(e.EventType.ToString());
            releaseScheduledAtUtcs[i] = e.ReleaseScheduledAtUtc.ToUniversalTime();
            idempotencyKeys[i] = e.IdempotencyKey;
            statuses[i] = SnakeCaseEnumConverter<ReleaseEventStatus>.ToSnake(e.Status.ToString());
            attemptCounts[i] = e.AttemptCount;
            nextAttemptAts[i] = e.NextAttemptAt.ToUniversalTime();
            lastErrors[i] = e.LastError;
            createdAts[i] = e.CreatedAt.ToUniversalTime();
            updatedAts[i] = e.UpdatedAt.ToUniversalTime();
            processedAts[i] = e.ProcessedAt?.ToUniversalTime();
        }

        const string sql = """
            INSERT INTO release_events (
                id, episode_release_id, event_type, release_scheduled_at_utc,
                idempotency_key, status, attempt_count, next_attempt_at,
                last_error, created_at, updated_at, processed_at
            )
            SELECT
                v.id, v.episode_release_id, v.event_type, v.release_scheduled_at_utc,
                v.idempotency_key, v.status, v.attempt_count, v.next_attempt_at,
                v.last_error, v.created_at, v.updated_at, v.processed_at
            FROM unnest(
                @ids, @episode_release_ids, @event_types, @release_scheduled_at_utcs,
                @idempotency_keys, @statuses, @attempt_counts, @next_attempt_ats,
                @last_errors, @created_ats, @updated_ats, @processed_ats
            ) AS v(
                id, episode_release_id, event_type, release_scheduled_at_utc,
                idempotency_key, status, attempt_count, next_attempt_at,
                last_error, created_at, updated_at, processed_at
            )
            ORDER BY v.idempotency_key COLLATE "C"
            ON CONFLICT (idempotency_key) DO NOTHING
            RETURNING id
            """;

        object[] parameters =
        [
            new NpgsqlParameter<Guid[]>("ids", ids) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<Guid[]>("episode_release_ids", episodeReleaseIds) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid },
            new NpgsqlParameter<string[]>("event_types", eventTypes) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<DateTimeOffset[]>("release_scheduled_at_utcs", releaseScheduledAtUtcs) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<string[]>("idempotency_keys", idempotencyKeys) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<string[]>("statuses", statuses) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<int[]>("attempt_counts", attemptCounts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Integer },
            new NpgsqlParameter<DateTimeOffset[]>("next_attempt_ats", nextAttemptAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<string?[]>("last_errors", lastErrors) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Varchar },
            new NpgsqlParameter<DateTimeOffset[]>("created_ats", createdAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<DateTimeOffset[]>("updated_ats", updatedAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
            new NpgsqlParameter<DateTimeOffset?[]>("processed_ats", processedAts) { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.TimestampTz },
        ];

        return await db.Database.SqlQueryRaw<Guid>(sql, parameters).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> ClaimPendingBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var nextAttempt = now.Add(lease);
        var maxAttempts = ReleaseEvent.MaxAttempts;
        if (!db.Database.IsRelational())
        {
            var exhausted = await db.ReleaseEvents
                .Where(e => e.Status == ReleaseEventStatus.Processing && e.NextAttemptAt <= now && e.AttemptCount >= maxAttempts)
                .Take(batchSize)
                .ToListAsync(ct);
            foreach (var exEv in exhausted)
            {
                exEv.Status = ReleaseEventStatus.Failed;
                exEv.LastError ??= "Exceeded maximum processing attempts after worker lease expiry.";
                exEv.ProcessedAt = now;
                exEv.UpdatedAt = now;
            }
            if (exhausted.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }

            var rows = await db.ReleaseEvents
                .Where(e => (e.Status == ReleaseEventStatus.Pending ||
                             (e.Status == ReleaseEventStatus.Processing && e.AttemptCount < maxAttempts)) &&
                            e.NextAttemptAt <= now)
                .OrderBy(e => e.NextAttemptAt)
                .ThenBy(e => e.Id)
                .Take(batchSize)
                .ToListAsync(ct);
            foreach (var r in rows)
            {
                if (r.Status == ReleaseEventStatus.Processing)
                {
                    r.AttemptCount++;
                }
                r.Status = ReleaseEventStatus.Processing;
                r.NextAttemptAt = nextAttempt;
                r.UpdatedAt = now;
            }
            if (rows.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }
            return rows.Select(r => r.Id).ToList();
        }

        // First dead-letter stale 'processing' rows (e.g., repeated OOM/SIGKILL crashes) whose attempt budget is exhausted.
        await db.ReleaseEvents
            .Where(e => e.Status == ReleaseEventStatus.Processing &&
                        e.NextAttemptAt <= now &&
                        e.AttemptCount >= maxAttempts)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(x => x.Status, ReleaseEventStatus.Failed)
                    .SetProperty(x => x.LastError, x => x.LastError ?? "Exceeded maximum processing attempts after worker lease expiry.")
                    .SetProperty(x => x.ProcessedAt, now)
                    .SetProperty(x => x.UpdatedAt, now),
                ct);

        FormattableString sql = $"""
            UPDATE release_events
            SET status = 'processing',
                attempt_count = CASE WHEN status = 'processing' THEN attempt_count + 1 ELSE attempt_count END,
                next_attempt_at = {nextAttempt},
                updated_at = {now}
            WHERE id IN (
                SELECT id FROM release_events
                WHERE (status = 'pending' OR (status = 'processing' AND attempt_count < {maxAttempts}))
                  AND next_attempt_at <= {now}
                ORDER BY next_attempt_at, id
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """;
        return await db.Database.SqlQuery<Guid>(sql).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> ClaimSpecificAsync(IReadOnlyList<Guid> ids, TimeSpan lease, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var now = clock.GetUtcNow();
        var nextAttempt = now.Add(lease);
        var orderedIds = ids.Distinct().OrderBy(id => id).ToArray();
        if (!db.Database.IsRelational())
        {
            var idSet = orderedIds.ToHashSet();
            var rows = await db.ReleaseEvents
                .Where(e => idSet.Contains(e.Id) && e.Status == ReleaseEventStatus.Pending)
                .OrderBy(e => e.Id)
                .ToListAsync(ct);
            foreach (var r in rows)
            {
                r.Status = ReleaseEventStatus.Processing;
                r.NextAttemptAt = nextAttempt;
                r.UpdatedAt = now;
            }
            if (rows.Count > 0)
            {
                await db.SaveChangesAsync(ct);
            }
            return rows.Select(r => r.Id).ToList();
        }

        FormattableString sql = $"""
            UPDATE release_events
            SET status = 'processing', next_attempt_at = {nextAttempt}, updated_at = {now}
            WHERE id IN (
                SELECT id FROM release_events
                WHERE id = ANY({orderedIds}) AND status = 'pending'
                ORDER BY id
                FOR UPDATE SKIP LOCKED
            )
            RETURNING id
            """;
        return await db.Database.SqlQuery<Guid>(sql).ToListAsync(ct);
    }

    public async Task ReleaseClaimsAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow();
        var idSet = ids.ToHashSet();
        if (!db.Database.IsRelational())
        {
            var rows = await db.ReleaseEvents
                .Where(e => idSet.Contains(e.Id)
                            && e.Status == ReleaseEventStatus.Processing
                            && e.NextAttemptAt > now
                            && e.NextAttemptAt <= maxExpectedLeaseExpiry)
                .ToListAsync(ct);
            if (rows.Count == 0)
            {
                return;
            }
            foreach (var r in rows)
            {
                r.Status = ReleaseEventStatus.Pending;
                r.NextAttemptAt = now;
                r.UpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
            return;
        }

        await db.ReleaseEvents
            .Where(e => idSet.Contains(e.Id)
                        && e.Status == ReleaseEventStatus.Processing
                        && e.NextAttemptAt > now
                        && e.NextAttemptAt <= maxExpectedLeaseExpiry)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.Status, ReleaseEventStatus.Pending)
                    .SetProperty(e => e.NextAttemptAt, now)
                    .SetProperty(e => e.UpdatedAt, now),
                ct);
    }

    public Task<ReleaseEvent?> FindByIdAsync(Guid id, CancellationToken ct) =>
        db.ReleaseEvents.AsNoTracking()
            .Include(e => e.EpisodeRelease)
            .FirstOrDefaultAsync(e => e.Id == id, ct);

    public async Task MarkProcessedAsync(Guid id, DateTimeOffset now, CancellationToken ct)
    {
        var ev = await db.ReleaseEvents.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (ev is null || ev.Status is ReleaseEventStatus.Processed or ReleaseEventStatus.Failed)
        {
            return;
        }

        ev.MarkProcessed(now);
        await db.SaveChangesAsync(ct);
    }

    public async Task<(bool RetryScheduled, ReleaseEventStatus FinalStatus)> RecordFailureAsync(Guid id, string error, DateTimeOffset now, CancellationToken ct)
    {
        var ev = await db.ReleaseEvents.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (ev is null)
        {
            return (false, ReleaseEventStatus.Processed);
        }
        if (ev.Status is ReleaseEventStatus.Processed or ReleaseEventStatus.Failed)
        {
            return (false, ev.Status);
        }

        var retryScheduled = ev.ScheduleRetry(error, now);
        await db.SaveChangesAsync(ct);
        return (retryScheduled, ev.Status);
    }
}

/// <summary>In-app notifications are materialized as notification_history rows by OutboxDispatcher.</summary>
public sealed class InAppNotificationChannel : INotificationChannel
{
    public NotificationChannel Channel => NotificationChannel.InApp;

    public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
        NotificationOutboxMessage message,
        NotificationPayload payload,
        IReadOnlySet<Guid> alreadyDeliveredDevices,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield return new ChannelDeliveryResult(null, DeliveryStatus.Delivered, false, null);
    }
}

/// <summary>
/// Resolves configured or auto-generated VAPID keys.
/// When stored in <c>app_secrets</c>, the private key is encrypted using ASP.NET Core DataProtection
/// (whose key ring is persisted in PostgreSQL <c>data_protection_keys</c>).
/// Uses an isolated <see cref="AppDbContext"/> scope (when available) so key generation or legacy plaintext migration
/// never flushes or poisons a caller's shared <c>DbContext</c> ChangeTracker.
/// </summary>
public sealed class PushKeyProvider(
    AppDbContext db,
    IDataProtectionProvider dataProtection,
    IOptions<WebPushOptions> options,
    TimeProvider clock,
    ILogger<PushKeyProvider> logger,
    IServiceScopeFactory? scopeFactory = null) : IPushConfiguration
{
    public const string ProtectorPurpose = "EpisodeAlert.WebPush.VapidPrivateKey.v1";
    public const string ProtectedPrefix = "dpapi:v1:";
    private const string PublicSecretKey = "vapid_public_key";
    private const string PrivateSecretKey = "vapid_private_key";

    private static readonly SemaphoreSlim Lock = new(1, 1);
    private readonly IDataProtector _protector = dataProtection.CreateProtector(ProtectorPurpose);
    private (string PublicKey, string PrivateKey)? _cached;

    public static void ResetCacheForTesting() => _cachedStatic = null;
    private static (string PublicKey, string PrivateKey)? _cachedStatic;

    public async Task<string?> GetPublicKeyAsync(CancellationToken ct) => (await GetKeysAsync(ct)).PublicKey;

    public async Task<(string PublicKey, string PrivateKey)> GetKeysAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.Value.PublicKey) && !string.IsNullOrWhiteSpace(options.Value.PrivateKey))
        {
            return (options.Value.PublicKey!, options.Value.PrivateKey!);
        }

        if (_cached is { } c)
        {
            return c;
        }
        if (_cachedStatic is { } cs)
        {
            _cached = cs;
            return cs;
        }

        await Lock.WaitAsync(ct);
        try
        {
            if (_cachedStatic is { } cs2)
            {
                _cached = cs2;
                return cs2;
            }

            var secrets = await db.AppSecrets.AsNoTracking()
                .Where(s => s.Key == PublicSecretKey || s.Key == PrivateSecretKey)
                .ToDictionaryAsync(s => s.Key, ct);

            if (secrets.TryGetValue(PublicSecretKey, out var pubRow) && secrets.TryGetValue(PrivateSecretKey, out var privRow))
            {
                if (privRow.Value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
                {
                    var plainPrivate = UnprotectCiphertext(privRow.Value[ProtectedPrefix.Length..]);
                    _cached = _cachedStatic = (pubRow.Value, plainPrivate);
                    return _cached.Value;
                }

                // Legacy plaintext key found: encrypt in-place using an isolated DbContext scope when available.
                var legacyPlain = privRow.Value;
                var protectedValue = ProtectedPrefix + _protector.Protect(legacyPlain);
                var migratedAt = clock.GetUtcNow();
                await PersistMigratedPrivateKeyAsync(protectedValue, migratedAt, ct);
                logger.LogInformation("Migrated existing VAPID private key in app_secrets to DataProtection-encrypted storage");
                _cached = _cachedStatic = (pubRow.Value, legacyPlain);
                return _cached.Value;
            }

            var generated = GenerateVapidKeys();
            var now = clock.GetUtcNow();
            var encryptedPrivate = ProtectedPrefix + _protector.Protect(generated.PrivateKey);

            var inserted = await TryInsertGeneratedKeysAsync(generated.PublicKey, encryptedPrivate, now, ct);
            if (inserted)
            {
                _cached = _cachedStatic = generated;
                logger.LogInformation("VAPID key pair initialized with DataProtection encryption in app_secrets");
                return _cached.Value;
            }

            // Another instance generated the keys concurrently; reload cleanly with AsNoTracking.
            var reloaded = await db.AppSecrets.AsNoTracking()
                .Where(s => s.Key == PublicSecretKey || s.Key == PrivateSecretKey)
                .ToDictionaryAsync(s => s.Key, ct);
            var priv = UnprotectValue(reloaded[PrivateSecretKey].Value);
            _cached = _cachedStatic = (reloaded[PublicSecretKey].Value, priv);
            return _cached.Value;
        }
        finally
        {
            Lock.Release();
        }
    }

    private async Task PersistMigratedPrivateKeyAsync(string protectedValue, DateTimeOffset migratedAt, CancellationToken ct)
    {
        if (scopeFactory is not null)
        {
            using var writeScope = scopeFactory.CreateScope();
            var writeDb = writeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await writeDb.AppSecrets.FirstOrDefaultAsync(s => s.Key == PrivateSecretKey, ct);
            if (row is not null && !row.Value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                row.Value = protectedValue;
                row.CreatedAt = migratedAt;
                await writeDb.SaveChangesAsync(ct);
            }
            return;
        }

        // Fallback for direct unit tests constructed without IServiceScopeFactory.
        var localRow = await db.AppSecrets.FirstOrDefaultAsync(s => s.Key == PrivateSecretKey, ct);
        if (localRow is not null && !localRow.Value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            localRow.Value = protectedValue;
            localRow.CreatedAt = migratedAt;
            await db.SaveChangesAsync(ct);
            db.Entry(localRow).State = EntityState.Detached;
        }
    }

    private async Task<bool> TryInsertGeneratedKeysAsync(string publicKey, string encryptedPrivate, DateTimeOffset now, CancellationToken ct)
    {
        if (scopeFactory is not null)
        {
            using var writeScope = scopeFactory.CreateScope();
            var writeDb = writeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            writeDb.AppSecrets.AddRange(
                new AppSecret { Key = PublicSecretKey, Value = publicKey, CreatedAt = now },
                new AppSecret { Key = PrivateSecretKey, Value = encryptedPrivate, CreatedAt = now });
            try
            {
                await writeDb.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException)
            {
                return false;
            }
        }

        // Fallback for direct unit tests constructed without IServiceScopeFactory: always detach added entities on failure
        // so failed inserts never poison subsequent SaveChangesAsync calls on the shared DbContext.
        var pubEntity = new AppSecret { Key = PublicSecretKey, Value = publicKey, CreatedAt = now };
        var privEntity = new AppSecret { Key = PrivateSecretKey, Value = encryptedPrivate, CreatedAt = now };
        db.AppSecrets.AddRange(pubEntity, privEntity);
        try
        {
            await db.SaveChangesAsync(ct);
            db.Entry(pubEntity).State = EntityState.Detached;
            db.Entry(privEntity).State = EntityState.Detached;
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(pubEntity).State = EntityState.Detached;
            db.Entry(privEntity).State = EntityState.Detached;
            return false;
        }
    }

    private string UnprotectValue(string stored) =>
        stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
            ? UnprotectCiphertext(stored[ProtectedPrefix.Length..])
            : stored;

    private string UnprotectCiphertext(string ciphertext)
    {
        try
        {
            return _protector.Unprotect(ciphertext);
        }
        catch (CryptographicException ex)
        {
            logger.LogCritical(
                ex,
                "Failed to decrypt VAPID private key from app_secrets using the DataProtection key ring. Verify that data_protection_keys is intact and any configured DataProtection certificate matches, or configure WebPush:PublicKey and WebPush:PrivateKey explicitly.");
            throw new InvalidOperationException(
                "VAPID private key could not be decrypted from app_secrets because the DataProtection key is missing, rotated out, or invalid.",
                ex);
        }
    }

    /// <summary>Generates a P-256 (prime256v1) VAPID key pair in uncompressed base64url form.</summary>
    public static (string PublicKey, string PrivateKey) GenerateVapidKeys()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(includePrivateParameters: true);
        var uncompressedPublic = new byte[65];
        uncompressedPublic[0] = 0x04;
        Buffer.BlockCopy(p.Q.X!, 0, uncompressedPublic, 1, 32);
        Buffer.BlockCopy(p.Q.Y!, 0, uncompressedPublic, 33, 32);
        return (Base64Url(uncompressedPublic), Base64Url(p.D!));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Raised when a Web Push endpoint violates SSRF, port, or DNS-rebinding security policy.</summary>
public sealed class PushEndpointSecurityException(string message) : InvalidOperationException(message);

/// <summary>Abstraction over Lib.Net.Http.WebPush so tests can substitute transport without network calls.</summary>
public interface IWebPushSender
{
    Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct);
}

public sealed class HttpWebPushSender(PushServiceClient client) : IWebPushSender
{
    public async Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct)
    {
        if (!Uri.TryCreate(device.PushEndpoint, UriKind.Absolute, out _) || !PushEndpointSecurity.IsSafeEndpointSyntax(device.PushEndpoint))
        {
            throw new PushEndpointSecurityException("Push endpoint failed syntax security validation.");
        }

        var subscription = new PushSubscription { Endpoint = device.PushEndpoint };
        subscription.SetKey(PushEncryptionKeyName.P256DH, device.PublicKey!);
        subscription.SetKey(PushEncryptionKeyName.Auth, device.AuthKey!);
        var message = new PushMessage(jsonPayload)
        {
            Topic = topic,
            TimeToLive = 24 * 3600,
            Urgency = PushMessageUrgency.Normal,
        };
        try
        {
            await client.RequestPushMessageDeliveryAsync(subscription, message, vapid, ct);
            return HttpStatusCode.Created;
        }
        catch (PushServiceClientException ex)
        {
            return ex.StatusCode;
        }
        catch (Exception ex) when (FindSecurityViolation(ex) is { } securityEx)
        {
            throw securityEx;
        }
    }

    /// <summary>
    /// Safely traverses the entire exception graph (including <see cref="AggregateException"/> and nested inner exceptions)
    /// to locate a security-policy rejection raised by <see cref="CreateSafePushHttpHandler"/>.
    /// </summary>
    public static InvalidOperationException? FindSecurityViolation(Exception? ex)
    {
        if (ex is null)
        {
            return null;
        }

        var stack = new Stack<Exception>();
        stack.Push(ex);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is PushEndpointSecurityException secEx)
            {
                return secEx;
            }
            if (current is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    stack.Push(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                stack.Push(current.InnerException);
            }
        }
        return null;
    }

    /// <summary>
    /// Creates a SocketsHttpHandler for Web Push delivery that disables HTTP redirects and validates
    /// resolved IP addresses at connection time in a single atomic DNS step to prevent DNS rebinding and internal SSRF.
    /// </summary>
    public static SocketsHttpHandler CreateSafePushHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, cancellationToken) =>
        {
            if (context.DnsEndPoint.Port != 443)
            {
                throw new PushEndpointSecurityException($"Blocked connection to non-standard Web Push port {context.DnsEndPoint.Port}.");
            }

            var host = context.DnsEndPoint.Host;
            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out var literal))
            {
                addresses = [literal];
            }
            else
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
            }

            if (addresses.Length == 0 || addresses.Any(PushEndpointSecurity.IsProhibitedIpAddress))
            {
                throw new PushEndpointSecurityException($"Push endpoint host '{host}' resolved to a prohibited IP address.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };
}

public sealed class WebPushNotificationChannel(
    AppDbContext db,
    PushKeyProvider keys,
    IWebPushSender sender,
    IOptions<WebPushOptions> options,
    TimeProvider clock,
    ILogger<WebPushNotificationChannel> logger) : INotificationChannel
{
    public NotificationChannel Channel => NotificationChannel.WebPush;

    public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
        NotificationOutboxMessage message,
        NotificationPayload payload,
        IReadOnlySet<Guid> alreadyDeliveredDevices,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var devices = await db.NotificationDevices.AsNoTracking()
            .Where(d => d.UserId == message.UserId && d.IsActive && !string.IsNullOrEmpty(d.PublicKey) && !string.IsNullOrEmpty(d.AuthKey))
            .OrderBy(d => d.CreatedAt)
            .ThenBy(d => d.Id)
            .ToListAsync(ct);
        if (devices.Count == 0)
        {
            yield break;
        }

        var (pub, priv) = await keys.GetKeysAsync(ct);
        var vapid = new VapidAuthentication(pub, priv) { Subject = options.Value.Subject };
        var json = payload.Serialize();
        // RFC 8030 topic: <= 32 base64url chars; collapses duplicate deliveries at the push service.
        var topic = (payload.Tag.Length <= 32 ? payload.Tag : payload.Tag[..32]).Replace(':', '-');
        var now = clock.GetUtcNow();
        var failureThreshold = options.Value.GetMaxConsecutiveTransientFailures();
        var nonTransientThreshold = Math.Min(3, failureThreshold);
        var perDeviceTimeout = options.Value.GetPerDeviceTimeout();
        var perMessageBudget = options.Value.GetPerMessageBudget();
        var maxConcurrency = options.Value.GetMaxConcurrentDeviceDeliveries();

        var eligibleDevices = new List<NotificationDevice>(devices.Count);
        foreach (var device in devices)
        {
            if (alreadyDeliveredDevices.Contains(device.Id))
            {
                continue;
            }

            if (!PushEndpointSecurity.IsSafeEndpointSyntax(device.PushEndpoint))
            {
                await DeactivateDeviceAtomicallyAsync(device, message.UserId);
                yield return new(device.Id, DeliveryStatus.Failed, false, "Blocked unsafe push endpoint.");
                continue;
            }

            eligibleDevices.Add(device);
        }

        if (eligibleDevices.Count == 0)
        {
            yield break;
        }

        using var messageCts = new CancellationTokenSource(perMessageBudget, clock);
        using var linkedMessageCts = CancellationTokenSource.CreateLinkedTokenSource(ct, messageCts.Token);
        using var semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var outcomeChannel = System.Threading.Channels.Channel.CreateBounded<DeviceAttemptOutcome>(new BoundedChannelOptions(eligibleDevices.Count)
        {
            SingleWriter = false,
            SingleReader = true,
        });

        var tasks = eligibleDevices
            .Select(device => SendToDeviceAsync(
                device,
                json,
                topic,
                vapid,
                perDeviceTimeout,
                semaphore,
                outcomeChannel.Writer,
                linkedMessageCts.Token,
                ct))
            .ToArray();

        var completionTask = CompleteChannelAsync(tasks, outcomeChannel.Writer);

        var sawCallerCancellation = false;
        try
        {
            // Drain all already-completed send outcomes before propagating caller cancellation so
            // external 2xx deliveries are always persisted to notification_history and never retried as duplicates.
            await foreach (var attempt in outcomeChannel.Reader.ReadAllAsync(CancellationToken.None))
            {
                var device = attempt.Device;
                if (attempt.OutcomeType == DeviceAttemptType.CallerCancelled)
                {
                    sawCallerCancellation = true;
                    continue;
                }

                ChannelDeliveryResult outcome;
                switch (attempt.OutcomeType)
                {
                    case DeviceAttemptType.Delivered:
                        await MarkDeviceDeliveredAtomicallyAsync(device, message.UserId, now);
                        outcome = new(device.Id, DeliveryStatus.Delivered, false, null);
                        break;

                    case DeviceAttemptType.ExpiredSubscription:
                        await DeactivateDeviceAtomicallyAsync(device, message.UserId);
                        outcome = new(device.Id, DeliveryStatus.ExpiredSubscription, false, attempt.Error);
                        break;

                    case DeviceAttemptType.TransientFailure:
                        var (existsAfterTransient, stillActiveTransient, failureCountAfterTransient) =
                            await IncrementFailureAtomicallyAsync(device, message.UserId, failureThreshold);
                        if (!existsAfterTransient)
                        {
                            logger.LogInformation(
                                "Push device {DeviceId} was concurrently deleted or reassigned during delivery; skipping failure history without resurrection",
                                device.Id);
                            continue;
                        }
                        if (!stillActiveTransient)
                        {
                            logger.LogWarning(
                                "Deactivating push device {DeviceId} after {Failures} consecutive transient failures: {Error}",
                                device.Id, failureCountAfterTransient, attempt.Error);
                            outcome = new(device.Id, DeliveryStatus.Failed, false, attempt.Error);
                        }
                        else
                        {
                            logger.LogWarning(
                                "Web Push transient failure for device {DeviceId} ({Failures}/{Threshold}): {Error}",
                                device.Id, failureCountAfterTransient, failureThreshold, attempt.Error);
                            outcome = new(device.Id, DeliveryStatus.Failed, true, attempt.Error);
                        }
                        break;

                    case DeviceAttemptType.BudgetExceeded:
                        logger.LogWarning(
                            "Web Push delivery skipped for queued device {DeviceId}: {Error}",
                            device.Id, attempt.Error);
                        outcome = new(device.Id, DeliveryStatus.Failed, true, attempt.Error);
                        break;

                    case DeviceAttemptType.SecurityViolation:
                        logger.LogWarning(
                            attempt.Exception,
                            "Deactivating push device {DeviceId} due to endpoint security policy",
                            device.Id);
                        await DeactivateDeviceAtomicallyAsync(device, message.UserId);
                        outcome = new(device.Id, DeliveryStatus.Failed, false, attempt.Error);
                        break;

                    case DeviceAttemptType.InvalidKeyMaterial:
                        logger.LogWarning(
                            attempt.Exception,
                            "Invalid Web Push key material for device {DeviceId}",
                            device.Id);
                        await IncrementFailureAtomicallyAsync(device, message.UserId, nonTransientThreshold);
                        outcome = new(device.Id, DeliveryStatus.Failed, false, attempt.Error);
                        break;

                    default:
                        await IncrementFailureAtomicallyAsync(device, message.UserId, nonTransientThreshold);
                        outcome = new(device.Id, DeliveryStatus.Failed, false, attempt.Error);
                        break;
                }

                yield return outcome;
            }

            await completionTask;
            if (sawCallerCancellation || ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
        }
        finally
        {
            if (!completionTask.IsCompleted)
            {
                await messageCts.CancelAsync();
                try
                {
                    await completionTask;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    private async Task<T> ExecuteWithUserRowShareLockAsync<T>(
        Guid userId,
        Func<Task<T>> action,
        T fallbackWhenDeleted)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            var exists = await db.AcquireUserRowLockAsync(userId, exclusive: false, CancellationToken.None);
            return exists ? await action() : fallbackWhenDeleted;
        }

        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, CancellationToken.None))
        {
            await tx.RollbackAsync(CancellationToken.None);
            return fallbackWhenDeleted;
        }

        var result = await action();
        await tx.CommitAsync(CancellationToken.None);
        return result;
    }

    private async Task MarkDeviceDeliveredAtomicallyAsync(NotificationDevice device, Guid userId, DateTimeOffset now)
    {
        if (db.Database.IsRelational())
        {
            await ExecuteWithUserRowShareLockAsync(
                userId,
                async () =>
                {
                    await db.NotificationDevices
                        .Where(d => d.Id == device.Id && d.UserId == userId && d.PushEndpoint == device.PushEndpoint)
                        .ExecuteUpdateAsync(
                            s => s.SetProperty(d => d.LastUsedAt, now).SetProperty(d => d.FailureCount, 0),
                            CancellationToken.None);
                    return true;
                },
                false);
            return;
        }

        var tracked = await db.NotificationDevices
            .FirstOrDefaultAsync(d => d.Id == device.Id && d.UserId == userId && d.PushEndpoint == device.PushEndpoint, CancellationToken.None);
        if (tracked is null) return;
        tracked.LastUsedAt = now;
        tracked.FailureCount = 0;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task DeactivateDeviceAtomicallyAsync(NotificationDevice device, Guid userId)
    {
        if (db.Database.IsRelational())
        {
            await ExecuteWithUserRowShareLockAsync(
                userId,
                async () =>
                {
                    await db.NotificationDevices
                        .Where(d => d.Id == device.Id && d.UserId == userId && d.PushEndpoint == device.PushEndpoint)
                        .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsActive, false), CancellationToken.None);
                    return true;
                },
                false);
            return;
        }

        var tracked = await db.NotificationDevices
            .FirstOrDefaultAsync(d => d.Id == device.Id && d.UserId == userId && d.PushEndpoint == device.PushEndpoint, CancellationToken.None);
        if (tracked is null) return;
        tracked.IsActive = false;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<(bool Exists, bool StillActive, int FailureCount)> IncrementFailureAtomicallyAsync(
        NotificationDevice device,
        Guid userId,
        int threshold)
    {
        if (db.Database.IsRelational())
        {
            return await ExecuteWithUserRowShareLockAsync(
                userId,
                async () =>
                {
                    var rows = await db.Database
                        .SqlQuery<bool>(
                            $"""
                            UPDATE notification_devices
                            SET failure_count = failure_count + 1,
                                is_active = (is_active AND (failure_count + 1) < {threshold})
                            WHERE id = {device.Id}
                              AND user_id = {userId}
                              AND push_endpoint = {device.PushEndpoint}
                            RETURNING is_active AS "Value"
                            """)
                        .ToListAsync(CancellationToken.None);
                    return rows.Count == 0
                        ? (false, false, 0)
                        : (true, rows[0], device.FailureCount + 1);
                },
                (false, false, 0));
        }

        var tracked = await db.NotificationDevices
            .FirstOrDefaultAsync(d => d.Id == device.Id && d.UserId == userId && d.PushEndpoint == device.PushEndpoint, CancellationToken.None);
        if (tracked is null)
        {
            return (false, false, 0);
        }

        tracked.FailureCount++;
        if (tracked.FailureCount >= threshold)
        {
            tracked.IsActive = false;
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return (true, tracked.IsActive, tracked.FailureCount);
    }

    private static async Task CompleteChannelAsync(Task[] tasks, ChannelWriter<DeviceAttemptOutcome> writer)
    {
        try
        {
            await Task.WhenAll(tasks);
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private static bool TryGetPreSendCancellationResult(
        NotificationDevice device,
        CancellationToken messageToken,
        CancellationToken callerCt,
        out DeviceAttemptOutcome outcome)
    {
        if (callerCt.IsCancellationRequested)
        {
            outcome = new(device, DeviceAttemptType.CallerCancelled, null, null);
            return true;
        }

        if (messageToken.IsCancellationRequested)
        {
            outcome = new(device, DeviceAttemptType.BudgetExceeded, "Web Push message delivery budget exceeded.", null);
            return true;
        }

        outcome = default!;
        return false;
    }

    private async Task SendToDeviceAsync(
        NotificationDevice device,
        string json,
        string topic,
        VapidAuthentication vapid,
        TimeSpan perDeviceTimeout,
        SemaphoreSlim semaphore,
        ChannelWriter<DeviceAttemptOutcome> writer,
        CancellationToken messageToken,
        CancellationToken callerCt)
    {
        var acquired = false;
        var deliveryStarted = false;
        DeviceAttemptOutcome result;
        try
        {
            if (!TryGetPreSendCancellationResult(device, messageToken, callerCt, out result))
            {
                await semaphore.WaitAsync(messageToken);
                acquired = true;

                // Re-check cancellation immediately after acquiring the semaphore: a concurrent
                // Release() from an exiting in-flight device can wake a queued waiter after
                // callerCt or messageToken has already transitioned to cancelled.
                if (!TryGetPreSendCancellationResult(device, messageToken, callerCt, out result))
                {
                    using var perDeviceCts = new CancellationTokenSource(perDeviceTimeout, clock);
                    using var deviceLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(messageToken, perDeviceCts.Token);

                    if (!TryGetPreSendCancellationResult(device, messageToken, callerCt, out result))
                    {
                        deliveryStarted = true;
                        var status = await sender.SendAsync(device, json, topic, vapid, deviceLinkedCts.Token);
                        if ((int)status is >= 200 and < 300)
                        {
                            result = new(device, DeviceAttemptType.Delivered, null, null);
                        }
                        else if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                        {
                            result = new(device, DeviceAttemptType.ExpiredSubscription, $"HTTP {(int)status}", null);
                        }
                        else if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
                        {
                            result = new(device, DeviceAttemptType.TransientFailure, $"HTTP {(int)status}", null);
                        }
                        else
                        {
                            result = new(device, DeviceAttemptType.PermanentHttpFailure, $"HTTP {(int)status}", null);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (HttpWebPushSender.FindSecurityViolation(ex) is { } securityEx)
        {
            result = new(device, DeviceAttemptType.SecurityViolation, securityEx.Message, securityEx);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            result = new(device, DeviceAttemptType.InvalidKeyMaterial, ex.Message, ex);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            result = new(device, DeviceAttemptType.CallerCancelled, null, null);
        }
        catch (OperationCanceledException ex)
        {
            if (!deliveryStarted)
            {
                result = new(device, DeviceAttemptType.BudgetExceeded, "Web Push message delivery budget exceeded.", ex);
            }
            else
            {
                var reason = messageToken.IsCancellationRequested
                    ? "Web Push message delivery budget exceeded."
                    : "Web Push per-device delivery timed out.";
                result = new(device, DeviceAttemptType.TransientFailure, reason, ex);
            }
        }
        catch (Exception ex)
        {
            result = new(device, DeviceAttemptType.TransientFailure, ex.Message, ex);
        }
        finally
        {
            if (acquired)
            {
                semaphore.Release();
            }
        }

        writer.TryWrite(result);
    }

    private enum DeviceAttemptType
    {
        Delivered,
        ExpiredSubscription,
        TransientFailure,
        BudgetExceeded,
        PermanentHttpFailure,
        SecurityViolation,
        InvalidKeyMaterial,
        CallerCancelled,
    }

    private sealed record DeviceAttemptOutcome(
        NotificationDevice Device,
        DeviceAttemptType OutcomeType,
        string? Error,
        Exception? Exception);
}
