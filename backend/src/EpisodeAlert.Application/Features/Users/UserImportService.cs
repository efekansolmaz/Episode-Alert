using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Users;

/// <summary>
/// Safely and idempotently imports a user's watchlist and watched episode progress from a JSON backup
/// matching <see cref="UserExportService"/> (<c>schemaVersion: 1</c>). Never modifies credentials, tokens,
/// preferences, regions, or reminder rules, and performs zero external HTTP calls.
/// </summary>
public sealed class UserImportService(
    IAppDbContext db,
    ICurrentUser currentUser,
    ReminderScheduler reminders,
    TimeProvider clock)
{
    public const int MaxUnmatchedShowsInResponse = 20;
    private const string UserShowUniqueIndex = "ix_user_shows_user_id_show_id";
    private const string UserEpisodeProgressUniqueIndex = "ix_user_episode_progress_user_id_episode_id";

    public async Task<UserImportResultDto> ImportAsync(UserImportRequest request, bool dryRun, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();

        // 1. Batched show resolution (ShowId first, then (Provider, ExternalId) fallback).
        var candidateShowIds = new HashSet<Guid>();
        foreach (var item in request.Watchlist)
        {
            if (item.ShowId is { } sid && sid != Guid.Empty) candidateShowIds.Add(sid);
        }
        foreach (var ep in request.WatchedEpisodes)
        {
            if (ep.ShowId is { } sid && sid != Guid.Empty) candidateShowIds.Add(sid);
        }

        var existingShowIds = candidateShowIds.Count == 0
            ? new HashSet<Guid>()
            : (await db.Shows.AsNoTracking()
                .Where(s => candidateShowIds.Contains(s.Id))
                .Select(s => s.Id)
                .ToListAsync(ct)).ToHashSet();

        var externalProviders = new HashSet<ProviderKind>();
        var externalValues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.Watchlist)
        {
            if (item.ShowId is { } sid && existingShowIds.Contains(sid)) continue;
            if (item.ExternalIds is null) continue;
            foreach (var ext in item.ExternalIds)
            {
                if (string.IsNullOrWhiteSpace(ext.Provider) || string.IsNullOrWhiteSpace(ext.ExternalId)) continue;
                if (ProviderNames.TryParse(ext.Provider.Trim(), out var pk))
                {
                    externalProviders.Add(pk);
                    externalValues.Add(ext.ExternalId.Trim());
                }
            }
        }

        var externalIdToShowId = new Dictionary<(ProviderKind Provider, string ExternalId), Guid>();
        if (externalProviders.Count > 0 && externalValues.Count > 0)
        {
            var matchedExternals = await db.ShowExternalIds.AsNoTracking()
                .Where(e => externalProviders.Contains(e.Provider) && externalValues.Contains(e.ExternalId))
                .Select(e => new { e.Provider, e.ExternalId, e.ShowId })
                .ToListAsync(ct);

            foreach (var row in matchedExternals)
            {
                externalIdToShowId.TryAdd((row.Provider, row.ExternalId), row.ShowId);
            }
        }

        var sourceShowIdToResolved = new Dictionary<Guid, Guid>();
        var dedupedWatchlist = new Dictionary<Guid, ImportShowItemDto>();
        var unmatchedShows = new List<ImportSkippedShowDto>();
        var watchlistSkipped = 0;

        foreach (var item in request.Watchlist)
        {
            Guid? resolvedShowId = null;
            if (item.ShowId is { } sid && sid != Guid.Empty && existingShowIds.Contains(sid))
            {
                resolvedShowId = sid;
            }
            else if (item.ExternalIds is { Count: > 0 })
            {
                foreach (var ext in item.ExternalIds)
                {
                    if (string.IsNullOrWhiteSpace(ext.Provider) || string.IsNullOrWhiteSpace(ext.ExternalId)) continue;
                    if (ProviderNames.TryParse(ext.Provider.Trim(), out var pk) &&
                        externalIdToShowId.TryGetValue((pk, ext.ExternalId.Trim()), out var matchedId))
                    {
                        resolvedShowId = matchedId;
                        break;
                    }
                }
            }

            if (resolvedShowId is { } showId)
            {
                if (item.ShowId is { } sourceId && sourceId != Guid.Empty)
                {
                    sourceShowIdToResolved[sourceId] = showId;
                }
                dedupedWatchlist.TryAdd(showId, item);
            }
            else
            {
                watchlistSkipped++;
                if (unmatchedShows.Count < MaxUnmatchedShowsInResponse)
                {
                    var label = !string.IsNullOrWhiteSpace(item.Title)
                        ? item.Title.Trim()
                        : item.ShowId?.ToString() ?? "Unknown show";
                    unmatchedShows.Add(new ImportSkippedShowDto(label, "not_found_in_catalog"));
                }
            }
        }

        // 2. Batched episode resolution (EpisodeId first, then (resolvedShowId, SeasonNumber, EpisodeNumber) fallback).
        var candidateEpisodeIds = new HashSet<Guid>();
        foreach (var ep in request.WatchedEpisodes)
        {
            if (ep.EpisodeId is { } eid && eid != Guid.Empty) candidateEpisodeIds.Add(eid);
        }

        var existingEpisodeIds = candidateEpisodeIds.Count == 0
            ? new HashSet<Guid>()
            : (await db.Episodes.AsNoTracking()
                .Where(e => candidateEpisodeIds.Contains(e.Id))
                .Select(e => e.Id)
                .ToListAsync(ct)).ToHashSet();

        var fallbackShowIds = new HashSet<Guid>();
        foreach (var ep in request.WatchedEpisodes)
        {
            if (ep.EpisodeId is { } eid && eid != Guid.Empty && existingEpisodeIds.Contains(eid)) continue;
            if (TryResolveShowId(ep.ShowId, sourceShowIdToResolved, existingShowIds, out var resolvedShowId))
            {
                fallbackShowIds.Add(resolvedShowId);
            }
        }

        var episodeByShowAndNumber = new Dictionary<(Guid ShowId, int SeasonNumber, int EpisodeNumber), Guid>();
        if (fallbackShowIds.Count > 0)
        {
            var candidateEpisodes = await db.Episodes.AsNoTracking()
                .Where(e => fallbackShowIds.Contains(e.ShowId))
                .Select(e => new { e.Id, e.ShowId, e.SeasonNumber, e.EpisodeNumber })
                .ToListAsync(ct);

            foreach (var row in candidateEpisodes)
            {
                episodeByShowAndNumber.TryAdd((row.ShowId, row.SeasonNumber, row.EpisodeNumber), row.Id);
            }
        }

        var dedupedEpisodes = new Dictionary<Guid, ImportWatchedEpisodeDto>();
        var episodesSkipped = 0;

        foreach (var ep in request.WatchedEpisodes)
        {
            Guid? resolvedEpisodeId = null;
            if (ep.EpisodeId is { } eid && eid != Guid.Empty && existingEpisodeIds.Contains(eid))
            {
                resolvedEpisodeId = eid;
            }
            else if (TryResolveShowId(ep.ShowId, sourceShowIdToResolved, existingShowIds, out var resolvedShowId) &&
                     episodeByShowAndNumber.TryGetValue((resolvedShowId, ep.SeasonNumber, ep.EpisodeNumber), out var matchedEpId))
            {
                resolvedEpisodeId = matchedEpId;
            }

            if (resolvedEpisodeId is { } episodeId)
            {
                dedupedEpisodes.TryAdd(episodeId, ep);
            }
            else
            {
                episodesSkipped++;
            }
        }

        if (dryRun)
        {
            var preview = await ApplyAsync(
                userId, now, dedupedWatchlist, dedupedEpisodes, persist: false, ct);
            return new UserImportResultDto(
                DryRun: true,
                WatchlistAdded: preview.WatchlistAdded,
                WatchlistUpdated: preview.WatchlistUpdated,
                WatchlistUnchanged: preview.WatchlistUnchanged,
                WatchlistSkipped: watchlistSkipped,
                EpisodesImported: preview.EpisodesImported,
                EpisodesAlreadyWatched: preview.EpisodesAlreadyWatched,
                EpisodesSkipped: episodesSkipped,
                UnmatchedShows: unmatchedShows);
        }

        const int maxAttempts = 3;
        ApplyOutcome outcome;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(Shows.WatchlistService.WatchlistLockScope, userId, ct);
                try
                {
                    outcome = await ApplyAsync(
                        userId, now, dedupedWatchlist, dedupedEpisodes, persist: true, ct);
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsImportConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
            }
            else
            {
                try
                {
                    outcome = await ApplyAsync(
                        userId, now, dedupedWatchlist, dedupedEpisodes, persist: true, ct);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsImportConflict(ex))
                {
                }
            }
        }

        if (outcome.ShouldReconcileReminders)
        {
            try
            {
                await reminders.ReconcileUserAsync(userId, ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
            {
                db.ClearChangeTracker();
                throw new NotFoundException("User");
            }
        }

        return new UserImportResultDto(
            DryRun: false,
            WatchlistAdded: outcome.WatchlistAdded,
            WatchlistUpdated: outcome.WatchlistUpdated,
            WatchlistUnchanged: outcome.WatchlistUnchanged,
            WatchlistSkipped: watchlistSkipped,
            EpisodesImported: outcome.EpisodesImported,
            EpisodesAlreadyWatched: outcome.EpisodesAlreadyWatched,
            EpisodesSkipped: episodesSkipped,
            UnmatchedShows: unmatchedShows);
    }

    private bool IsImportConflict(DbUpdateException ex) =>
        (ex is DbUpdateConcurrencyException concurrency &&
         concurrency.Entries.Count > 0 &&
         concurrency.Entries.All(e => e.Entity is UserShow or UserEpisodeProgress)) ||
        db.IsUniqueConstraintViolation(ex, UserShowUniqueIndex, UserEpisodeProgressUniqueIndex);

    private async Task<ApplyOutcome> ApplyAsync(
        Guid userId,
        DateTimeOffset now,
        Dictionary<Guid, ImportShowItemDto> dedupedWatchlist,
        Dictionary<Guid, ImportWatchedEpisodeDto> dedupedEpisodes,
        bool persist,
        CancellationToken ct)
    {
        var showIds = dedupedWatchlist.Keys.OrderBy(id => id).ToList();
        var episodeIds = dedupedEpisodes.Keys.OrderBy(id => id).ToList();

        Dictionary<Guid, UserShow> existingShows;
        if (showIds.Count == 0)
        {
            existingShows = [];
        }
        else
        {
            var query = db.UserShows.Where(us => us.UserId == userId && showIds.Contains(us.ShowId)).OrderBy(us => us.ShowId);
            existingShows = persist
                ? await query.ToDictionaryAsync(us => us.ShowId, ct)
                : await query.AsNoTracking().ToDictionaryAsync(us => us.ShowId, ct);
        }

        Dictionary<Guid, UserEpisodeProgress> existingProgress;
        if (episodeIds.Count == 0)
        {
            existingProgress = [];
        }
        else
        {
            var query = db.UserEpisodeProgress.Where(p => p.UserId == userId && episodeIds.Contains(p.EpisodeId)).OrderBy(p => p.EpisodeId);
            existingProgress = persist
                ? await query.ToDictionaryAsync(p => p.EpisodeId, ct)
                : await query.AsNoTracking().ToDictionaryAsync(p => p.EpisodeId, ct);
        }

        var watchlistAdded = 0;
        var watchlistUpdated = 0;
        var watchlistUnchanged = 0;
        var episodesImported = 0;
        var episodesAlreadyWatched = 0;
        var shouldReconcileReminders = false;

        var newlyAddedEntities = new List<object>();
        var missingShows = new List<(Guid ShowId, ImportShowItemDto Item, DateTimeOffset AddedAt)>();

        foreach (var showId in showIds)
        {
            var item = dedupedWatchlist[showId];
            var addedAt = NormalizeImportTimestamp(item.AddedAt, now);
            if (!existingShows.TryGetValue(showId, out var existing))
            {
                watchlistAdded++;
                if (ShowNotificationPolicy.ShouldNotify(item.TrackingStatus, item.NotificationsMuted))
                {
                    shouldReconcileReminders = true;
                }
                if (persist)
                {
                    missingShows.Add((showId, item, addedAt));
                }
            }
            else if (existing.TrackingStatus != item.TrackingStatus ||
                     existing.IsFavorite != item.IsFavorite ||
                     existing.NotificationsMuted != item.NotificationsMuted)
            {
                watchlistUpdated++;
                var wasEligible = ShowNotificationPolicy.ShouldNotify(existing.TrackingStatus, existing.NotificationsMuted);
                var isEligible = ShowNotificationPolicy.ShouldNotify(item.TrackingStatus, item.NotificationsMuted);
                if (wasEligible != isEligible)
                {
                    shouldReconcileReminders = true;
                }
                if (persist)
                {
                    existing.TrackingStatus = item.TrackingStatus;
                    existing.IsFavorite = item.IsFavorite;
                    existing.NotificationsMuted = item.NotificationsMuted;
                }
            }
            else
            {
                watchlistUnchanged++;
            }
        }

        if (persist && missingShows.Count > 0)
        {
            var orderedShowIds = CreateSortedGuidV7Batch(missingShows.Count);
            for (var i = 0; i < missingShows.Count; i++)
            {
                var (showId, item, addedAt) = missingShows[i];
                var entity = UserShow.Create(
                    orderedShowIds[i],
                    userId,
                    showId,
                    item.TrackingStatus,
                    item.IsFavorite,
                    item.NotificationsMuted,
                    addedAt);
                db.UserShows.Add(entity);
                newlyAddedEntities.Add(entity);
            }
        }

        var missingEpisodes = new List<(Guid EpisodeId, DateTimeOffset WatchedAt)>();
        foreach (var episodeId in episodeIds)
        {
            var ep = dedupedEpisodes[episodeId];
            var watchedAt = NormalizeImportTimestamp(ep.WatchedAt, now);
            if (!existingProgress.TryGetValue(episodeId, out var existing))
            {
                episodesImported++;
                shouldReconcileReminders = true;
                if (persist)
                {
                    missingEpisodes.Add((episodeId, watchedAt));
                }
            }
            else if (!existing.IsWatched)
            {
                episodesImported++;
                shouldReconcileReminders = true;
                if (persist)
                {
                    existing.IsWatched = true;
                    existing.WatchedAt = watchedAt;
                }
            }
            else
            {
                episodesAlreadyWatched++;
            }
        }

        if (persist && missingEpisodes.Count > 0)
        {
            var orderedProgressIds = CreateSortedGuidV7Batch(missingEpisodes.Count);
            for (var i = 0; i < missingEpisodes.Count; i++)
            {
                var (episodeId, watchedAt) = missingEpisodes[i];
                var entity = UserEpisodeProgress.Create(orderedProgressIds[i], userId, episodeId, watchedAt);
                db.UserEpisodeProgress.Add(entity);
                newlyAddedEntities.Add(entity);
            }
        }

        if (persist && (watchlistAdded > 0 || watchlistUpdated > 0 || episodesImported > 0))
        {
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsImportConflict(ex))
            {
                foreach (var entity in newlyAddedEntities)
                {
                    db.Detach(entity);
                }
                foreach (var entity in existingShows.Values)
                {
                    db.Detach(entity);
                }
                foreach (var entity in existingProgress.Values)
                {
                    db.Detach(entity);
                }
                throw;
            }
        }

        return new ApplyOutcome(
            watchlistAdded,
            watchlistUpdated,
            watchlistUnchanged,
            episodesImported,
            episodesAlreadyWatched,
            shouldReconcileReminders);
    }

    private static DateTimeOffset NormalizeImportTimestamp(DateTimeOffset? candidate, DateTimeOffset utcNow)
    {
        var normalizedNow = utcNow.ToUniversalTime();
        if (candidate is not { } value || value == DateTimeOffset.MinValue)
        {
            return normalizedNow;
        }

        var utcValue = value.ToUniversalTime();
        return utcValue <= normalizedNow ? utcValue : normalizedNow;
    }

    private static bool TryResolveShowId(
        Guid? sourceShowId,
        Dictionary<Guid, Guid> sourceShowIdToResolved,
        HashSet<Guid> existingShowIds,
        out Guid resolvedShowId)
    {
        if (sourceShowId is { } sid && sid != Guid.Empty)
        {
            if (sourceShowIdToResolved.TryGetValue(sid, out resolvedShowId))
            {
                return true;
            }
            if (existingShowIds.Contains(sid))
            {
                resolvedShowId = sid;
                return true;
            }
        }
        resolvedShowId = Guid.Empty;
        return false;
    }

    private static Guid[] CreateSortedGuidV7Batch(int count)
    {
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = Guid.CreateVersion7();
        }
        Array.Sort(ids);
        return ids;
    }

    private sealed record ApplyOutcome(
        int WatchlistAdded,
        int WatchlistUpdated,
        int WatchlistUnchanged,
        int EpisodesImported,
        int EpisodesAlreadyWatched,
        bool ShouldReconcileReminders);
}
