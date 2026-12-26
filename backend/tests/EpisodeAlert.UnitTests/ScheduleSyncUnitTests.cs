using System.Net;
using System.Text;
using System.Text.Json;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.TvMaze;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class ScheduleSyncUnitTests
{
    [Fact]
    public void TvMaze_WebSchedule_HybridShow_Uses_WebChannel_Not_Broadcast_Network()
    {
        var hybridShow = new TvMazeShow
        {
            Id = 501,
            Name = "Hybrid Signal",
            Type = "Scripted",
            Language = "English",
            Status = "Running",
            Network = new TvMazeChannel { Id = 10, Name = "ABC", Country = new TvMazeCountry { Code = "US" } },
            WebChannel = new TvMazeChannel { Id = 20, Name = "Disney+", Country = new TvMazeCountry { Code = "CA" } },
        };

        var episode = new TvMazeEpisode
        {
            Id = 9001,
            Season = 1,
            Number = 3,
            Name = "Split Feed",
            Airdate = "2026-12-10",
            Airtime = "12:00",
            Airstamp = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero),
            Runtime = 45,
        };

        var webMapped = TvMazeProvider.MapEpisode(episode, hybridShow, isWebSchedule: true, requestedCountryCode: "GB");
        webMapped.Release.Should().NotBeNull();
        webMapped.Release!.CountryCode.Should().Be("CA");
        webMapped.Release.Network.Should().Be("Disney+");
        webMapped.Release.PlatformName.Should().Be("Disney+");

        // When webChannel has no country, fall back to requestedCountryCode or WW (never broadcast Network country).
        hybridShow.WebChannel!.Country = null;
        var webRequestedFallback = TvMazeProvider.MapEpisode(episode, hybridShow, isWebSchedule: true, requestedCountryCode: "GB");
        webRequestedFallback.Release!.CountryCode.Should().Be("GB");
        webRequestedFallback.Release.Network.Should().Be("Disney+");
        webRequestedFallback.Release.PlatformName.Should().Be("Disney+");

        var webGlobalFallback = TvMazeProvider.MapEpisode(episode, hybridShow, isWebSchedule: true, requestedCountryCode: null);
        webGlobalFallback.Release!.CountryCode.Should().Be(RegionCodes.Worldwide);
        webGlobalFallback.Release.PlatformName.Should().Be("Disney+");

        // Broadcast schedule on the same hybrid show still attributes to Network with null PlatformName.
        var broadcastMapped = TvMazeProvider.MapEpisode(episode, hybridShow, isWebSchedule: false, requestedCountryCode: "US");
        broadcastMapped.Release!.CountryCode.Should().Be("US");
        broadcastMapped.Release.Network.Should().Be("ABC");
        broadcastMapped.Release.PlatformName.Should().BeNull();
    }

    [Fact]
    public void TvMaze_BroadcastSchedule_Falls_Back_To_RequestedCountry_When_NetworkCountry_Is_Null()
    {
        var show = new TvMazeShow
        {
            Id = 502,
            Name = "Regional Mystery",
            Network = new TvMazeChannel { Id = 11, Name = "BBC Two", Country = null },
        };
        var ep = new TvMazeEpisode
        {
            Id = 9002,
            Season = 2,
            Number = 1,
            Airdate = "2026-12-11",
            Airtime = "21:00",
            Airstamp = new DateTimeOffset(2026, 12, 11, 21, 0, 0, TimeSpan.Zero),
        };

        var mapped = TvMazeProvider.MapEpisode(ep, show, isWebSchedule: false, requestedCountryCode: "gb");

        mapped.Release.Should().NotBeNull();
        mapped.Release!.CountryCode.Should().Be("GB");
        mapped.Release.Network.Should().Be("BBC Two");
        mapped.Release.PlatformName.Should().BeNull();
    }

    [Fact]
    public async Task TvMaze_ScheduleEndpoints_Escape_CountryCode_And_Preserve_Requested_Attribution()
    {
        var requestedUris = new List<string>();
        var handler = new CapturingHttpHandler(req =>
        {
            requestedUris.Add(req.RequestUri!.PathAndQuery);
            object payload;
            if (req.RequestUri.AbsolutePath.EndsWith("/schedule/web", StringComparison.Ordinal))
            {
                payload = new[]
                {
                    new
                    {
                        id = 101,
                        season = 1,
                        number = 1,
                        name = "Web Ep",
                        airdate = "2026-12-15",
                        airtime = "08:00",
                        airstamp = "2026-12-15T08:00:00+00:00",
                        runtime = 40,
                        _embedded = new
                        {
                            show = new
                            {
                                id = 88,
                                name = "Hybrid Web",
                                type = "Scripted",
                                language = "English",
                                status = "Running",
                                network = new { id = 1, name = "CBS", country = new { code = "US" } },
                                webChannel = new { id = 2, name = "Paramount+", country = (object?)null },
                            },
                        },
                    },
                };
            }
            else
            {
                payload = new[]
                {
                    new
                    {
                        id = 102,
                        season = 1,
                        number = 2,
                        name = "Air Ep",
                        airdate = "2026-12-15",
                        airtime = "20:00",
                        airstamp = "2026-12-15T20:00:00+00:00",
                        runtime = 42,
                        show = new
                        {
                            id = 89,
                            name = "Sanitized Regional",
                            type = "Scripted",
                            language = "English",
                            status = "Running",
                            network = new { id = 3, name = "Network X", country = new { code = "USA" } },
                        },
                    },
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.tvmaze.com/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var provider = new TvMazeProvider(http, cache, NullLogger<TvMazeProvider>.Instance);

        var webEntries = await provider.GetWebScheduleAsync(new DateOnly(2026, 12, 15), "G&B=1", CancellationToken.None);
        var regionalEntries = await provider.GetScheduleAsync("U S&x=1", new DateOnly(2026, 12, 15), CancellationToken.None);

        requestedUris.Should().Contain("/schedule/web?date=2026-12-15&country=G%26B%3D1");
        requestedUris.Should().Contain("/schedule?country=U%20S%26x%3D1&date=2026-12-15");

        webEntries.Should().ContainSingle();
        webEntries[0].Episode.Release!.PlatformName.Should().Be("Paramount+");
        webEntries[0].Episode.Release!.CountryCode.Should().Be(RegionCodes.Worldwide);

        regionalEntries.Should().ContainSingle();
        regionalEntries[0].Show.OriginCountry.Should().BeNull("invalid 3-letter 'USA' must be sanitized to null");
        regionalEntries[0].Episode.Release!.CountryCode.Should().Be(RegionCodes.Worldwide);
    }

    [Theory]
    [InlineData(null, "WW", null)]
    [InlineData("", "WW", null)]
    [InlineData("   ", "WW", null)]
    [InlineData("USA", "WW", null)]
    [InlineData("12", "WW", null)]
    [InlineData("U1", "WW", null)]
    [InlineData(" tr ", "TR", "TR")]
    [InlineData("us", "US", "US")]
    public void RegionCodes_Sanitizes_CountryCodes_For_Releases_And_Show_OriginCountry(
        string? input, string expectedNormalize, string? expectedOrNull)
    {
        RegionCodes.Normalize(input).Should().Be(expectedNormalize);
        RegionCodes.NormalizeOrNull(input).Should().Be(expectedOrNull);

        var show = new Show { Title = "S", OriginCountry = "GB" };
        var summary = new ProviderShowSummary(
            ProviderKind.Tvmaze, "1", "S", null, null, null, null,
            ShowType.Tv, "running", null, [], input, null, new Dictionary<ProviderKind, string>());
        ShowSyncService.ApplyMetadata(show, new ProviderShowDetails(summary, null, "en", null, [], []));
        show.OriginCountry.Should().Be(expectedOrNull ?? "GB");
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_Isolates_ShowA_Failure_And_Persists_ShowB_Plus_Deduplicates_Episodes()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"sched_isolation_{Guid.NewGuid():N}").Options;
        await using var innerDb = new AppDbContext(options);
        var wrappedDb = new FailShowTitleDbContext(innerDb, failingTitle: "Broken Show A");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

        var reminders = new ReminderScheduler(wrappedDb, new UserContextLoader(wrappedDb), clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(wrappedDb, new UserContextLoader(wrappedDb), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var registry = new ProviderRegistry(new StubTvMaze(), new DisabledTmdb(), new DisabledAniList());
        var sync = new ShowSyncService(wrappedDb, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);

        var entries = new[]
        {
            MakeEntry("1001", "Broken Show A", 1, 1, clock.GetUtcNow().AddHours(4), new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt1001" }),
            MakeEntry("1002", "Healthy Show B", 1, 1, clock.GetUtcNow().AddHours(5), new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt1002" }),
            MakeEntry("1002", "Healthy Show B", 1, 1, clock.GetUtcNow().AddHours(6), new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt1002" }), // same ep updated in-batch
            MakeEntry("1002", "Healthy Show B", 1, 2, clock.GetUtcNow().AddDays(7), new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt1002" }),
        };

        var processed = await sync.ApplyScheduleEntriesAsync(entries, CancellationToken.None);

        processed.Should().Be(3);
        (await innerDb.Shows.CountAsync()).Should().Be(1);
        var healthy = await innerDb.Shows.Include(s => s.Episodes).ThenInclude(e => e.Releases).SingleAsync();
        healthy.Title.Should().Be("Healthy Show B");
        healthy.Episodes.Should().HaveCount(2);
        healthy.Episodes.Single(e => e.EpisodeNumber == 1).Releases.Single().ScheduledAtUtc
            .Should().Be(clock.GetUtcNow().AddHours(6));
    }

    [Fact]
    public async Task ScheduleSyncService_Continues_Remaining_Countries_And_Days_When_One_Fails()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"sched_service_{Guid.NewGuid():N}").Options;
        await using var db = new AppDbContext(options);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

        var reminders = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var tvMaze = new PartiallyFailingScheduleTvMaze(clock.GetUtcNow());
        var registry = new ProviderRegistry(tvMaze, new DisabledTmdb(), new DisabledAniList());
        var showSync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        var scheduleService = new ScheduleSyncService(db, registry, showSync, clock, NullLogger<ScheduleSyncService>.Instance);

        var total = await scheduleService.SyncAsync(days: 2, defaultCountries: ["US", "GB"], CancellationToken.None);

        // Day 0: web throws InvalidOperationException, US throws ProviderUnavailableException, GB returns 1.
        // Day 1: web returns 1, US returns 1, GB returns 1. Total = 4.
        total.Should().Be(4);
        (await db.Shows.CountAsync()).Should().Be(4);
    }

    private static ProviderScheduleEntry MakeEntry(
        string tvMazeId,
        string title,
        int season,
        int episode,
        DateTimeOffset airUtc,
        IReadOnlyDictionary<ProviderKind, string> crossRefs) =>
        new(
            new ProviderShowSummary(
                ProviderKind.Tvmaze, tvMazeId, title, null, null, null, null,
                ShowType.Tv, "running", null, ["Drama"], "US", 50, crossRefs),
            new ProviderEpisode(
                season, episode, $"Ep {episode}", null, 45, DateOnly.FromDateTime(airUtc.UtcDateTime),
                new ProviderReleaseInfo("US", airUtc, true, Confidence.High, "HBO", null),
                $"tvmaze:ep:{tvMazeId}:{season}:{episode}", false, "Running"));

    private sealed class CapturingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FailShowTitleDbContext(AppDbContext inner, string failingTitle) : IAppDbContext
    {
        public DbSet<UserPreferences> UserPreferences => inner.UserPreferences;
        public DbSet<UserRegion> UserRegions => inner.UserRegions;
        public DbSet<Show> Shows => inner.Shows;
        public DbSet<ShowExternalId> ShowExternalIds => inner.ShowExternalIds;
        public DbSet<Season> Seasons => inner.Seasons;
        public DbSet<Episode> Episodes => inner.Episodes;
        public DbSet<EpisodeSourceObservation> EpisodeSourceObservations => inner.EpisodeSourceObservations;
        public DbSet<EpisodeRelease> EpisodeReleases => inner.EpisodeReleases;
        public DbSet<StreamingPlatform> StreamingPlatforms => inner.StreamingPlatforms;
        public DbSet<PlatformAvailability> PlatformAvailability => inner.PlatformAvailability;
        public DbSet<UserShow> UserShows => inner.UserShows;
        public DbSet<UserEpisodeProgress> UserEpisodeProgress => inner.UserEpisodeProgress;
        public DbSet<NotificationPreferences> NotificationPreferences => inner.NotificationPreferences;
        public DbSet<ReminderRule> ReminderRules => inner.ReminderRules;
        public DbSet<NotificationDevice> NotificationDevices => inner.NotificationDevices;
        public DbSet<ScheduledNotification> ScheduledNotifications => inner.ScheduledNotifications;
        public DbSet<NotificationOutboxMessage> NotificationOutbox => inner.NotificationOutbox;
        public DbSet<NotificationHistoryEntry> NotificationHistory => inner.NotificationHistory;
        public DbSet<RefreshToken> RefreshTokens => inner.RefreshTokens;
        public DbSet<UserCalendarFeed> UserCalendarFeeds => inner.UserCalendarFeeds;
        public Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (inner.ChangeTracker.Entries<Show>().Any(e => e.Entity.Title == failingTitle))
                throw new DbUpdateException($"Simulated DB error for {failingTitle}");
            return inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) => inner.FilterUserShowsByTitle(query, searchTerm);
    }

    private sealed class PartiallyFailingScheduleTvMaze(DateTimeOffset baseTime) : ITvMazeProvider
    {
        private readonly DateOnly _day0 = DateOnly.FromDateTime(baseTime.UtcDateTime);
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct)
        {
            if (date == _day0) throw new InvalidOperationException("Corrupt web schedule JSON");
            return Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([MakeEntry("web-d1", "Web D1", 1, 1, baseTime.AddDays(1), new Dictionary<ProviderKind, string>())]);
        }

        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct)
        {
            if (date == _day0 && countryCode == "US") throw new ProviderUnavailableException(ProviderKind.Tvmaze, "429");
            var id = $"{countryCode}-{date:MMdd}";
            return Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([MakeEntry(id, $"Show {id}", 1, 1, baseTime.AddHours(3), new Dictionary<ProviderKind, string>())]);
        }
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

    private sealed class DisabledTmdb : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class DisabledAniList : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
