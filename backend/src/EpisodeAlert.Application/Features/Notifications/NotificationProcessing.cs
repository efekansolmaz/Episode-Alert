using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Notifications;

/// <summary>Creates aired / release-changed notification intents in response to release events.</summary>
public sealed class ReleaseEventNotifier(
    IAppDbContext db,
    UserContextLoader contexts,
    TimeProvider clock,
    ILogger<ReleaseEventNotifier> logger,
    IScheduledNotificationStore? store = null,
    IReleaseEventStore? eventStore = null,
    EpisodeAlertMetrics? metrics = null,
    IServiceScopeFactory? scopeFactory = null,
    TimeSpan? batchTimeBudget = null)
{
    internal const int FollowerChunkSize = 250;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LeaseSafetyMargin = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultBatchTimeBudget = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _batchTimeBudget = batchTimeBudget is { } budget && budget > TimeSpan.Zero
        ? budget
        : DefaultBatchTimeBudget;

    public sealed record StagedReleaseEvents(
        IReadOnlyList<Guid> EventIds,
        IReadOnlyList<(EpisodeRelease Release, NotificationType Type)> FallbackEvents)
    {
        public static readonly StagedReleaseEvents Empty = new([], []);
        public bool IsEmpty => EventIds.Count == 0 && FallbackEvents.Count == 0;
    }

    /// <summary>
    /// Stages durable release-event fan-out work inside the caller's active database transaction
    /// so committed release transitions can never be lost if post-commit fan-out fails.
    /// When no <see cref="IReleaseEventStore"/> is registered (unit test fallback), returns the in-memory pairs
    /// for immediate post-commit dispatch.
    /// </summary>
    public async Task<StagedReleaseEvents> StageEventsAsync(
        IReadOnlyCollection<EpisodeRelease> airedReleases,
        IReadOnlyCollection<EpisodeRelease> changedReleases,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var candidates = new List<(EpisodeRelease Release, NotificationType Type, string Key)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var release in airedReleases)
        {
            var key = NotificationKeys.ReleaseEventAired(release.Id);
            if (seenKeys.Add(key))
            {
                candidates.Add((release, NotificationType.Aired, key));
            }
        }

        foreach (var release in changedReleases)
        {
            if (release.ScheduledAtUtc <= now)
            {
                continue;
            }

            var key = NotificationKeys.ReleaseEventChanged(release.Id, release.ScheduledAtUtc);
            if (seenKeys.Add(key))
            {
                candidates.Add((release, NotificationType.ReleaseChanged, key));
            }
        }

        if (candidates.Count == 0)
        {
            return StagedReleaseEvents.Empty;
        }

        if (eventStore is not null)
        {
            var rows = candidates.Select(c => new ReleaseEvent
            {
                EpisodeReleaseId = c.Release.Id,
                EventType = c.Type,
                ReleaseScheduledAtUtc = c.Release.ScheduledAtUtc,
                IdempotencyKey = c.Key,
                Status = ReleaseEventStatus.Pending,
                NextAttemptAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            }).ToList();

            var insertedIds = await eventStore.InsertIgnoreConflictsAsync(rows, ct);
            return insertedIds.Count == 0 ? StagedReleaseEvents.Empty : new StagedReleaseEvents(insertedIds, []);
        }

        return new StagedReleaseEvents([], candidates.Select(c => (c.Release, c.Type)).ToList());
    }

    /// <summary>
    /// Executes follower notification fan-out strictly AFTER the triggering release transaction has committed,
    /// isolating per-event failures with durable retry tracking instead of aborting or holding source-sync locks.
    /// </summary>
    public async Task<int> ProcessEventsPostCommitAsync(StagedReleaseEvents staged, CancellationToken ct)
    {
        if (staged.IsEmpty)
        {
            return 0;
        }

        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Post-commit release event fan-out must not execute inside an open database transaction.");
        }

        var totalInserted = 0;
        if (eventStore is not null && staged.EventIds.Count > 0)
        {
            var claimStartedAt = clock.GetUtcNow();
            var claimed = await eventStore.ClaimSpecificAsync(staged.EventIds, Lease, ct);
            if (claimed.Count == 0)
            {
                return 0;
            }

            var claimFinishedAt = clock.GetUtcNow();
            totalInserted += await ProcessClaimedEventIdsAsync(claimed, claimStartedAt, claimFinishedAt, ct);
            return totalInserted;
        }

        foreach (var (release, type) in staged.FallbackEvents)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                totalInserted += type == NotificationType.Aired
                    ? await OnReleaseAiredAsync(release, ct)
                    : await OnReleaseChangedAsync(release, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Post-commit fallback release event fan-out failed for release {ReleaseId} ({Type})", release.Id, type);
            }
        }

        return totalInserted;
    }

    /// <summary>Claims and processes pending/lease-expired durable release events in background worker recovery polls.</summary>
    public Task<int> ProcessPendingEventsAsync(int batchSize, CancellationToken ct) =>
        ProcessPendingEventsAsync(batchSize, null, ct);

    /// <summary>Claims and processes pending/lease-expired durable release events with an optional batch time budget override.</summary>
    public async Task<int> ProcessPendingEventsAsync(int batchSize, TimeSpan? batchTimeBudgetOverride, CancellationToken ct)
    {
        if (eventStore is null)
        {
            return 0;
        }

        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("Release event recovery must not execute inside an open database transaction.");
        }

        var claimStartedAt = clock.GetUtcNow();
        var claimed = await eventStore.ClaimPendingBatchAsync(batchSize, Lease, ct);
        if (claimed.Count == 0)
        {
            return 0;
        }

        var claimFinishedAt = clock.GetUtcNow();
        return await ProcessClaimedEventIdsAsync(claimed, claimStartedAt, claimFinishedAt, ct, batchTimeBudgetOverride);
    }

    private async Task<int> ProcessClaimedEventIdsAsync(
        IReadOnlyList<Guid> claimedIds,
        DateTimeOffset claimStartedAt,
        DateTimeOffset claimFinishedAt,
        CancellationToken ct,
        TimeSpan? batchTimeBudgetOverride = null)
    {
        var maxExpectedLeaseExpiry = claimFinishedAt.Add(Lease).AddSeconds(1);
        var hardLeaseCutoff = claimStartedAt.Add(Lease).Subtract(LeaseSafetyMargin);
        var effectiveBudget = batchTimeBudgetOverride is { } overrideBudget && overrideBudget > TimeSpan.Zero
            ? overrideBudget
            : _batchTimeBudget;
        var softStopAt = claimStartedAt.Add(effectiveBudget);
        var effectiveCutoff = softStopAt <= hardLeaseCutoff ? softStopAt : hardLeaseCutoff;
        var totalInserted = 0;
        var index = 0;

        try
        {
            for (; index < claimedIds.Count; index++)
            {
                var loopNow = clock.GetUtcNow();
                if (ct.IsCancellationRequested || loopNow >= effectiveCutoff)
                {
                    logger.LogWarning(
                        "Stopping release event fan-out early after {Processed}/{Total} events (cancelled={Cancelled}, now={Now}, cutoff={Cutoff}); releasing remaining claims",
                        index, claimedIds.Count, ct.IsCancellationRequested, loopNow, effectiveCutoff);
                    break;
                }

                var eventId = claimedIds[index];
                NotificationType? observedEventType = null;
                try
                {
                    if (scopeFactory is not null)
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var itemStore = scope.ServiceProvider.GetRequiredService<IReleaseEventStore>();
                        var itemNotifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
                        totalInserted += await ProcessOneClaimedEventAsync(itemStore, itemNotifier, eventId, t => observedEventType = t, ct);
                    }
                    else
                    {
                        db.ClearChangeTracker();
                        totalInserted += await ProcessOneClaimedEventAsync(eventStore!, this, eventId, t => observedEventType = t, ct);
                        db.ClearChangeTracker();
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
                        db.ClearChangeTracker();
                    }
                    await RecordReleaseEventFailureSafelyAsync(eventId, observedEventType, ex, ct);
                }
            }
        }
        finally
        {
            if (index < claimedIds.Count && clock.GetUtcNow() < maxExpectedLeaseExpiry)
            {
                var remaining = claimedIds.Skip(index).ToArray();
                try
                {
                    using var releaseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await eventStore!.ReleaseClaimsAsync(remaining, maxExpectedLeaseExpiry, releaseCts.Token);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to release {Count} remaining release-event claims", remaining.Length);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        return totalInserted;
    }

    private async Task<int> ProcessOneClaimedEventAsync(
        IReleaseEventStore itemStore,
        ReleaseEventNotifier itemNotifier,
        Guid eventId,
        Action<NotificationType> onEventTypeResolved,
        CancellationToken ct)
    {
        var ev = await itemStore.FindByIdAsync(eventId, ct);
        if (ev is null || ev.Status is ReleaseEventStatus.Processed or ReleaseEventStatus.Failed)
        {
            return 0;
        }

        onEventTypeResolved(ev.EventType);
        var now = clock.GetUtcNow();
        if (ev.EpisodeRelease is null)
        {
            await itemStore.MarkProcessedAsync(eventId, now, CancellationToken.None);
            metrics?.RecordReleaseEventProcessed(ToSnakeEventType(ev.EventType), "skipped");
            return 0;
        }

        var inserted = ev.EventType == NotificationType.Aired
            ? await itemNotifier.OnReleaseAiredAsync(ev.EpisodeRelease, ct)
            : await itemNotifier.OnReleaseChangedAsync(ev.EpisodeRelease, ct);

        await itemStore.MarkProcessedAsync(eventId, clock.GetUtcNow(), CancellationToken.None);
        metrics?.RecordReleaseEventProcessed(ToSnakeEventType(ev.EventType), "processed");
        return inserted;
    }

    private async Task RecordReleaseEventFailureSafelyAsync(Guid eventId, NotificationType? eventType, Exception failure, CancellationToken ct)
    {
        try
        {
            var now = clock.GetUtcNow();
            (bool RetryScheduled, ReleaseEventStatus FinalStatus) outcome;
            if (scopeFactory is not null)
            {
                await using var errScope = scopeFactory.CreateAsyncScope();
                var errStore = errScope.ServiceProvider.GetRequiredService<IReleaseEventStore>();
                outcome = await errStore.RecordFailureAsync(eventId, failure.Message, now, CancellationToken.None);
            }
            else
            {
                db.ClearChangeTracker();
                outcome = await eventStore!.RecordFailureAsync(eventId, failure.Message, now, CancellationToken.None);
                db.ClearChangeTracker();
            }

            var metricType = eventType is { } resolved ? ToSnakeEventType(resolved) : "unknown";
            metrics?.RecordReleaseEventProcessed(metricType, outcome.RetryScheduled ? "retry_scheduled" : "dead_lettered");
            if (outcome.RetryScheduled)
            {
                logger.LogWarning(failure, "Release event {EventId} fan-out failed; retry scheduled", eventId);
            }
            else
            {
                logger.LogError(failure, "Release event {EventId} fan-out exhausted retries and dead-lettered (status={Status})", eventId, outcome.FinalStatus);
            }
        }
        catch (Exception persistEx) when (persistEx is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (scopeFactory is null)
            {
                db.ClearChangeTracker();
            }
            logger.LogWarning(persistEx, "Failed to record retry backoff for release event {EventId}", eventId);
        }
    }

    private static string ToSnakeEventType(NotificationType type) => type switch
    {
        NotificationType.Aired => "aired",
        NotificationType.ReleaseChanged => "release_changed",
        _ => "unknown",
    };

    public async Task<int> OnReleaseAiredAsync(EpisodeRelease release, CancellationToken ct) =>
        await CreateForFollowersAsync(release, NotificationType.Aired, ct);

    public async Task<int> OnReleaseChangedAsync(EpisodeRelease release, CancellationToken ct) =>
        release.ScheduledAtUtc <= clock.GetUtcNow() ? 0 : await CreateForFollowersAsync(release, NotificationType.ReleaseChanged, ct);

    private async Task<int> CreateForFollowersAsync(EpisodeRelease release, NotificationType type, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var episode = await db.Episodes.AsNoTracking().FirstAsync(e => e.Id == release.EpisodeId, ct);
        var allReleases = await db.EpisodeReleases.AsNoTracking().Where(r => r.EpisodeId == release.EpisodeId).ToListAsync(ct);
        var followers = await db.UserShows.AsNoTracking()
            .Where(us => us.ShowId == episode.ShowId &&
                         us.TrackingStatus == TrackingStatus.Watching &&
                         !us.NotificationsMuted)
            .Select(us => us.UserId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(ct);
        if (followers.Count == 0)
        {
            return 0;
        }

        var totalInserted = 0;
        foreach (var followerChunk in followers.Chunk(FollowerChunkSize))
        {
            ct.ThrowIfCancellationRequested();
            var chunkIds = followerChunk.ToList();

            if (type == NotificationType.Aired)
            {
                var watchedUsers = (await db.UserEpisodeProgress.AsNoTracking()
                        .Where(p => p.EpisodeId == episode.Id && p.IsWatched && chunkIds.Contains(p.UserId))
                        .Select(p => p.UserId)
                        .ToListAsync(ct))
                    .ToHashSet();
                if (watchedUsers.Count > 0)
                {
                    chunkIds = chunkIds.Where(id => !watchedUsers.Contains(id)).ToList();
                    if (chunkIds.Count == 0)
                    {
                        continue;
                    }
                }
            }

            // Batch-load notification preferences, user timezone/region contexts, and candidate idempotency keys per chunk.
            var notifPrefsByUser = await db.NotificationPreferences.AsNoTracking()
                .Where(p => chunkIds.Contains(p.UserId))
                .ToDictionaryAsync(p => p.UserId, ct);

            var contextsByUser = await contexts.LoadBatchAsync(chunkIds, ct);

            var candidateKeys = chunkIds.SelectMany(userId =>
            {
                var baseKey = type == NotificationType.Aired
                    ? NotificationKeys.Aired(userId, episode.Id)
                    : NotificationKeys.ReleaseChanged(userId, release.Id, release.ScheduledAtUtc);
                var emailKey = type == NotificationType.Aired
                    ? NotificationKeys.AiredEmail(userId, episode.Id)
                    : NotificationKeys.ReleaseChangedEmail(userId, release.Id, release.ScheduledAtUtc);
                return new[] { baseKey, emailKey };
            }).ToList();

            var existingKeys = (await db.ScheduledNotifications.AsNoTracking()
                .Where(s => candidateKeys.Contains(s.IdempotencyKey))
                .Select(s => s.IdempotencyKey)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);

            var chunkNotifications = new List<ScheduledNotification>();
            foreach (var userId in chunkIds)
            {
                var prefs = notifPrefsByUser.GetValueOrDefault(userId) ?? new NotificationPreferences { UserId = userId };
                if (!prefs.Enabled)
                {
                    continue;
                }
                if (type == NotificationType.Aired && !prefs.AiredNotificationsEnabled)
                {
                    continue;
                }
                if (type == NotificationType.ReleaseChanged && !prefs.ReleaseChangeNotificationsEnabled)
                {
                    continue;
                }

                var ctx = contextsByUser[userId];
                var effective = ReleaseRegionResolver.Resolve(allReleases, ctx.PrimaryCountry, ctx.AdditionalCountries);
                if (effective?.Id != release.Id)
                {
                    // Only notify about the release relevant to the user's region.
                    continue;
                }

                var due = ctx.QuietHours is { } qh ? qh.DeferToEnd(now, ctx.TimeZone) : now;
                var key = type == NotificationType.Aired
                    ? NotificationKeys.Aired(userId, episode.Id)
                    : NotificationKeys.ReleaseChanged(userId, release.Id, release.ScheduledAtUtc);
                if (existingKeys.Add(key))
                {
                    chunkNotifications.Add(new ScheduledNotification
                    {
                        UserId = userId,
                        EpisodeReleaseId = release.Id,
                        NotificationType = type,
                        Channel = prefs.PreferredChannels.Contains(NotificationChannel.WebPush) ? NotificationChannel.WebPush : NotificationChannel.InApp,
                        DueAtUtc = due,
                        ReleaseScheduledAtUtc = release.ScheduledAtUtc,
                        IdempotencyKey = key,
                        CreatedAt = now,
                        UpdatedAt = now,
                    });
                }

                if (prefs.PreferredChannels.Contains(NotificationChannel.Email) &&
                    prefs.EmailUnsubscribedAt is null &&
                    prefs.EmailDeliverySuppressedAt is null)
                {
                    var emailKey = type == NotificationType.Aired
                        ? NotificationKeys.AiredEmail(userId, episode.Id)
                        : NotificationKeys.ReleaseChangedEmail(userId, release.Id, release.ScheduledAtUtc);
                    if (existingKeys.Add(emailKey))
                    {
                        chunkNotifications.Add(new ScheduledNotification
                        {
                            UserId = userId,
                            EpisodeReleaseId = release.Id,
                            NotificationType = type,
                            Channel = NotificationChannel.Email,
                            DueAtUtc = due,
                            ReleaseScheduledAtUtc = release.ScheduledAtUtc,
                            IdempotencyKey = emailKey,
                            CreatedAt = now,
                            UpdatedAt = now,
                        });
                    }
                }
            }

            if (chunkNotifications.Count > 0)
            {
                chunkNotifications.Sort((a, b) => StringComparer.Ordinal.Compare(a.IdempotencyKey, b.IdempotencyKey));
                if (db.Database.IsRelational())
                {
                    if (db.Database.CurrentTransaction is null)
                    {
                        await using var tx = await db.Database.BeginTransactionAsync(ct);
                        totalInserted += await PersistLockedChunkAsync(chunkNotifications, type, release.Id, ct);
                        await tx.CommitAsync(ct);
                    }
                    else
                    {
                        totalInserted += await PersistLockedChunkAsync(chunkNotifications, type, release.Id, ct);
                    }
                }
                else
                {
                    totalInserted += await PersistChunkWithFallbackAsync(chunkNotifications, type, release.Id, ct);
                }
            }
        }

        return totalInserted;
    }

    private async Task<int> PersistLockedChunkAsync(
        List<ScheduledNotification> chunkNotifications,
        NotificationType type,
        Guid releaseId,
        CancellationToken ct)
    {
        var userIds = chunkNotifications.Select(n => n.UserId).Distinct().ToList();
        var liveUsers = await db.AcquireUserRowLocksAsync(userIds, exclusive: false, ct);
        if (liveUsers.Count < userIds.Count)
        {
            chunkNotifications = chunkNotifications.Where(n => liveUsers.Contains(n.UserId)).ToList();
            if (chunkNotifications.Count == 0)
            {
                return 0;
            }
        }

        return store is not null
            ? await store.InsertIgnoreConflictsAsync(chunkNotifications, ct)
            : await PersistChunkWithFallbackAsync(chunkNotifications, type, releaseId, ct);
    }

    private async Task<int> PersistChunkWithFallbackAsync(
        List<ScheduledNotification> chunkNotifications,
        NotificationType type,
        Guid releaseId,
        CancellationToken ct)
    {
        var currentTx = db.Database.CurrentTransaction;
        var useSavepoints = currentTx is not null && db.Database.IsRelational();
        var batchSavepoint = useSavepoints ? $"sp_evt_b_{Guid.NewGuid():N}" : null;

        foreach (var notification in chunkNotifications)
        {
            db.ScheduledNotifications.Add(notification);
        }

        if (batchSavepoint is not null)
        {
            await currentTx!.CreateSavepointAsync(batchSavepoint, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            if (batchSavepoint is not null)
            {
                await currentTx!.ReleaseSavepointAsync(batchSavepoint, ct);
            }
            return chunkNotifications.Count;
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex))
        {
            if (batchSavepoint is not null)
            {
                await currentTx!.RollbackToSavepointAsync(batchSavepoint, CancellationToken.None);
                await currentTx.ReleaseSavepointAsync(batchSavepoint, CancellationToken.None);
            }

            foreach (var added in chunkNotifications)
            {
                db.Detach(added);
            }

            logger.LogWarning(
                ex,
                "Unique constraint collision during {Type} notification fan-out for release {ReleaseId}; falling back to isolated per-item persistence",
                type,
                releaseId);

            var chunkKeys = chunkNotifications.Select(n => n.IdempotencyKey).ToList();
            var confirmedExisting = (await db.ScheduledNotifications.AsNoTracking()
                    .Where(s => chunkKeys.Contains(s.IdempotencyKey))
                    .Select(s => s.IdempotencyKey)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);

            var inserted = 0;
            foreach (var candidate in chunkNotifications)
            {
                ct.ThrowIfCancellationRequested();
                if (confirmedExisting.Contains(candidate.IdempotencyKey))
                {
                    continue;
                }

                db.ScheduledNotifications.Add(candidate);
                var itemSavepoint = useSavepoints ? $"sp_evt_i_{Guid.NewGuid():N}" : null;
                if (itemSavepoint is not null)
                {
                    await currentTx!.CreateSavepointAsync(itemSavepoint, ct);
                }

                try
                {
                    await db.SaveChangesAsync(ct);
                    if (itemSavepoint is not null)
                    {
                        await currentTx!.ReleaseSavepointAsync(itemSavepoint, ct);
                    }
                    confirmedExisting.Add(candidate.IdempotencyKey);
                    inserted++;
                }
                catch (DbUpdateException itemEx) when (db.IsUniqueConstraintViolation(itemEx))
                {
                    if (itemSavepoint is not null)
                    {
                        await currentTx!.RollbackToSavepointAsync(itemSavepoint, CancellationToken.None);
                        await currentTx.ReleaseSavepointAsync(itemSavepoint, CancellationToken.None);
                    }
                    db.Detach(candidate);
                    logger.LogWarning(itemEx, "Duplicate {Type} notification suppressed for key {IdempotencyKey}", type, candidate.IdempotencyKey);
                }
            }

            return inserted;
        }
    }
}

/// <summary>Moves due notification intents into the transactional outbox after claiming and re-validating them.</summary>
public sealed class DueNotificationProcessor(
    IAppDbContext db,
    IScheduledNotificationStore store,
    UserContextLoader contexts,
    TimeProvider clock,
    ILogger<DueNotificationProcessor> logger,
    EpisodeAlertMetrics? metrics = null,
    IServiceScopeFactory? scopeFactory = null,
    IEmailNotificationConfig? emailConfig = null)
{
    /// <summary>Optional test hook invoked per item inside its isolated evaluation boundary.</summary>
    internal Action<ScheduledNotification>? BeforeEvaluateItem { get; set; }

    public async Task<int> ProcessAsync(int batchSize, CancellationToken ct)
    {
        var claimedIds = await store.ClaimDueBatchAsync(batchSize, ct);
        if (claimedIds.Count == 0)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        // Order loaded rows deterministically by Id (matching ReminderScheduler Tier 3 locking)
        // after ClaimDueBatchAsync has selected the batch ordered by DueAtUtc.
        var due = await db.ScheduledNotifications
            .Include(s => s.EpisodeRelease!).ThenInclude(r => r.Episode!).ThenInclude(e => e.Show!)
            .Where(s => claimedIds.Contains(s.Id))
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var userIds = due.Select(s => s.UserId).Distinct().ToList();
        var contextsByUser = await contexts.LoadBatchAsync(userIds, ct);
        var prefsByUser = await db.NotificationPreferences.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId))
            .ToDictionaryAsync(p => p.UserId, ct);
        var emailUserIds = due.Where(s => s.Channel == NotificationChannel.Email).Select(s => s.UserId).Distinct().ToList();
        var emailUserInfos = emailUserIds.Count == 0
            ? new Dictionary<Guid, UserInfo>()
            : await db.UserInfos.AsNoTracking()
                .Where(u => emailUserIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, ct);
        var showIds = due
            .Where(s => s.EpisodeRelease?.Episode is not null)
            .Select(s => s.EpisodeRelease!.Episode!.ShowId)
            .Distinct()
            .ToList();
        var userShowsByPair = showIds.Count == 0
            ? []
            : (await db.UserShows.AsNoTracking()
                    .Where(us => userIds.Contains(us.UserId) && showIds.Contains(us.ShowId))
                    .Select(us => new { us.UserId, us.ShowId, us.TrackingStatus, us.NotificationsMuted })
                    .ToListAsync(ct))
                .ToDictionary(x => (x.UserId, x.ShowId), x => (x.TrackingStatus, x.NotificationsMuted));

        var episodeIds = due
            .Where(s => s.EpisodeRelease is not null)
            .Select(s => s.EpisodeRelease!.EpisodeId)
            .Distinct()
            .ToList();
        var watchedPairs = episodeIds.Count == 0
            ? []
            : (await db.UserEpisodeProgress.AsNoTracking()
                    .Where(p => userIds.Contains(p.UserId) && p.IsWatched && episodeIds.Contains(p.EpisodeId))
                    .Select(p => new { p.UserId, p.EpisodeId })
                    .ToListAsync(ct))
                .Select(x => (x.UserId, x.EpisodeId))
                .ToHashSet();

        var dueKeys = due.Select(s => s.IdempotencyKey).ToList();
        var alreadyInOutbox = (await db.NotificationOutbox.AsNoTracking()
            .Where(o => dueKeys.Contains(o.IdempotencyKey))
            .Select(o => o.IdempotencyKey)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        var enqueued = 0;
        var healthyItems = new List<EvaluatedNotificationItem>(due.Count);
        var addedOutboxBySnId = new Dictionary<Guid, NotificationOutboxMessage>(due.Count);
        var evaluationFailures = new List<EvaluationFailure>();
        foreach (var sn in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                BeforeEvaluateItem?.Invoke(sn);
                if (!contextsByUser.TryGetValue(sn.UserId, out var ctx))
                {
                    throw new KeyNotFoundException($"User context missing for user {sn.UserId}.");
                }

                var (outcome, outbox) = EvaluateScheduledNotification(
                    sn,
                    ctx,
                    prefsByUser.GetValueOrDefault(sn.UserId),
                    emailUserInfos.GetValueOrDefault(sn.UserId),
                    emailConfig,
                    userShowsByPair,
                    watchedPairs,
                    existsInOutbox: !alreadyInOutbox.Add(sn.IdempotencyKey),
                    now);
                if (outbox is not null)
                {
                    db.NotificationOutbox.Add(outbox);
                    addedOutboxBySnId[sn.Id] = outbox;
                    enqueued++;
                }
                healthyItems.Add(new(sn.Id, sn.UserId, sn.NotificationType, outcome, outbox is not null));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                db.Detach(sn);
                evaluationFailures.Add(new(sn.Id, sn.AttemptCount, IsPermanentEvaluationException(db, ex), ex.Message));
            }
        }

        // Single transaction on the happy path following Tier 1 (users FOR SHARE) -> Tier 3 (scheduled_notifications ORDER BY id FOR UPDATE):
        // outbox rows + status updates commit together before metrics are emitted.
        if (healthyItems.Count > 0)
        {
            var tx = db.Database.IsRelational() && db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionAsync(ct)
                : null;
            try
            {
                if (db.Database.IsRelational())
                {
                    var batchUserIds = healthyItems.Select(x => x.UserId).Distinct().ToList();
                    var liveUsers = await db.AcquireUserRowLocksAsync(batchUserIds, exclusive: false, ct);
                    if (liveUsers.Count < batchUserIds.Count)
                    {
                        var deadItems = healthyItems.Where(x => !liveUsers.Contains(x.UserId)).ToList();
                        foreach (var dead in deadItems)
                        {
                            var deadSn = due.First(s => s.Id == dead.Id);
                            db.Detach(deadSn);
                            if (addedOutboxBySnId.TryGetValue(dead.Id, out var deadOutbox))
                            {
                                db.Detach(deadOutbox);
                                enqueued--;
                            }
                            healthyItems.Remove(dead);
                        }
                    }

                    if (healthyItems.Count > 0)
                    {
                        await db.LockScheduledNotificationIdsByIdsAsync(healthyItems.Select(x => x.Id).ToList(), ct);
                    }
                }

                if (healthyItems.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                }

                if (tx is not null)
                {
                    await tx.CommitAsync(ct);
                    await tx.DisposeAsync();
                    tx = null;
                }

                if (metrics is not null)
                {
                    foreach (var item in healthyItems)
                    {
                        metrics.RecordNotificationProcessed(ToSnakeType(item.Type), item.Outcome);
                    }
                }
            }
            catch (DbUpdateException ex)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    await tx.DisposeAsync();
                    tx = null;
                }

                // Discard all dirty/added batch entities immediately so poisoned references are never reused.
                db.ClearChangeTracker();

                var healthyIds = healthyItems.Select(x => x.Id).ToList();
                if (healthyIds.Count == 1 && !db.IsUniqueConstraintViolation(ex))
                {
                    var single = due.First(s => s.Id == healthyIds[0]);
                    var permanent = db.IsPermanentDataException(ex);
                    var exhausted = single.AttemptCount >= ScheduledNotification.MaxProcessingAttempts;
                    if (permanent || exhausted)
                    {
                        var reason = permanent ? "permanent_data_error" : "max_attempts_exceeded";
                        await DeadLetterScheduledNotificationAsync(single.Id, reason, ex.Message, now, ct);
                        enqueued = 0;
                    }
                    else
                    {
                        await HandleEvaluationFailuresAsync(evaluationFailures, now, ct);
                        logger.LogWarning(ex, "Due notification persistence failed for single item batch; lease recovery will retry");
                        throw;
                    }
                }
                else
                {
                    logger.LogWarning(ex, "Batch outbox persistence failed for {Count} notifications; falling back to isolated per-item processing", healthyIds.Count);
                    enqueued = await ProcessFallbackIndividuallyAsync(healthyIds, contextsByUser, prefsByUser, emailUserInfos, userShowsByPair, watchedPairs, now, ct);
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

        await HandleEvaluationFailuresAsync(evaluationFailures, now, ct);
        return enqueued;
    }

    private async Task HandleEvaluationFailuresAsync(List<EvaluationFailure> evaluationFailures, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var failure in evaluationFailures)
        {
            ct.ThrowIfCancellationRequested();
            if (failure.IsPermanent || failure.AttemptCount >= ScheduledNotification.MaxProcessingAttempts)
            {
                var reason = failure.IsPermanent ? "permanent_data_error" : "max_attempts_exceeded";
                await DeadLetterScheduledNotificationAsync(failure.Id, reason, failure.Error, now, ct);
            }
            else
            {
                logger.LogError(
                    "Evaluation failed transiently for scheduled notification {ScheduledNotificationId} (attempt {Attempt}/{Max}); lease recovery will retry: {Error}",
                    failure.Id, failure.AttemptCount, ScheduledNotification.MaxProcessingAttempts, failure.Error);
            }
        }
    }

    private static bool IsPermanentEvaluationException(IAppDbContext targetDb, Exception ex) =>
        targetDb.IsPermanentDataException(ex) ||
        ex is FormatException or ArgumentException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException;

    private sealed record EvaluatedNotificationItem(Guid Id, Guid UserId, NotificationType Type, string Outcome, bool Enqueued);
    private sealed record EvaluationFailure(Guid Id, int AttemptCount, bool IsPermanent, string Error);

    private async Task<int> ProcessFallbackIndividuallyAsync(
        IReadOnlyList<Guid> claimedIds,
        IReadOnlyDictionary<Guid, UserContext> contextsByUser,
        IReadOnlyDictionary<Guid, NotificationPreferences> prefsByUser,
        IReadOnlyDictionary<Guid, UserInfo> emailUserInfos,
        IReadOnlyDictionary<(Guid UserId, Guid ShowId), (TrackingStatus TrackingStatus, bool NotificationsMuted)> userShowsByPair,
        IReadOnlySet<(Guid UserId, Guid EpisodeId)> watchedPairs,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var enqueued = 0;
        foreach (var id in claimedIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (scopeFactory is not null)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var itemDb = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
                    var itemContexts = scope.ServiceProvider.GetRequiredService<UserContextLoader>();
                    enqueued += await ProcessOneFallbackItemAsync(itemDb, itemContexts, id, contextsByUser, prefsByUser, emailUserInfos, userShowsByPair, watchedPairs, now, ct);
                }
                else
                {
                    db.ClearChangeTracker();
                    enqueued += await ProcessOneFallbackItemAsync(db, contexts, id, contextsByUser, prefsByUser, emailUserInfos, userShowsByPair, watchedPairs, now, ct);
                    db.ClearChangeTracker();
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
                    db.ClearChangeTracker();
                }
                logger.LogError(ex, "Isolated per-item processing failed for scheduled notification {ScheduledNotificationId}; lease recovery will retry", id);
            }
        }
        return enqueued;
    }

    private async Task<int> ProcessOneFallbackItemAsync(
        IAppDbContext itemDb,
        UserContextLoader itemContexts,
        Guid scheduledNotificationId,
        IReadOnlyDictionary<Guid, UserContext> contextsByUser,
        IReadOnlyDictionary<Guid, NotificationPreferences> prefsByUser,
        IReadOnlyDictionary<Guid, UserInfo> emailUserInfos,
        IReadOnlyDictionary<(Guid UserId, Guid ShowId), (TrackingStatus TrackingStatus, bool NotificationsMuted)> userShowsByPair,
        IReadOnlySet<(Guid UserId, Guid EpisodeId)> watchedPairs,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var snMeta = await itemDb.ScheduledNotifications.AsNoTracking()
            .Where(s => s.Id == scheduledNotificationId)
            .Select(s => new { s.UserId, s.IdempotencyKey, s.NotificationType, s.AttemptCount })
            .FirstOrDefaultAsync(ct);
        if (snMeta is null)
        {
            return 0;
        }

        var idempotencyKey = snMeta.IdempotencyKey;
        var notificationType = snMeta.NotificationType;
        var attemptCount = snMeta.AttemptCount;

        NotificationOutboxMessage? outbox = null;
        var itemTx = itemDb.Database.IsRelational() && itemDb.Database.CurrentTransaction is null
            ? await itemDb.Database.BeginTransactionAsync(ct)
            : null;
        try
        {
            if (itemDb.Database.IsRelational())
            {
                if (!await itemDb.AcquireUserRowLockAsync(snMeta.UserId, exclusive: false, ct))
                {
                    if (itemTx is not null)
                    {
                        await itemTx.RollbackAsync(CancellationToken.None);
                        await itemTx.DisposeAsync();
                        itemTx = null;
                    }

                    itemDb.ClearChangeTracker();
                    return 0;
                }

                await itemDb.LockScheduledNotificationIdsByIdsAsync([scheduledNotificationId], ct);
            }

            var sn = await itemDb.ScheduledNotifications
                .Include(s => s.EpisodeRelease!).ThenInclude(r => r.Episode!).ThenInclude(e => e.Show!)
                .FirstOrDefaultAsync(s => s.Id == scheduledNotificationId, ct);
            if (sn is null)
            {
                if (itemTx is not null)
                {
                    await itemTx.RollbackAsync(CancellationToken.None);
                    await itemTx.DisposeAsync();
                    itemTx = null;
                }

                return 0;
            }

            attemptCount = sn.AttemptCount;
            var existsInOutbox = await itemDb.NotificationOutbox.AsNoTracking()
                .AnyAsync(o => o.ScheduledNotificationId == scheduledNotificationId || o.IdempotencyKey == idempotencyKey, ct);

            BeforeEvaluateItem?.Invoke(sn);
            var ctx = contextsByUser.TryGetValue(sn.UserId, out var cachedCtx)
                ? cachedCtx
                : await itemContexts.LoadAsync(sn.UserId, ct);

            var (outcome, builtOutbox) = EvaluateScheduledNotification(
                sn,
                ctx,
                prefsByUser.GetValueOrDefault(sn.UserId),
                emailUserInfos.GetValueOrDefault(sn.UserId),
                emailConfig,
                userShowsByPair,
                watchedPairs,
                existsInOutbox,
                now);
            outbox = builtOutbox;

            if (outbox is not null)
            {
                itemDb.NotificationOutbox.Add(outbox);
            }

            await itemDb.SaveChangesAsync(ct);
            if (itemTx is not null)
            {
                await itemTx.CommitAsync(ct);
                await itemTx.DisposeAsync();
                itemTx = null;
            }
            metrics?.RecordNotificationProcessed(ToSnakeType(notificationType), outcome);
            return outbox is not null ? 1 : 0;
        }
        catch (DbUpdateException ex) when (itemDb.IsUniqueConstraintViolation(ex) && outbox is not null)
        {
            if (itemTx is not null)
            {
                await itemTx.RollbackAsync(CancellationToken.None);
                await itemTx.DisposeAsync();
                itemTx = null;
            }

            itemDb.ClearChangeTracker();
            var confirmedOutbox = await itemDb.NotificationOutbox.AsNoTracking()
                .AnyAsync(o => o.ScheduledNotificationId == scheduledNotificationId || o.IdempotencyKey == idempotencyKey, ct);
            if (!confirmedOutbox)
            {
                logger.LogError(ex, "Unexpected unique constraint violation processing scheduled notification {ScheduledNotificationId}", scheduledNotificationId);
                return 0;
            }

            if (itemDb.Database.IsRelational())
            {
                await using var repairTx = await itemDb.Database.BeginTransactionAsync(ct);
                var userId = await itemDb.ScheduledNotifications.AsNoTracking()
                    .Where(s => s.Id == scheduledNotificationId)
                    .Select(s => (Guid?)s.UserId)
                    .FirstOrDefaultAsync(ct);
                if (userId is null || !await itemDb.AcquireUserRowLockAsync(userId.Value, exclusive: false, ct))
                {
                    await repairTx.RollbackAsync(CancellationToken.None);
                    return 0;
                }

                await itemDb.LockScheduledNotificationIdsByIdsAsync([scheduledNotificationId], ct);
                var retrySn = await itemDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == scheduledNotificationId, ct);
                if (retrySn is null)
                {
                    await repairTx.RollbackAsync(CancellationToken.None);
                    return 0;
                }

                if (retrySn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
                {
                    retrySn.MarkEnqueued(now);
                    await itemDb.SaveChangesAsync(ct);
                }

                await repairTx.CommitAsync(ct);
            }
            else
            {
                var retrySn = await itemDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == scheduledNotificationId, ct);
                if (retrySn is null)
                {
                    return 0;
                }

                // Guard against overwriting Sent/Cancelled/Skipped if OutboxDispatcher finished concurrently.
                if (retrySn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
                {
                    retrySn.MarkEnqueued(now);
                    await itemDb.SaveChangesAsync(ct);
                }
            }
            metrics?.RecordNotificationProcessed(ToSnakeType(notificationType), "enqueued");
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (itemTx is not null)
            {
                await itemTx.RollbackAsync(CancellationToken.None);
                await itemTx.DisposeAsync();
                itemTx = null;
            }
            throw;
        }
        catch (Exception ex)
        {
            if (itemTx is not null)
            {
                await itemTx.RollbackAsync(CancellationToken.None);
                await itemTx.DisposeAsync();
                itemTx = null;
            }

            itemDb.ClearChangeTracker();
            var permanent = IsPermanentEvaluationException(itemDb, ex);
            var exhausted = attemptCount >= ScheduledNotification.MaxProcessingAttempts;
            if (permanent || exhausted)
            {
                var reason = permanent ? "permanent_data_error" : "max_attempts_exceeded";
                await PersistScheduledFailureAsync(itemDb, scheduledNotificationId, reason, ex.Message, now, ct);
                return 0;
            }

            logger.LogError(ex, "Isolated per-item processing failed for scheduled notification {ScheduledNotificationId} (attempt {Attempt}/{Max}); lease recovery will retry",
                scheduledNotificationId, attemptCount, ScheduledNotification.MaxProcessingAttempts);
            return 0;
        }
        finally
        {
            if (itemTx is not null)
            {
                await itemTx.DisposeAsync();
            }
        }
    }

    private async Task DeadLetterScheduledNotificationAsync(
        Guid scheduledNotificationId,
        string reason,
        string error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        try
        {
            if (scopeFactory is not null)
            {
                await using var errScope = scopeFactory.CreateAsyncScope();
                var errDb = errScope.ServiceProvider.GetRequiredService<IAppDbContext>();
                await PersistScheduledFailureAsync(errDb, scheduledNotificationId, reason, error, now, ct);
            }
            else
            {
                db.ClearChangeTracker();
                await PersistScheduledFailureAsync(db, scheduledNotificationId, reason, error, now, ct);
                db.ClearChangeTracker();
            }
        }
        catch (Exception persistEx) when (persistEx is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (scopeFactory is null)
            {
                db.ClearChangeTracker();
            }
            logger.LogWarning(persistEx, "Failed to dead-letter scheduled notification {ScheduledNotificationId}", scheduledNotificationId);
        }
    }

    private async Task PersistScheduledFailureAsync(
        IAppDbContext errDb,
        Guid scheduledNotificationId,
        string reason,
        string error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (errDb.Database.IsRelational())
        {
            var meta = await errDb.ScheduledNotifications.AsNoTracking()
                .Where(s => s.Id == scheduledNotificationId)
                .Select(s => new { s.UserId, s.Status })
                .FirstOrDefaultAsync(ct);
            if (meta is null || meta.Status is not (ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued))
            {
                return;
            }

            await using var tx = await errDb.Database.BeginTransactionAsync(ct);
            if (!await errDb.AcquireUserRowLockAsync(meta.UserId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return;
            }

            await errDb.LockScheduledNotificationIdsByIdsAsync([scheduledNotificationId], ct);
            var lockedSn = await errDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == scheduledNotificationId, ct);
            if (lockedSn is null || lockedSn.Status is not (ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return;
            }

            lockedSn.MarkFailed(reason, error, now);
            await errDb.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            metrics?.RecordNotificationProcessed(ToSnakeType(lockedSn.NotificationType), "dead_lettered");
            logger.LogError(
                "Dead-lettered scheduled notification {ScheduledNotificationId} ({Reason}): {Error}",
                scheduledNotificationId, reason, lockedSn.LastError);
            return;
        }

        var sn = await errDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == scheduledNotificationId, ct);
        if (sn is null || sn.Status is not (ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued))
        {
            return;
        }

        sn.MarkFailed(reason, error, now);
        await errDb.SaveChangesAsync(ct);
        metrics?.RecordNotificationProcessed(ToSnakeType(sn.NotificationType), "dead_lettered");
        logger.LogError(
            "Dead-lettered scheduled notification {ScheduledNotificationId} ({Reason}): {Error}",
            scheduledNotificationId, reason, sn.LastError);
    }

    private static (string Outcome, NotificationOutboxMessage? Outbox) EvaluateScheduledNotification(
        ScheduledNotification sn,
        UserContext ctx,
        NotificationPreferences? prefs,
        UserInfo? emailUserInfo,
        IEmailNotificationConfig? emailConfig,
        IReadOnlyDictionary<(Guid UserId, Guid ShowId), (TrackingStatus TrackingStatus, bool NotificationsMuted)> userShowsByPair,
        IReadOnlySet<(Guid UserId, Guid EpisodeId)> watchedPairs,
        bool existsInOutbox,
        DateTimeOffset now)
    {
        if (sn.EpisodeRelease?.Episode?.Show is null)
        {
            throw new InvalidDataException($"Scheduled notification {sn.Id} is missing release, episode, or show metadata.");
        }

        var release = sn.EpisodeRelease;
        var episode = release.Episode;
        var show = episode.Show;

        if (!userShowsByPair.TryGetValue((sn.UserId, show.Id), out var userShow))
        {
            sn.Cancel(ShowNotificationPolicy.ReasonUnfollowed, now);
            return ("cancelled", null);
        }
        if (ShowNotificationPolicy.GetSuppressionReason(userShow.TrackingStatus, userShow.NotificationsMuted) is { } showSuppression)
        {
            sn.Cancel(showSuppression, now);
            return ("cancelled", null);
        }
        if (prefs is { Enabled: false })
        {
            sn.Cancel(ShowNotificationPolicy.ReasonNotificationsDisabled, now);
            return ("cancelled", null);
        }
        if (sn.Channel == NotificationChannel.Email)
        {
            if (prefs?.EmailUnsubscribedAt is not null)
            {
                sn.Cancel(ShowNotificationPolicy.ReasonEmailUnsubscribed, now);
                return ("cancelled", null);
            }
            if (prefs?.EmailDeliverySuppressedAt is not null)
            {
                sn.Cancel(ShowNotificationPolicy.ReasonEmailSuppressed, now);
                return ("cancelled", null);
            }
            if (emailConfig?.RequireVerifiedEmail == true && emailUserInfo is { EmailConfirmed: false })
            {
                sn.Cancel(ShowNotificationPolicy.ReasonEmailUnverified, now);
                return ("cancelled", null);
            }
            if (sn.NotificationType is NotificationType.Aired or NotificationType.ReleaseChanged &&
                (prefs is null || !prefs.PreferredChannels.Contains(NotificationChannel.Email)))
            {
                sn.Cancel(ShowNotificationPolicy.ReasonEmailDisabled, now);
                return ("cancelled", null);
            }
        }
        if (sn.NotificationType is NotificationType.UpcomingReminder or NotificationType.Aired &&
            watchedPairs.Contains((sn.UserId, episode.Id)))
        {
            sn.Skip(ShowNotificationPolicy.ReasonAlreadyWatched, now);
            return ("skipped", null);
        }

        if (sn.NotificationType == NotificationType.UpcomingReminder)
        {
            if (release.ScheduledAtUtc != sn.ReleaseScheduledAtUtc)
            {
                sn.Cancel("release_changed", now);
                return ("cancelled", null);
            }
            if (release.ScheduledAtUtc <= now)
            {
                sn.Skip("release_passed", now);
                return ("skipped", null);
            }
            if (release.Status is not (ReleaseStatus.Scheduled or ReleaseStatus.Delayed))
            {
                sn.Skip("release_not_scheduled", now);
                return ("skipped", null);
            }
        }
        else if (ctx.QuietHours is { } qh && qh.Contains(TimeOnly.FromDateTime(TimeZones.ToLocal(now, ctx.TimeZone))))
        {
            sn.Defer(qh.DeferToEnd(now, ctx.TimeZone), now);
            return ("deferred", null);
        }

        if (existsInOutbox)
        {
            sn.MarkEnqueued(now);
            return ("enqueued", null);
        }

        var payload = NotificationComposer.Compose(sn.NotificationType, ctx.Language, show, episode, release, ctx.TimeZone, sn.OffsetMinutes);
        var outbox = new NotificationOutboxMessage
        {
            UserId = sn.UserId,
            ScheduledNotificationId = sn.Id,
            EpisodeReleaseId = release.Id,
            ShowId = show.Id,
            NotificationType = sn.NotificationType,
            Channel = sn.Channel,
            Payload = payload.Serialize(),
            IdempotencyKey = sn.IdempotencyKey,
            NextAttemptAt = now,
            CreatedAt = now,
        };
        sn.MarkEnqueued(now);
        return ("enqueued", outbox);
    }

    private static string ToSnakeType(NotificationType type) => type switch
    {
        NotificationType.UpcomingReminder => "upcoming_reminder",
        NotificationType.Aired => "aired",
        NotificationType.ReleaseChanged => "release_changed",
        NotificationType.Test => "test",
        _ => "unknown",
    };

    /// <summary>Enqueues a test notification directly into the outbox.</summary>
    public static NotificationOutboxMessage CreateTest(Guid userId, string language, NotificationChannel channel, DateTimeOffset now) => new()
    {
        UserId = userId,
        NotificationType = NotificationType.Test,
        Channel = channel,
        Payload = NotificationComposer.Test(language).Serialize(),
        IdempotencyKey = NotificationKeys.Test(userId, Guid.NewGuid()),
        NextAttemptAt = now,
        CreatedAt = now,
    };
}

/// <summary>Delivers outbox messages through all applicable channels with retries and idempotency.</summary>
public sealed class OutboxDispatcher(
    IAppDbContext db,
    IOutboxStore store,
    IEnumerable<INotificationChannel> channels,
    TimeProvider clock,
    ILogger<OutboxDispatcher> logger,
    EpisodeAlertMetrics? metrics = null,
    IServiceScopeFactory? scopeFactory = null,
    TimeSpan? batchTimeBudget = null)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LeaseSafetyMargin = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultBatchTimeBudget = TimeSpan.FromSeconds(20);

    private readonly TimeSpan _batchTimeBudget = batchTimeBudget is { } budget && budget > TimeSpan.Zero
        ? budget
        : DefaultBatchTimeBudget;

    public Task<int> DispatchAsync(int batchSize, CancellationToken ct) =>
        DispatchAsync(batchSize, null, ct);

    public async Task<int> DispatchAsync(int batchSize, TimeSpan? batchTimeBudgetOverride, CancellationToken ct)
    {
        var claimStartedAt = clock.GetUtcNow();
        var ids = await store.ClaimBatchAsync(batchSize, Lease, ct);
        if (ids.Count == 0)
        {
            return 0;
        }

        var claimFinishedAt = clock.GetUtcNow();
        var leaseExpiry = claimStartedAt.Add(Lease);
        var maxExpectedLeaseExpiry = claimFinishedAt.Add(Lease).AddSeconds(1);
        var hardLeaseCutoff = leaseExpiry.Subtract(LeaseSafetyMargin);
        var effectiveBudget = batchTimeBudgetOverride is { } overrideBudget && overrideBudget > TimeSpan.Zero
            ? overrideBudget
            : _batchTimeBudget;
        var softStopAt = claimStartedAt.Add(effectiveBudget);
        var effectiveCutoff = softStopAt <= hardLeaseCutoff ? softStopAt : hardLeaseCutoff;

        var processed = 0;
        var index = 0;
        try
        {
            for (; index < ids.Count; index++)
            {
                var loopNow = clock.GetUtcNow();
                if (ct.IsCancellationRequested || loopNow >= effectiveCutoff)
                {
                    logger.LogWarning(
                        "Stopping outbox batch early after {Processed}/{Total} messages (cancelled={Cancelled}, now={Now}, cutoff={Cutoff}); releasing remaining claims",
                        index, ids.Count, ct.IsCancellationRequested, loopNow, effectiveCutoff);
                    break;
                }

                var remainingUntilLeaseCutoff = hardLeaseCutoff - loopNow;
                if (remainingUntilLeaseCutoff <= TimeSpan.Zero)
                {
                    break;
                }

                var id = ids[index];
                using var leaseBudgetCts = new CancellationTokenSource(remainingUntilLeaseCutoff, clock);
                using var itemDispatchCts = CancellationTokenSource.CreateLinkedTokenSource(ct, leaseBudgetCts.Token);

                try
                {
                    if (scopeFactory is not null)
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var itemDb = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
                        var itemChannels = scope.ServiceProvider.GetServices<INotificationChannel>();
                        await DispatchOneAsync(itemDb, itemChannels, id, maxExpectedLeaseExpiry, itemDispatchCts.Token, ct);
                    }
                    else
                    {
                        db.ClearChangeTracker();
                        await DispatchOneAsync(db, channels, id, maxExpectedLeaseExpiry, itemDispatchCts.Token, ct);
                    }
                    processed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (scopeFactory is null)
                    {
                        // Safe fallback when constructed without DI scope factory: loop holds only Guid IDs.
                        db.ClearChangeTracker();
                    }
                    logger.LogError(ex, "Unexpected failure dispatching outbox message {OutboxId}", id);
                    await RecordPoisonFailureAsync(id, maxExpectedLeaseExpiry, ex, ct);
                }
            }
        }
        finally
        {
            if (index < ids.Count && clock.GetUtcNow() < maxExpectedLeaseExpiry)
            {
                var remaining = ids.Skip(index).ToArray();
                try
                {
                    using var releaseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await store.ReleaseClaimsAsync(remaining, maxExpectedLeaseExpiry, releaseCts.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Failed to release {Count} remaining outbox claims", remaining.Length);
                }
                catch (OperationCanceledException ex)
                {
                    logger.LogWarning(ex, "Timed out releasing {Count} remaining outbox claims", remaining.Length);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        return processed;
    }

    private async Task RecordPoisonFailureAsync(Guid outboxId, DateTimeOffset expectedLeaseExpiry, Exception failure, CancellationToken ct)
    {
        try
        {
            if (scopeFactory is not null)
            {
                await using var errScope = scopeFactory.CreateAsyncScope();
                var errDb = errScope.ServiceProvider.GetRequiredService<IAppDbContext>();
                await PersistPoisonFailureAsync(errDb, outboxId, expectedLeaseExpiry, failure, ct);
            }
            else
            {
                db.ClearChangeTracker();
                await PersistPoisonFailureAsync(db, outboxId, expectedLeaseExpiry, failure, ct);
                db.ClearChangeTracker();
            }
        }
        catch (Exception persistEx) when (persistEx is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (scopeFactory is null)
            {
                db.ClearChangeTracker();
            }
            logger.LogWarning(persistEx, "Failed to record retry backoff for outbox message {OutboxId}", outboxId);
        }
    }

    private async Task PersistPoisonFailureAsync(
        IAppDbContext errDb,
        Guid outboxId,
        DateTimeOffset expectedLeaseExpiry,
        Exception failure,
        CancellationToken ct)
    {
        NotificationOutboxMessage? msg;
        if (errDb.Database.IsRelational())
        {
            var meta = await errDb.NotificationOutbox.AsNoTracking()
                .Where(m => m.Id == outboxId)
                .Select(m => new { m.UserId, m.Status, m.RetryCount, m.NextAttemptAt })
                .FirstOrDefaultAsync(ct);
            if (meta is null || !IsLeaseOwned(meta.Status, meta.RetryCount, meta.NextAttemptAt, expectedLeaseExpiry))
            {
                return;
            }

            await using var tx = await errDb.Database.BeginTransactionAsync(ct);
            if (!await errDb.AcquireUserRowLockAsync(meta.UserId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return;
            }

            await errDb.LockOutboxIdsByIdsAsync([outboxId], ct);
            msg = await errDb.NotificationOutbox.FirstOrDefaultAsync(m => m.Id == outboxId, ct);
            if (msg is null || !IsLeaseOwned(msg.Status, msg.RetryCount, msg.NextAttemptAt, expectedLeaseExpiry))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return;
            }

            var nowRel = clock.GetUtcNow();
            var retryScheduledRel = msg.ScheduleRetry(failure.Message, nowRel);
            if (!retryScheduledRel && msg.ScheduledNotificationId is { } relSnId)
            {
                await errDb.LockScheduledNotificationIdsByIdsAsync([relSnId], ct);
                var sn = await errDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == relSnId, ct);
                if (sn is not null && sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
                {
                    sn.MarkFailed("outbox_failed", msg.LastError, nowRel);
                }
            }

            await errDb.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            metrics?.RecordOutboxMessageOutcome(ToSnakeChannel(msg.Channel), retryScheduledRel ? "retry_scheduled" : "dead_lettered");
            return;
        }

        msg = await errDb.NotificationOutbox.FirstOrDefaultAsync(m => m.Id == outboxId, ct);
        if (msg is null || !IsLeaseOwned(msg.Status, msg.RetryCount, msg.NextAttemptAt, expectedLeaseExpiry))
        {
            return;
        }

        var now = clock.GetUtcNow();
        var retryScheduled = msg.ScheduleRetry(failure.Message, now);
        if (!retryScheduled && msg.ScheduledNotificationId is { } snId)
        {
            var sn = await errDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == snId, ct);
            if (sn is not null && sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
            {
                sn.MarkFailed("outbox_failed", msg.LastError, now);
            }
        }

        await errDb.SaveChangesAsync(ct);
        metrics?.RecordOutboxMessageOutcome(ToSnakeChannel(msg.Channel), retryScheduled ? "retry_scheduled" : "dead_lettered");
    }

    private async Task DispatchOneAsync(
        IAppDbContext itemDb,
        IEnumerable<INotificationChannel> itemChannels,
        Guid id,
        DateTimeOffset expectedLeaseExpiry,
        CancellationToken dispatchCt,
        CancellationToken callerCt)
    {
        var now = clock.GetUtcNow();
        var isRelational = itemDb.Database.IsRelational();
        var message = isRelational
            ? await itemDb.NotificationOutbox.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, callerCt)
            : await itemDb.NotificationOutbox.FirstOrDefaultAsync(m => m.Id == id, callerCt);
        if (message is null || message.Status is OutboxStatus.Processed or OutboxStatus.Failed)
        {
            return;
        }
        if (!IsLeaseOwned(message.Status, message.RetryCount, message.NextAttemptAt, expectedLeaseExpiry))
        {
            logger.LogWarning(
                "Skipping outbox {OutboxId} because its lease was superseded (Status={Status}, NextAttemptAt={NextAttemptAt}, expected<={ExpectedLeaseExpiry})",
                message.Id, message.Status, message.NextAttemptAt, expectedLeaseExpiry);
            return;
        }

        var claimedSnapshot = (message.Status, message.RetryCount, message.NextAttemptAt);

        var payload = NotificationPayload.Deserialize(message.Payload);
        var history = (await itemDb.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == id)
            .Select(h => new HistorySummary(h.Channel, h.DeviceId, h.DeliveryStatus, h.Error)).ToListAsync(callerCt));

        // Re-check show & notification eligibility on EVERY dispatch attempt (including retries after partial delivery)
        // as close as practical to channel delivery. Existing successful delivery history is always preserved.
        if (message.ShowId is { } showId)
        {
            var suppressionReason = await CheckOutboxSuppressionAsync(itemDb, message, showId, callerCt);
            if (suppressionReason is not null)
            {
                if (isRelational)
                {
                    await using var suppressTx = await itemDb.Database.BeginTransactionAsync(callerCt);
                    if (!await itemDb.AcquireUserRowLockAsync(message.UserId, exclusive: false, callerCt))
                    {
                        await suppressTx.RollbackAsync(CancellationToken.None);
                        return;
                    }

                    await itemDb.LockOutboxIdsByIdsAsync([id], callerCt);
                    var trackedMsg = await itemDb.NotificationOutbox.FirstOrDefaultAsync(m => m.Id == id, callerCt);
                    if (trackedMsg is null || !IsLeaseOwned(trackedMsg.Status, trackedMsg.RetryCount, trackedMsg.NextAttemptAt, expectedLeaseExpiry, claimedSnapshot))
                    {
                        await suppressTx.RollbackAsync(CancellationToken.None);
                        return;
                    }

                    ApplyOutboxSuppression(trackedMsg, suppressionReason, now);
                    if (trackedMsg.ScheduledNotificationId is { } suppressedSnId)
                    {
                        await itemDb.LockScheduledNotificationIdsByIdsAsync([suppressedSnId], callerCt);
                        var suppressedSn = await itemDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == suppressedSnId, callerCt);
                        ApplySuppressedScheduledNotification(suppressedSn, history, suppressionReason, now);
                    }

                    await itemDb.SaveChangesAsync(callerCt);
                    await suppressTx.CommitAsync(callerCt);
                }
                else
                {
                    ApplyOutboxSuppression(message, suppressionReason, now);
                    if (message.ScheduledNotificationId is { } suppressedSnId)
                    {
                        var suppressedSn = await itemDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == suppressedSnId, callerCt);
                        ApplySuppressedScheduledNotification(suppressedSn, history, suppressionReason, now);
                    }

                    await itemDb.SaveChangesAsync(callerCt);
                }

                metrics?.RecordOutboxMessageOutcome(ToSnakeChannel(message.Channel), "suppressed");
                logger.LogInformation("Outbox {OutboxId} {Type} suppressed due to {Reason}", message.Id, message.NotificationType, suppressionReason);
                return;
            }
        }

        // In-app is always delivered; web push additionally when requested.
        var targets = new List<NotificationChannel> { NotificationChannel.InApp };
        if (message.Channel == NotificationChannel.WebPush)
        {
            targets.Add(NotificationChannel.WebPush);
        }

        var transientErrors = new List<string>();
        foreach (var target in targets)
        {
            var channel = itemChannels.FirstOrDefault(c => c.Channel == target);
            if (channel is null)
            {
                continue;
            }
            // Skip all devices already finalized (delivered or permanently failed/expired) for this outbox message.
            var finalized = history.Where(h => h.Channel == target)
                .Select(h => h.DeviceId ?? Guid.Empty).ToHashSet();
            if (target == NotificationChannel.InApp && finalized.Contains(Guid.Empty))
            {
                continue;
            }

            await using var enumerator = channel.DeliverAsync(message, payload, finalized, dispatchCt).GetAsyncEnumerator(dispatchCt);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !callerCt.IsCancellationRequested)
                {
                    transientErrors.Add($"{target}: {ex.Message}");
                    break;
                }

                if (!hasNext)
                {
                    break;
                }

                var r = enumerator.Current;
                if (r.IsTransientFailure)
                {
                    transientErrors.Add($"{target}: {r.Error}");
                    continue;
                }
                var exists = history.Any(h => h.Channel == target && h.DeviceId == r.DeviceId);
                if (exists)
                {
                    continue;
                }
                var entry = new NotificationHistoryEntry
                {
                    UserId = message.UserId,
                    OutboxId = message.Id,
                    EpisodeReleaseId = message.EpisodeReleaseId,
                    ShowId = message.ShowId,
                    NotificationType = message.NotificationType,
                    Channel = target,
                    DeviceId = r.DeviceId,
                    Title = TruncateRequired(payload.Title, NotificationComposer.MaxTitleLength, "EpisodeAlert"),
                    Body = TruncateOptional(payload.Body, NotificationComposer.MaxBodyLength),
                    Url = payload.Url is null ? null : NotificationOutboxMessage.SafeTruncate(payload.Url, 1000),
                    SentAt = now,
                    DeliveryStatus = r.Status,
                    Error = r.Error is null ? null : NotificationOutboxMessage.SafeTruncate(r.Error, 2000),
                    // Push-only rows are not shown in the feed; mark them read so unread counts stay meaningful.
                    ReadAt = target == NotificationChannel.InApp ? null : now,
                };
                // Persist each device/target outcome immediately under Tier 1 user lock so concurrent DeleteAccount
                // never collides with 23503 FK violations and a crash before the next device never causes duplicates.
                var historyTx = isRelational
                    ? await itemDb.Database.BeginTransactionAsync(CancellationToken.None)
                    : null;
                try
                {
                    if (isRelational && !await itemDb.AcquireUserRowLockAsync(message.UserId, exclusive: false, CancellationToken.None))
                    {
                        await historyTx!.RollbackAsync(CancellationToken.None);
                        await historyTx.DisposeAsync();
                        historyTx = null;
                        return;
                    }

                    itemDb.NotificationHistory.Add(entry);
                    await itemDb.SaveChangesAsync(CancellationToken.None);
                    if (historyTx is not null)
                    {
                        await historyTx.CommitAsync(CancellationToken.None);
                        await historyTx.DisposeAsync();
                        historyTx = null;
                    }
                }
                catch (DbUpdateException dbEx) when (itemDb.IsUniqueConstraintViolation(dbEx))
                {
                    if (historyTx is not null)
                    {
                        await historyTx.RollbackAsync(CancellationToken.None);
                        await historyTx.DisposeAsync();
                        historyTx = null;
                    }
                    itemDb.Detach(entry);
                    var existing = await itemDb.NotificationHistory.AsNoTracking()
                        .Where(h => h.OutboxId == message.Id && h.Channel == target && h.DeviceId == r.DeviceId)
                        .Select(h => new HistorySummary(h.Channel, h.DeviceId, h.DeliveryStatus, h.Error))
                        .FirstOrDefaultAsync(callerCt);
                    if (existing is null)
                    {
                        throw;
                    }
                    history.Add(existing);
                    continue;
                }
                catch (DbUpdateException)
                {
                    if (historyTx is not null)
                    {
                        await historyTx.RollbackAsync(CancellationToken.None);
                        await historyTx.DisposeAsync();
                        historyTx = null;
                    }
                    itemDb.Detach(entry);
                    throw;
                }
                finally
                {
                    if (historyTx is not null)
                    {
                        await historyTx.DisposeAsync();
                    }
                }
                history.Add(new HistorySummary(target, r.DeviceId, r.Status, entry.Error));
                metrics?.RecordOutboxDeliveryOutcome(ToSnakeChannel(target), ToSnakeDeliveryStatus(r.Status));
            }
        }

        if (isRelational)
        {
            await using var finalTx = await itemDb.Database.BeginTransactionAsync(callerCt);
            if (!await itemDb.AcquireUserRowLockAsync(message.UserId, exclusive: false, callerCt))
            {
                await finalTx.RollbackAsync(CancellationToken.None);
                return;
            }

            await itemDb.LockOutboxIdsByIdsAsync([id], callerCt);
            var trackedMessage = await itemDb.NotificationOutbox.FirstOrDefaultAsync(m => m.Id == id, callerCt);
            if (trackedMessage is null || !IsLeaseOwned(trackedMessage.Status, trackedMessage.RetryCount, trackedMessage.NextAttemptAt, expectedLeaseExpiry, claimedSnapshot))
            {
                await finalTx.RollbackAsync(CancellationToken.None);
                return;
            }

            ScheduledNotification? sn = null;
            if (trackedMessage.ScheduledNotificationId is { } snId)
            {
                await itemDb.LockScheduledNotificationIdsByIdsAsync([snId], callerCt);
                sn = await itemDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == snId, callerCt);
            }

            var retryScheduledRel = ApplyFinalOutboxState(trackedMessage, sn, history, transientErrors, now);
            await itemDb.SaveChangesAsync(callerCt);
            await finalTx.CommitAsync(callerCt);
            EmitOutboxOutcomeMetrics(trackedMessage, retryScheduledRel);
            return;
        }

        if (!IsLeaseOwned(message.Status, message.RetryCount, message.NextAttemptAt, expectedLeaseExpiry, claimedSnapshot))
        {
            return;
        }

        ScheduledNotification? inMemSn = message.ScheduledNotificationId is { } inMemSnId
            ? await itemDb.ScheduledNotifications.FirstOrDefaultAsync(s => s.Id == inMemSnId, callerCt)
            : null;

        var retryScheduled = ApplyFinalOutboxState(message, inMemSn, history, transientErrors, now);
        await itemDb.SaveChangesAsync(callerCt);
        EmitOutboxOutcomeMetrics(message, retryScheduled);
    }

    private bool IsLeaseOwned(
        OutboxStatus status,
        int retryCount,
        DateTimeOffset nextAttemptAt,
        DateTimeOffset expectedLeaseExpiry,
        (OutboxStatus Status, int RetryCount, DateTimeOffset NextAttemptAt)? claimedSnapshot = null)
    {
        if (status is OutboxStatus.Processed or OutboxStatus.Failed)
        {
            return false;
        }

        if (store.ClaimsSetProcessingStatus && status != OutboxStatus.Processing)
        {
            return false;
        }

        if (nextAttemptAt > expectedLeaseExpiry)
        {
            return false;
        }

        if (claimedSnapshot is { } snapshot &&
            (status != snapshot.Status || retryCount != snapshot.RetryCount || nextAttemptAt != snapshot.NextAttemptAt))
        {
            return false;
        }

        return true;
    }

    private static void ApplyOutboxSuppression(NotificationOutboxMessage outbox, string suppressionReason, DateTimeOffset now)
    {
        outbox.Status = OutboxStatus.Processed;
        outbox.ProcessedAt = now;
        outbox.LastError = TruncateError($"Suppressed ({suppressionReason})");
    }

    private static void ApplySuppressedScheduledNotification(
        ScheduledNotification? suppressedSn,
        List<HistorySummary> history,
        string suppressionReason,
        DateTimeOffset now)
    {
        if (suppressedSn is null)
        {
            return;
        }

        var hadDelivered = history.Any(h => h.DeliveryStatus == DeliveryStatus.Delivered);
        if (hadDelivered)
        {
            suppressedSn.Status = ScheduledNotificationStatus.Sent;
            suppressedSn.CancelReason = suppressionReason;
            suppressedSn.ProcessedAt = now;
            suppressedSn.UpdatedAt = now;
        }
        else if (suppressionReason == ShowNotificationPolicy.ReasonAlreadyWatched)
        {
            suppressedSn.Skip(suppressionReason, now);
        }
        else
        {
            suppressedSn.Cancel(suppressionReason, now);
        }
    }

    private bool ApplyFinalOutboxState(
        NotificationOutboxMessage message,
        ScheduledNotification? sn,
        List<HistorySummary> history,
        List<string> transientErrors,
        DateTimeOffset now)
    {
        var retryScheduled = false;
        if (transientErrors.Count > 0 && message.ScheduleRetry(string.Join("; ", transientErrors), now))
        {
            retryScheduled = true;
            logger.LogWarning("Outbox {OutboxId} transient failure, retry {Retry} at {Next}", message.Id, message.RetryCount, message.NextAttemptAt);
            return retryScheduled;
        }

        var inAppDelivered = history.Any(h => h.Channel == NotificationChannel.InApp && h.DeliveryStatus == DeliveryStatus.Delivered);
        var webPushOutcomes = history.Where(h => h.Channel == NotificationChannel.WebPush).ToList();
        var webPushDelivered = webPushOutcomes.Any(h => h.DeliveryStatus == DeliveryStatus.Delivered);
        var webPushFailures = webPushOutcomes
            .Where(h => h.DeliveryStatus != DeliveryStatus.Delivered)
            .Select(h => $"{h.DeliveryStatus}: {h.Error ?? "failed"}")
            .ToList();
        var inAppFailures = history
            .Where(h => h.Channel == NotificationChannel.InApp && h.DeliveryStatus != DeliveryStatus.Delivered)
            .Select(h => $"InApp {h.DeliveryStatus}: {h.Error ?? "failed"}")
            .ToList();

        if (message.Status != OutboxStatus.Failed)
        {
            if (message.Channel == NotificationChannel.WebPush)
            {
                if (webPushOutcomes.Count > 0 && !webPushDelivered)
                {
                    // Requested WebPush channel failed permanently on all devices: do NOT allow InApp success to mask it.
                    message.Status = OutboxStatus.Failed;
                    message.LastError = TruncateError(string.Join("; ", webPushFailures));
                }
                else if (!inAppDelivered && !webPushDelivered)
                {
                    message.Status = OutboxStatus.Failed;
                    message.LastError = TruncateError(string.Join("; ", inAppFailures.Concat(webPushFailures)));
                }
                else
                {
                    message.Status = OutboxStatus.Processed;
                    if (webPushFailures.Count > 0)
                    {
                        // Partial WebPush delivery: at least one device succeeded while others failed permanently.
                        message.LastError = TruncateError($"Partial delivery: {string.Join("; ", webPushFailures)}");
                    }
                }
            }
            else
            {
                if (inAppDelivered)
                {
                    message.Status = OutboxStatus.Processed;
                }
                else
                {
                    message.Status = OutboxStatus.Failed;
                    message.LastError = TruncateError(string.Join("; ", inAppFailures));
                }
            }
            message.ProcessedAt = now;
        }

        if (sn is not null)
        {
            if (message.Status == OutboxStatus.Failed)
            {
                sn.MarkFailed("outbox_failed", message.LastError, now);
            }
            else
            {
                sn.Status = ScheduledNotificationStatus.Sent;
                sn.ProcessedAt = now;
                sn.UpdatedAt = now;
            }
        }

        logger.LogInformation("Outbox {OutboxId} {Type} processed with status {Status}", message.Id, message.NotificationType, message.Status);
        return retryScheduled;
    }

    private void EmitOutboxOutcomeMetrics(NotificationOutboxMessage message, bool retryScheduled)
    {
        if (retryScheduled)
        {
            metrics?.RecordOutboxMessageOutcome(ToSnakeChannel(message.Channel), "retry_scheduled");
        }
        else if (message.Status == OutboxStatus.Failed)
        {
            metrics?.RecordOutboxMessageOutcome(ToSnakeChannel(message.Channel), "dead_lettered");
        }
        else if (message.Status == OutboxStatus.Processed)
        {
            metrics?.RecordOutboxMessageOutcome(ToSnakeChannel(message.Channel), "processed");
        }
    }

    private static string ToSnakeChannel(NotificationChannel channel) => channel switch
    {
        NotificationChannel.InApp => "in_app",
        NotificationChannel.WebPush => "web_push",
        NotificationChannel.Email => "email",
        _ => "unknown",
    };

    private static string ToSnakeDeliveryStatus(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Delivered => "delivered",
        DeliveryStatus.Failed => "failed",
        DeliveryStatus.ExpiredSubscription => "expired_subscription",
        _ => "unknown",
    };

    private static async Task<string?> CheckOutboxSuppressionAsync(IAppDbContext itemDb, NotificationOutboxMessage message, Guid showId, CancellationToken ct)
    {
        var userShow = await itemDb.UserShows.AsNoTracking()
            .Where(us => us.UserId == message.UserId && us.ShowId == showId)
            .Select(us => new { us.TrackingStatus, us.NotificationsMuted })
            .FirstOrDefaultAsync(ct);

        if (userShow is null)
        {
            return ShowNotificationPolicy.ReasonUnfollowed;
        }

        if (ShowNotificationPolicy.GetSuppressionReason(userShow.TrackingStatus, userShow.NotificationsMuted) is { } showSuppression)
        {
            return showSuppression;
        }

        var prefsEnabled = await itemDb.NotificationPreferences.AsNoTracking()
            .Where(p => p.UserId == message.UserId)
            .Select(p => (bool?)p.Enabled)
            .FirstOrDefaultAsync(ct);

        if (prefsEnabled is false)
        {
            return ShowNotificationPolicy.ReasonNotificationsDisabled;
        }

        if (message.NotificationType is NotificationType.UpcomingReminder or NotificationType.Aired &&
            message.EpisodeReleaseId is { } releaseId)
        {
            var isWatched = await itemDb.EpisodeReleases.AsNoTracking()
                .Where(r => r.Id == releaseId)
                .AnyAsync(r => itemDb.UserEpisodeProgress.Any(p => p.UserId == message.UserId && p.IsWatched && p.EpisodeId == r.EpisodeId), ct);
            if (isWatched)
            {
                return ShowNotificationPolicy.ReasonAlreadyWatched;
            }
        }

        return null;
    }

    private static string? TruncateError(string error) =>
        string.IsNullOrWhiteSpace(error) ? null : NotificationOutboxMessage.SafeTruncate(error, 2000);

    private static string TruncateRequired(string? value, int maxLength, string fallback)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? fallback : value;
        return NotificationOutboxMessage.SafeTruncate(normalized, maxLength);
    }

    private static string TruncateOptional(string? value, int maxLength)
    {
        var normalized = value ?? string.Empty;
        return NotificationOutboxMessage.SafeTruncate(normalized, maxLength);
    }

    private sealed record HistorySummary(NotificationChannel Channel, Guid? DeviceId, DeliveryStatus DeliveryStatus, string? Error);
}
