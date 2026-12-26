using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Infrastructure.Providers.Fixtures;

/// <summary>
/// Deterministic in-memory provider adapters used ONLY by automated tests when Providers:Mode=Fixtures
/// (refused in Production). Includes "Fixture Chronicles" (tvmaze:900001) for the Playwright E2E journey.
/// </summary>
public sealed class FixtureTvMazeProvider(TimeProvider? clock = null) : ITvMazeProvider
{
    public const string FixtureShowId = "900001";
    public ProviderKind Kind => ProviderKind.Tvmaze;
    public bool IsConfigured => true;

    public bool PostAirConfirmed { get; set; }
    public DateTimeOffset? OverrideEpisode2At { get; set; }

    private readonly DateTimeOffset _baseDay =
        new DateTimeOffset((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.Date, TimeSpan.Zero).AddHours(18);

    private ProviderShowDetails BuildShow()
    {
        var ep1At = _baseDay.AddDays(-5);
        var ep2At = OverrideEpisode2At ?? _baseDay.AddDays(2);
        var ep3At = _baseDay.AddDays(9);
        var summary = new ProviderShowSummary(
            ProviderKind.Tvmaze, FixtureShowId, "Fixture Chronicles", null,
            "An expedition crew tracks anomalous broadcast signals across the globe.",
            null, null, ShowType.Tv, "running", DateOnly.FromDateTime(ep1At.UtcDateTime),
            ["Drama", "Science-Fiction"], "US", 99,
            new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt9000010" });
        var seasons = new List<ProviderSeason> { new(1, "Season 1", "The first transmission.", summary.FirstAirDate) };
        var episodes = new List<ProviderEpisode>
        {
            new(1, 1, "Signal at Dawn", "The first signal arrives.", 45, DateOnly.FromDateTime(ep1At.UtcDateTime),
                new ProviderReleaseInfo(RegionCodes.Worldwide, ep1At, true, Confidence.High, "Netflix", "Netflix"),
                "tvmaze:episode:9000011", PostAirConfirmed, "Running"),
            new(1, 2, "The Meridian Drift", "The crew follows the drift.", 48, DateOnly.FromDateTime(ep2At.UtcDateTime),
                new ProviderReleaseInfo(RegionCodes.Worldwide, ep2At, true, Confidence.High, "Netflix", "Netflix"),
                "tvmaze:episode:9000012", false, "Running"),
            new(1, 3, "Quiet Horizon", "Transmission from Istanbul.", 50, DateOnly.FromDateTime(ep3At.UtcDateTime),
                new ProviderReleaseInfo("TR", ep3At, true, Confidence.High, "TRT", null),
                "tvmaze:episode:9000013", false, "Running"),
        };
        return new ProviderShowDetails(summary, null, "en", "Netflix", seasons, episodes);
    }

    public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct)
    {
        var show = BuildShow().Summary;
        IReadOnlyList<ProviderShowSummary> list = show.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ? [show] : [];
        return Task.FromResult(list);
    }

    public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
        Task.FromResult(externalId == FixtureShowId ? BuildShow() : null);

    public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);

    public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct)
    {
        var d = BuildShow();
        IReadOnlyList<ProviderScheduleEntry> entries = d.Episodes.Where(e => e.AirDate == date)
            .Select(e => new ProviderScheduleEntry(d.Summary, e)).ToList();
        return Task.FromResult(entries);
    }

    public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
        Task.FromResult(externalProvider == ProviderKind.Imdb && externalId == "tt9000010" ? FixtureShowId : null);
}

public sealed class FixtureTmdbProvider : ITmdbProvider
{
    public const string FixtureShowId = "800001";
    public ProviderKind Kind => ProviderKind.Tmdb;
    public bool IsConfigured => true;

    private static ProviderShowSummary Summary() => new(
        ProviderKind.Tmdb, FixtureShowId, "Fixture Chronicles", null,
        "An expedition crew tracks anomalous broadcast signals across the globe.",
        null, null, ShowType.Tv, "running", new DateOnly(2026, 11, 1), ["Drama", "Sci-Fi & Fantasy"], "US", 95,
        new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt9000010" });

    private static ProviderShowSummary Page2Summary() => new(
        ProviderKind.Tmdb, "800002", "Fixture Horizon", null,
        "A second deterministic fixture series returned on page 2 of Discover.",
        null, null, ShowType.Tv, "running", new DateOnly(2026, 10, 15), ["Drama", "Sci-Fi & Fantasy"], "US", 82,
        new Dictionary<ProviderKind, string>());

    private static ProviderShowSummary OutpostSummary() => new(
        ProviderKind.Tmdb, "800003", "Fixture Outpost", null,
        "A remote listening station detects echoes from another decade.",
        null, null, ShowType.Tv, "ended", new DateOnly(2025, 4, 12), ["Drama", "Mystery"], "GB", 74,
        new Dictionary<ProviderKind, string>());

    private static ProviderShowSummary FixtureAnimeSummary() => new(
        ProviderKind.Tmdb, "800004", "Fixture Starlight Anime", null,
        "A deterministic fixture anime title available on Crunchyroll and Netflix.",
        null, null, ShowType.Anime, "running", new DateOnly(2026, 9, 10), ["Animation", "Sci-Fi & Fantasy"], "JP", 86,
        new Dictionary<ProviderKind, string>());

    private sealed record FixtureAvailabilityEntry(
        ProviderShowSummary Summary,
        string Region,
        int ProviderId,
        AvailabilityType Type,
        string[] GenreIds);

    private static IReadOnlyList<FixtureAvailabilityEntry> BuildFixtureAvailabilityEntries() =>
    [
        new(Summary(), "TR", 8, AvailabilityType.Flatrate, ["18", "10765"]),
        new(Summary(), "US", 8, AvailabilityType.Flatrate, ["18", "10765"]),
        new(Page2Summary(), "TR", 337, AvailabilityType.Flatrate, ["18", "10765"]),
        new(Page2Summary(), "US", 15, AvailabilityType.Flatrate, ["18", "10765"]),
        new(OutpostSummary(), "TR", 341, AvailabilityType.Rent, ["18", "9648"]),
        new(OutpostSummary(), "US", 337, AvailabilityType.Buy, ["18", "9648"]),
        new(FixtureAnimeSummary(), "TR", 283, AvailabilityType.Flatrate, ["16", "10765"]),
        new(FixtureAnimeSummary(), "TR", 8, AvailabilityType.Flatrate, ["16", "10765"]),
        new(FixtureAnimeSummary(), "US", 283, AvailabilityType.Flatrate, ["16", "10765"]),
    ];

    public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderShowSummary>>(Summary().Title.Contains(query, StringComparison.OrdinalIgnoreCase) ? [Summary()] : []);

    public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct)
    {
        var hasWatchFilters = (query.TmdbWatchProviderIds is { Count: > 0 }) || (query.AvailabilityTypes is { Count: > 0 });
        if (!hasWatchFilters)
        {
            return Task.FromResult<IReadOnlyList<ProviderShowSummary>>(query.Page switch
            {
                1 => [Summary()],
                2 => [Page2Summary()],
                _ => [],
            });
        }

        var region = string.IsNullOrWhiteSpace(query.WatchRegion) ? "US" : query.WatchRegion.Trim().ToUpperInvariant();
        var providerFilter = query.TmdbWatchProviderIds is { Count: > 0 } pids ? pids.ToHashSet() : null;
        var availabilityFilter = query.AvailabilityTypes is { Count: > 0 } atypes ? atypes.ToHashSet() : null;
        var requiredGenres = string.IsNullOrWhiteSpace(query.Genre)
            ? []
            : query.Genre.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var matched = BuildFixtureAvailabilityEntries()
            .Where(e => string.Equals(e.Region, region, StringComparison.OrdinalIgnoreCase))
            .Where(e => providerFilter is null || providerFilter.Contains(e.ProviderId))
            .Where(e => availabilityFilter is null || availabilityFilter.Contains(e.Type))
            .Where(e => string.IsNullOrWhiteSpace(query.Country) || string.Equals(e.Summary.OriginCountry, query.Country, StringComparison.OrdinalIgnoreCase))
            .Where(e => requiredGenres.Length == 0 || requiredGenres.All(g =>
                e.GenreIds.Contains(g, StringComparer.OrdinalIgnoreCase) ||
                e.Summary.Genres.Contains(g, StringComparer.OrdinalIgnoreCase)))
            .Select(e => e.Summary)
            .DistinctBy(s => s.ExternalId)
            .OrderByDescending(s => s.Popularity ?? 0)
            .ThenBy(s => s.Title, StringComparer.Ordinal)
            .Skip((Math.Clamp(query.Page, 1, 20) - 1) * 20)
            .Take(20)
            .ToList();

        return Task.FromResult<IReadOnlyList<ProviderShowSummary>>(matched);
    }

    public Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct)
    {
        var region = countryCode.Trim().ToUpperInvariant();
        IReadOnlyList<ProviderWatchProvider> list = region switch
        {
            "TR" =>
            [
                new(8, "Netflix", null, 1),
                new(337, "Disney+", null, 2),
                new(341, "BluTV", null, 3),
                new(283, "Crunchyroll", null, 4),
                new(119, "Amazon Prime Video", null, 5),
            ],
            "US" =>
            [
                new(8, "Netflix", null, 1),
                new(15, "Hulu", null, 2),
                new(337, "Disney+", null, 3),
                new(283, "Crunchyroll", null, 4),
                new(9, "Amazon Prime Video", null, 5),
            ],
            _ =>
            [
                new(8, "Netflix", null, 1),
                new(337, "Disney+", null, 2),
                new(283, "Crunchyroll", null, 3),
                new(119, "Amazon Prime Video", null, 4),
            ],
        };
        return Task.FromResult(list);
    }

    public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderGenre>>([new("18", "Drama"), new("10765", "Sci-Fi & Fantasy")]);

    public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
    {
        ProviderShowSummary? match = externalId switch
        {
            FixtureShowId => Summary(),
            "800002" => Page2Summary(),
            "800003" => OutpostSummary(),
            "800004" => FixtureAnimeSummary(),
            _ => null,
        };
        return Task.FromResult(match is null ? null : new ProviderShowDetails(match, null, "en", "Netflix", [], []));
    }

    public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct)
    {
        var maxResults = Math.Clamp(limit, 1, 12);
        IReadOnlyList<ProviderRecommendation> items = tmdbId == FixtureShowId
            ? new List<ProviderRecommendation>
            {
                new(Page2Summary(), RecommendationRelationType.Similar),
                new(OutpostSummary(), RecommendationRelationType.Similar),
            }.Take(maxResults).ToList()
            : [];
        return Task.FromResult(items);
    }

    public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct)
    {
        IReadOnlyList<ProviderAvailability> list = tmdbId switch
        {
            FixtureShowId =>
            [
                new("US", 8, "Netflix", null, AvailabilityType.Flatrate),
                new("US", 15, "Hulu", null, AvailabilityType.Rent),
                new("US", 9, "Amazon Prime Video", null, AvailabilityType.Buy),
                new("US", 300, "Pluto TV", null, AvailabilityType.Free),
                new("US", 73, "Tubi TV", null, AvailabilityType.Ads),
                new("TR", 8, "Netflix", null, AvailabilityType.Flatrate),
                new("TR", 119, "Amazon Prime Video", null, AvailabilityType.Flatrate),
                new("TR", 341, "BluTV", null, AvailabilityType.Rent),
            ],
            "800002" =>
            [
                new("US", 15, "Hulu", null, AvailabilityType.Flatrate),
                new("TR", 337, "Disney+", null, AvailabilityType.Flatrate),
            ],
            "800003" =>
            [
                new("US", 337, "Disney+", null, AvailabilityType.Buy),
                new("TR", 341, "BluTV", null, AvailabilityType.Rent),
            ],
            "800004" =>
            [
                new("US", 283, "Crunchyroll", null, AvailabilityType.Flatrate),
                new("TR", 283, "Crunchyroll", null, AvailabilityType.Flatrate),
                new("TR", 8, "Netflix", null, AvailabilityType.Flatrate),
            ],
            _ => [],
        };
        return Task.FromResult(list);
    }

    public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
        Task.FromResult(externalProvider == ProviderKind.Imdb && externalId == "tt9000010" ? FixtureShowId : null);

    public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
        string tmdbId,
        int seasonNumber,
        string? originCountry,
        string? network,
        string? showStatus,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
}

public sealed class FixtureAniListProvider : IAniListProvider
{
    private static readonly DateTimeOffset BaseDay = new(2026, 11, 18, 15, 0, 0, TimeSpan.Zero);
    public const string FixtureAnimeId = "700001";
    public ProviderKind Kind => ProviderKind.Anilist;
    public bool IsConfigured => true;
    public IReadOnlyList<ProviderGenre> Genres => [new("Adventure", "Adventure"), new("Fantasy", "Fantasy")];

    private static ProviderShowDetails BuildAnime()
    {
        var ep1 = BaseDay.AddDays(3);
        var summary = new ProviderShowSummary(ProviderKind.Anilist, FixtureAnimeId, "Aether Journey", "エーテルの旅",
            "A mage catalogues forgotten spells across the northern continent.", null, null, ShowType.Anime,
            "running", DateOnly.FromDateTime(ep1.UtcDateTime), ["Adventure", "Fantasy"], "JP", 88,
            new Dictionary<ProviderKind, string> { [ProviderKind.Mal] = "700001" });
        return new ProviderShowDetails(summary, null, "ja", "Madhouse",
            [new(1, "Season 1", null, summary.FirstAirDate)],
            [new(1, 1, "Episode 1", null, 24, DateOnly.FromDateTime(ep1.UtcDateTime),
                new ProviderReleaseInfo("JP", ep1, true, Confidence.High, "Madhouse", null), "anilist:airing:7000011", false, "RELEASING")]);
    }

    private static ProviderShowSummary RelatedAnimeSummary(string id, string title, string? originalTitle, int year, double popularity) => new(
        ProviderKind.Anilist, id, title, originalTitle,
        "Deterministic fixture related anime title.", null, null, ShowType.Anime,
        "running", new DateOnly(year, 1, 10), ["Adventure", "Fantasy"], "JP", popularity,
        new Dictionary<ProviderKind, string> { [ProviderKind.Mal] = id });

    public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct)
    {
        var s = BuildAnime().Summary;
        IReadOnlyList<ProviderShowSummary> list = s.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ? [s] : [];
        return Task.FromResult(list);
    }

    public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderShowSummary>>([BuildAnime().Summary]);

    public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct)
    {
        if (externalId == FixtureAnimeId)
        {
            return Task.FromResult<ProviderShowDetails?>(BuildAnime());
        }

        ProviderShowSummary? related = externalId switch
        {
            "700002" => RelatedAnimeSummary("700002", "Aether Journey: Season 2", "エーテルの旅 第2期", 2027, 84),
            "700003" => RelatedAnimeSummary("700003", "Aether Journey: Guild Chronicles", "エーテルの旅 ギルド記録", 2026, 70),
            "700004" => RelatedAnimeSummary("700004", "Starlight Alchemist", "星光の錬金術師", 2025, 79),
            _ => null,
        };
        return Task.FromResult(related is null ? null : new ProviderShowDetails(related, null, "ja", "Madhouse", [], []));
    }

    public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string externalId, int limit, CancellationToken ct)
    {
        var maxResults = Math.Clamp(limit, 1, 12);
        IReadOnlyList<ProviderRecommendation> items = externalId == FixtureAnimeId
            ? new List<ProviderRecommendation>
            {
                new(RelatedAnimeSummary("700002", "Aether Journey: Season 2", "エーテルの旅 第2期", 2027, 84), RecommendationRelationType.Sequel),
                new(RelatedAnimeSummary("700003", "Aether Journey: Guild Chronicles", "エーテルの旅 ギルド記録", 2026, 70), RecommendationRelationType.SideStory),
                new(RelatedAnimeSummary("700004", "Starlight Alchemist", "星光の錬金術師", 2025, 79), RecommendationRelationType.Similar),
            }.Take(maxResults).ToList()
            : [];
        return Task.FromResult(items);
    }
}
