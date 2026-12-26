using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Calendar;

/// <summary>Region-resolved release queries shared by calendar, dashboard, show detail and watchlist.</summary>
public sealed class ReleaseQueries(IAppDbContext db)
{
    public const int NextReleaseHorizonDays = 365;

    public sealed record ReleaseRow(
        Guid ReleaseId,
        Guid EpisodeId,
        Guid ShowId,
        string ShowTitle,
        ShowType ShowType,
        string? ShowPosterPath,
        DataOrigin ShowDataOrigin,
        int SeasonNumber,
        int EpisodeNumber,
        string? EpisodeName,
        int? EpisodeRuntime,
        DateTimeOffset ScheduledAtUtc,
        bool IsTimeKnown,
        string CountryCode,
        ReleaseStatus Status,
        Confidence Confidence,
        ProviderKind Source,
        string? Network,
        Guid? StreamingPlatformId,
        string? PlatformName,
        string? PlatformLogoPath,
        string? PlatformWebsiteUrl,
        DateTimeOffset? LastVerifiedAt) : IReleaseCandidate
    {
        public DateOnly ReleaseDateUtc => DateOnly.FromDateTime(ScheduledAtUtc.UtcDateTime);

        public PlatformDto? ToPlatformDto() =>
            StreamingPlatformId is { } platformId && PlatformName is not null
                ? new PlatformDto(platformId, PlatformName, PlatformLogoPath, PlatformWebsiteUrl)
                : null;

        public CalendarItemDto ToCalendarItem(string requestedCountry, bool isFollowed, bool isWatched) =>
            new(
                ReleaseId,
                EpisodeId,
                ShowId,
                ShowTitle,
                ShowType,
                ShowPosterPath,
                SeasonNumber,
                EpisodeNumber,
                EpisodeName,
                ScheduledAtUtc,
                IsTimeKnown,
                CountryCode,
                ReleaseRegionResolver.IsRegionalMatch(CountryCode, requestedCountry),
                Status,
                Confidence,
                ProviderNames.ToApi(Source),
                Network,
                ToPlatformDto(),
                isFollowed,
                isWatched,
                LastVerifiedAt,
                ShowDataOrigin == DataOrigin.DevSeed);
    }

    /// <summary>Loads minimal scalar release projections matching a filter without loading full Show/Episode text payloads.</summary>
    public Task<List<ReleaseRow>> LoadAsync(IQueryable<EpisodeRelease> query, CancellationToken ct) =>
        query.AsNoTracking()
            .Select(r => new ReleaseRow(
                r.Id,
                r.EpisodeId,
                r.Episode!.ShowId,
                r.Episode.Show!.Title,
                r.Episode.Show.ShowType,
                r.Episode.Show.PosterPath,
                r.Episode.Show.DataOrigin,
                r.Episode.SeasonNumber,
                r.Episode.EpisodeNumber,
                r.Episode.Name,
                r.Episode.Runtime,
                r.ScheduledAtUtc,
                r.IsTimeKnown,
                r.CountryCode,
                r.Status,
                r.Confidence,
                r.Source,
                r.Network,
                r.StreamingPlatformId,
                r.StreamingPlatform != null ? r.StreamingPlatform.Name : null,
                r.StreamingPlatform != null ? r.StreamingPlatform.LogoPath : null,
                r.StreamingPlatform != null ? r.StreamingPlatform.WebsiteUrl : null,
                r.LastVerifiedAt))
            .ToListAsync(ct);

    /// <summary>Picks one release per episode for the requested country (see docs/API.md calendar).</summary>
    public static List<ReleaseRow> ResolvePerEpisode(IEnumerable<ReleaseRow> rows, string country, IReadOnlyCollection<string> additional, bool includeOriginal)
    {
        var result = new List<ReleaseRow>();
        foreach (var group in rows.GroupBy(r => r.EpisodeId))
        {
            var chosen = ReleaseRegionResolver.Resolve(group, country, additional, includeOriginal);
            if (chosen is not null) result.Add(chosen);
        }
        return result;
    }

    public async Task<(HashSet<Guid> Followed, HashSet<Guid> Watched)> UserStateAsync(Guid userId, IEnumerable<ReleaseRow> rows, CancellationToken ct)
    {
        var rowList = rows as IReadOnlyCollection<ReleaseRow> ?? rows.ToList();
        var showIds = rowList.Select(r => r.ShowId).Distinct().ToList();
        var episodeIds = rowList.Select(r => r.EpisodeId).Distinct().ToList();
        var followed = showIds.Count == 0 ? [] : (await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId && showIds.Contains(us.ShowId)).Select(us => us.ShowId).ToListAsync(ct)).ToHashSet();
        var watched = episodeIds.Count == 0 ? [] : (await db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && p.IsWatched && episodeIds.Contains(p.EpisodeId)).Select(p => p.EpisodeId).ToListAsync(ct)).ToHashSet();
        return (followed, watched);
    }

    /// <summary>Next upcoming effective release per show for the user's regions within the horizon.</summary>
    public async Task<Dictionary<Guid, CalendarItemDto>> NextReleasesAsync(UserContext ctx, IReadOnlyCollection<Guid> showIds, DateTimeOffset now, CancellationToken ct)
    {
        if (showIds.Count == 0) return [];
        // Date-only releases are stored at 12:00Z; include releases from the start of today so "today" items stay visible.
        var from = now.AddHours(-12);
        var to = now.AddDays(NextReleaseHorizonDays);
        var todayUtc = DateOnly.FromDateTime(now.UtcDateTime);
        var rows = await LoadAsync(
            db.EpisodeReleases.Where(r =>
                showIds.Contains(r.Episode!.ShowId) &&
                r.ScheduledAtUtc >= from &&
                r.ScheduledAtUtc <= to &&
                r.Status != ReleaseStatus.AiredConfirmed),
            ct);
        var nextPerShow = ResolvePerEpisode(rows, ctx.PrimaryCountry, ctx.AdditionalCountries, true)
            .Where(r => r.IsTimeKnown ? r.ScheduledAtUtc > now : r.ReleaseDateUtc >= todayUtc)
            .GroupBy(r => r.ShowId)
            .Select(g => g.OrderBy(r => r.ScheduledAtUtc).ThenBy(r => r.SeasonNumber).ThenBy(r => r.EpisodeNumber).First())
            .ToList();
        if (nextPerShow.Count == 0) return [];
        var (followed, watched) = await UserStateAsync(ctx.UserId, nextPerShow, ct);
        return nextPerShow.ToDictionary(
            next => next.ShowId,
            next => next.ToCalendarItem(ctx.PrimaryCountry, followed.Contains(next.ShowId), watched.Contains(next.EpisodeId)));
    }
}

public sealed record CalendarQuery(
    string? Country, DateOnly? From, DateOnly? To, string? TimeZone, ShowType? ShowType, Guid? Platform,
    ReleaseStatus? Status, bool FollowedOnly = true, bool IncludeOriginal = true, bool MyServices = false);

public sealed class CalendarService(
    IAppDbContext db, ICurrentUser currentUser, UserContextLoader contexts, ReleaseQueries releases, TimeProvider clock,
    UserStreamingPlatformMatcher? streamingMatcher = null)
{
    public const int MaxRangeDays = 62;
    public const int MaxGlobalRangeDays = 45;
    public const int MaxGlobalReleaseRows = 2500;

    public async Task<CalendarResponse> GetAsync(CalendarQuery q, CancellationToken ct)
    {
        var ctx = await contexts.LoadAsync(currentUser.UserId, ct);
        var tzId = q.TimeZone is not null && TimeZones.IsValid(q.TimeZone) ? q.TimeZone : ctx.TimeZoneId;
        var tz = TimeZones.FindOrUtc(tzId);
        var country = q.Country is not null ? q.Country.Trim().ToUpperInvariant() : ctx.PrimaryCountry;
        var todayLocal = DateOnly.FromDateTime(TimeZones.ToLocal(clock.GetUtcNow(), tz));
        var from = q.From ?? new DateOnly(todayLocal.Year, todayLocal.Month, 1);
        var to = q.To ?? from.AddMonths(1).AddDays(-1);
        if (to < from) throw new BadRequestException("'to' must be on or after 'from'.", "validation_failed");
        var maxRange = q.FollowedOnly ? MaxRangeDays : MaxGlobalRangeDays;
        if (to.DayNumber - from.DayNumber > maxRange)
        {
            throw new BadRequestException(
                q.FollowedOnly
                    ? $"Range must not exceed {MaxRangeDays} days."
                    : $"Range must not exceed {MaxGlobalRangeDays} days when followedOnly is false.",
                "validation_failed");
        }

        var startUtc = TimeZones.ToUtc(from.ToDateTime(TimeOnly.MinValue), tz);
        var endUtc = TimeZones.ToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), tz);
        var additional = country == ctx.PrimaryCountry ? ctx.AdditionalCountries : [];
        // Widen by a day for date-only releases (12:00Z) and filter by local/UTC date afterwards.
        var query = db.EpisodeReleases.Where(r => r.ScheduledAtUtc >= startUtc.AddDays(-1) && r.ScheduledAtUtc < endUtc.AddDays(1));
        if (!q.IncludeOriginal)
        {
            var allowedCountries = additional
                .Append(country)
                .Append(RegionCodes.Worldwide)
                .Select(c => c.Trim().ToUpperInvariant())
                .Where(c => c.Length == 2)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            query = query.Where(r => allowedCountries.Contains(r.CountryCode));
        }
        if (q.FollowedOnly)
        {
            var followed = db.UserShows.Where(us => us.UserId == ctx.UserId).Select(us => us.ShowId);
            query = query.Where(r => followed.Contains(r.Episode!.ShowId));
        }
        if (q.ShowType is { } type) query = query.Where(r => r.Episode!.Show!.ShowType == type);
        if (q.MyServices)
        {
            var matcher = streamingMatcher ?? new UserStreamingPlatformMatcher(db);
            var subscribedPlatformIds = await matcher.ResolveSubscribedLocalPlatformIdsAsync(ctx.UserId, ct);
            if (subscribedPlatformIds.Count == 0)
            {
                return new CalendarResponse(country, tzId, from, to, []);
            }

            query = query.Where(r =>
                db.PlatformAvailability.Any(a =>
                    a.ShowId == r.Episode!.ShowId &&
                    a.CountryCode == country &&
                    a.AvailabilityType == AvailabilityType.Flatrate &&
                    subscribedPlatformIds.Contains(a.StreamingPlatformId)));
        }
        if (!q.FollowedOnly)
        {
            query = query.OrderBy(r => r.ScheduledAtUtc).ThenBy(r => r.EpisodeId).ThenBy(r => r.Id).Take(MaxGlobalReleaseRows);
        }

        var rows = await releases.LoadAsync(query, ct);
        var resolved = ReleaseQueries.ResolvePerEpisode(rows, country, additional, q.IncludeOriginal)
            .Where(r => InRange(r, tz, from, to));
        if (q.Platform is { } platform) resolved = resolved.Where(r => r.StreamingPlatformId == platform);
        if (q.Status is { } status) resolved = resolved.Where(r => r.Status == status);

        var list = resolved.ToList();
        var (followedSet, watched) = await releases.UserStateAsync(ctx.UserId, list, ct);
        var items = list.OrderBy(r => r.ScheduledAtUtc).ThenBy(r => r.ShowTitle).ThenBy(r => r.EpisodeNumber)
            .Select(r => r.ToCalendarItem(country, followedSet.Contains(r.ShowId), watched.Contains(r.EpisodeId)))
            .ToList();
        return new CalendarResponse(country, tzId, from, to, items);
    }

    private static bool InRange(ReleaseQueries.ReleaseRow r, TimeZoneInfo tz, DateOnly from, DateOnly to)
    {
        var date = r.IsTimeKnown ? DateOnly.FromDateTime(TimeZones.ToLocal(r.ScheduledAtUtc, tz)) : r.ReleaseDateUtc;
        return date >= from && date <= to;
    }

    public async Task<IReadOnlyList<CalendarItemDto>> GetUpcomingAsync(int limit, CancellationToken ct)
    {
        var ctx = await contexts.LoadAsync(currentUser.UserId, ct);
        var now = clock.GetUtcNow();
        var followed = db.UserShows.Where(us => us.UserId == ctx.UserId).Select(us => us.ShowId);
        var rows = await releases.LoadAsync(db.EpisodeReleases.Where(r => followed.Contains(r.Episode!.ShowId) &&
                                                                       r.ScheduledAtUtc >= now.AddHours(-12) &&
                                                                       r.ScheduledAtUtc <= now.AddDays(90)), ct);
        var resolved = ReleaseQueries.ResolvePerEpisode(rows, ctx.PrimaryCountry, ctx.AdditionalCountries, true)
            .Where(r => r.Status != ReleaseStatus.AiredConfirmed &&
                        (r.IsTimeKnown ? r.ScheduledAtUtc > now : r.ReleaseDateUtc >= DateOnly.FromDateTime(now.UtcDateTime)))
            .OrderBy(r => r.ScheduledAtUtc).Take(Math.Clamp(limit, 1, 50)).ToList();
        var (_, watched) = await releases.UserStateAsync(ctx.UserId, resolved, ct);
        return resolved.Select(r => r.ToCalendarItem(ctx.PrimaryCountry, true, watched.Contains(r.EpisodeId))).ToList();
    }

    public async Task<IReadOnlyList<CalendarItemDto>> GetMissedAsync(int days, int limit, CancellationToken ct)
    {
        var clampedDays = Math.Clamp(days, 1, 30);
        var clampedLimit = Math.Clamp(limit, 1, 50);

        var ctx = await contexts.LoadAsync(currentUser.UserId, ct);
        var now = clock.GetUtcNow();
        var windowStart = now.AddDays(-clampedDays);
        var todayLocal = DateOnly.FromDateTime(TimeZones.ToLocal(now, ctx.TimeZone));
        var fromDate = todayLocal.AddDays(-clampedDays);

        var activeFollowed = db.UserShows
            .Where(us => us.UserId == ctx.UserId && us.TrackingStatus != TrackingStatus.Dropped)
            .Select(us => us.ShowId);

        var rows = await releases.LoadAsync(
            db.EpisodeReleases.Where(r =>
                activeFollowed.Contains(r.Episode!.ShowId) &&
                r.ScheduledAtUtc >= windowStart.AddDays(-1) &&
                r.ScheduledAtUtc <= now.AddDays(1) &&
                !db.UserEpisodeProgress.Any(p => p.UserId == ctx.UserId && p.IsWatched && p.EpisodeId == r.EpisodeId)),
            ct);

        if (rows.Count == 0) return [];

        return ReleaseQueries.ResolvePerEpisode(rows, ctx.PrimaryCountry, ctx.AdditionalCountries, includeOriginal: true)
            .Where(r => IsRecentlyAired(r, now, windowStart, todayLocal, fromDate))
            .OrderByDescending(r => r.ScheduledAtUtc)
            .ThenBy(r => r.ShowTitle, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(r => r.SeasonNumber)
            .ThenByDescending(r => r.EpisodeNumber)
            .Take(clampedLimit)
            .Select(r => r.ToCalendarItem(ctx.PrimaryCountry, true, false))
            .ToList();
    }

    private static bool IsRecentlyAired(
        ReleaseQueries.ReleaseRow release,
        DateTimeOffset now,
        DateTimeOffset windowStart,
        DateOnly todayLocal,
        DateOnly fromDate)
    {
        if (release.Status is ReleaseStatus.Unknown or ReleaseStatus.Delayed) return false;

        if (release.IsTimeKnown)
        {
            return release.ScheduledAtUtc <= now && release.ScheduledAtUtc >= windowStart;
        }

        return (release.Status == ReleaseStatus.AiredConfirmed &&
                release.ReleaseDateUtc >= fromDate &&
                release.ReleaseDateUtc <= todayLocal) ||
               (release.ReleaseDateUtc >= fromDate &&
                release.ReleaseDateUtc < todayLocal);
    }

    public async Task<IReadOnlyList<CalendarItemDto>> GetTodayAsync(CancellationToken ct)
    {
        var ctx = await contexts.LoadAsync(currentUser.UserId, ct);
        var today = DateOnly.FromDateTime(TimeZones.ToLocal(clock.GetUtcNow(), ctx.TimeZone));
        var startUtc = TimeZones.ToUtc(today.ToDateTime(TimeOnly.MinValue), ctx.TimeZone);
        var endUtc = TimeZones.ToUtc(today.AddDays(1).ToDateTime(TimeOnly.MinValue), ctx.TimeZone);

        var allowedCountries = ctx.AdditionalCountries
            .Append(ctx.PrimaryCountry)
            .Append(RegionCodes.Worldwide)
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c => c.Length == 2)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var followedQuery = db.UserShows.Where(us => us.UserId == ctx.UserId).Select(us => us.ShowId);

        var rows = await releases.LoadAsync(
            db.EpisodeReleases.Where(r =>
                r.ScheduledAtUtc >= startUtc.AddDays(-1)
                && r.ScheduledAtUtc < endUtc.AddDays(1)
                && (allowedCountries.Contains(r.CountryCode) || followedQuery.Contains(r.Episode!.ShowId))),
            ct);
        if (rows.Count == 0) return [];

        var showIds = rows.Select(r => r.ShowId).Distinct().ToList();
        var followedSet = (await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == ctx.UserId && showIds.Contains(us.ShowId))
            .Select(us => us.ShowId)
            .ToListAsync(ct)).ToHashSet();

        var followedRows = ReleaseQueries.ResolvePerEpisode(
                rows.Where(r => followedSet.Contains(r.ShowId)),
                ctx.PrimaryCountry,
                ctx.AdditionalCountries,
                includeOriginal: true)
            .Where(r => InRange(r, ctx.TimeZone, today, today))
            .ToList();

        var seenEpisodes = followedRows.Select(r => r.EpisodeId).ToHashSet();
        var regionalRows = ReleaseQueries.ResolvePerEpisode(
                rows,
                ctx.PrimaryCountry,
                ctx.AdditionalCountries,
                includeOriginal: false)
            .Where(r => !seenEpisodes.Contains(r.EpisodeId) && InRange(r, ctx.TimeZone, today, today))
            .ToList();

        var combined = followedRows.Concat(regionalRows).ToList();
        if (combined.Count == 0) return [];

        var episodeIds = combined.Select(r => r.EpisodeId).Distinct().ToList();
        var watched = (await db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == ctx.UserId && p.IsWatched && episodeIds.Contains(p.EpisodeId))
            .Select(p => p.EpisodeId)
            .ToListAsync(ct)).ToHashSet();

        return combined
            .Select(r => r.ToCalendarItem(
                ctx.PrimaryCountry,
                followedSet.Contains(r.ShowId),
                watched.Contains(r.EpisodeId)))
            .OrderByDescending(i => i.IsFollowed)
            .ThenBy(i => i.ScheduledAtUtc)
            .ThenBy(i => i.ShowTitle)
            .ThenBy(i => i.EpisodeNumber)
            .Take(30)
            .ToList();
    }
}
