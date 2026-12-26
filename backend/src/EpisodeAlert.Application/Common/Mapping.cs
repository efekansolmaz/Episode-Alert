using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Common;

public static class Mapping
{
    public static ShowSummaryDto ToSummary(this Show show, bool isFollowed)
    {
        var primary = PrimaryExternal(show);
        return new ShowSummaryDto(
            show.Id,
            primary is null ? $"internal:{show.Id:N}" : SourceKeys.Format(primary.Provider, primary.ExternalId),
            show.Title, show.OriginalTitle, show.Overview, show.PosterPath, show.BackdropPath, show.ShowType, show.Status,
            show.FirstAirDate, show.FirstAirDate?.Year, show.Genres, show.OriginCountry, isFollowed,
            show.DataOrigin == DataOrigin.DevSeed,
            show.ExternalIds.Where(e => e.Provider is ProviderKind.Tvmaze or ProviderKind.Tmdb or ProviderKind.Anilist or ProviderKind.DevSeed)
                .Select(e => ProviderNames.ToApi(e.Provider)).Distinct().ToList());
    }

    public static ShowSummaryDto ToSummary(this ProviderShowSummary s, Guid? internalId, bool isFollowed) => new(
        internalId, s.SourceKey, s.Title, s.OriginalTitle, s.Overview, s.PosterUrl, s.BackdropUrl, s.ShowType, s.Status,
        s.FirstAirDate, s.FirstAirDate?.Year, s.Genres, s.OriginCountry, isFollowed, false, [ProviderNames.ToApi(s.Provider)]);

    public static ShowRecommendationItemDto ToRecommendationItem(
        this ProviderRecommendation recommendation,
        Guid? internalId,
        bool isFollowed)
    {
        var s = recommendation.Summary;
        return new ShowRecommendationItemDto(
            internalId, s.SourceKey, s.Title, s.OriginalTitle, s.Overview, s.PosterUrl, s.BackdropUrl, s.ShowType, s.Status,
            s.FirstAirDate, s.FirstAirDate?.Year, s.Genres, s.OriginCountry, isFollowed, false, [ProviderNames.ToApi(s.Provider)],
            recommendation.RelationType);
    }

    private static ShowExternalId? PrimaryExternal(Show show) =>
        show.ExternalIds.OrderBy(e => e.Provider switch
        {
            ProviderKind.Anilist => 0,
            ProviderKind.Tvmaze => 1,
            ProviderKind.Tmdb => 2,
            ProviderKind.DevSeed => 3,
            _ => 9,
        }).FirstOrDefault(e => e.Provider is ProviderKind.Anilist or ProviderKind.Tvmaze or ProviderKind.Tmdb or ProviderKind.DevSeed);

    public static PlatformDto? ToDto(this StreamingPlatform? p) =>
        p is null ? null : new PlatformDto(p.Id, p.Name, p.LogoPath, p.WebsiteUrl, p.TmdbProviderId);

    public static ReleaseDto ToDto(this EpisodeRelease r) => new(
        r.Id, r.CountryCode, r.ScheduledAtUtc, r.IsTimeKnown, r.Status, r.Confidence, ProviderNames.ToApi(r.Source),
        r.Network, r.StreamingPlatform.ToDto(), r.LastVerifiedAt);

    public static CalendarItemDto ToCalendarItem(this EpisodeRelease r, Episode e, Show s, string requestedCountry,
        bool isFollowed, bool isWatched) => new(
        r.Id, e.Id, s.Id, s.Title, s.ShowType, s.PosterPath, e.SeasonNumber, e.EpisodeNumber, e.Name,
        r.ScheduledAtUtc, r.IsTimeKnown, r.CountryCode, ReleaseRegionResolver.IsRegionalMatch(r.CountryCode, requestedCountry),
        r.Status, r.Confidence, ProviderNames.ToApi(r.Source), r.Network, r.StreamingPlatform.ToDto(),
        isFollowed, isWatched, r.LastVerifiedAt, s.DataOrigin == DataOrigin.DevSeed);

    public static string ToHhMm(this TimeOnly t) => t.ToString("HH:mm");

    public static string? ExternalUrl(ProviderKind p, string id) => p switch
    {
        ProviderKind.Tvmaze => $"https://www.tvmaze.com/shows/{id}",
        ProviderKind.Tmdb => $"https://www.themoviedb.org/tv/{id}",
        ProviderKind.Anilist => $"https://anilist.co/anime/{id}",
        ProviderKind.Imdb => $"https://www.imdb.com/title/{id}/",
        ProviderKind.Thetvdb => $"https://thetvdb.com/dereferrer/series/{id}",
        ProviderKind.Mal => $"https://myanimelist.net/anime/{id}",
        _ => null,
    };

    public static IReadOnlyList<string> Attribution(IEnumerable<ProviderKind> providers)
    {
        var list = new List<string>();
        var set = providers.ToHashSet();
        if (set.Contains(ProviderKind.Tmdb)) list.Add("This product uses the TMDB API but is not endorsed or certified by TMDB.");
        if (set.Contains(ProviderKind.Tvmaze)) list.Add("TV data provided by TVmaze.com (CC BY-SA 4.0).");
        if (set.Contains(ProviderKind.Anilist)) list.Add("Anime data provided by AniList.co.");
        if (set.Contains(ProviderKind.DevSeed)) list.Add("Development demo data — not real release information.");
        return list;
    }
}

/// <summary>Region and timezone context of a user.</summary>
public sealed record UserContext(
    Guid UserId,
    TimeZoneInfo TimeZone,
    string TimeZoneId,
    string PrimaryCountry,
    IReadOnlyList<string> AdditionalCountries,
    string DefaultCountry,
    string Language,
    QuietHours? QuietHours);

public sealed class UserContextLoader(IAppDbContext db)
{
    public async Task<UserContext> LoadAsync(Guid userId, CancellationToken ct)
    {
        var prefs = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct)
                    ?? new UserPreferences { UserId = userId };
        var regions = await db.UserRegions.AsNoTracking().Where(r => r.UserId == userId).ToListAsync(ct);
        return Build(userId, prefs, regions);
    }

    public async Task<Dictionary<Guid, UserContext>> LoadBatchAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        var prefsByUser = await db.UserPreferences.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId))
            .ToDictionaryAsync(p => p.UserId, ct);

        var regionsByUser = (await db.UserRegions.AsNoTracking()
            .Where(r => userIds.Contains(r.UserId))
            .ToListAsync(ct))
            .GroupBy(r => r.UserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = new Dictionary<Guid, UserContext>(userIds.Count);
        foreach (var userId in userIds)
        {
            var prefs = prefsByUser.GetValueOrDefault(userId) ?? new UserPreferences { UserId = userId };
            var regions = regionsByUser.GetValueOrDefault(userId) ?? [];
            result[userId] = Build(userId, prefs, regions);
        }
        return result;
    }

    private static UserContext Build(Guid userId, UserPreferences prefs, List<UserRegion> regions)
    {
        var primary = regions.FirstOrDefault(r => r.IsPrimary)?.CountryCode ?? prefs.DefaultCountryCode;
        var additional = regions.Where(r => !r.IsPrimary).Select(r => r.CountryCode).ToList();
        return new UserContext(
            userId,
            TimeZones.FindOrUtc(prefs.TimeZone),
            prefs.TimeZone,
            primary,
            additional,
            prefs.DefaultCountryCode,
            prefs.Language,
            prefs.GetQuietHours());
    }
}
