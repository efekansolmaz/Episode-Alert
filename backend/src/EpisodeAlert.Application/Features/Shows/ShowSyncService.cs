using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Shows;

public sealed class ProviderRegistry(ITvMazeProvider tvMaze, ITmdbProvider tmdb, IAniListProvider aniList)
{
    public ITvMazeProvider TvMaze { get; } = tvMaze;
    public ITmdbProvider Tmdb { get; } = tmdb;
    public IAniListProvider AniList { get; } = aniList;

    public IShowProvider? Get(ProviderKind kind) => kind switch
    {
        ProviderKind.Tvmaze => TvMaze,
        ProviderKind.Tmdb => Tmdb,
        ProviderKind.Anilist => AniList,
        _ => null,
    };
}

public sealed record ReleaseChangeEvent(EpisodeRelease Release, ReleaseChange Change);

/// <summary>Imports shows from providers and keeps internal show/episode/release data in sync.</summary>
public sealed class ShowSyncService(
    IAppDbContext db,
    ProviderRegistry providers,
    ReminderScheduler reminders,
    ReleaseEventNotifier notifier,
    TimeProvider clock,
    ILogger<ShowSyncService> logger,
    IServiceScopeFactory? scopeFactory = null,
    IAvailabilitySyncQueue? availabilityQueue = null)
{
    private static readonly ProviderKind[] CrossRefKinds = [ProviderKind.Imdb, ProviderKind.Thetvdb, ProviderKind.Mal, ProviderKind.Tmdb, ProviderKind.Tvmaze, ProviderKind.Anilist];

    /// <summary>
    /// Enqueues a best-effort background TMDB watch-provider availability sync for an eligible show
    /// without blocking the caller or holding any database lock/transaction during provider I/O.
    /// </summary>
    public async Task<bool> TryEnqueueAvailabilitySyncAsync(Guid showId, CancellationToken ct)
    {
        if (availabilityQueue is null || showId == Guid.Empty || !providers.Tmdb.IsConfigured || db.Database.CurrentTransaction is not null)
        {
            return false;
        }

        if (availabilityQueue.IsQueuedOrRecentlySynced(showId))
        {
            return false;
        }

        try
        {
            var cutoff = clock.GetUtcNow().Add(-AvailabilitySyncService.FreshnessWindow);
            var isEligible = await db.Shows.AsNoTracking()
                .Where(s => s.Id == showId && s.DataOrigin != DataOrigin.DevSeed)
                .Where(s => s.ExternalIds.Any(e => e.Provider == ProviderKind.Tmdb))
                .Where(s => !db.PlatformAvailability.Any(a => a.ShowId == showId && a.LastCheckedAt > cutoff))
                .AnyAsync(ct);

            if (!isEligible)
            {
                return false;
            }

            var enqueued = availabilityQueue.TryEnqueue(showId);
            if (!enqueued && !availabilityQueue.IsQueuedOrRecentlySynced(showId))
            {
                logger.LogWarning(
                    "Immediate availability sync queue dropped show {ShowId} (queue full or closed)",
                    showId);
            }
            return enqueued;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enqueue immediate availability sync for show {ShowId}", showId);
            return false;
        }
    }

    /// <summary>Imports (idempotently) a show identified by a provider source key and returns its internal id.</summary>
    public async Task<Guid> ImportAsync(string sourceKey, CancellationToken ct)
    {
        if (!SourceKeys.TryParse(sourceKey, out var kind, out var externalId))
            throw new BadRequestException("Invalid source key.", "validation_failed");

        var existingId = await FindShowIdAsync(kind, externalId, ct);
        if (existingId is { } id)
        {
            await TryEnqueueAvailabilitySyncAsync(id, ct);
            return id;
        }

        var provider = providers.Get(kind) ?? throw new BadRequestException("Unsupported provider.");
        if (!provider.IsConfigured) throw new BadRequestException($"{ProviderNames.ToApi(kind)} is not configured on this server.", "provider_not_configured");

        var details = await provider.GetShowDetailsAsync(externalId, ct) ?? throw new NotFoundException("Show", sourceKey);

        // Deduplicate via any cross reference (IMDb, TheTVDB, MAL, …).
        Guid? matchId = null;
        foreach (var (refKind, refId) in details.Summary.CrossReferences)
        {
            if (string.IsNullOrWhiteSpace(refId)) continue;
            matchId = await FindShowIdAsync(refKind, refId.Trim(), ct);
            if (matchId is not null) break;
        }

        var now = clock.GetUtcNow();
        Show show;
        if (matchId is { } m)
        {
            show = await db.Shows.Include(s => s.ExternalIds).FirstAsync(s => s.Id == m, ct);
        }
        else
        {
            show = new Show { Title = details.Summary.Title, ShowType = details.Summary.ShowType, CreatedAt = now, UpdatedAt = now };
            db.Shows.Add(show);
        }

        AddExternalIdTracked(show, kind, externalId);
        foreach (var (refKind, refId) in details.Summary.CrossReferences)
        {
            if (!CrossRefKinds.Contains(refKind) || string.IsNullOrWhiteSpace(refId)) continue;
            var trimmedRefId = refId.Trim();
            if (await FindShowIdAsync(refKind, trimmedRefId, ct) is null)
                AddExternalIdTracked(show, refKind, trimmedRefId);
        }

        await LinkCompanionProvidersAsync(show, ct);

        var candidateKeys = CollectAttachedKeys(show);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex))
        {
            // Concurrent import of the same title: clear poisoned state and return the winning show.
            db.ClearChangeTracker();
            if (await FindShowIdAsync(kind, externalId, ct) is { } winner)
            {
                await TryEnqueueAvailabilitySyncAsync(winner, ct);
                return winner;
            }
            foreach (var (candidateKind, candidateId) in candidateKeys)
            {
                if (await FindShowIdAsync(candidateKind, candidateId, ct) is { } candidateWinner)
                {
                    await TryEnqueueAvailabilitySyncAsync(candidateWinner, ct);
                    return candidateWinner;
                }
            }
            throw;
        }

        await SyncShowAsync(show.Id, ct, preloaded: (kind, details));
        await TryEnqueueAvailabilitySyncAsync(show.Id, ct);
        return show.Id;
    }

    /// <summary>Attaches TVmaze (exact schedules) and TMDB (artwork, availability) ids when resolvable.</summary>
    private async Task LinkCompanionProvidersAsync(Show show, CancellationToken ct)
    {
        if (show.ShowType == ShowType.Anime && show.GetExternalId(ProviderKind.Anilist) is not null) return;
        var imdb = show.GetExternalId(ProviderKind.Imdb);
        var tvdb = show.GetExternalId(ProviderKind.Thetvdb);

        try
        {
            if (show.GetExternalId(ProviderKind.Tvmaze) is null)
            {
                var id = imdb is not null ? await providers.TvMaze.LookupAsync(ProviderKind.Imdb, imdb, ct) : null;
                id ??= tvdb is not null ? await providers.TvMaze.LookupAsync(ProviderKind.Thetvdb, tvdb, ct) : null;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    var trimmed = id.Trim();
                    if (await FindShowIdAsync(ProviderKind.Tvmaze, trimmed, ct) is null)
                        AddExternalIdTracked(show, ProviderKind.Tvmaze, trimmed);
                }
            }
            if (show.GetExternalId(ProviderKind.Tmdb) is null && providers.Tmdb.IsConfigured)
            {
                var id = imdb is not null ? await providers.Tmdb.FindAsync(ProviderKind.Imdb, imdb, ct) : null;
                id ??= tvdb is not null ? await providers.Tmdb.FindAsync(ProviderKind.Thetvdb, tvdb, ct) : null;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    var trimmed = id.Trim();
                    if (await FindShowIdAsync(ProviderKind.Tmdb, trimmed, ct) is null)
                        AddExternalIdTracked(show, ProviderKind.Tmdb, trimmed);
                }
            }
        }
        catch (ProviderUnavailableException ex)
        {
            logger.LogWarning(ex, "Companion provider lookup failed for show {ShowId}", show.Id);
        }
    }

    private bool AddExternalIdTracked(Show show, ProviderKind provider, string externalId)
    {
        if (string.IsNullOrWhiteSpace(externalId)) return false;
        var trimmed = externalId.Trim();
        if (show.ExternalIds.Any(e => e.Provider == provider)) return false;
        if (db.ShowExternalIds.Local.Any(e => e.Provider == provider && e.ExternalId == trimmed && e.ShowId != show.Id))
            return false;

        var ext = new ShowExternalId { ShowId = show.Id, Provider = provider, ExternalId = trimmed };
        show.ExternalIds.Add(ext);
        db.ShowExternalIds.Add(ext);
        return true;
    }

    private async Task<Guid?> FindShowIdAsync(ProviderKind kind, string externalId, CancellationToken ct) =>
        await db.ShowExternalIds.Where(e => e.Provider == kind && e.ExternalId == externalId)
            .Select(e => (Guid?)e.ShowId).FirstOrDefaultAsync(ct);

    /// <summary>Synchronizes metadata, seasons, episodes and releases from every provider the show is linked to.</summary>
    public async Task SyncShowAsync(Guid showId, CancellationToken ct, (ProviderKind Kind, ProviderShowDetails Details)? preloaded = null)
    {
        var show = await db.Shows
            .Include(s => s.ExternalIds)
            .Include(s => s.Seasons)
            .Include(s => s.Episodes).ThenInclude(e => e.Releases)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == showId, ct) ?? throw new NotFoundException("Show", showId);
        if (show.DataOrigin == DataOrigin.DevSeed) return;

        // Lowest metadata priority first; later providers overwrite.
        ProviderKind[] order = show.ShowType == ShowType.Anime
            ? [ProviderKind.Tmdb, ProviderKind.Tvmaze, ProviderKind.Anilist]
            : [ProviderKind.Tvmaze, ProviderKind.Tmdb];
        var hasPreciseSchedule = show.GetExternalId(ProviderKind.Tvmaze) is not null || show.GetExternalId(ProviderKind.Anilist) is not null;

        var events = new List<ReleaseChangeEvent>();
        var anySuccess = false;
        foreach (var kind in order)
        {
            var externalId = show.GetExternalId(kind);
            var provider = providers.Get(kind);
            if (externalId is null || provider is null || !provider.IsConfigured) continue;
            try
            {
                var details = preloaded?.Kind == kind ? preloaded.Value.Details : await provider.GetShowDetailsAsync(externalId, ct);
                if (details is null) continue;
                ApplyMetadata(show, details);
                var createReleases = kind != ProviderKind.Tmdb || !hasPreciseSchedule;
                await ApplyEpisodesAsync(show, kind, details, createReleases, events, ct);
                anySuccess = true;
            }
            catch (ProviderUnavailableException ex)
            {
                logger.LogWarning(ex, "Provider {Provider} unavailable while syncing show {ShowId}", kind, showId);
            }
        }

        var now = clock.GetUtcNow();
        if (anySuccess) show.LastSyncedAt = now;
        show.UpdatedAt = now;

        var pruned = false;
        var changedReleases = GetNotifiableChangedReleases(events);
        ReleaseEventNotifier.StagedReleaseEvents stagedEvents;
        if (db.Database.IsRelational())
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                if (hasPreciseSchedule)
                {
                    pruned = await PruneSupersededTmdbReleasesAsync(show, now, ct);
                }
                await db.SaveChangesAsync(ct);
                stagedEvents = await notifier.StageEventsAsync([], changedReleases, ct);
                await tx.CommitAsync(ct);
            }
        }
        else
        {
            if (hasPreciseSchedule)
            {
                pruned = await PruneSupersededTmdbReleasesAsync(show, now, ct);
            }
            await db.SaveChangesAsync(ct);
            stagedEvents = await notifier.StageEventsAsync([], changedReleases, ct);
        }

        if (!stagedEvents.IsEmpty)
        {
            await ProcessReleaseEventsPostCommitSafelyAsync(stagedEvents, ct);
        }

        if (events.Count > 0 || pruned)
        {
            await ReconcileRemindersPostCommitAsync([show.Id], ct);
        }
    }

    /// <summary>
    /// Scoped core implementation for on-demand TMDB season synchronization.
    /// Invoked inside an independent DI scope by <see cref="TmdbSeasonSyncService"/>.
    /// </summary>
    internal async Task<int> SyncTmdbSeasonCoreAsync(Guid showId, int seasonNumber, CancellationToken ct)
    {
        if (seasonNumber <= 0 || !providers.Tmdb.IsConfigured) return 0;

        var existingCount = await db.Episodes.CountAsync(e => e.ShowId == showId && e.SeasonNumber == seasonNumber, ct);
        if (existingCount > 0) return existingCount;

        var show = await db.Shows
            .Include(s => s.ExternalIds)
            .Include(s => s.Seasons)
            .Include(s => s.Episodes.Where(e => e.SeasonNumber == seasonNumber)).ThenInclude(e => e.Releases)
            .AsSplitQuery()
            .FirstOrDefaultAsync(s => s.Id == showId, ct);
        if (show is null || show.DataOrigin == DataOrigin.DevSeed) return 0;

        var tmdbId = show.GetExternalId(ProviderKind.Tmdb);
        if (tmdbId is null) return 0;
        var hasPreciseSchedule = show.GetExternalId(ProviderKind.Tvmaze) is not null
                                 || show.GetExternalId(ProviderKind.Anilist) is not null;
        if (hasPreciseSchedule) return 0;

        var episodes = await providers.Tmdb.GetSeasonEpisodesAsync(
            tmdbId, seasonNumber, show.OriginCountry, show.Network, show.Status, ct);
        if (episodes is null || episodes.Count == 0) return 0;

        var summary = new ProviderShowSummary(
            ProviderKind.Tmdb, tmdbId, show.Title, show.OriginalTitle, show.Overview, show.PosterPath,
            show.BackdropPath, show.ShowType, show.Status, show.FirstAirDate, show.Genres, show.OriginCountry,
            show.Popularity, new Dictionary<ProviderKind, string>());
        var details = new ProviderShowDetails(summary, show.EndDate, show.OriginalLanguage, show.Network, [], episodes);

        var events = new List<ReleaseChangeEvent>();
        await ApplyEpisodesAsync(show, ProviderKind.Tmdb, details, createReleases: true, events, ct);
        show.UpdatedAt = clock.GetUtcNow();
        var changedReleases = GetNotifiableChangedReleases(events);
        ReleaseEventNotifier.StagedReleaseEvents stagedEvents;
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            stagedEvents = await notifier.StageEventsAsync([], changedReleases, ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            await db.SaveChangesAsync(ct);
            stagedEvents = await notifier.StageEventsAsync([], changedReleases, ct);
        }

        if (!stagedEvents.IsEmpty)
        {
            await ProcessReleaseEventsPostCommitSafelyAsync(stagedEvents, ct);
        }
        if (events.Count > 0)
        {
            await ReconcileRemindersPostCommitAsync([show.Id], ct);
        }
        return episodes.Count;
    }

    /// <summary>
    /// Cross-provider release reconciliation: when a precise schedule provider (TVmaze or AniList) has synced
    /// releases for an episode, prune superseded Confidence.Low TMDB placeholder releases in non-final statuses
    /// (Scheduled/Delayed/Unknown) while strictly preserving AiredConfirmed releases and all notification history.
    /// </summary>
    private async Task<bool> PruneSupersededTmdbReleasesAsync(Show show, DateTimeOffset now, CancellationToken ct)
    {
        var candidates = new List<(Episode Episode, EpisodeRelease Release)>();
        foreach (var episode in show.Episodes)
        {
            var hasPreciseRelease = episode.Releases.Any(r => r.Source is ProviderKind.Tvmaze or ProviderKind.Anilist);
            if (!hasPreciseRelease) continue;

            foreach (var release in episode.Releases)
            {
                if (release.Source == ProviderKind.Tmdb
                    && release.Confidence == Confidence.Low
                    && release.Status is ReleaseStatus.Scheduled or ReleaseStatus.Delayed or ReleaseStatus.Unknown)
                {
                    candidates.Add((episode, release));
                }
            }
        }

        if (candidates.Count == 0) return false;

        var candidateIds = candidates.Select(c => c.Release.Id).Distinct().OrderBy(id => id).ToList();
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is not null)
        {
            var affectedUserIds = await db.ScheduledNotifications.AsNoTracking()
                .Where(s => candidateIds.Contains(s.EpisodeReleaseId))
                .Select(s => s.UserId)
                .Distinct()
                .OrderBy(id => id)
                .ToListAsync(ct);

            if (affectedUserIds.Count > 0)
            {
                // Follow canonical Tier 1 (users FOR SHARE) -> Tier 2 (reminder_reconcile) -> Tier 3 (scheduled_notifications ORDER BY id FOR UPDATE)
                // so ShowSync release pruning never deadlocks with DeleteAccount or ReminderScheduler.
                var liveUsers = await db.AcquireUserRowLocksAsync(affectedUserIds, exclusive: false, ct);
                foreach (var uid in liveUsers.OrderBy(id => id))
                {
                    await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, uid, ct);
                }

                await db.LockScheduledNotificationIdsByReleaseIdsAsync(candidateIds, ct);
            }
        }

        var scheduled = await db.ScheduledNotifications
            .Where(s => candidateIds.Contains(s.EpisodeReleaseId))
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var protectedReleaseIds = scheduled
            .Where(s => s.Status is ScheduledNotificationStatus.Sent or ScheduledNotificationStatus.Enqueued)
            .Select(s => s.EpisodeReleaseId)
            .ToHashSet();

        foreach (var sn in scheduled.Where(s => s.Status == ScheduledNotificationStatus.Pending))
        {
            if (protectedReleaseIds.Contains(sn.EpisodeReleaseId))
            {
                sn.Cancel("release_reconciled", now);
            }
            else
            {
                // Unprotected releases are cascade-deleted in this batch; removing pending rows avoids an UPDATE after FK cascade.
                db.ScheduledNotifications.Remove(sn);
            }
        }

        foreach (var (episode, release) in candidates.OrderBy(c => c.Release.Id))
        {
            if (protectedReleaseIds.Contains(release.Id)) continue;
            episode.Releases.Remove(release);
            db.EpisodeReleases.Remove(release);
        }

        return true;
    }

    public async Task HandleReleaseEventsAsync(IReadOnlyCollection<ReleaseChangeEvent> events, IReadOnlyCollection<Guid> showIds, CancellationToken ct)
    {
        var changedReleases = GetNotifiableChangedReleases(events);
        if (changedReleases.Count > 0)
        {
            var stagedEvents = await notifier.StageEventsAsync([], changedReleases, ct);
            if (!stagedEvents.IsEmpty && db.Database.CurrentTransaction is null)
            {
                await ProcessReleaseEventsPostCommitSafelyAsync(stagedEvents, ct);
            }
        }
        if (events.Count > 0)
        {
            await ReconcileRemindersPostCommitAsync(showIds, ct);
        }
    }

    private static List<EpisodeRelease> GetNotifiableChangedReleases(IReadOnlyCollection<ReleaseChangeEvent> events)
    {
        var list = new List<EpisodeRelease>();
        foreach (var e in events.Where(e => e.Change.Kind is ReleaseChangeKind.Delayed or ReleaseChangeKind.Rescheduled))
        {
            // Only notify about meaningful changes of already-known schedules.
            if (e.Change.PreviousScheduledAtUtc is { } prev && Math.Abs((prev - e.Release.ScheduledAtUtc).TotalMinutes) >= 5)
                list.Add(e.Release);
        }
        return list;
    }

    private async Task ProcessReleaseEventsPostCommitSafelyAsync(ReleaseEventNotifier.StagedReleaseEvents stagedEvents, CancellationToken ct)
    {
        try
        {
            await notifier.ProcessEventsPostCommitAsync(stagedEvents, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Post-commit release event fan-out failed; worker recovery will retry");
        }
    }

    private async Task ReconcileRemindersPostCommitAsync(IReadOnlyCollection<Guid> showIds, CancellationToken ct)
    {
        try
        {
            await reminders.ReconcileEpisodesAsync(showIds, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Post-sync reminder reconciliation failed for shows {ShowIds}; periodic scheduler will converge", showIds);
        }
    }

    internal static void ApplyMetadata(Show show, ProviderShowDetails d)
    {
        var s = d.Summary;
        show.Title = s.Title;
        show.ShowType = show.GetExternalId(ProviderKind.Anilist) is not null ? ShowType.Anime : s.ShowType;
        show.OriginalTitle = s.OriginalTitle ?? show.OriginalTitle;
        show.Overview = s.Overview ?? show.Overview;
        show.PosterPath = s.PosterUrl ?? show.PosterPath;
        show.BackdropPath = s.BackdropUrl ?? show.BackdropPath;
        show.Status = s.Status ?? show.Status;
        show.FirstAirDate = s.FirstAirDate ?? show.FirstAirDate;
        show.EndDate = d.EndDate ?? show.EndDate;
        show.OriginalLanguage = d.OriginalLanguage ?? show.OriginalLanguage;
        show.OriginCountry = RegionCodes.NormalizeOrNull(s.OriginCountry) ?? show.OriginCountry;
        show.Network = d.Network ?? show.Network;
        if (s.Genres.Count > 0) show.Genres = s.Genres.Distinct().ToList();
        show.Popularity = s.Popularity ?? show.Popularity;
    }

    private async Task ApplyEpisodesAsync(Show show, ProviderKind kind, ProviderShowDetails details, bool createReleases,
        List<ReleaseChangeEvent> events, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var seasonLookup = new Dictionary<int, Season>();
        foreach (var existingSeason in show.Seasons)
            seasonLookup.TryAdd(existingSeason.SeasonNumber, existingSeason);

        var episodeLookup = new Dictionary<(int SeasonNumber, int EpisodeNumber), Episode>();
        foreach (var existingEpisode in show.Episodes)
            episodeLookup.TryAdd((existingEpisode.SeasonNumber, existingEpisode.EpisodeNumber), existingEpisode);

        foreach (var ps in details.Seasons) UpsertSeason(show, seasonLookup, ps.SeasonNumber, ps.Name, ps.Overview, ps.AirDate);

        foreach (var pe in details.Episodes)
        {
            var season = UpsertSeason(show, seasonLookup, pe.SeasonNumber, null, null, null);
            if (!episodeLookup.TryGetValue((pe.SeasonNumber, pe.EpisodeNumber), out var episode))
            {
                episode = new Episode
                {
                    ShowId = show.Id,
                    SeasonId = season.Id,
                    SeasonNumber = pe.SeasonNumber,
                    EpisodeNumber = pe.EpisodeNumber,
                };
                show.Episodes.Add(episode);
                db.Episodes.Add(episode);
                episodeLookup[(pe.SeasonNumber, pe.EpisodeNumber)] = episode;
            }
            episode.Name = pe.Name ?? episode.Name;
            episode.Overview = pe.Overview ?? episode.Overview;
            episode.Runtime = pe.Runtime ?? episode.Runtime;
            episode.AirDate = pe.AirDate ?? episode.AirDate;

            if (!createReleases) continue;

            var releaseCandidates = new List<ProviderReleaseInfo>();
            if (pe.Release is not null) releaseCandidates.Add(pe.Release);
            if (pe.AdditionalReleases is { Count: > 0 }) releaseCandidates.AddRange(pe.AdditionalReleases);
            if (releaseCandidates.Count == 0) continue;

            var seenCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in releaseCandidates)
            {
                var country = Domain.Entities.RegionCodes.Normalize(info.CountryCode);
                if (!seenCountries.Add(country)) continue;

                Guid? platformId = info.PlatformName is null ? null : await GetOrCreatePlatformIdAsync(info.PlatformName, ct);
                var release = episode.Releases.FirstOrDefault(r => r.CountryCode == country && r.Source == kind);
                var observationNeeded = false;
                if (release is null)
                {
                    release = EpisodeRelease.Create(episode.Id, country, info.ScheduledAtUtc, info.IsTimeKnown, kind, info.Confidence, now);
                    episode.Releases.Add(release);
                    db.EpisodeReleases.Add(release);
                    observationNeeded = true;
                    if (info.ScheduledAtUtc > now) events.Add(new ReleaseChangeEvent(release, new ReleaseChange(ReleaseChangeKind.None, null, release.ScheduledAtUtc)));
                }
                else
                {
                    var change = release.ApplyObservation(info.ScheduledAtUtc, info.IsTimeKnown, now);
                    if (change.HasChanged) { events.Add(new ReleaseChangeEvent(release, change)); observationNeeded = true; }
                    if (release.Status != ReleaseStatus.AiredConfirmed) release.Confidence = info.Confidence;
                }
                release.Network = info.Network ?? release.Network;
                release.StreamingPlatformId = platformId ?? release.StreamingPlatformId;

                if (observationNeeded)
                {
                    db.EpisodeSourceObservations.Add(new EpisodeSourceObservation
                    {
                        EpisodeId = episode.Id,
                        Provider = kind,
                        SourceReleaseAt = info.IsTimeKnown ? info.ScheduledAtUtc : null,
                        SourceReleaseDate = DateOnly.FromDateTime(info.ScheduledAtUtc.UtcDateTime),
                        SourceStatus = pe.SourceStatus,
                        RawDataReference = pe.RawReference,
                        ObservedAt = now,
                    });
                }
            }
        }
    }

    private Season UpsertSeason(Show show, Dictionary<int, Season> seasonLookup, int number, string? name, string? overview, DateOnly? airDate)
    {
        if (!seasonLookup.TryGetValue(number, out var season))
        {
            season = new Season { ShowId = show.Id, SeasonNumber = number };
            show.Seasons.Add(season);
            db.Seasons.Add(season);
            seasonLookup[number] = season;
        }
        season.Name = name ?? season.Name ?? $"Season {number}";
        season.Overview = overview ?? season.Overview;
        season.AirDate = airDate ?? season.AirDate;
        return season;
    }

    private readonly Dictionary<string, Guid> _platformCache = new();

    private async Task<Guid> GetOrCreatePlatformIdAsync(string name, CancellationToken ct)
    {
        var normalized = StreamingPlatform.Normalize(name);
        if (_platformCache.TryGetValue(normalized, out var cached)) return cached;
        var platform = db.StreamingPlatforms.Local.FirstOrDefault(p => p.NormalizedName == normalized)
                       ?? await db.StreamingPlatforms.FirstOrDefaultAsync(p => p.NormalizedName == normalized, ct);
        if (platform is null)
        {
            platform = new StreamingPlatform { Name = name, NormalizedName = normalized };
            db.StreamingPlatforms.Add(platform);
        }
        _platformCache[normalized] = platform.Id;
        return platform.Id;
    }

    /// <summary>Imports schedule entries from the TVmaze regional/web schedules with batch external-ID resolution and per-show isolation.</summary>
    public async Task<int> ApplyScheduleEntriesAsync(IReadOnlyList<ProviderScheduleEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return 0;

        var groups = entries
            .GroupBy(e => (e.Show.Provider, ExternalId: e.Show.ExternalId.Trim()))
            .Select(g => g.ToList())
            .ToList();

        var resolvedIds = await BatchResolveExternalIdsAsync(groups.Select(g => g[0].Show).ToList(), ct);
        var processedCount = 0;

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var summary = group[0].Show;
            var hintShowId = ResolveHintShowId(summary, resolvedIds);

            try
            {
                ScheduleGroupOutcome outcome;
                if (scopeFactory is not null)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var scopedSync = scope.ServiceProvider.GetRequiredService<ShowSyncService>();
                    outcome = await scopedSync.PersistScheduleShowGroupAsync(group, hintShowId, ct);
                }
                else
                {
                    outcome = await PersistScheduleShowGroupAsync(group, hintShowId, ct);
                }

                if (outcome.ShowId is { } persistedId)
                {
                    foreach (var key in outcome.ResolvedKeys)
                    {
                        resolvedIds[key] = persistedId;
                    }
                }
                processedCount += outcome.ProcessedEntries;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Schedule ingestion failed for show {Provider}:{ExternalId}", summary.Provider, summary.ExternalId);
            }
        }

        return processedCount;
    }

    internal sealed record ScheduleGroupOutcome(
        Guid? ShowId,
        IReadOnlyList<(ProviderKind Provider, string ExternalId)> ResolvedKeys,
        int ProcessedEntries);

    internal async Task<ScheduleGroupOutcome> PersistScheduleShowGroupAsync(
        IReadOnlyList<ProviderScheduleEntry> group,
        Guid? hintShowId,
        CancellationToken ct)
    {
        var summary = group[0].Show;
        var candidateKeys = CollectExternalKeys(summary);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            IDbContextTransaction? ownedTx = null;
            string? savepointName = null;
            if (db.Database.IsRelational())
            {
                if (db.Database.CurrentTransaction is { SupportsSavepoints: true } ambientTx)
                {
                    savepointName = $"sched_{Guid.NewGuid():N}";
                    await ambientTx.CreateSavepointAsync(savepointName, ct);
                }
                else if (db.Database.CurrentTransaction is null)
                {
                    ownedTx = await db.Database.BeginTransactionAsync(ct);
                }
            }

            try
            {
                var now = clock.GetUtcNow();
                var seasonNumbers = group.Select(g => g.Episode.SeasonNumber).Distinct().ToList();
                var episodeNumbers = group.Select(g => g.Episode.EpisodeNumber).Distinct().ToList();

                var targetShowId = hintShowId ?? await ResolveShowIdFromDatabaseAsync(candidateKeys, ct);
                var isNew = targetShowId is null;
                Show show;

                if (targetShowId is { } existingId)
                {
                    show = await LoadScheduleShowGraphAsync(existingId, seasonNumbers, episodeNumbers, ct);
                    if (show.DataOrigin == DataOrigin.DevSeed)
                    {
                        if (savepointName is not null) await db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepointName, ct);
                        if (ownedTx is not null) await ownedTx.CommitAsync(ct);
                        return new ScheduleGroupOutcome(show.Id, CollectAttachedKeys(show), 0);
                    }
                    await AttachExternalIdsSafelyAsync(show, summary, existingOwners: null, ct);
                }
                else
                {
                    var latestOwners = await ResolveExternalKeysMapAsync(candidateKeys, ct);
                    var concurrentWinnerId = candidateKeys
                        .Select(k => latestOwners.TryGetValue(k, out var ownerId) ? (Guid?)ownerId : null)
                        .FirstOrDefault(id => id is not null);

                    if (concurrentWinnerId is { } winnerId)
                    {
                        isNew = false;
                        show = await LoadScheduleShowGraphAsync(winnerId, seasonNumbers, episodeNumbers, ct);
                        if (show.DataOrigin == DataOrigin.DevSeed)
                        {
                            if (savepointName is not null) await db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepointName, ct);
                            if (ownedTx is not null) await ownedTx.CommitAsync(ct);
                            return new ScheduleGroupOutcome(show.Id, CollectAttachedKeys(show), 0);
                        }
                        await AttachExternalIdsSafelyAsync(show, summary, latestOwners, ct);
                    }
                    else
                    {
                        show = new Show { Title = summary.Title, ShowType = summary.ShowType, CreatedAt = now, UpdatedAt = now };
                        db.Shows.Add(show);

                        // Always attach the primary external ID on new Show creation so any later concurrent commit
                        // triggers PostgreSQL 23505 recovery instead of persisting an orphan Show without external IDs.
                        var primaryExt = new ShowExternalId
                        {
                            ShowId = show.Id,
                            Provider = summary.Provider,
                            ExternalId = summary.ExternalId.Trim(),
                        };
                        show.ExternalIds.Add(primaryExt);
                        db.ShowExternalIds.Add(primaryExt);

                        await AttachExternalIdsSafelyAsync(show, summary, latestOwners, ct);
                    }
                }

                var details = new ProviderShowDetails(
                    summary, null, null, group[0].Episode.Release?.Network, [], group.Select(g => g.Episode).ToList());
                if (isNew) ApplyMetadata(show, details);

                var events = new List<ReleaseChangeEvent>();
                await ApplyEpisodesAsync(show, summary.Provider, details, createReleases: true, events, ct);

                var pruned = summary.Provider is ProviderKind.Tvmaze or ProviderKind.Anilist
                             && await PruneSupersededTmdbReleasesAsync(show, now, ct);

                await db.SaveChangesAsync(ct);
                var changedReleases = GetNotifiableChangedReleases(events);
                var stagedEvents = await notifier.StageEventsAsync([], changedReleases, ct);

                if (savepointName is not null) await db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepointName, ct);
                if (ownedTx is not null)
                {
                    await ownedTx.CommitAsync(ct);
                    await ownedTx.DisposeAsync();
                    ownedTx = null;
                }

                if (db.Database.CurrentTransaction is null)
                {
                    if (!stagedEvents.IsEmpty)
                    {
                        await ProcessReleaseEventsPostCommitSafelyAsync(stagedEvents, ct);
                    }
                    if (events.Count > 0 || pruned)
                    {
                        await ReconcileRemindersPostCommitAsync([show.Id], ct);
                    }
                }

                return new ScheduleGroupOutcome(show.Id, CollectAttachedKeys(show), group.Count);
            }
            catch (DbUpdateException ex) when (attempt == 0 && db.IsUniqueConstraintViolation(ex))
            {
                if (savepointName is not null)
                {
                    await db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await db.Database.CurrentTransaction.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                }
                if (ownedTx is not null)
                {
                    await ownedTx.RollbackAsync(CancellationToken.None);
                    await ownedTx.DisposeAsync();
                    ownedTx = null;
                }
                db.ClearChangeTracker();
                _platformCache.Clear();
                logger.LogWarning(ex, "Unique constraint race during schedule sync for {Provider}:{ExternalId}; recovering winning show", summary.Provider, summary.ExternalId);
                hintShowId = await ResolveShowIdFromDatabaseAsync(candidateKeys, ct);
            }
            catch
            {
                if (savepointName is not null)
                {
                    await db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await db.Database.CurrentTransaction.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                }
                if (ownedTx is not null)
                {
                    await ownedTx.RollbackAsync(CancellationToken.None);
                    await ownedTx.DisposeAsync();
                    ownedTx = null;
                }
                db.ClearChangeTracker();
                _platformCache.Clear();
                throw;
            }
            finally
            {
                if (ownedTx is not null) await ownedTx.DisposeAsync();
            }
        }

        throw new InvalidOperationException($"Schedule ingestion failed after retry for {summary.Provider}:{summary.ExternalId}.");
    }

    private async Task<Dictionary<(ProviderKind Provider, string ExternalId), Guid>> BatchResolveExternalIdsAsync(
        IReadOnlyList<ProviderShowSummary> summaries,
        CancellationToken ct)
    {
        var keys = new HashSet<(ProviderKind Provider, string ExternalId)>();
        foreach (var summary in summaries)
        {
            foreach (var key in CollectExternalKeys(summary))
                keys.Add(key);
        }

        return await ResolveExternalKeysMapAsync(keys, ct);
    }

    private async Task<Guid?> ResolveShowIdFromDatabaseAsync(
        IReadOnlyList<(ProviderKind Provider, string ExternalId)> candidateKeys,
        CancellationToken ct)
    {
        var map = await ResolveExternalKeysMapAsync(candidateKeys, ct);
        foreach (var key in candidateKeys)
        {
            if (map.TryGetValue(key, out var showId))
                return showId;
        }
        return null;
    }

    private async Task<Dictionary<(ProviderKind Provider, string ExternalId), Guid>> ResolveExternalKeysMapAsync(
        IEnumerable<(ProviderKind Provider, string ExternalId)> keys,
        CancellationToken ct)
    {
        var result = new Dictionary<(ProviderKind Provider, string ExternalId), Guid>();
        var distinct = keys.Distinct().ToList();
        if (distinct.Count == 0) return result;

        foreach (var entry in db.ShowExternalIds.Local)
        {
            var k = (entry.Provider, entry.ExternalId);
            if (distinct.Contains(k))
                result.TryAdd(k, entry.ShowId);
        }

        foreach (var byProvider in distinct.Where(k => !result.ContainsKey(k)).GroupBy(k => k.Provider))
        {
            var provider = byProvider.Key;
            var ids = byProvider.Select(x => x.ExternalId).ToList();
            var rows = await db.ShowExternalIds.AsNoTracking()
                .Where(e => e.Provider == provider && ids.Contains(e.ExternalId))
                .Select(e => new { e.Provider, e.ExternalId, e.ShowId })
                .ToListAsync(ct);

            foreach (var row in rows)
                result.TryAdd((row.Provider, row.ExternalId), row.ShowId);
        }

        return result;
    }

    private Task<Show> LoadScheduleShowGraphAsync(
        Guid showId,
        IReadOnlyCollection<int> seasonNumbers,
        IReadOnlyCollection<int> episodeNumbers,
        CancellationToken ct)
    {
        var query = db.Shows
            .Include(s => s.ExternalIds)
            .Include(s => s.Seasons.Where(sn => seasonNumbers.Contains(sn.SeasonNumber)))
            .Include(s => s.Episodes.Where(ep => seasonNumbers.Contains(ep.SeasonNumber) && episodeNumbers.Contains(ep.EpisodeNumber)))
            .ThenInclude(ep => ep.Releases);

        return (db.Database.IsRelational() ? query.AsSplitQuery() : query)
            .FirstAsync(s => s.Id == showId, ct);
    }

    private async Task AttachExternalIdsSafelyAsync(
        Show show,
        ProviderShowSummary summary,
        IReadOnlyDictionary<(ProviderKind Provider, string ExternalId), Guid>? existingOwners,
        CancellationToken ct)
    {
        var keys = CollectExternalKeys(summary);
        existingOwners ??= await ResolveExternalKeysMapAsync(keys, ct);

        foreach (var (k, v) in keys)
        {
            if (existingOwners.TryGetValue((k, v), out var ownerId) && ownerId != show.Id)
                continue;
            if (db.ShowExternalIds.Local.Any(e => e.Provider == k && e.ExternalId == v && e.ShowId != show.Id))
                continue;
            if (show.ExternalIds.Any(e => e.Provider == k))
                continue;

            var ext = new ShowExternalId { ShowId = show.Id, Provider = k, ExternalId = v };
            show.ExternalIds.Add(ext);
            db.ShowExternalIds.Add(ext);
        }
    }

    private static List<(ProviderKind Provider, string ExternalId)> CollectExternalKeys(ProviderShowSummary summary)
    {
        var keys = new List<(ProviderKind, string)>();
        if (!string.IsNullOrWhiteSpace(summary.ExternalId))
            keys.Add((summary.Provider, summary.ExternalId.Trim()));

        foreach (var (refKind, refId) in summary.CrossReferences)
        {
            if (!CrossRefKinds.Contains(refKind) || string.IsNullOrWhiteSpace(refId)) continue;
            var trimmed = refId.Trim();
            if (!keys.Contains((refKind, trimmed)))
                keys.Add((refKind, trimmed));
        }
        return keys;
    }

    private static Guid? ResolveHintShowId(
        ProviderShowSummary summary,
        IReadOnlyDictionary<(ProviderKind Provider, string ExternalId), Guid> resolvedIds)
    {
        foreach (var key in CollectExternalKeys(summary))
        {
            if (resolvedIds.TryGetValue(key, out var showId))
                return showId;
        }
        return null;
    }

    private static List<(ProviderKind Provider, string ExternalId)> CollectAttachedKeys(Show show) =>
        show.ExternalIds
            .Select(e => (e.Provider, e.ExternalId))
            .Distinct()
            .ToList();
}
