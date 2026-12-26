using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class SyncReliabilityUnitTests
{
    [Fact]
    public async Task SyncShowAsync_HybridAdditionalReleases_PersistsBothAndDeduplicatesSameCountry()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"td019_hybrid_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var show = new Show { Title = "Hybrid Drama", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        show.AddExternalId(ProviderKind.Tvmaze, "777");
        db.Shows.Add(show);
        await db.SaveChangesAsync();

        var ep1 = new ProviderEpisode(
            1, 1, "Split Airing", null, 45, new DateOnly(2026, 12, 10),
            new ProviderReleaseInfo("US", now.AddDays(4), true, Confidence.High, "ABC", null),
            "tvmaze:ep:777:1:1", false, "Running",
            AdditionalReleases:
            [
                new ProviderReleaseInfo("GB", now.AddDays(4).AddHours(3), true, Confidence.High, "Disney+", "Disney+"),
                // Duplicate normalized country with primary should be ignored without collision.
                new ProviderReleaseInfo("us", now.AddDays(5), true, Confidence.High, "Hulu", "Hulu"),
            ]);

        var tvMaze = new SingleShowTvMaze(new ProviderShowDetails(
            new ProviderShowSummary(ProviderKind.Tvmaze, "777", "Hybrid Drama", null, null, null, null, ShowType.Tv, "running", null, ["Drama"], "US", 50, new Dictionary<ProviderKind, string>()),
            null, "en", "ABC",
            [new ProviderSeason(1, "Season 1", null, new DateOnly(2026, 12, 10))],
            [ep1]));

        var registry = new ProviderRegistry(tvMaze, new StubTmdb([]), new StubAniList());
        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);

        await sync.SyncShowAsync(show.Id, CancellationToken.None);

        var releases = await db.EpisodeReleases.AsNoTracking().OrderBy(r => r.CountryCode).ToListAsync();
        releases.Should().HaveCount(2);
        releases.Should().Contain(r => r.CountryCode == "US" && r.Network == "ABC");
        releases.Should().Contain(r => r.CountryCode == "GB" && r.Network == "Disney+");
    }

    [Fact]
    public async Task AvailabilitySync_SyncShowAsync_DeduplicatesNormalizedPlatformsAndAvailability()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"td019_avail_dedup_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var show = new Show { Title = "Stream Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        show.AddExternalId(ProviderKind.Tmdb, "tmdb-900");
        db.Shows.Add(show);
        await db.SaveChangesAsync();

        var tmdb = new StubTmdb(
        [
            new ProviderAvailability("US", 337, "Disney-Plus", "https://img/d1.png", AvailabilityType.Flatrate),
            new ProviderAvailability("us", 9999, "Disney Plus", "https://img/d2.png", AvailabilityType.Flatrate),
            new ProviderAvailability("TR", 9999, "Disney Plus", "https://img/d2.png", AvailabilityType.Flatrate),
        ]);
        var registry = new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList());
        var svc = new AvailabilitySyncService(db, registry, clock, NullLogger<AvailabilitySyncService>.Instance);

        var synced = await svc.SyncShowAsync(show.Id, CancellationToken.None);

        synced.Should().Be(2);
        (await db.StreamingPlatforms.CountAsync()).Should().Be(1);
        var avail = await db.PlatformAvailability.AsNoTracking().OrderBy(a => a.CountryCode).ToListAsync();
        avail.Should().HaveCount(2);
        avail.Select(a => a.CountryCode).Should().BeEquivalentTo(["TR", "US"]);
    }

    [Fact]
    public async Task AvailabilitySync_SyncFollowedAsync_IsolatesPerShowFailures()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"td019_avail_iso_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var userId = Guid.NewGuid();
        var show1 = new Show { Title = "Failing TMDB Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        show1.AddExternalId(ProviderKind.Tmdb, "fail-1");
        var show2 = new Show { Title = "Healthy TMDB Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        show2.AddExternalId(ProviderKind.Tmdb, "ok-2");
        db.Shows.AddRange(show1, show2);
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = show1.Id, AddedAt = now },
            new UserShow { UserId = userId, ShowId = show2.Id, AddedAt = now });
        await db.SaveChangesAsync();

        var tmdb = new StubTmdb(
            [new ProviderAvailability("US", 8, "Netflix", null, AvailabilityType.Flatrate)],
            failingTmdbId: "fail-1");
        var registry = new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList());
        var svc = new AvailabilitySyncService(db, registry, clock, NullLogger<AvailabilitySyncService>.Instance);

        var count = await svc.SyncFollowedAsync(CancellationToken.None);

        count.Should().Be(1);
        (await db.PlatformAvailability.CountAsync(a => a.ShowId == show2.Id)).Should().Be(1);
    }

    [Fact]
    public async Task AvailabilitySync_SyncFollowedAsync_ContinuesAfterNonShutdownTaskCanceledException_AndPropagatesShutdownCancellation()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"td019_avail_cancel_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var userId = Guid.NewGuid();
        var timeoutShow = new Show { Title = "Timeout Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        timeoutShow.AddExternalId(ProviderKind.Tmdb, "timeout-1");
        var healthyShow = new Show { Title = "Healthy Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        healthyShow.AddExternalId(ProviderKind.Tmdb, "ok-2");
        db.Shows.AddRange(timeoutShow, healthyShow);
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = timeoutShow.Id, AddedAt = now },
            new UserShow { UserId = userId, ShowId = healthyShow.Id, AddedAt = now });
        await db.SaveChangesAsync();

        var tmdb = new StubTmdb(
            [new ProviderAvailability("US", 8, "Netflix", null, AvailabilityType.Flatrate)],
            timeoutTmdbId: "timeout-1");
        var registry = new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList());
        var svc = new AvailabilitySyncService(db, registry, clock, NullLogger<AvailabilitySyncService>.Instance);

        // Non-shutdown TaskCanceledException (HTTP/DB timeout) on show 1 must log and continue to show 2.
        var count = await svc.SyncFollowedAsync(CancellationToken.None);
        count.Should().Be(1);
        (await db.PlatformAvailability.CountAsync(a => a.ShowId == healthyShow.Id)).Should().Be(1);

        // Caller shutdown cancellation inside the loop must propagate immediately (covers R2-L2).
        using var cts = new CancellationTokenSource();
        var cancelDuringCallTmdb = new StubTmdb(
            [],
            onGetWatchProviders: _ => cts.Cancel());
        var cancelSvc = new AvailabilitySyncService(
            db,
            new ProviderRegistry(new StubTvMaze(), cancelDuringCallTmdb, new StubAniList()),
            clock,
            NullLogger<AvailabilitySyncService>.Instance);
        await FluentActions.Awaiting(() => cancelSvc.SyncFollowedAsync(cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class SingleShowTvMaze(ProviderShowDetails details) : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(details);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTvMaze : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTmdb(
        IReadOnlyList<ProviderAvailability> items,
        string? failingTmdbId = null,
        string? timeoutTmdbId = null,
        Action<string>? onGetWatchProviders = null) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);

        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct)
        {
            onGetWatchProviders?.Invoke(tmdbId);
            ct.ThrowIfCancellationRequested();
            if (tmdbId == timeoutTmdbId)
                throw new TaskCanceledException("Simulated transient HTTP timeout");
            if (tmdbId == failingTmdbId)
                throw new InvalidOperationException("Simulated unexpected provider failure");
            return Task.FromResult(items);
        }
    }

    private sealed class StubAniList : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
