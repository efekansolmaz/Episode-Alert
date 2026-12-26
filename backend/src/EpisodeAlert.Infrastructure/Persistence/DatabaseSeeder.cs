using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure.Persistence;

public sealed class SeedOptions
{
    public const string Section = "Seed";
    public bool DevData { get; set; }
}

public sealed class DatabaseSeeder(AppDbContext db, IOptions<SeedOptions> options, IHostEnvironment env, TimeProvider clock, ILogger<DatabaseSeeder> logger)
{
    private static readonly (string Name, int TmdbId, string Url)[] ReferencePlatforms =
    [
        ("Netflix", 8, "https://www.netflix.com"),
        ("Amazon Prime Video", 119, "https://www.primevideo.com"),
        ("Disney+", 337, "https://www.disneyplus.com"),
        ("Apple TV+", 350, "https://tv.apple.com"),
        ("Max", 1899, "https://www.max.com"),
        ("Crunchyroll", 283, "https://www.crunchyroll.com"),
        ("Hulu", 15, "https://www.hulu.com"),
        ("Paramount+", 531, "https://www.paramountplus.com"),
        ("Peacock", 386, "https://www.peacocktv.com"),
        ("BBC iPlayer", 38, "https://www.bbc.co.uk/iplayer"),
        ("BluTV", 341, "https://www.blutv.com"),
        ("TOD", 1796, "https://www.todtv.com.tr"),
    ];

    public async Task SeedAsync(CancellationToken ct)
    {
        await SeedReferencePlatformsAsync(ct);

        if (!options.Value.DevData) return;
        if (!IsDevDataAllowedEnvironment(env))
        {
            logger.LogWarning("Seed:DevData=true was ignored in environment {Environment}.", env.EnvironmentName);
            return;
        }
        await SeedDemoDataAsync(ct);
    }

    public static bool IsDevDataAllowedEnvironment(IHostEnvironment env) =>
        env.IsDevelopment() || env.IsEnvironment("Testing") || env.IsEnvironment("E2E");

    public async Task SeedReferencePlatformsAsync(CancellationToken ct)
    {
        var existing = await db.StreamingPlatforms
            .Select(p => new { p.NormalizedName, p.TmdbProviderId })
            .ToListAsync(ct);
        var names = existing.Select(p => p.NormalizedName).ToHashSet();
        var tmdbIds = existing.Where(p => p.TmdbProviderId.HasValue).Select(p => p.TmdbProviderId!.Value).ToHashSet();
        var added = new List<StreamingPlatform>();
        foreach (var (name, tmdbId, url) in ReferencePlatforms)
        {
            var norm = StreamingPlatform.Normalize(name);
            if (names.Contains(norm) || tmdbIds.Contains(tmdbId)) continue;
            var p = new StreamingPlatform { Name = name, NormalizedName = norm, TmdbProviderId = tmdbId, WebsiteUrl = url };
            db.StreamingPlatforms.Add(p);
            added.Add(p);
        }

        if (added.Count == 0) return;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex))
        {
            foreach (var p in added) db.Detach(p);
            var reloaded = await db.StreamingPlatforms
                .Select(p => new { p.NormalizedName, p.TmdbProviderId })
                .ToListAsync(ct);
            var reloadedNames = reloaded.Select(p => p.NormalizedName).ToHashSet();
            var reloadedTmdbIds = reloaded.Where(p => p.TmdbProviderId.HasValue).Select(p => p.TmdbProviderId!.Value).ToHashSet();
            foreach (var (name, tmdbId, url) in ReferencePlatforms)
            {
                var norm = StreamingPlatform.Normalize(name);
                if (reloadedNames.Contains(norm) || reloadedTmdbIds.Contains(tmdbId)) continue;
                db.StreamingPlatforms.Add(new StreamingPlatform { Name = name, NormalizedName = norm, TmdbProviderId = tmdbId, WebsiteUrl = url });
            }
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task SeedDemoDataAsync(CancellationToken ct)
    {
        if (await db.Shows.AnyAsync(s => s.DataOrigin == DataOrigin.DevSeed, ct)) return;
        var now = clock.GetUtcNow();
        var today18 = new DateTimeOffset(now.Year, now.Month, now.Day, 18, 0, 0, TimeSpan.Zero);
        var platforms = await db.StreamingPlatforms.ToDictionaryAsync(p => p.NormalizedName, p => p, ct);
        var netflix = platforms[StreamingPlatform.Normalize("Netflix")];
        var blutv = platforms[StreamingPlatform.Normalize("BluTV")];
        var crunchy = platforms[StreamingPlatform.Normalize("Crunchyroll")];

        // 1. Global sci-fi series (Worldwide + regional differences)
        var s1 = CreateDemoShow("demo-chronicles", "Chronicles of the Bosporus (Demo)", "Boğaziçi Günlükleri",
            "Demo data: An investigative thriller set between Istanbul and Zurich, demonstrating regional release differences.",
            ShowType.Tv, "TR", "BluTV / Netflix", ["Drama", "Mystery", "Thriller"], new DateOnly(2026, 10, 1), now);
        AddDemoEpisode(s1, 1, 1, "The First Crossing", 52, today18.AddDays(-7), [("TR", blutv, ReleaseStatus.AiredConfirmed), ("WW", netflix, ReleaseStatus.AiredConfirmed)], now);
        AddDemoEpisode(s1, 1, 2, "Golden Horn", 50, today18, [("TR", blutv, ReleaseStatus.Scheduled)], now);
        AddDemoEpisode(s1, 1, 2, "Golden Horn", 50, today18.AddDays(1), [("WW", netflix, ReleaseStatus.Scheduled)], now);
        AddDemoEpisode(s1, 1, 3, "Cipher of Pera", 54, today18.AddDays(3), [("TR", blutv, ReleaseStatus.Scheduled), ("WW", netflix, ReleaseStatus.Scheduled)], now);
        AddDemoAvailability(s1.Id, "TR", blutv.Id, AvailabilityType.Flatrate, now);
        AddDemoAvailability(s1.Id, "US", netflix.Id, AvailabilityType.Flatrate, now);
        AddDemoAvailability(s1.Id, "DE", netflix.Id, AvailabilityType.Flatrate, now);

        // 2. Anime series (JP broadcast + worldwide simulcast)
        var s2 = CreateDemoShow("demo-skyforge", "Skyforge Alchemist (Demo)", "蒼穹の錬金術師",
            "Demo data: An apprentice alchemist repairs floating observatories across an endless sea of clouds.",
            ShowType.Anime, "JP", "Studio Horizon", ["Adventure", "Fantasy", "Sci-Fi"], new DateOnly(2026, 10, 5), now);
        AddDemoEpisode(s2, 1, 1, "Cloud Anvil", 24, today18.AddDays(-6), [("JP", null, ReleaseStatus.AiredConfirmed), ("WW", crunchy, ReleaseStatus.AiredConfirmed)], now);
        AddDemoEpisode(s2, 1, 2, "Wind Compass", 24, today18.AddDays(2), [("JP", null, ReleaseStatus.Scheduled), ("WW", crunchy, ReleaseStatus.Scheduled)], now);
        AddDemoEpisode(s2, 1, 3, "Storm Astrolabe", 24, today18.AddDays(9), [("JP", null, ReleaseStatus.Scheduled), ("WW", crunchy, ReleaseStatus.Scheduled)], now);
        AddDemoAvailability(s2.Id, "TR", crunchy.Id, AvailabilityType.Flatrate, now);
        AddDemoAvailability(s2.Id, "US", crunchy.Id, AvailabilityType.Flatrate, now);

        // 3. Series with a delayed episode and a date-only episode (demonstrates honest uncertainty)
        var s3 = CreateDemoShow("demo-meridian", "Orbital Station Nine (Demo)", null,
            "Demo data: Life aboard a deep-space relay station — includes a delayed episode and an episode whose exact release time is unknown.",
            ShowType.Tv, "US", "Apple TV+", ["Science-Fiction", "Drama"], new DateOnly(2026, 11, 1), now);
        AddDemoEpisode(s3, 1, 1, "Perigee", 58, today18.AddDays(4), [("WW", null, ReleaseStatus.Delayed)], now);
        AddDemoEpisode(s3, 1, 2, "Apogee", 55, today18.AddDays(11), [("US", null, ReleaseStatus.Scheduled)], now, isTimeKnown: false);

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded 3 development demo shows (DataOrigin=dev_seed). Set Seed:DevData=false to disable.");
    }

    private Show CreateDemoShow(string extId, string title, string? original, string overview, ShowType type, string country,
        string network, List<string> genres, DateOnly firstAir, DateTimeOffset now)
    {
        var show = new Show
        {
            Title = title,
            OriginalTitle = original,
            Overview = overview,
            ShowType = type,
            Status = "running",
            FirstAirDate = firstAir,
            OriginCountry = country,
            OriginalLanguage = country == "JP" ? "ja" : country == "TR" ? "tr" : "en",
            Network = network,
            Genres = genres,
            DataOrigin = DataOrigin.DevSeed,
            Popularity = 50,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        show.AddExternalId(ProviderKind.DevSeed, extId);
        show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1", AirDate = firstAir });
        db.Shows.Add(show);
        return show;
    }

    private void AddDemoEpisode(Show show, int seasonNumber, int episodeNumber, string name, int runtime, DateTimeOffset at,
        (string Country, StreamingPlatform? Platform, ReleaseStatus Status)[] releases, DateTimeOffset now, bool isTimeKnown = true)
    {
        var season = show.Seasons.First(s => s.SeasonNumber == seasonNumber);
        var ep = show.Episodes.FirstOrDefault(e => e.SeasonNumber == seasonNumber && e.EpisodeNumber == episodeNumber);
        if (ep is null)
        {
            ep = new Episode
            {
                ShowId = show.Id,
                SeasonId = season.Id,
                SeasonNumber = seasonNumber,
                EpisodeNumber = episodeNumber,
                Name = name,
                Runtime = runtime,
                AirDate = DateOnly.FromDateTime(at.UtcDateTime),
            };
            show.Episodes.Add(ep);
        }
        foreach (var (country, platform, status) in releases)
        {
            var r = EpisodeRelease.Create(ep.Id, country, at, isTimeKnown, ProviderKind.DevSeed,
                isTimeKnown ? Confidence.Medium : Confidence.Low, now);
            r.Network = platform?.Name ?? show.Network;
            r.StreamingPlatformId = platform?.Id;
            r.ForceStatus(status);
            if (status == ReleaseStatus.AiredConfirmed) r.LastVerifiedAt = now;
            ep.Releases.Add(r);
        }
    }

    private void AddDemoAvailability(Guid showId, string country, Guid platformId, AvailabilityType type, DateTimeOffset now) =>
        db.PlatformAvailability.Add(new PlatformAvailability
        {
            ShowId = showId,
            CountryCode = country,
            StreamingPlatformId = platformId,
            AvailabilityType = type,
            LastCheckedAt = now,
        });
}
