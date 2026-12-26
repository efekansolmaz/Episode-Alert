using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Notifications;

/// <summary>
/// Reconciles persistent reminder records with the user's rules, regions and the current release data.
/// Never sends anything itself.
/// </summary>
public sealed class ReminderScheduler(
    IAppDbContext db,
    UserContextLoader contexts,
    TimeProvider clock,
    ILogger<ReminderScheduler> logger,
    IServiceScopeFactory? scopeFactory = null)
{
    internal const string ReconcileLockScope = "reminder_reconcile";
    public static readonly TimeSpan Horizon = TimeSpan.FromDays(31);

    /// <summary>
    /// Periodic reconciliation strategy:
    /// All state transitions (follow/unfollow, reminder rule CRUD, preference/timezone/quiet-hours updates,
    /// region changes, and provider schedule/release changes) already trigger immediate targeted reconciliation
    /// via <see cref="ReconcileUserAsync"/> or <see cref="ReconcileEpisodesAsync"/>.
    /// Consequently, the periodic background job only needs to reconcile users who:
    ///   (1) have notifications enabled and at least one enabled reminder rule, AND
    ///   (2) follow at least one show that has a scheduled/delayed release within the 31-day horizon,
    ///       OR still have pending scheduled reminders that may need cancellation.
    /// </summary>
    public async Task<int> ReconcileAllAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var horizonEnd = now.Add(Horizon).AddDays(1);

        var usersWithActiveRules = db.ReminderRules.AsNoTracking()
            .Where(r => r.IsEnabled)
            .Select(r => r.UserId);

        var disabledUsers = db.NotificationPreferences.AsNoTracking()
            .Where(p => !p.Enabled)
            .Select(p => p.UserId);

        var showsWithUpcomingReleases = db.EpisodeReleases.AsNoTracking()
            .Where(r => r.ScheduledAtUtc > now && r.ScheduledAtUtc <= horizonEnd &&
                        (r.Status == ReleaseStatus.Scheduled || r.Status == ReleaseStatus.Delayed))
            .Select(r => r.Episode!.ShowId);

        var usersFollowingUpcoming = db.UserShows.AsNoTracking()
            .Where(us => us.TrackingStatus == TrackingStatus.Watching &&
                         !us.NotificationsMuted &&
                         usersWithActiveRules.Contains(us.UserId) &&
                         !disabledUsers.Contains(us.UserId) &&
                         showsWithUpcomingReleases.Contains(us.ShowId))
            .Select(us => us.UserId);

        var usersWithPendingReminders = db.ScheduledNotifications.AsNoTracking()
            .Where(s => s.NotificationType == NotificationType.UpcomingReminder &&
                        s.Status == ScheduledNotificationStatus.Pending)
            .Select(s => s.UserId);

        var userIds = await usersFollowingUpcoming
            .Union(usersWithPendingReminders)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct);

        var total = 0;
        foreach (var userId in userIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (scopeFactory is not null)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var scopedScheduler = scope.ServiceProvider.GetRequiredService<ReminderScheduler>();
                    total += await scopedScheduler.ReconcileUserAsync(userId, ct);
                }
                else
                {
                    db.ClearChangeTracker();
                    total += await ReconcileUserAsync(userId, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (scopeFactory is null)
                {
                    // Safe fallback when constructed without DI scope factory: loop holds only Guid userIds.
                    // Note: ReconcileUserAsync itself does NOT clear ChangeTracker because request-scoped callers
                    // (e.g. WatchlistService.FollowAsync) may hold outer tracked state or active savepoints.
                    db.ClearChangeTracker();
                }
                logger.LogError(ex, "Reminder reconciliation failed for user {UserId}", userId);
            }
        }
        return total;
    }

    /// <summary>Reconcile reminders of every user following the shows of the given episodes.</summary>
    public async Task ReconcileEpisodesAsync(IReadOnlyCollection<Guid> showIds, CancellationToken ct)
    {
        if (showIds.Count == 0) return;
        var userIds = await db.UserShows.AsNoTracking().Where(us => showIds.Contains(us.ShowId))
            .Select(us => us.UserId).Distinct().OrderBy(id => id).ToListAsync(ct);
        var hasAmbientTransaction = db.Database.CurrentTransaction is not null;
        foreach (var userId in userIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (scopeFactory is not null && !hasAmbientTransaction)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var scopedScheduler = scope.ServiceProvider.GetRequiredService<ReminderScheduler>();
                    await scopedScheduler.ReconcileUserAsync(userId, ct);
                }
                else
                {
                    if (!hasAmbientTransaction) db.ClearChangeTracker();
                    await ReconcileUserAsync(userId, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (!hasAmbientTransaction)
            {
                if (scopeFactory is null) db.ClearChangeTracker();
                logger.LogWarning(ex, "Follower reminder reconciliation failed for user {UserId}", userId);
            }
        }
    }

    /// <returns>Number of inserted, updated, reactivated, skipped, or cancelled reminder records.</returns>
    public async Task<int> ReconcileUserAsync(Guid userId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return await ReconcileCoreAsync(userId, ct);
        }

        if (db.Database.CurrentTransaction is null)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return 0;
            }

            await db.AcquireUserTransactionLockAsync(ReconcileLockScope, userId, ct);
            db.DetachUnchanged<ScheduledNotification>();
            var changes = await ReconcileCoreAsync(userId, ct);
            await tx.CommitAsync(ct);
            return changes;
        }

        if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
        {
            return 0;
        }

        await db.AcquireUserTransactionLockAsync(ReconcileLockScope, userId, ct);
        db.DetachUnchanged<ScheduledNotification>();
        return await ReconcileCoreAsync(userId, ct);
    }

    private async Task<int> ReconcileCoreAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var ctx = await contexts.LoadAsync(userId, ct);
        var prefs = await db.NotificationPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct)
                    ?? new NotificationPreferences { UserId = userId };
        var allRules = await db.ReminderRules.AsNoTracking()
            .Where(r => r.UserId == userId)
            .Select(r => new { r.Id, r.OffsetMinutes, r.NotificationChannel, r.IsEnabled })
            .ToListAsync(ct);
        var rules = allRules
            .Where(r => r.IsEnabled)
            .Select(r => new ReminderRuleSpec(r.Id, r.OffsetMinutes, r.NotificationChannel))
            .ToList();
        var disabledRuleIds = allRules
            .Where(r => !r.IsEnabled)
            .Select(r => r.Id)
            .ToHashSet();

        var desired = new Dictionary<string, ScheduledNotification>();
        if (prefs.Enabled && rules.Count > 0)
        {
            var effective = await GetEffectiveUpcomingReleasesAsync(ctx, now, ct);
            foreach (var release in effective)
            {
                var plan = ReminderPlanner.Plan(release.ScheduledAtUtc, release.IsTimeKnown, rules, ctx.TimeZone, ctx.QuietHours, now);
                foreach (var p in plan.Planned)
                {
                    var key = NotificationKeys.Reminder(userId, release.Id, p.RuleId, release.ScheduledAtUtc);
                    desired[key] = new ScheduledNotification
                    {
                        UserId = userId,
                        EpisodeReleaseId = release.Id,
                        ReminderRuleId = p.RuleId,
                        NotificationType = NotificationType.UpcomingReminder,
                        Channel = p.Channel,
                        DueAtUtc = p.DueAtUtc,
                        ReleaseScheduledAtUtc = release.ScheduledAtUtc,
                        OffsetMinutes = p.OffsetMinutes,
                        IdempotencyKey = key,
                        CreatedAt = now,
                        UpdatedAt = now,
                    };
                }
            }
        }

        var lockedPendingIds = await db.LockPendingUpcomingReminderIdsAsync(userId, ct);
        List<ScheduledNotification> pending;
        if (lockedPendingIds is not null)
        {
            pending = lockedPendingIds.Count == 0
                ? []
                : await db.ScheduledNotifications
                    .Include(s => s.EpisodeRelease!).ThenInclude(r => r.Episode!)
                    .Where(s => lockedPendingIds.Contains(s.Id) && s.Status == ScheduledNotificationStatus.Pending)
                    .OrderBy(s => s.Id)
                    .ToListAsync(ct);
        }
        else
        {
            pending = await db.ScheduledNotifications
                .Include(s => s.EpisodeRelease!).ThenInclude(r => r.Episode!)
                .Where(s => s.UserId == userId && s.NotificationType == NotificationType.UpcomingReminder &&
                            s.Status == ScheduledNotificationStatus.Pending)
                .OrderBy(s => s.Id)
                .ToListAsync(ct);
        }

        Dictionary<Guid, (TrackingStatus TrackingStatus, bool NotificationsMuted)>? userShowsByShow = null;
        HashSet<Guid>? watchedEpisodes = null;
        if (pending.Count > 0)
        {
            var pendingShowIds = pending
                .Where(p => p.EpisodeRelease?.Episode is not null)
                .Select(p => p.EpisodeRelease!.Episode!.ShowId)
                .Distinct()
                .ToList();
            var pendingEpisodeIds = pending
                .Where(p => p.EpisodeRelease is not null)
                .Select(p => p.EpisodeRelease!.EpisodeId)
                .Distinct()
                .ToList();
            userShowsByShow = pendingShowIds.Count == 0
                ? []
                : (await db.UserShows.AsNoTracking()
                        .Where(us => us.UserId == userId && pendingShowIds.Contains(us.ShowId))
                        .Select(us => new { us.ShowId, us.TrackingStatus, us.NotificationsMuted })
                        .ToListAsync(ct))
                    .ToDictionary(x => x.ShowId, x => (x.TrackingStatus, x.NotificationsMuted));
            watchedEpisodes = pendingEpisodeIds.Count == 0
                ? []
                : (await db.UserEpisodeProgress.AsNoTracking()
                        .Where(p => p.UserId == userId && p.IsWatched && pendingEpisodeIds.Contains(p.EpisodeId))
                        .Select(p => p.EpisodeId)
                        .ToListAsync(ct))
                    .ToHashSet();
        }

        var changes = 0;
        var modifiedPending = new List<ScheduledNotification>();
        foreach (var record in pending)
        {
            if (desired.TryGetValue(record.IdempotencyKey, out var want))
            {
                if (record.DueAtUtc != want.DueAtUtc ||
                    record.Channel != want.Channel ||
                    record.OffsetMinutes != want.OffsetMinutes)
                {
                    record.DueAtUtc = want.DueAtUtc;
                    record.Channel = want.Channel;
                    record.OffsetMinutes = want.OffsetMinutes;
                    record.UpdatedAt = now;
                    modifiedPending.Add(record);
                    changes++;
                }
                continue;
            }
            var reason = CancelReasonFor(record, prefs, rules, disabledRuleIds, userShowsByShow, watchedEpisodes);
            if (reason == ShowNotificationPolicy.ReasonAlreadyWatched)
            {
                record.Skip(reason, now);
            }
            else
            {
                record.Cancel(reason, now);
            }
            modifiedPending.Add(record);
            changes++;
        }

        var desiredKeys = desired.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (desiredKeys.Count > 0)
        {
            await db.LockScheduledNotificationIdsByKeysAsync(desiredKeys, ct);
        }

        var existingByKey = desiredKeys.Count == 0
            ? []
            : await db.ScheduledNotifications
                .Where(s => desiredKeys.Contains(s.IdempotencyKey))
                .ToDictionaryAsync(s => s.IdempotencyKey, ct);
        var existingOutboxKeys = desiredKeys.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await db.NotificationOutbox.AsNoTracking()
                .Where(o => desiredKeys.Contains(o.IdempotencyKey))
                .Select(o => o.IdempotencyKey)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
        var addedNotifications = new List<ScheduledNotification>();
        var toInsert = new List<ScheduledNotification>();
        foreach (var key in desiredKeys)
        {
            var record = desired[key];
            if (existingByKey.TryGetValue(key, out var existingRecord))
            {
                if (!existingOutboxKeys.Contains(key) &&
                    existingRecord.Reactivate(record.DueAtUtc, record.Channel, record.OffsetMinutes, now))
                {
                    modifiedPending.Add(existingRecord);
                    changes++;
                }
                continue;
            }
            toInsert.Add(record);
        }

        if (toInsert.Count > 0)
        {
            var orderedIds = new Guid[toInsert.Count];
            for (var i = 0; i < orderedIds.Length; i++)
            {
                orderedIds[i] = Guid.CreateVersion7();
            }
            Array.Sort(orderedIds);

            for (var i = 0; i < toInsert.Count; i++)
            {
                var entity = ScheduledNotification.CreateWithId(orderedIds[i], toInsert[i]);
                db.ScheduledNotifications.Add(entity);
                addedNotifications.Add(entity);
                changes++;
            }
        }

        if (addedNotifications.Count == 0 && modifiedPending.Count == 0)
        {
            return 0;
        }

        var currentTx = db.Database.CurrentTransaction;
        var savepointName = currentTx is not null && db.Database.IsRelational()
            ? $"sp_rem_{Guid.NewGuid():N}"
            : null;
        if (savepointName is not null)
        {
            await currentTx!.CreateSavepointAsync(savepointName, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            if (savepointName is not null)
            {
                await currentTx!.ReleaseSavepointAsync(savepointName, ct);
            }
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex) || db.IsForeignKeyViolation(ex))
        {
            if (savepointName is not null)
            {
                await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
            }

            foreach (var added in addedNotifications) db.Detach(added);
            foreach (var modified in modifiedPending) db.Detach(modified);

            // A concurrent reconciliation, release prune, or account deletion updated referenced state; converge cleanly.
            logger.LogWarning(ex, "Concurrent reminder reconciliation conflict for user {UserId}", userId);
            return 0;
        }
        return changes;
    }

    private static string CancelReasonFor(
        ScheduledNotification record,
        NotificationPreferences prefs,
        List<ReminderRuleSpec> rules,
        HashSet<Guid> disabledRuleIds,
        Dictionary<Guid, (TrackingStatus TrackingStatus, bool NotificationsMuted)>? userShowsByShow,
        HashSet<Guid>? watchedEpisodes)
    {
        if (!prefs.Enabled) return ShowNotificationPolicy.ReasonNotificationsDisabled;
        if (record.ReminderRuleId is { } ruleId && disabledRuleIds.Contains(ruleId)) return ShowNotificationPolicy.ReasonRuleDisabled;
        if (record.ReminderRuleId is null || rules.All(r => r.RuleId != record.ReminderRuleId)) return ShowNotificationPolicy.ReasonRuleRemoved;
        var showId = record.EpisodeRelease?.Episode?.ShowId;
        if (showId is { } sid && userShowsByShow is not null)
        {
            if (!userShowsByShow.TryGetValue(sid, out var us))
            {
                return ShowNotificationPolicy.ReasonUnfollowed;
            }
            if (ShowNotificationPolicy.GetSuppressionReason(us.TrackingStatus, us.NotificationsMuted) is { } reason)
            {
                return reason;
            }
        }
        if (record.EpisodeRelease is { } rel && watchedEpisodes is not null && watchedEpisodes.Contains(rel.EpisodeId))
        {
            return ShowNotificationPolicy.ReasonAlreadyWatched;
        }
        return "release_changed";
    }

    /// <summary>Effective (region-resolved) releases of eligible followed shows within the reminder horizon.</summary>
    public async Task<List<EpisodeRelease>> GetEffectiveUpcomingReleasesAsync(UserContext ctx, DateTimeOffset now, CancellationToken ct)
    {
        var windowStart = now.AddDays(-30);
        var windowEnd = now.Add(Horizon).AddDays(31);
        var followed = db.UserShows
            .Where(us => us.UserId == ctx.UserId &&
                         us.TrackingStatus == TrackingStatus.Watching &&
                         !us.NotificationsMuted)
            .Select(us => us.ShowId);

        var releases = await db.EpisodeReleases.AsNoTracking()
            .Where(r => followed.Contains(r.Episode!.ShowId) &&
                        r.ScheduledAtUtc >= windowStart &&
                        r.ScheduledAtUtc <= windowEnd &&
                        !db.UserEpisodeProgress.Any(p => p.UserId == ctx.UserId && p.IsWatched && p.EpisodeId == r.EpisodeId))
            .ToListAsync(ct);

        return releases.GroupBy(r => r.EpisodeId)
            .Select(g => ReleaseRegionResolver.Resolve(g, ctx.PrimaryCountry, ctx.AdditionalCountries))
            .Where(r => r is not null && r.ScheduledAtUtc > now && r.ScheduledAtUtc <= now.Add(Horizon) &&
                        r.Status is ReleaseStatus.Scheduled or ReleaseStatus.Delayed)
            .Select(r => r!)
            .ToList();
    }
}
