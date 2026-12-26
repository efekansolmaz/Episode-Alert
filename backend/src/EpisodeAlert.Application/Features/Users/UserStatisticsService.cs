using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Users;

/// <summary>
/// Computes accurate, set-based user viewing and watchlist statistics without fabricating unavailable data.
/// </summary>
public sealed class UserStatisticsService(
    IAppDbContext db,
    ICurrentUser currentUser,
    UserContextLoader contexts,
    ReleaseQueries releases,
    TimeProvider clock)
{
    private const int RecentWatchedLimit = 10;

    public async Task<UserStatsDto> GetStatsAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();

        // 1. Watchlist aggregates (single set-based query)
        var userShowsSummary = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId)
            .Select(us => new
            {
                us.ShowId,
                us.TrackingStatus,
                us.IsFavorite,
                us.NotificationsMuted,
                us.Show!.ShowType,
            })
            .ToListAsync(ct);

        var totalShows = userShowsSummary.Count;
        var favoriteShows = userShowsSummary.Count(x => x.IsFavorite);
        var mutedShows = userShowsSummary.Count(x => x.NotificationsMuted);
        var byStatus = new UserShowStatusCountsDto(
            Watching: userShowsSummary.Count(x => x.TrackingStatus == TrackingStatus.Watching),
            PlanToWatch: userShowsSummary.Count(x => x.TrackingStatus == TrackingStatus.PlanToWatch),
            Completed: userShowsSummary.Count(x => x.TrackingStatus == TrackingStatus.Completed),
            Paused: userShowsSummary.Count(x => x.TrackingStatus == TrackingStatus.Paused),
            Dropped: userShowsSummary.Count(x => x.TrackingStatus == TrackingStatus.Dropped));
        var byType = new UserShowTypeCountsDto(
            Tv: userShowsSummary.Count(x => x.ShowType == ShowType.Tv),
            Anime: userShowsSummary.Count(x => x.ShowType == ShowType.Anime));

        // 2. Episode progress aggregates (single consistent set-based SQL query)
        var watchedQuery = db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && p.IsWatched);

        var watchedAgg = await watchedQuery
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                WithRuntime = g.Count(p => p.Episode!.Runtime != null && p.Episode.Runtime > 0),
                RuntimeSum = g.Sum(p => p.Episode!.Runtime != null && p.Episode.Runtime > 0 ? p.Episode.Runtime.Value : 0),
            })
            .FirstOrDefaultAsync(ct);

        var totalWatchedEpisodes = watchedAgg?.Total ?? 0;
        var watchedEpisodesWithRuntime = watchedAgg?.WithRuntime ?? 0;
        var watchedEpisodesWithoutRuntime = totalWatchedEpisodes - watchedEpisodesWithRuntime;

        int? estimatedWatchTimeMinutes;
        if (totalWatchedEpisodes == 0)
        {
            estimatedWatchTimeMinutes = 0;
        }
        else if (watchedEpisodesWithRuntime == 0)
        {
            // Explicitly distinguish unavailable runtime data from zero minutes watched.
            estimatedWatchTimeMinutes = null;
        }
        else
        {
            estimatedWatchTimeMinutes = watchedAgg!.RuntimeSum;
        }

        // 3. Tracked regular episodes (SeasonNumber > 0) across followed shows
        var followedShowIds = userShowsSummary.Select(x => x.ShowId).ToList();
        var totalTrackedEpisodes = 0;
        var watchedTrackedEpisodes = 0;
        if (followedShowIds.Count > 0)
        {
            totalTrackedEpisodes = await db.Episodes.AsNoTracking()
                .Where(e => followedShowIds.Contains(e.ShowId) && e.SeasonNumber > 0)
                .CountAsync(ct);

            watchedTrackedEpisodes = await watchedQuery
                .Where(p => followedShowIds.Contains(p.Episode!.ShowId) && p.Episode.SeasonNumber > 0)
                .CountAsync(ct);
        }

        // 4. Upcoming episodes (next 7 & 30 days) for followed shows, region-resolved
        var upcoming7 = 0;
        var upcoming30 = 0;
        if (followedShowIds.Count > 0)
        {
            var ctx = await contexts.LoadAsync(userId, ct);
            var windowEnd = now.AddDays(30);
            var rows = await releases.LoadAsync(
                db.EpisodeReleases.Where(r =>
                    followedShowIds.Contains(r.Episode!.ShowId) &&
                    r.Status != ReleaseStatus.AiredConfirmed &&
                    r.ScheduledAtUtc >= now.AddHours(-12) &&
                    r.ScheduledAtUtc <= windowEnd.AddDays(1)),
                ct);

            var todayLocal = DateOnly.FromDateTime(TimeZones.ToLocal(now, ctx.TimeZone));
            var day7Local = todayLocal.AddDays(7);
            var day30Local = todayLocal.AddDays(30);
            var cutoff7 = now.AddDays(7);

            var resolved = ReleaseQueries.ResolvePerEpisode(rows, ctx.PrimaryCountry, ctx.AdditionalCountries, includeOriginal: true);
            foreach (var r in resolved)
            {
                if (r.IsTimeKnown)
                {
                    if (r.ScheduledAtUtc > now && r.ScheduledAtUtc <= windowEnd)
                    {
                        upcoming30++;
                        if (r.ScheduledAtUtc <= cutoff7)
                        {
                            upcoming7++;
                        }
                    }
                }
                else if (r.ReleaseDateUtc >= todayLocal && r.ReleaseDateUtc <= day30Local)
                {
                    upcoming30++;
                    if (r.ReleaseDateUtc <= day7Local)
                    {
                        upcoming7++;
                    }
                }
            }
        }

        // 5. Recently watched episodes
        var recentlyWatched = await watchedQuery
            .OrderByDescending(p => p.WatchedAt)
            .ThenByDescending(p => p.Episode!.SeasonNumber)
            .ThenByDescending(p => p.Episode!.EpisodeNumber)
            .Take(RecentWatchedLimit)
            .Select(p => new RecentlyWatchedEpisodeDto(
                p.EpisodeId,
                p.Episode!.ShowId,
                p.Episode.Show!.Title,
                p.Episode.Show.ShowType,
                p.Episode.Show.PosterPath,
                p.Episode.SeasonNumber,
                p.Episode.EpisodeNumber,
                p.Episode.Name,
                p.Episode.Runtime,
                p.WatchedAt))
            .ToListAsync(ct);

        return new UserStatsDto(
            TotalShows: totalShows,
            FavoriteShows: favoriteShows,
            MutedShows: mutedShows,
            ByStatus: byStatus,
            ByType: byType,
            TotalWatchedEpisodes: totalWatchedEpisodes,
            TotalTrackedEpisodes: totalTrackedEpisodes,
            WatchedTrackedEpisodes: watchedTrackedEpisodes,
            WatchedEpisodesWithRuntime: watchedEpisodesWithRuntime,
            WatchedEpisodesWithoutRuntime: watchedEpisodesWithoutRuntime,
            EstimatedWatchTimeMinutes: estimatedWatchTimeMinutes,
            UpcomingNext7Days: upcoming7,
            UpcomingNext30Days: upcoming30,
            RecentlyWatched: recentlyWatched);
    }
}
