using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Services;

/// <summary>Chooses the single effective release of an episode for a user's regions.</summary>
public static class ReleaseRegionResolver
{
    public static T? Resolve<T>(
        IEnumerable<T> releases,
        string primaryCountry,
        IReadOnlyCollection<string> additionalCountries,
        bool includeOriginal = true) where T : class, IReleaseCandidate
    {
        var list = releases as IReadOnlyCollection<T> ?? releases.ToList();
        if (list.Count == 0) return null;

        var primary = Best(list.Where(r => r.CountryCode == primaryCountry));
        if (primary is not null) return primary;

        var worldwide = Best(list.Where(r => r.CountryCode == RegionCodes.Worldwide));
        if (worldwide is not null) return worldwide;

        var additional = list.Where(r => additionalCountries.Contains(r.CountryCode))
            .GroupBy(r => r.CountryCode)
            .Select(g => Best(g)!)
            .OrderBy(r => r.ScheduledAtUtc)
            .FirstOrDefault();
        if (additional is not null) return additional;

        if (!includeOriginal) return null;
        return list.GroupBy(r => r.CountryCode).Select(g => Best(g)!).OrderBy(r => r.ScheduledAtUtc).FirstOrDefault();
    }

    /// <summary>Within one country prefer higher confidence, then precise sources over date-only ones.</summary>
    private static T? Best<T>(IEnumerable<T> sameCountry) where T : class, IReleaseCandidate =>
        sameCountry
            .OrderByDescending(r => r.Confidence)
            .ThenBy(r => SourcePriority(r.Source))
            .FirstOrDefault();

    public static int SourcePriority(ProviderKind source) => source switch
    {
        ProviderKind.Anilist => 0,
        ProviderKind.Tvmaze => 1,
        ProviderKind.Tmdb => 2,
        _ => 3,
    };

    public static bool IsRegionalMatch(string releaseCountry, string requestedCountry) =>
        releaseCountry == requestedCountry || releaseCountry == RegionCodes.Worldwide;
}
