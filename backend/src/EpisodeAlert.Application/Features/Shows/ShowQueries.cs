using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features.Shows;

public sealed class ShowQueries(
    IAppDbContext db, ICurrentUser currentUser, UserContextLoader contexts, ReleaseQueries releases,
    ShowSyncService sync, TmdbSeasonSyncService tmdbSeasonSync, ProviderRegistry providers, TimeProvider clock, ILogger<ShowQueries> logger)
{
    private Guid UserId => currentUser.UserId;

    public async Task<ShowDetailDto> GetDetailAsync(Guid id, CancellationToken ct)
    {
        var lastSynced = await db.Shows.Where(s => s.Id == id).Select(s => new { s.LastSyncedAt, s.DataOrigin }).FirstOrDefaultAsync(ct)
                         ?? throw new NotFoundException("Show", id);
        if (lastSynced.LastSyncedAt is null && lastSynced.DataOrigin == DataOrigin.Provider)
        {
            // First view of a title discovered via schedules: fetch full details once (best effort).
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                await sync.SyncShowAsync(id, cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "On-demand sync failed for show {ShowId}", id);
            }
        }

        var show = await db.Shows.AsNoTracking().Include(s => s.ExternalIds).Include(s => s.Seasons)
            .AsSplitQuery().FirstAsync(s => s.Id == id, ct);
        var episodeCounts = await db.Episodes.Where(e => e.ShowId == id).GroupBy(e => e.SeasonNumber)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var watchedBySeason = await GetWatchedBySeasonAsync(id, ct);
        var userShow = currentUser.UserIdOrNull is { } uid && uid != Guid.Empty
            ? await db.UserShows.AsNoTracking().FirstOrDefaultAsync(us => us.UserId == uid && us.ShowId == id, ct)
            : null;

        TrackingDto? tracking = null;
        if (userShow is not null)
        {
            tracking = new TrackingDto(
                userShow.IsFavorite,
                userShow.TrackingStatus,
                userShow.AddedAt,
                watchedBySeason.Values.Sum(),
                episodeCounts.Values.Sum(),
                userShow.NotificationsMuted);
        }

        var ctx = await contexts.LoadAsync(UserId, ct);
        var next = await releases.NextReleasesAsync(ctx, [id], clock.GetUtcNow(), ct);
        var summary = show.ToSummary(userShow is not null);
        var seasons = MapSeasonDtos(show.Seasons, episodeCounts, watchedBySeason);
        var providerKinds = show.ExternalIds.Select(e => e.Provider).ToList();

        return new ShowDetailDto(
            show.Id, summary.SourceKey, show.Title, show.OriginalTitle, show.Overview, show.PosterPath, show.BackdropPath,
            show.ShowType, show.Status, show.FirstAirDate, show.FirstAirDate?.Year, show.Genres, show.OriginCountry,
            userShow is not null, show.DataOrigin == DataOrigin.DevSeed, summary.Sources, show.EndDate, show.OriginalLanguage,
            show.Network, seasons,
            show.ExternalIds.OrderBy(e => e.Provider).Select(e => new ExternalIdDto(ProviderNames.ToApi(e.Provider), e.ExternalId, Mapping.ExternalUrl(e.Provider, e.ExternalId))).ToList(),
            tracking, next.GetValueOrDefault(id), show.LastSyncedAt, Mapping.Attribution(providerKinds));
    }

    public async Task<IReadOnlyList<SeasonDto>> GetSeasonsAsync(Guid id, CancellationToken ct)
    {
        await EnsureExistsAsync(id, ct);
        var counts = await db.Episodes.Where(e => e.ShowId == id).GroupBy(e => e.SeasonNumber)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var watchedBySeason = await GetWatchedBySeasonAsync(id, ct);
        var seasons = await db.Seasons.AsNoTracking().Where(s => s.ShowId == id).ToListAsync(ct);
        return MapSeasonDtos(seasons, counts, watchedBySeason);
    }

    private async Task<Dictionary<int, int>> GetWatchedBySeasonAsync(Guid showId, CancellationToken ct) =>
        currentUser.UserIdOrNull is { } uid && uid != Guid.Empty
            ? await db.UserEpisodeProgress.AsNoTracking()
                .Where(p => p.UserId == uid && p.IsWatched && p.Episode!.ShowId == showId)
                .GroupBy(p => p.Episode!.SeasonNumber)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct)
            : new Dictionary<int, int>();

    private static List<SeasonDto> MapSeasonDtos(
        IEnumerable<Season> seasons,
        IReadOnlyDictionary<int, int> episodeCounts,
        IReadOnlyDictionary<int, int> watchedBySeason) =>
        seasons.OrderBy(s => s.SeasonNumber == 0 ? int.MaxValue : s.SeasonNumber)
            .Select(s => new SeasonDto(
                s.Id,
                s.SeasonNumber,
                s.Name,
                s.Overview,
                s.AirDate,
                episodeCounts.GetValueOrDefault(s.SeasonNumber),
                watchedBySeason.GetValueOrDefault(s.SeasonNumber)))
            .ToList();

    public async Task<IReadOnlyList<EpisodeDto>> GetEpisodesAsync(Guid id, int? season, CancellationToken ct)
    {
        await EnsureExistsAsync(id, ct);
        var episodes = await LoadEpisodesAsync(id, season, ct);
        if (episodes.Count == 0 && season is { } s && s > 0 && providers.Tmdb.IsConfigured)
        {
            var canLazySync = await db.Shows.AsNoTracking()
                .Where(sh => sh.Id == id && sh.DataOrigin == DataOrigin.Provider)
                .Select(sh => new
                {
                    HasTmdb = sh.ExternalIds.Any(e => e.Provider == ProviderKind.Tmdb),
                    HasPrecise = sh.ExternalIds.Any(e => e.Provider == ProviderKind.Tvmaze || e.Provider == ProviderKind.Anilist),
                    HasSeason = sh.Seasons.Any(sn => sn.SeasonNumber == s),
                })
                .FirstOrDefaultAsync(ct);

            if (canLazySync is { HasTmdb: true, HasPrecise: false, HasSeason: true })
            {
                try
                {
                    await tmdbSeasonSync.SyncSeasonAsync(id, s, ct);
                    episodes = await LoadEpisodesAsync(id, season, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "On-demand TMDB season sync failed for show {ShowId} season {SeasonNumber}", id, s);
                }
            }
        }

        var ids = episodes.Select(e => e.Id).ToList();
        var watched = ids.Count == 0
            ? []
            : (await db.UserEpisodeProgress.AsNoTracking().Where(p => p.UserId == UserId && p.IsWatched && ids.Contains(p.EpisodeId))
                .Select(p => p.EpisodeId).ToListAsync(ct)).ToHashSet();
        return episodes.Select(e => new EpisodeDto(e.Id, e.SeasonNumber, e.EpisodeNumber, e.Name, e.Overview, e.Runtime, e.AirDate,
            watched.Contains(e.Id), e.Releases.OrderBy(r => r.CountryCode).Select(r => r.ToDto()).ToList())).ToList();
    }

    private async Task<List<Episode>> LoadEpisodesAsync(Guid id, int? season, CancellationToken ct)
    {
        var query = db.Episodes.AsNoTracking().Include(e => e.Releases).ThenInclude(r => r.StreamingPlatform).Where(e => e.ShowId == id);
        if (season is { } s) query = query.Where(e => e.SeasonNumber == s);
        return await query.OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).Take(2000).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<CalendarItemDto>> GetReleasesAsync(Guid id, string? country, bool upcomingOnly, CancellationToken ct)
    {
        await EnsureExistsAsync(id, ct);
        var ctx = await contexts.LoadAsync(UserId, ct);
        country ??= ctx.PrimaryCountry;
        var now = clock.GetUtcNow();
        var query = db.EpisodeReleases.Where(r => r.Episode!.ShowId == id);
        if (upcomingOnly) query = query.Where(r => r.ScheduledAtUtc >= now.AddHours(-12));
        var rows = await releases.LoadAsync(query, ct);
        var additional = country == ctx.PrimaryCountry ? ctx.AdditionalCountries : [];
        var resolved = ReleaseQueries.ResolvePerEpisode(rows, country, additional, true);
        if (upcomingOnly)
            resolved = resolved.Where(r => r.Status != ReleaseStatus.AiredConfirmed &&
                                           (r.IsTimeKnown ? r.ScheduledAtUtc > now : r.ReleaseDateUtc >= DateOnly.FromDateTime(now.UtcDateTime))).ToList();
        var limited = resolved.OrderBy(r => r.ScheduledAtUtc).Take(100).ToList();
        var (followed, watched) = await releases.UserStateAsync(UserId, limited, ct);
        return limited
            .Select(r => r.ToCalendarItem(country, followed.Contains(id), watched.Contains(r.EpisodeId))).ToList();
    }

    public async Task<AvailabilityResponse> GetAvailabilityAsync(Guid id, string? country, CancellationToken ct)
    {
        await EnsureExistsAsync(id, ct);
        string? normalizedCountry = null;
        if (country is not null)
        {
            if (!Countries.TryNormalize(country, out var parsed))
                throw new AppValidationException(new Dictionary<string, string[]> { ["country"] = ["Unsupported country."] });
            normalizedCountry = parsed;
        }
        var ctx = await contexts.LoadAsync(UserId, ct);
        var effectiveCountry = normalizedCountry ?? ctx.PrimaryCountry;
        var rows = await db.PlatformAvailability.AsNoTracking().Include(a => a.StreamingPlatform)
            .Where(a => a.ShowId == id && a.CountryCode == effectiveCountry).ToListAsync(ct);
        var platforms = rows.OrderBy(a => a.AvailabilityType).ThenBy(a => a.StreamingPlatform!.Name)
            .Select(a => new AvailabilityPlatformDto(a.StreamingPlatform.ToDto()!, a.AvailabilityType, a.LastCheckedAt)).ToList();
        var hasTmdb = await db.ShowExternalIds.AnyAsync(e => e.ShowId == id && e.Provider == ProviderKind.Tmdb, ct);
        var status = platforms.Count > 0 ? "ok" : !providers.Tmdb.IsConfigured ? "not_configured" : hasTmdb ? "no_data" : "no_data";
        return new AvailabilityResponse(id, effectiveCountry, status, platforms,
            platforms.Count > 0 ? "Streaming availability data provided by JustWatch via TMDB." : null);
    }

    private async Task EnsureExistsAsync(Guid id, CancellationToken ct)
    {
        if (!await db.Shows.AnyAsync(s => s.Id == id, ct)) throw new NotFoundException("Show", id);
    }
}

public sealed record WatchlistQuery(
    string? Q,
    ShowType? Type,
    bool? Favorite,
    string Sort,
    PageRequest Page,
    TrackingStatus? Status = null,
    bool? Muted = null,
    Guid? PlatformId = null,
    string? Country = null,
    bool MyServices = false,
    bool? UnwatchedOnly = null);

public sealed class WatchlistService(
    IAppDbContext db, ICurrentUser currentUser, UserContextLoader contexts, ReleaseQueries releases,
    ShowSyncService sync, ReminderScheduler reminders, TimeProvider clock, ILogger<WatchlistService> logger,
    UserStreamingPlatformMatcher? streamingMatcher = null)
{
    private const string UserShowUniqueIndex = "ix_user_shows_user_id_show_id";
    internal const string WatchlistLockScope = "watchlist";
    private Guid UserId => currentUser.UserId;

    public async Task<PagedResult<UserShowDto>> GetAsync(WatchlistQuery q, CancellationToken ct)
    {
        if (q.PlatformId == Guid.Empty)
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["platformId"] = ["Platform ID must be a non-empty GUID."],
            });
        }

        string? normalizedCountry = null;
        if (q.Country is not null)
        {
            if (!Countries.TryNormalize(q.Country, out var parsedCountry))
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["country"] = ["Unsupported country."],
                });
            }
            normalizedCountry = parsedCountry;
        }

        var baseQuery = db.UserShows.AsNoTracking().Where(us => us.UserId == UserId);
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            baseQuery = db.FilterUserShowsByTitle(baseQuery, q.Q);
        }
        if (q.Type is { } type)
        {
            baseQuery = baseQuery.Where(us => us.Show!.ShowType == type);
        }
        if (q.Favorite is true)
        {
            baseQuery = baseQuery.Where(us => us.IsFavorite);
        }
        if (q.Status is { } trackingStatus)
        {
            baseQuery = baseQuery.Where(us => us.TrackingStatus == trackingStatus);
        }
        else if (q.UnwatchedOnly is true)
        {
            baseQuery = baseQuery.Where(us => us.TrackingStatus != TrackingStatus.Dropped);
        }
        if (q.Muted is { } muted)
        {
            baseQuery = baseQuery.Where(us => us.NotificationsMuted == muted);
        }

        UserContext? ctx = null;
        if (q.PlatformId is not null || q.MyServices)
        {
            var effectiveCountry = normalizedCountry ?? (ctx ??= await contexts.LoadAsync(UserId, ct)).PrimaryCountry;
            if (q.PlatformId is { } platformId)
            {
                baseQuery = baseQuery.Where(us =>
                    db.PlatformAvailability.Any(a =>
                        a.ShowId == us.ShowId &&
                        a.StreamingPlatformId == platformId &&
                        a.CountryCode == effectiveCountry));
            }

            if (q.MyServices)
            {
                var matcher = streamingMatcher ?? new UserStreamingPlatformMatcher(db);
                var subscribedPlatformIds = await matcher.ResolveSubscribedLocalPlatformIdsAsync(UserId, ct);
                if (subscribedPlatformIds.Count == 0)
                {
                    return new PagedResult<UserShowDto>([], q.Page.SafePage, q.Page.SafePageSize, 0);
                }

                baseQuery = baseQuery.Where(us =>
                    db.PlatformAvailability.Any(a =>
                        a.ShowId == us.ShowId &&
                        a.CountryCode == effectiveCountry &&
                        a.AvailabilityType == AvailabilityType.Flatrate &&
                        subscribedPlatformIds.Contains(a.StreamingPlatformId)));
            }
        }

        var now = clock.GetUtcNow();
        Dictionary<Guid, ShowAiredUnwatchedSummary>? unwatchedByShow = null;
        int totalCount;
        if (q.UnwatchedOnly is true)
        {
            // SQL prefilter is a strict superset; EvaluateByShowAsync applies exact regional release semantics
            // using the user's primary/additional regions (never q.Country, which filters streaming availability only).
            baseQuery = AiredEpisodeEvaluator.FilterCandidateAiredUnwatchedShows(
                baseQuery, db, UserId, now, AiredEpisodeEvaluationPolicy.Watchlist);

            var candidateShowIds = await baseQuery.Select(us => us.ShowId).ToListAsync(ct);
            if (candidateShowIds.Count == 0)
            {
                return new PagedResult<UserShowDto>([], q.Page.SafePage, q.Page.SafePageSize, 0);
            }

            ctx ??= await contexts.LoadAsync(UserId, ct);
            unwatchedByShow = await AiredEpisodeEvaluator.EvaluateByShowAsync(
                db, UserId, candidateShowIds, ctx, now, AiredEpisodeEvaluationPolicy.Watchlist, ct);

            var qualifyingShowIds = unwatchedByShow.Keys.ToList();
            if (qualifyingShowIds.Count == 0)
            {
                return new PagedResult<UserShowDto>([], q.Page.SafePage, q.Page.SafePageSize, 0);
            }

            baseQuery = baseQuery.Where(us => qualifyingShowIds.Contains(us.ShowId));
            totalCount = qualifyingShowIds.Count;
        }
        else
        {
            totalCount = await baseQuery.CountAsync(ct);
        }

        if (totalCount == 0 || q.Page.SkipLong >= totalCount)
        {
            return new PagedResult<UserShowDto>([], q.Page.SafePage, q.Page.SafePageSize, totalCount);
        }

        ctx ??= await contexts.LoadAsync(UserId, ct);
        List<UserShow> pageEntries;
        Dictionary<Guid, CalendarItemDto> nextByShow;

        if (q.Sort == "next_episode")
        {
            // Load lightweight (ShowId, Title) pairs to resolve regional next release instants, then fetch only the page entities.
            var candidates = await baseQuery
                .Select(us => new { us.Id, us.ShowId, us.Show!.Title })
                .ToListAsync(ct);
            var allShowIds = candidates.Select(c => c.ShowId).ToList();
            var allNext = await releases.NextReleasesAsync(ctx, allShowIds, now, ct);

            var pageShowIds = candidates
                .OrderBy(c => allNext.TryGetValue(c.ShowId, out var n) ? n.ScheduledAtUtc : DateTimeOffset.MaxValue)
                .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ShowId)
                .Skip(q.Page.Skip)
                .Take(q.Page.SafePageSize)
                .Select(c => c.ShowId)
                .ToList();

            var loaded = await baseQuery
                .Include(us => us.Show!).ThenInclude(s => s.ExternalIds)
                .Where(us => pageShowIds.Contains(us.ShowId))
                .ToListAsync(ct);
            var orderIndex = pageShowIds.Select((id, idx) => (id, idx)).ToDictionary(x => x.id, x => x.idx);
            pageEntries = loaded.OrderBy(us => orderIndex[us.ShowId]).ToList();
            nextByShow = pageShowIds.Where(allNext.ContainsKey).ToDictionary(id => id, id => allNext[id]);
        }
        else
        {
            var ordered = q.Sort == "added_desc"
                ? baseQuery.OrderByDescending(us => us.AddedAt).ThenBy(us => us.Show!.Title).ThenBy(us => us.ShowId)
                : baseQuery.OrderBy(us => us.Show!.Title).ThenBy(us => us.ShowId);

            pageEntries = await ordered
                .Include(us => us.Show!).ThenInclude(s => s.ExternalIds)
                .Skip(q.Page.Skip)
                .Take(q.Page.SafePageSize)
                .ToListAsync(ct);

            var pageShowIds = pageEntries.Select(us => us.ShowId).ToList();
            nextByShow = await releases.NextReleasesAsync(ctx, pageShowIds, now, ct);
        }

        var currentShowIds = pageEntries.Select(us => us.ShowId).ToList();
        var totals = currentShowIds.Count == 0
            ? []
            : await db.Episodes.Where(e => currentShowIds.Contains(e.ShowId))
                .GroupBy(e => e.ShowId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var watched = currentShowIds.Count == 0
            ? []
            : await db.UserEpisodeProgress.Where(p => p.UserId == UserId && p.IsWatched && currentShowIds.Contains(p.Episode!.ShowId))
                .GroupBy(p => p.Episode!.ShowId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        unwatchedByShow ??= await AiredEpisodeEvaluator.EvaluateByShowAsync(
            db, UserId, currentShowIds, ctx, now, AiredEpisodeEvaluationPolicy.Watchlist, ct);

        var page = pageEntries
            .Select(us =>
            {
                var unwatched = unwatchedByShow.GetValueOrDefault(us.ShowId);
                return new UserShowDto(
                    us.Show!.ToSummary(true),
                    us.AddedAt,
                    us.IsFavorite,
                    us.TrackingStatus,
                    nextByShow.GetValueOrDefault(us.ShowId),
                    watched.GetValueOrDefault(us.ShowId),
                    totals.GetValueOrDefault(us.ShowId),
                    us.NotificationsMuted,
                    unwatched?.AiredUnwatchedCount ?? 0,
                    unwatched?.NextEpisode.ToNextUnwatchedDto());
            })
            .ToList();
        return new PagedResult<UserShowDto>(page, q.Page.SafePage, q.Page.SafePageSize, totalCount);
    }

    public async Task<UserShowDto> FollowAsync(Guid showId, CancellationToken ct)
    {
        var show = await db.Shows.AsNoTracking().Include(s => s.ExternalIds).FirstOrDefaultAsync(s => s.Id == showId, ct)
                   ?? throw new NotFoundException("Show", showId);

        async Task<bool> ApplyFollowAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(WatchlistLockScope, UserId, ct);
            }

            var existing = await db.UserShows.AsNoTracking().AnyAsync(us => us.UserId == UserId && us.ShowId == showId, ct);
            if (existing)
            {
                return false;
            }

            var now = clock.GetUtcNow();
            var userShow = new UserShow { UserId = UserId, ShowId = showId, AddedAt = now };
            db.UserShows.Add(userShow);

            var currentTx = db.Database.CurrentTransaction;
            var savepointName = currentTx is not null && db.Database.IsRelational()
                ? $"sp_follow_{Guid.NewGuid():N}"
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
                return true;
            }
            catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, UserShowUniqueIndex))
            {
                if (savepointName is not null)
                {
                    await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                }

                // Concurrent follow: detach the failed Added entity so subsequent SaveChangesAsync calls are not poisoned,
                // and still run post-commit sync/reminder reconciliation for the newly followed show.
                db.Detach(userShow);
                return true;
            }
            catch (DbUpdateException ex) when (db.IsForeignKeyViolation(ex))
            {
                if (savepointName is not null)
                {
                    await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                }

                db.Detach(userShow);
                throw new NotFoundException("User");
            }
        }

        bool newlyFollowed;
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            newlyFollowed = await ApplyFollowAsync();
            await tx.CommitAsync(ct);
        }
        else
        {
            newlyFollowed = await ApplyFollowAsync();
        }

        if (newlyFollowed)
        {
            // Only perform an on-demand metadata sync when the show has never been synced (e.g., stub created from schedule feed).
            // External provider calls execute strictly after the watchlist transaction commits so DB locks are never held over HTTP I/O.
            var hasEpisodes = await db.Episodes.AnyAsync(e => e.ShowId == showId, ct);
            if (show.DataOrigin == DataOrigin.Provider && show.LastSyncedAt is null && !hasEpisodes)
            {
                try
                {
                    await sync.SyncShowAsync(showId, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Sync on follow failed for {ShowId}", showId);
                }
            }

            try
            {
                await reminders.ReconcileUserAsync(UserId, ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
            {
                db.ClearChangeTracker();
                throw new NotFoundException("User");
            }
        }

        // Enqueue strictly outside any active transaction so background consumers never observe
        // uncommitted follow state or hold DB locks over provider HTTP calls.
        if (db.Database.CurrentTransaction is null)
        {
            await sync.TryEnqueueAvailabilitySyncAsync(showId, ct);
        }

        return await GetOneAsync(showId, ct);
    }

    public async Task UnfollowAsync(Guid showId, CancellationToken ct)
    {
        async Task ApplyUnfollowAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                    return;
                await db.AcquireUserTransactionLockAsync(WatchlistLockScope, UserId, ct);
                await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, UserId, ct);
            }

            var existing = await db.UserShows.FirstOrDefaultAsync(us => us.UserId == UserId && us.ShowId == showId, ct);
            if (existing is null) return;
            db.UserShows.Remove(existing);
            var now = clock.GetUtcNow();
            await SuppressPendingShowNotificationsAsync(db, UserId, showId, ShowNotificationPolicy.ReasonUnfollowed, now, ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Detach(existing);
            }
        }

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await ApplyUnfollowAsync();
            await tx.CommitAsync(ct);
        }
        else
        {
            await ApplyUnfollowAsync();
        }
    }

    public async Task<UserShowDto> UpdateAsync(Guid showId, UpdateUserShowRequest request, CancellationToken ct)
    {
        bool wasEligible = false;
        bool isEligible = false;

        async Task ApplyUpdateAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(WatchlistLockScope, UserId, ct);
            }

            var us = await db.UserShows.FirstOrDefaultAsync(x => x.UserId == UserId && x.ShowId == showId, ct)
                     ?? throw new NotFoundException("Watchlist entry", showId);
            wasEligible = ShowNotificationPolicy.ShouldNotify(us.TrackingStatus, us.NotificationsMuted);

            if (request.IsFavorite is { } fav) us.IsFavorite = fav;
            if (request.TrackingStatus is { } status) us.TrackingStatus = status;
            if (request.NotificationsMuted is { } muted) us.NotificationsMuted = muted;

            var suppressionReason = ShowNotificationPolicy.GetSuppressionReason(us.TrackingStatus, us.NotificationsMuted);
            isEligible = suppressionReason is null;

            if (!isEligible)
            {
                if (db.Database.IsRelational())
                {
                    // Strict Tier 2 DAG: watchlist -> reminder_reconcile -> Tier 3 scheduled_notifications.
                    await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, UserId, ct);
                }

                var now = clock.GetUtcNow();
                await SuppressPendingShowNotificationsAsync(db, UserId, showId, suppressionReason!, now, ct);
            }

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Detach(us);
                throw new NotFoundException("Watchlist entry", showId);
            }
        }

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await ApplyUpdateAsync();
            await tx.CommitAsync(ct);
        }
        else
        {
            await ApplyUpdateAsync();
        }

        if (isEligible && !wasEligible)
        {
            try
            {
                await reminders.ReconcileUserAsync(UserId, ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
            {
                db.ClearChangeTracker();
                throw new NotFoundException("User");
            }
        }

        return await GetOneAsync(showId, ct);
    }

    /// <summary>
    /// Cancels pending scheduled notifications and terminally suppresses pending (non-Processing) outbox retries
    /// for the user's show so old retries cannot be revived if the show becomes eligible again before backoff expires.
    /// Active <c>Processing</c> outbox rows are left to <see cref="OutboxDispatcher"/> lease/eligibility safeguards.
    /// </summary>
    internal static async Task SuppressPendingShowNotificationsAsync(
        IAppDbContext db,
        Guid userId,
        Guid showId,
        string reason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // Strict global lock order (Option A): Tier 3a (notification_outbox ORDER BY id) -> Tier 3d (scheduled_notifications ORDER BY id).
        // Active Processing outbox rows remain untouched and are governed by dispatcher lease/eligibility safeguards.
        var lockedOutboxIds = await db.LockPendingShowOutboxIdsAsync(userId, showId, ct);
        List<NotificationOutboxMessage> pendingOutbox;
        if (lockedOutboxIds is not null)
        {
            pendingOutbox = lockedOutboxIds.Count == 0
                ? []
                : await db.NotificationOutbox
                    .Where(o => lockedOutboxIds.Contains(o.Id) && o.Status == OutboxStatus.Pending)
                    .OrderBy(o => o.Id)
                    .ToListAsync(ct);
        }
        else
        {
            pendingOutbox = await db.NotificationOutbox
                .Where(o => o.UserId == userId &&
                            o.ShowId == showId &&
                            o.Status == OutboxStatus.Pending)
                .OrderBy(o => o.Id)
                .ToListAsync(ct);
        }

        var deliveredOutboxIds = new HashSet<Guid>();
        var linkedSnIds = new List<Guid>();
        if (pendingOutbox.Count > 0)
        {
            var outboxIds = pendingOutbox.Select(o => o.Id).ToList();
            deliveredOutboxIds = (await db.NotificationHistory.AsNoTracking()
                    .Where(h => outboxIds.Contains(h.OutboxId) && h.DeliveryStatus == DeliveryStatus.Delivered)
                    .Select(h => h.OutboxId)
                    .Distinct()
                    .ToListAsync(ct))
                .ToHashSet();

            linkedSnIds = pendingOutbox
                .Where(o => o.ScheduledNotificationId.HasValue)
                .Select(o => o.ScheduledNotificationId!.Value)
                .Distinct()
                .OrderBy(id => id)
                .ToList();
        }

        // Single ascending Tier 3d lock pass over pending show notifications AND any outbox-linked scheduled notifications.
        var lockedSnIds = await db.LockShowPendingAndLinkedNotificationIdsAsync(userId, showId, linkedSnIds, ct);
        Dictionary<Guid, ScheduledNotification> snById;
        if (lockedSnIds is not null)
        {
            snById = lockedSnIds.Count == 0
                ? []
                : await db.ScheduledNotifications
                    .Where(s => lockedSnIds.Contains(s.Id))
                    .OrderBy(s => s.Id)
                    .ToDictionaryAsync(s => s.Id, ct);
        }
        else
        {
            var linkedSet = linkedSnIds.ToHashSet();
            snById = await db.ScheduledNotifications
                .Where(s => s.UserId == userId &&
                            ((s.Status == ScheduledNotificationStatus.Pending && s.EpisodeRelease!.Episode!.ShowId == showId) ||
                             linkedSet.Contains(s.Id)))
                .OrderBy(s => s.Id)
                .ToDictionaryAsync(s => s.Id, ct);
        }

        foreach (var sn in snById.Values)
        {
            if (sn.Status == ScheduledNotificationStatus.Pending)
            {
                sn.Cancel(reason, now);
            }
        }

        foreach (var outbox in pendingOutbox)
        {
            outbox.Status = OutboxStatus.Processed;
            outbox.ProcessedAt = now;
            outbox.LastError = $"Suppressed ({reason})";

            if (outbox.ScheduledNotificationId is { } snId && snById.TryGetValue(snId, out var sn))
            {
                if (deliveredOutboxIds.Contains(outbox.Id))
                {
                    if (sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued ||
                        (sn.Status == ScheduledNotificationStatus.Cancelled && sn.CancelReason == reason))
                    {
                        sn.Status = ScheduledNotificationStatus.Sent;
                        sn.CancelReason = reason;
                        sn.ProcessedAt = now;
                        sn.UpdatedAt = now;
                    }
                }
                else if (sn.Status is ScheduledNotificationStatus.Pending or ScheduledNotificationStatus.Enqueued)
                {
                    sn.Cancel(reason, now);
                }
            }
        }
    }

    private async Task<UserShowDto> GetOneAsync(Guid showId, CancellationToken ct)
    {
        var us = await db.UserShows.AsNoTracking().Include(x => x.Show!).ThenInclude(s => s.ExternalIds)
                     .FirstOrDefaultAsync(x => x.UserId == UserId && x.ShowId == showId, ct)
                 ?? throw new NotFoundException("Watchlist entry", showId);
        var ctx = await contexts.LoadAsync(UserId, ct);
        var now = clock.GetUtcNow();
        var next = await releases.NextReleasesAsync(ctx, [showId], now, ct);
        var total = await db.Episodes.CountAsync(e => e.ShowId == showId, ct);
        var watched = await db.UserEpisodeProgress.CountAsync(p => p.UserId == UserId && p.IsWatched && p.Episode!.ShowId == showId, ct);
        var unwatchedByShow = await AiredEpisodeEvaluator.EvaluateByShowAsync(
            db, UserId, [showId], ctx, now, AiredEpisodeEvaluationPolicy.Watchlist, ct);
        var unwatched = unwatchedByShow.GetValueOrDefault(showId);
        return new UserShowDto(
            us.Show!.ToSummary(true),
            us.AddedAt,
            us.IsFavorite,
            us.TrackingStatus,
            next.GetValueOrDefault(showId),
            watched,
            total,
            us.NotificationsMuted,
            unwatched?.AiredUnwatchedCount ?? 0,
            unwatched?.NextEpisode.ToNextUnwatchedDto());
    }
}

public sealed class ProgressService(
    IAppDbContext db,
    ICurrentUser currentUser,
    UserContextLoader contexts,
    TimeProvider clock,
    ReminderScheduler? reminders = null)
{
    private const string UserEpisodeProgressUniqueIndex = "ix_user_episode_progress_user_id_episode_id";
    public async Task<IReadOnlyList<ProgressDto>> GetAsync(Guid? showId, CancellationToken ct)
    {
        var query = db.UserEpisodeProgress.AsNoTracking().Where(p => p.UserId == currentUser.UserId && p.IsWatched);
        if (showId is { } s) query = query.Where(p => p.Episode!.ShowId == s);
        return await query.OrderByDescending(p => p.WatchedAt).Take(5000)
            .Select(p => new ProgressDto(p.EpisodeId, p.Episode!.ShowId, p.WatchedAt)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<UpNextItemDto>> GetUpNextAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var watchingShows = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId && us.TrackingStatus == TrackingStatus.Watching)
            .Select(us => new
            {
                us.ShowId,
                us.Show!.Title,
                us.Show.ShowType,
                us.Show.PosterPath,
            })
            .ToListAsync(ct);

        if (watchingShows.Count == 0) return [];

        var ctx = await contexts.LoadAsync(userId, ct);
        var now = clock.GetUtcNow();
        var showIds = watchingShows.Select(s => s.ShowId).ToList();

        var lastWatchedByShow = await db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && p.IsWatched && showIds.Contains(p.Episode!.ShowId))
            .GroupBy(p => p.Episode!.ShowId)
            .Select(g => new { ShowId = g.Key, LastWatchedAt = g.Max(x => x.WatchedAt) })
            .ToDictionaryAsync(x => x.ShowId, x => x.LastWatchedAt, ct);

        var summaries = await AiredEpisodeEvaluator.EvaluateByShowAsync(
            db, userId, showIds, ctx, now, AiredEpisodeEvaluationPolicy.UpNext, ct);

        if (summaries.Count == 0) return [];

        var showMap = watchingShows.ToDictionary(s => s.ShowId);
        var results = new List<UpNextItemDto>(summaries.Count);

        foreach (var (showId, summary) in summaries)
        {
            var show = showMap[showId];
            var next = summary.NextEpisode;
            DateTimeOffset? lastWatchedAt = lastWatchedByShow.TryGetValue(showId, out var lw) ? lw : null;
            results.Add(new UpNextItemDto(
                show.ShowId,
                show.Title,
                show.ShowType,
                show.PosterPath,
                next.EpisodeId,
                next.SeasonNumber,
                next.EpisodeNumber,
                next.EpisodeName,
                next.AirDate,
                next.ScheduledAtUtc,
                next.IsTimeKnown,
                next.CountryCode,
                next.ReleaseStatus,
                summary.AiredUnwatchedCount,
                lastWatchedAt));
        }

        return results
            .OrderByDescending(i => i.LastWatchedAt.HasValue)
            .ThenByDescending(i => i.LastWatchedAt)
            .ThenByDescending(i => i.ScheduledAtUtc ?? (i.AirDate.HasValue
                ? new DateTimeOffset(i.AirDate.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
                : DateTimeOffset.MinValue))
            .ThenBy(i => i.ShowTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.ShowId)
            .ToList();
    }

    private sealed record StatusTransitionOutcome(
        TrackingStatus? PreviousStatus,
        TrackingStatus? CurrentStatus,
        bool Changed,
        bool BecameNotificationEligible)
    {
        public static readonly StatusTransitionOutcome None = new(null, null, false, false);
    }

    private readonly record struct ProgressLockPlan(bool LockWatchlist, bool LockReminderReconcile)
    {
        public bool Covers(ProgressLockPlan required) =>
            (!required.LockWatchlist || LockWatchlist) &&
            (!required.LockReminderReconcile || LockReminderReconcile);

        public ProgressLockPlan Merge(ProgressLockPlan required) =>
            new(LockWatchlist || required.LockWatchlist, LockReminderReconcile || required.LockReminderReconcile);
    }

    private sealed class StaleProgressLockPlanException(ProgressLockPlan requiredPlan)
        : Exception("Progress lock plan became stale before applying tracking status transition.")
    {
        public ProgressLockPlan RequiredPlan { get; } = requiredPlan;
    }

    private async Task<ProgressLockPlan> BuildProgressLockPlanAsync(
        Guid userId,
        Guid showId,
        EpisodeProgressAction action,
        bool affectsRegularEpisode,
        CancellationToken ct)
    {
        if (!affectsRegularEpisode || !db.Database.IsRelational())
        {
            return new ProgressLockPlan(false, false);
        }

        var state = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId && us.ShowId == showId)
            .Select(us => new { us.TrackingStatus, ShowStatus = us.Show!.Status })
            .FirstOrDefaultAsync(ct);

        if (state is null || state.TrackingStatus == TrackingStatus.Dropped)
        {
            return new ProgressLockPlan(false, false);
        }

        var isTerminal = TrackingStatusTransitionPolicy.IsTerminalShowStatus(state.ShowStatus);
        if (action == EpisodeProgressAction.MarkWatched)
        {
            var lockWatchlist = isTerminal ||
                                state.TrackingStatus is TrackingStatus.PlanToWatch or TrackingStatus.Paused;
            var lockReminderReconcile = isTerminal;
            return new ProgressLockPlan(lockWatchlist, lockReminderReconcile);
        }

        var lockForUnmark = state.TrackingStatus == TrackingStatus.Completed || isTerminal;
        return new ProgressLockPlan(lockForUnmark, false);
    }

    private async Task AcquireProgressLocksAsync(Guid userId, ProgressLockPlan lockPlan, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return;
        }

        if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
        {
            throw new NotFoundException("User");
        }

        if (lockPlan.LockWatchlist)
        {
            await db.AcquireUserTransactionLockAsync(WatchlistService.WatchlistLockScope, userId, ct);
        }

        if (lockPlan.LockReminderReconcile)
        {
            await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, userId, ct);
        }
    }

    public async Task<ProgressDto> MarkWatchedAsync(Guid episodeId, UpdateProgressRequest request, CancellationToken ct)
    {
        var episode = await db.Episodes.AsNoTracking()
                          .Where(e => e.Id == episodeId)
                          .Select(e => new { e.Id, e.ShowId, e.SeasonNumber })
                          .FirstOrDefaultAsync(ct)
                      ?? throw new NotFoundException("Episode", episodeId);
        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();
        DateTimeOffset? explicitWatchedAt = request.WatchedAt is { } w ? (w <= now ? w : now) : null;
        var affectsRegularEpisode = episode.SeasonNumber > 0;
        var lockPlan = await BuildProgressLockPlanAsync(
            userId, episode.ShowId, EpisodeProgressAction.MarkWatched, affectsRegularEpisode, ct);

        async Task<(DateTimeOffset WatchedAt, bool ProgressChanged, StatusTransitionOutcome Transition)> ApplyAsync()
        {
            await AcquireProgressLocksAsync(userId, lockPlan, ct);

            var progress = await db.UserEpisodeProgress.FirstOrDefaultAsync(
                p => p.UserId == userId && p.EpisodeId == episodeId, ct);

            DateTimeOffset resultWatchedAt;
            bool progressChanged = false;

            if (progress is null)
            {
                var initialWatchedAt = explicitWatchedAt ?? now;
                progress = new UserEpisodeProgress
                {
                    UserId = userId,
                    EpisodeId = episodeId,
                    IsWatched = true,
                    WatchedAt = initialWatchedAt,
                };
                db.UserEpisodeProgress.Add(progress);

                var currentTx = db.Database.CurrentTransaction;
                var savepointName = currentTx is not null && db.Database.IsRelational()
                    ? $"sp_mark_watched_{Guid.NewGuid():N}"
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
                    resultWatchedAt = progress.WatchedAt;
                    progressChanged = true;
                }
                catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex))
                {
                    if (savepointName is not null)
                    {
                        await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                        await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                    }

                    db.Detach(progress);
                    var existing = await db.UserEpisodeProgress.FirstOrDefaultAsync(
                        p => p.UserId == userId && p.EpisodeId == episodeId, ct);
                    if (existing is null) throw;

                    if (!existing.IsWatched)
                    {
                        existing.IsWatched = true;
                        existing.WatchedAt = explicitWatchedAt ?? now;
                        await db.SaveChangesAsync(ct);
                        progressChanged = true;
                    }
                    else if (explicitWatchedAt is { } explicitAt && existing.WatchedAt != explicitAt)
                    {
                        existing.WatchedAt = explicitAt;
                        await db.SaveChangesAsync(ct);
                    }

                    resultWatchedAt = existing.WatchedAt;
                }
            }
            else
            {
                if (!progress.IsWatched)
                {
                    progress.IsWatched = true;
                    progress.WatchedAt = explicitWatchedAt ?? now;
                    await db.SaveChangesAsync(ct);
                    progressChanged = true;
                }
                else if (explicitWatchedAt is { } explicitAt)
                {
                    progress.WatchedAt = explicitAt;
                    await db.SaveChangesAsync(ct);
                }

                resultWatchedAt = progress.WatchedAt;
            }

            var transition = await ApplyTrackingStatusTransitionInTransactionAsync(
                userId,
                episode.ShowId,
                EpisodeProgressAction.MarkWatched,
                progressChanged,
                affectsRegularEpisode,
                lockPlan,
                now,
                ct);

            return (resultWatchedAt, progressChanged, transition);
        }

        DateTimeOffset watchedAt;
        bool changed;
        StatusTransitionOutcome outcome;
        if (db.Database.IsRelational())
        {
            while (true)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    (watchedAt, changed, outcome) = await ApplyAsync();
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (StaleProgressLockPlanException ex) when (!lockPlan.Covers(ex.RequiredPlan))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                    lockPlan = lockPlan.Merge(ex.RequiredPlan);
                }
            }
        }
        else
        {
            (watchedAt, changed, outcome) = await ApplyAsync();
        }

        if (outcome.BecameNotificationEligible)
        {
            await ReconcileUserRemindersPostCommitAsync(userId, ct);
        }
        else if (changed)
        {
            await ReconcilePendingRemindersAfterWatchAsync(userId, [episodeId], ct);
        }

        return new ProgressDto(
            episodeId,
            episode.ShowId,
            watchedAt,
            outcome.PreviousStatus,
            outcome.CurrentStatus,
            outcome.Changed);
    }

    public async Task UnmarkAsync(Guid episodeId, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();
        var episodeInfo = await db.Episodes.AsNoTracking()
            .Where(e => e.Id == episodeId)
            .Select(e => new { e.ShowId, e.SeasonNumber })
            .FirstOrDefaultAsync(ct);
        var lockPlan = episodeInfo is not null
            ? await BuildProgressLockPlanAsync(
                userId, episodeInfo.ShowId, EpisodeProgressAction.UnmarkWatched, episodeInfo.SeasonNumber > 0, ct)
            : new ProgressLockPlan(false, false);

        async Task<(bool Removed, StatusTransitionOutcome Transition)> ApplyDeleteAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                    return (false, StatusTransitionOutcome.None);
                if (lockPlan.LockWatchlist)
                {
                    await db.AcquireUserTransactionLockAsync(WatchlistService.WatchlistLockScope, userId, ct);
                }
                if (lockPlan.LockReminderReconcile)
                {
                    await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, userId, ct);
                }
            }

            var progress = await db.UserEpisodeProgress
                .Include(p => p.Episode)
                .FirstOrDefaultAsync(p => p.UserId == userId && p.EpisodeId == episodeId, ct);
            if (progress is null) return (false, StatusTransitionOutcome.None);

            var showId = progress.Episode?.ShowId;
            var affectsRegularEpisode = progress.Episode is { SeasonNumber: > 0 };
            var wasWatched = progress.IsWatched;

            db.UserEpisodeProgress.Remove(progress);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Detach(progress);
                return (false, StatusTransitionOutcome.None);
            }

            var transition = showId is { } sid && wasWatched
                ? await ApplyTrackingStatusTransitionInTransactionAsync(
                    userId,
                    sid,
                    EpisodeProgressAction.UnmarkWatched,
                    progressChanged: true,
                    affectsRegularEpisode,
                    lockPlan,
                    now,
                    ct)
                : StatusTransitionOutcome.None;

            return (true, transition);
        }

        bool removed;
        StatusTransitionOutcome outcome;
        if (db.Database.IsRelational())
        {
            while (true)
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    (removed, outcome) = await ApplyDeleteAsync();
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (StaleProgressLockPlanException ex) when (!lockPlan.Covers(ex.RequiredPlan))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                    lockPlan = lockPlan.Merge(ex.RequiredPlan);
                }
            }
        }
        else
        {
            (removed, outcome) = await ApplyDeleteAsync();
        }

        if (outcome.BecameNotificationEligible)
        {
            await ReconcileUserRemindersPostCommitAsync(userId, ct);
        }
        else if (removed)
        {
            await ReconcileUpcomingRemindersAfterUnwatchAsync(userId, [episodeId], ct);
        }
    }

    public async Task<SeasonProgressDto> MarkSeasonWatchedAsync(Guid showId, int seasonNumber, UpdateProgressRequest request, CancellationToken ct)
    {
        if (!await db.Shows.AnyAsync(s => s.Id == showId, ct))
            throw new NotFoundException("Show", showId);

        var episodeIds = await db.Episodes.AsNoTracking()
            .Where(e => e.ShowId == showId && e.SeasonNumber == seasonNumber)
            .OrderBy(e => e.EpisodeNumber)
            .ThenBy(e => e.Id)
            .Select(e => e.Id)
            .ToListAsync(ct);

        if (episodeIds.Count == 0 && !await db.Seasons.AnyAsync(s => s.ShowId == showId && s.SeasonNumber == seasonNumber, ct))
            throw new NotFoundException("Season", $"{showId}:S{seasonNumber}");

        var userId = currentUser.UserId;
        if (episodeIds.Count == 0)
        {
            var currentStatus = await db.UserShows.AsNoTracking()
                .Where(us => us.UserId == userId && us.ShowId == showId)
                .Select(us => (TrackingStatus?)us.TrackingStatus)
                .FirstOrDefaultAsync(ct);
            return new SeasonProgressDto(showId, seasonNumber, 0, 0, 0, currentStatus, currentStatus, false);
        }

        var now = clock.GetUtcNow();
        var watchedAt = request.WatchedAt is { } w && w <= now ? w : now;
        var affectsRegularEpisode = seasonNumber > 0;
        var hadAmbientTransaction = db.Database.CurrentTransaction is not null;
        var lockPlan = await BuildProgressLockPlanAsync(
            userId, showId, EpisodeProgressAction.MarkWatched, affectsRegularEpisode, ct);

        bool IsProgressConflict(DbUpdateException ex) =>
            (ex is DbUpdateConcurrencyException concurrency &&
             concurrency.Entries.Count > 0 &&
             concurrency.Entries.All(e => e.Entity is UserEpisodeProgress)) ||
            db.IsUniqueConstraintViolation(ex, UserEpisodeProgressUniqueIndex);

        async Task<(int Affected, StatusTransitionOutcome Transition)> ApplyOnceAsync()
        {
            var existing = await db.UserEpisodeProgress
                .Where(p => p.UserId == userId && episodeIds.Contains(p.EpisodeId))
                .OrderBy(p => p.EpisodeId)
                .ToDictionaryAsync(p => p.EpisodeId, ct);

            var added = new List<UserEpisodeProgress>();
            var missingEpisodeIds = new List<Guid>();
            var affected = 0;
            foreach (var episodeId in episodeIds)
            {
                if (!existing.TryGetValue(episodeId, out var progress))
                {
                    missingEpisodeIds.Add(episodeId);
                }
                else if (!progress.IsWatched)
                {
                    progress.IsWatched = true;
                    progress.WatchedAt = watchedAt;
                    affected++;
                }
            }

            if (missingEpisodeIds.Count > 0)
            {
                affected += AddOrderedProgressInserts(db, userId, missingEpisodeIds, watchedAt, added);
            }

            if (affected > 0)
            {
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (IsProgressConflict(ex))
                {
                    foreach (var entry in added)
                    {
                        db.Detach(entry);
                    }

                    foreach (var entry in existing.Values)
                    {
                        db.Detach(entry);
                    }

                    throw;
                }
            }

            StatusTransitionOutcome transition;
            try
            {
                transition = await ApplyTrackingStatusTransitionInTransactionAsync(
                    userId,
                    showId,
                    EpisodeProgressAction.MarkWatched,
                    progressChanged: affected > 0,
                    affectsRegularEpisode,
                    lockPlan,
                    now,
                    ct);
            }
            catch (StaleProgressLockPlanException)
            {
                foreach (var entry in added)
                {
                    db.Detach(entry);
                }

                foreach (var entry in existing.Values)
                {
                    db.Detach(entry);
                }

                throw;
            }

            return (affected, transition);
        }

        async Task<(int Affected, StatusTransitionOutcome Transition)> ExecuteInTransactionAsync()
        {
            if (!db.Database.IsRelational())
            {
                return await ApplyOnceAsync();
            }

            if (db.Database.CurrentTransaction is { } currentTx)
            {
                await AcquireProgressLocksAsync(userId, lockPlan, ct);
                var savepointName = $"sp_season_progress_{Guid.NewGuid():N}";
                await currentTx.CreateSavepointAsync(savepointName, ct);
                try
                {
                    var result = await ApplyOnceAsync();
                    await currentTx.ReleaseSavepointAsync(savepointName, ct);
                    return result;
                }
                catch (DbUpdateException ex) when (IsProgressConflict(ex))
                {
                    await currentTx.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                    throw;
                }
                catch (StaleProgressLockPlanException ex)
                {
                    await currentTx.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                    throw new InvalidOperationException(
                        "Cannot escalate progress lock plan inside an ambient database transaction without violating lock ordering.",
                        ex);
                }
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await AcquireProgressLocksAsync(userId, lockPlan, ct);
            try
            {
                var result = await ApplyOnceAsync();
                await tx.CommitAsync(ct);
                return result;
            }
            catch (DbUpdateException ex) when (IsProgressConflict(ex))
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw;
            }
            catch (StaleProgressLockPlanException)
            {
                await tx.RollbackAsync(CancellationToken.None);
                db.ClearChangeTracker();
                throw;
            }
        }

        const int maxAttempts = 3;
        int affectedCount;
        StatusTransitionOutcome outcome;
        for (var attempt = 1; ;)
        {
            try
            {
                (affectedCount, outcome) = await ExecuteInTransactionAsync();
                break;
            }
            catch (StaleProgressLockPlanException ex) when (!hadAmbientTransaction && !lockPlan.Covers(ex.RequiredPlan))
            {
                lockPlan = lockPlan.Merge(ex.RequiredPlan);
            }
            catch (DbUpdateException ex) when (attempt < maxAttempts && IsProgressConflict(ex))
            {
                attempt++;
            }
        }

        if (!hadAmbientTransaction)
        {
            if (outcome.BecameNotificationEligible)
            {
                await ReconcileUserRemindersPostCommitAsync(userId, ct);
            }
            else if (affectedCount > 0)
            {
                await ReconcilePendingRemindersAfterWatchAsync(userId, episodeIds, ct);
            }
        }

        return new SeasonProgressDto(
            showId,
            seasonNumber,
            affectedCount,
            episodeIds.Count,
            episodeIds.Count,
            outcome.PreviousStatus,
            outcome.CurrentStatus,
            outcome.Changed);
    }

    public async Task UnmarkSeasonWatchedAsync(Guid showId, int seasonNumber, CancellationToken ct)
    {
        if (!await db.Shows.AnyAsync(s => s.Id == showId, ct))
            throw new NotFoundException("Show", showId);

        var episodeIds = await db.Episodes.AsNoTracking()
            .Where(e => e.ShowId == showId && e.SeasonNumber == seasonNumber)
            .OrderBy(e => e.Id)
            .Select(e => e.Id)
            .ToListAsync(ct);

        if (episodeIds.Count == 0 && !await db.Seasons.AnyAsync(s => s.ShowId == showId && s.SeasonNumber == seasonNumber, ct))
            throw new NotFoundException("Season", $"{showId}:S{seasonNumber}");

        if (episodeIds.Count == 0) return;

        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();
        var affectsRegularEpisode = seasonNumber > 0;
        var lockPlan = await BuildProgressLockPlanAsync(
            userId, showId, EpisodeProgressAction.UnmarkWatched, affectsRegularEpisode, ct);

        async Task<(int Removed, StatusTransitionOutcome Transition)> ApplyAsync()
        {
            var existing = await db.UserEpisodeProgress
                .Where(p => p.UserId == userId && episodeIds.Contains(p.EpisodeId))
                .OrderBy(p => p.EpisodeId)
                .ToListAsync(ct);
            if (existing.Count == 0) return (0, StatusTransitionOutcome.None);
            var hadWatched = existing.Any(p => p.IsWatched);
            db.UserEpisodeProgress.RemoveRange(existing);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                foreach (var entry in existing) db.Detach(entry);
                throw;
            }

            var transition = hadWatched
                ? await ApplyTrackingStatusTransitionInTransactionAsync(
                    userId,
                    showId,
                    EpisodeProgressAction.UnmarkWatched,
                    progressChanged: true,
                    affectsRegularEpisode,
                    lockPlan,
                    now,
                    ct)
                : StatusTransitionOutcome.None;

            return (existing.Count, transition);
        }

        var removedCount = 0;
        var outcome = StatusTransitionOutcome.None;
        const int maxAttempts = 2;
        for (var attempt = 1; ;)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return;
                }
                if (lockPlan.LockWatchlist)
                {
                    await db.AcquireUserTransactionLockAsync(WatchlistService.WatchlistLockScope, userId, ct);
                }
                if (lockPlan.LockReminderReconcile)
                {
                    await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, userId, ct);
                }
                try
                {
                    (removedCount, outcome) = await ApplyAsync();
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (StaleProgressLockPlanException ex) when (!lockPlan.Covers(ex.RequiredPlan))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                    lockPlan = lockPlan.Merge(ex.RequiredPlan);
                }
                catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    attempt++;
                }
                catch (DbUpdateConcurrencyException)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    removedCount = 0;
                    outcome = StatusTransitionOutcome.None;
                    break;
                }
            }
            else
            {
                try
                {
                    (removedCount, outcome) = await ApplyAsync();
                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
                {
                    attempt++;
                }
                catch (DbUpdateConcurrencyException)
                {
                    removedCount = 0;
                    outcome = StatusTransitionOutcome.None;
                    break;
                }
            }
        }

        if (outcome.BecameNotificationEligible)
        {
            await ReconcileUserRemindersPostCommitAsync(userId, ct);
        }
        else if (removedCount > 0)
        {
            await ReconcileUpcomingRemindersAfterUnwatchAsync(userId, episodeIds, ct);
        }
    }

    public async Task<ShowProgressUpToDto> MarkWatchedUpToAsync(Guid showId, MarkWatchedUpToRequest? request, CancellationToken ct)
    {
        if (request is null || request.EpisodeId == Guid.Empty)
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["episodeId"] = ["EpisodeId is required."],
            });
        }

        if (!await db.Shows.AnyAsync(s => s.Id == showId, ct))
            throw new NotFoundException("Show", showId);

        var target = await db.Episodes.AsNoTracking()
            .Where(e => e.Id == request.EpisodeId && e.ShowId == showId)
            .Select(e => new { e.Id, e.SeasonNumber, e.EpisodeNumber })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Episode", request.EpisodeId);

        var episodeQuery = db.Episodes.AsNoTracking().Where(e => e.ShowId == showId);
        episodeQuery = target.SeasonNumber > 0
            ? episodeQuery.Where(e =>
                e.SeasonNumber > 0 &&
                (e.SeasonNumber < target.SeasonNumber ||
                 (e.SeasonNumber == target.SeasonNumber && e.EpisodeNumber <= target.EpisodeNumber)))
            : episodeQuery.Where(e =>
                e.SeasonNumber == 0 && e.EpisodeNumber <= target.EpisodeNumber);

        // Enforce deterministic ascending EpisodeId order matching MarkSeasonWatchedAsync and UserImportService.
        var episodeIds = await episodeQuery
            .OrderBy(e => e.Id)
            .Select(e => e.Id)
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        var watchedAt = request.WatchedAt is { } w && w <= now ? w : now;
        var userId = currentUser.UserId;
        var affectsRegularEpisode = target.SeasonNumber > 0;
        var lockPlan = await BuildProgressLockPlanAsync(
            userId, showId, EpisodeProgressAction.MarkWatched, affectsRegularEpisode, ct);

        bool IsProgressConflict(DbUpdateException ex) =>
            (ex is DbUpdateConcurrencyException concurrency &&
             concurrency.Entries.Count > 0 &&
             concurrency.Entries.All(e => e.Entity is UserEpisodeProgress)) ||
            db.IsUniqueConstraintViolation(ex, UserEpisodeProgressUniqueIndex);

        async Task<(int Affected, StatusTransitionOutcome Transition)> ApplyOnceAsync()
        {
            var existing = await db.UserEpisodeProgress
                .Where(p => p.UserId == userId && episodeIds.Contains(p.EpisodeId))
                .OrderBy(p => p.EpisodeId)
                .ToDictionaryAsync(p => p.EpisodeId, ct);

            var added = new List<UserEpisodeProgress>();
            var missingEpisodeIds = new List<Guid>();
            var affected = 0;
            foreach (var episodeId in episodeIds)
            {
                if (!existing.TryGetValue(episodeId, out var progress))
                {
                    missingEpisodeIds.Add(episodeId);
                }
                else if (!progress.IsWatched)
                {
                    progress.IsWatched = true;
                    progress.WatchedAt = watchedAt;
                    affected++;
                }
            }

            if (missingEpisodeIds.Count > 0)
            {
                affected += AddOrderedProgressInserts(db, userId, missingEpisodeIds, watchedAt, added);
            }

            if (affected > 0)
            {
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (IsProgressConflict(ex))
                {
                    foreach (var entry in added)
                    {
                        db.Detach(entry);
                    }

                    foreach (var entry in existing.Values)
                    {
                        db.Detach(entry);
                    }

                    throw;
                }
            }

            var transition = await ApplyTrackingStatusTransitionInTransactionAsync(
                userId,
                showId,
                EpisodeProgressAction.MarkWatched,
                progressChanged: affected > 0,
                affectsRegularEpisode,
                lockPlan,
                now,
                ct);

            return (affected, transition);
        }

        async Task<(int Affected, StatusTransitionOutcome Transition)> ExecuteInTransactionAsync()
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await AcquireProgressLocksAsync(userId, lockPlan, ct);
                try
                {
                    var result = await ApplyOnceAsync();
                    await tx.CommitAsync(ct);
                    return result;
                }
                catch (DbUpdateException ex) when (IsProgressConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
                catch (StaleProgressLockPlanException)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                    throw;
                }
            }

            return await ApplyOnceAsync();
        }

        const int maxAttempts = 3;
        int affectedCount;
        StatusTransitionOutcome outcome;
        for (var attempt = 1; ;)
        {
            try
            {
                (affectedCount, outcome) = await ExecuteInTransactionAsync();
                break;
            }
            catch (StaleProgressLockPlanException ex) when (!lockPlan.Covers(ex.RequiredPlan))
            {
                lockPlan = lockPlan.Merge(ex.RequiredPlan);
            }
            catch (DbUpdateException ex) when (attempt < maxAttempts && IsProgressConflict(ex))
            {
                attempt++;
            }
        }

        if (outcome.BecameNotificationEligible)
        {
            await ReconcileUserRemindersPostCommitAsync(userId, ct);
        }
        else if (affectedCount > 0)
        {
            await ReconcilePendingRemindersAfterWatchAsync(userId, episodeIds, ct);
        }

        var watchedCount = await db.UserEpisodeProgress.CountAsync(
            p => p.UserId == userId && p.IsWatched && p.Episode!.ShowId == showId, ct);
        var totalCount = await db.Episodes.CountAsync(e => e.ShowId == showId, ct);

        return new ShowProgressUpToDto(
            showId,
            target.Id,
            target.SeasonNumber,
            target.EpisodeNumber,
            affectedCount,
            watchedCount,
            totalCount,
            outcome.PreviousStatus,
            outcome.CurrentStatus,
            outcome.Changed);
    }

    private async Task<StatusTransitionOutcome> ApplyTrackingStatusTransitionInTransactionAsync(
        Guid userId,
        Guid showId,
        EpisodeProgressAction action,
        bool progressChanged,
        bool affectsRegularEpisode,
        ProgressLockPlan lockPlan,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var userShow = await db.UserShows.FirstOrDefaultAsync(us => us.UserId == userId && us.ShowId == showId, ct);
        if (userShow is null)
        {
            return StatusTransitionOutcome.None;
        }

        if (!progressChanged ||
            !affectsRegularEpisode ||
            userShow.TrackingStatus == TrackingStatus.Dropped)
        {
            return new StatusTransitionOutcome(userShow.TrackingStatus, userShow.TrackingStatus, false, false);
        }

        var showInfo = await db.Shows.AsNoTracking()
            .Where(s => s.Id == showId)
            .Select(s => new { s.Status, s.DataOrigin, s.LastSyncedAt })
            .FirstOrDefaultAsync(ct);

        var needsEpisodeCounts =
            (action == EpisodeProgressAction.MarkWatched &&
             userShow.TrackingStatus != TrackingStatus.Completed &&
             TrackingStatusTransitionPolicy.IsTerminalShowStatus(showInfo?.Status)) ||
            (action == EpisodeProgressAction.UnmarkWatched &&
             userShow.TrackingStatus == TrackingStatus.Completed);

        var hasCompleteSync = false;
        var totalRegularEpisodes = 0;
        var watchedRegularEpisodes = 0;

        if (needsEpisodeCounts)
        {
            var regularSeasonCount = await db.Seasons.AsNoTracking()
                .CountAsync(s => s.ShowId == showId && s.SeasonNumber > 0, ct);

            var emptyRegularSeasonCount = regularSeasonCount == 0
                ? 0
                : await db.Seasons.AsNoTracking()
                    .CountAsync(s => s.ShowId == showId && s.SeasonNumber > 0 && !s.Episodes.Any(), ct);

            totalRegularEpisodes = await db.Episodes.AsNoTracking()
                .CountAsync(e => e.ShowId == showId && e.SeasonNumber > 0, ct);

            watchedRegularEpisodes = totalRegularEpisodes == 0
                ? 0
                : await db.UserEpisodeProgress.AsNoTracking()
                    .CountAsync(p =>
                        p.UserId == userId &&
                        p.IsWatched &&
                        p.Episode!.ShowId == showId &&
                        p.Episode.SeasonNumber > 0, ct);

            hasCompleteSync = showInfo is not null &&
                              (showInfo.DataOrigin == DataOrigin.DevSeed || showInfo.LastSyncedAt is not null) &&
                              regularSeasonCount > 0 &&
                              emptyRegularSeasonCount == 0;
        }

        var decision = TrackingStatusTransitionPolicy.Evaluate(new TrackingStatusTransitionContext(
            userShow.TrackingStatus,
            action,
            affectsRegularEpisode,
            showInfo?.Status,
            hasCompleteSync,
            totalRegularEpisodes,
            watchedRegularEpisodes));

        if (!decision.Changed)
        {
            return new StatusTransitionOutcome(decision.PreviousStatus, decision.NextStatus, false, false);
        }

        var wasEligible = ShowNotificationPolicy.ShouldNotify(userShow.TrackingStatus, userShow.NotificationsMuted);
        var suppressionReason = ShowNotificationPolicy.GetSuppressionReason(decision.NextStatus, userShow.NotificationsMuted);
        var isEligible = suppressionReason is null;

        if (db.Database.IsRelational())
        {
            var requiredPlan = new ProgressLockPlan(
                LockWatchlist: true,
                LockReminderReconcile: !isEligible && wasEligible);
            if (!lockPlan.Covers(requiredPlan))
            {
                throw new StaleProgressLockPlanException(lockPlan.Merge(requiredPlan));
            }
        }

        userShow.TrackingStatus = decision.NextStatus;

        if (!isEligible && wasEligible)
        {
            // When transitioning away from an eligible Watching state, lockPlan.LockReminderReconcile
            // was acquired upfront in strict Tier 2 order before any Tier 3 write.
            await WatchlistService.SuppressPendingShowNotificationsAsync(db, userId, showId, suppressionReason!, now, ct);
        }

        await db.SaveChangesAsync(ct);

        return new StatusTransitionOutcome(
            decision.PreviousStatus,
            decision.NextStatus,
            Changed: true,
            BecameNotificationEligible: isEligible && !wasEligible);
    }

    private async Task ReconcileUserRemindersPostCommitAsync(Guid userId, CancellationToken ct)
    {
        if (reminders is null)
        {
            return;
        }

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

    private async Task ReconcilePendingRemindersAfterWatchAsync(Guid userId, IReadOnlyCollection<Guid> episodeIds, CancellationToken ct)
    {
        if (reminders is null || episodeIds.Count == 0)
        {
            return;
        }

        var hasPending = await db.ScheduledNotifications.AsNoTracking()
            .AnyAsync(s => s.UserId == userId &&
                           s.NotificationType == NotificationType.UpcomingReminder &&
                           s.Status == ScheduledNotificationStatus.Pending &&
                           episodeIds.Contains(s.EpisodeRelease!.EpisodeId), ct);
        if (hasPending)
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
    }

    private async Task ReconcileUpcomingRemindersAfterUnwatchAsync(Guid userId, IReadOnlyCollection<Guid> episodeIds, CancellationToken ct)
    {
        if (reminders is null || episodeIds.Count == 0)
        {
            return;
        }

        var now = clock.GetUtcNow();
        var hasUpcoming = await db.EpisodeReleases.AsNoTracking()
            .AnyAsync(r => episodeIds.Contains(r.EpisodeId) &&
                           r.ScheduledAtUtc > now &&
                           (r.Status == ReleaseStatus.Scheduled || r.Status == ReleaseStatus.Delayed), ct);
        if (hasUpcoming)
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
    }

    private static int AddOrderedProgressInserts(
        IAppDbContext db,
        Guid userId,
        List<Guid> missingEpisodeIds,
        DateTimeOffset watchedAt,
        List<UserEpisodeProgress> added)
    {
        // Order inserts deterministically by EpisodeId and assign pre-sorted Version 7 GUIDs so EF Core's
        // PK-sorted INSERT batch executes in identical EpisodeId order across concurrent requests (no 40P01).
        missingEpisodeIds.Sort();
        var orderedIds = new Guid[missingEpisodeIds.Count];
        for (var i = 0; i < orderedIds.Length; i++)
        {
            orderedIds[i] = Guid.CreateVersion7();
        }
        Array.Sort(orderedIds);

        for (var i = 0; i < missingEpisodeIds.Count; i++)
        {
            var entry = UserEpisodeProgress.Create(orderedIds[i], userId, missingEpisodeIds[i], watchedAt);
            db.UserEpisodeProgress.Add(entry);
            added.Add(entry);
        }

        return missingEpisodeIds.Count;
    }
}
