using System.Net;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using EpisodeAlert.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class M51ImmediateAvailabilitySyncUnitTests
{
    private static AppDbContext CreateInMemoryDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"m51-avail-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    [Fact]
    public async Task ImportAndFollow_EligibleTmdbShow_EnqueuesOnce_AndSkipsIneligibleOrFreshShows()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var now = clock.GetUtcNow();

        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "TR", TimeZone = "UTC", Language = "en" });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "TR", IsPrimary = true });

        var aniListOnly = new Show { Title = "Anime Only", ShowType = ShowType.Anime, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        aniListOnly.AddExternalId(ProviderKind.Anilist, "ani-100");

        var devSeed = new Show { Title = "DevSeed Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.DevSeed, CreatedAt = now, UpdatedAt = now };
        devSeed.AddExternalId(ProviderKind.Tmdb, "tmdb-dev");

        var alreadyFresh = new Show { Title = "Fresh Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        alreadyFresh.AddExternalId(ProviderKind.Tmdb, "tmdb-fresh");
        var platform = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix" };
        db.StreamingPlatforms.Add(platform);
        db.PlatformAvailability.Add(new PlatformAvailability
        {
            ShowId = alreadyFresh.Id,
            StreamingPlatformId = platform.Id,
            CountryCode = "TR",
            AvailabilityType = AvailabilityType.Flatrate,
            LastCheckedAt = now.AddMinutes(-30),
        });

        db.Shows.AddRange(aniListOnly, devSeed, alreadyFresh);
        await db.SaveChangesAsync();

        var tmdbDetails = new ProviderShowDetails(
            new ProviderShowSummary(ProviderKind.Tmdb, "501", "Eligible TMDB Show", null, null, null, null, ShowType.Tv, "running", new DateOnly(2026, 10, 1), ["Drama"], "US", 80, new Dictionary<ProviderKind, string>()),
            null, "en", "Netflix", [], []);
        var registry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(details: tmdbDetails), new StubAniList());
        var queue = new AvailabilitySyncQueue(clock);
        var contexts = new UserContextLoader(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance, availabilityQueue: queue);
        var watchlist = new WatchlistService(db, new FixedCurrentUser(userId), contexts, new ReleaseQueries(db), sync, reminders, clock, NullLogger<WatchlistService>.Instance);

        // Import newly eligible TMDB show -> enqueued once.
        var importedId = await sync.ImportAsync("tmdb:501", CancellationToken.None);
        queue.PendingCount.Should().Be(1);
        queue.IsQueuedOrRecentlySynced(importedId).Should().BeTrue();

        // Following the same show while queued -> deduplicated (still 1).
        await watchlist.FollowAsync(importedId, CancellationToken.None);
        queue.PendingCount.Should().Be(1);

        // Ineligible / already-fresh shows do NOT enqueue.
        await watchlist.FollowAsync(aniListOnly.Id, CancellationToken.None);
        await watchlist.FollowAsync(devSeed.Id, CancellationToken.None);
        await watchlist.FollowAsync(alreadyFresh.Id, CancellationToken.None);
        queue.PendingCount.Should().Be(1);

        // Unconfigured TMDB never enqueues.
        var unconfiguredQueue = new AvailabilitySyncQueue(clock);
        var unconfiguredRegistry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(isConfigured: false), new StubAniList());
        var unconfiguredSync = new ShowSyncService(db, unconfiguredRegistry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance, availabilityQueue: unconfiguredQueue);
        (await unconfiguredSync.TryEnqueueAvailabilitySyncAsync(importedId, CancellationToken.None)).Should().BeFalse();
        unconfiguredQueue.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task AvailabilitySyncQueue_DeduplicatesConcurrentEnqueues_AppliesCooldown_AndHandlesFullQueue()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var queue = new AvailabilitySyncQueue(clock, capacity: 2)
        {
            SuccessCooldown = TimeSpan.FromHours(1),
            MaxTrackedEntries = 4,
        };

        var showId = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => queue.TryEnqueue(showId))));
        results.Count(r => r).Should().Be(1);
        queue.PendingCount.Should().Be(1);

        // Completing with recordCooldown=true blocks re-enqueue until cooldown expires.
        await DrainOneAsync(queue);
        queue.CompleteShow(showId, recordCooldown: true);
        queue.PendingCount.Should().Be(0);
        queue.TryEnqueue(showId).Should().BeFalse();

        clock.Advance(TimeSpan.FromHours(2));
        queue.TryEnqueue(showId).Should().BeTrue();

        // Completing with recordCooldown=false (failure/cancel) allows immediate retry.
        await DrainOneAsync(queue);
        queue.CompleteShow(showId, recordCooldown: false);
        queue.TryEnqueue(showId).Should().BeTrue();
        await DrainOneAsync(queue);
        queue.CompleteShow(showId, recordCooldown: false);

        // Full queue drops gracefully without leaving stale _pendingOrActive entry.
        var show1 = Guid.NewGuid();
        var show2 = Guid.NewGuid();
        var show3 = Guid.NewGuid();
        queue.TryEnqueue(show1).Should().BeTrue();
        queue.TryEnqueue(show2).Should().BeTrue();
        queue.TryEnqueue(show3).Should().BeFalse();
        queue.IsQueuedOrRecentlySynced(show3).Should().BeFalse();
    }

    private static async Task<Guid> DrainOneAsync(AvailabilitySyncQueue queue)
    {
        await foreach (var id in queue.ReadAllAsync(CancellationToken.None))
        {
            return id;
        }
        throw new InvalidOperationException("Queue completed unexpectedly.");
    }

    [Fact]
    public async Task ThrowingQueue_DoesNotBreakImportOrFollow()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var now = clock.GetUtcNow();

        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "US", TimeZone = "UTC", Language = "en" });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = true });
        await db.SaveChangesAsync();

        var tmdbDetails = new ProviderShowDetails(
            new ProviderShowSummary(ProviderKind.Tmdb, "777", "Resilient Show", null, null, null, null, ShowType.Tv, "running", new DateOnly(2026, 10, 1), ["Drama"], "US", 70, new Dictionary<ProviderKind, string>()),
            null, "en", "HBO", [], []);
        var registry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(details: tmdbDetails), new StubAniList());
        var contexts = new UserContextLoader(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance, availabilityQueue: new ThrowingQueue());
        var watchlist = new WatchlistService(db, new FixedCurrentUser(userId), contexts, new ReleaseQueries(db), sync, reminders, clock, NullLogger<WatchlistService>.Instance);

        var importedId = await sync.ImportAsync("tmdb:777", CancellationToken.None);
        (await db.Shows.AnyAsync(s => s.Id == importedId)).Should().BeTrue();

        var followed = await watchlist.FollowAsync(importedId, CancellationToken.None);
        followed.Show.Id.Should().Be(importedId);
        (await db.UserShows.AnyAsync(us => us.UserId == userId && us.ShowId == importedId)).Should().BeTrue();
    }

    [Fact]
    public async Task BackgroundService_TransientFailureRetriesWithoutCooldown_PreservesValidRows_AndEmptyClearsDistinctly()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var dbName = $"m51-worker-{Guid.NewGuid():N}";
        var providerAttempts = 0;
        var providerMode = "fail"; // "fail" | "empty" | "ok"

        var tmdb = new StubTmdb(
            onGetWatchProviders: _ =>
            {
                Interlocked.Increment(ref providerAttempts);
                return providerMode switch
                {
                    "fail" => throw new ProviderUnavailableException(ProviderKind.Tmdb, "HTTP 503"),
                    "empty" => [],
                    _ => [new ProviderAvailability("TR", 8, "Netflix", "https://image.tmdb.org/t/p/w92/n.png", AvailabilityType.Flatrate)],
                };
            });

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton(new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList()));
        services.AddSingleton<AvailabilitySyncQueue>();
        services.AddScoped<AvailabilitySyncService>();

        await using var sp = services.BuildServiceProvider();
        var queue = sp.GetRequiredService<AvailabilitySyncQueue>();
        var worker = new AvailabilitySyncBackgroundService(
            queue,
            sp.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<AvailabilitySyncBackgroundService>.Instance)
        {
            RetryBaseDelay = TimeSpan.Zero,
        };

        Guid showId;
        using (var seedScope = sp.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = clock.GetUtcNow();
            var show = new Show { Title = "Existing Avail Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tmdb, "888");
            var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
            db.Shows.Add(show);
            db.StreamingPlatforms.Add(netflix);
            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = show.Id,
                StreamingPlatformId = netflix.Id,
                CountryCode = "TR",
                AvailabilityType = AvailabilityType.Flatrate,
                LastCheckedAt = now.AddDays(-1),
            });
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        // 1. Transient failure retries MaxTransientAttempts, preserves valid row, and records NO cooldown.
        queue.TryEnqueue(showId).Should().BeTrue();
        await worker.ProcessShowAsync(showId, CancellationToken.None);
        providerAttempts.Should().Be(AvailabilitySyncBackgroundService.MaxTransientAttempts);
        queue.CooldownCacheCount.Should().Be(0);
        using (var verifyScope = sp.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.PlatformAvailability.CountAsync(a => a.ShowId == showId)).Should().Be(1);
        }

        // 2. Genuine empty provider response succeeds distinctly, clears stale availability, and records cooldown.
        providerAttempts = 0;
        providerMode = "empty";
        queue.TryEnqueue(showId).Should().BeTrue();
        await worker.ProcessShowAsync(showId, CancellationToken.None);
        providerAttempts.Should().Be(1);
        queue.CooldownCacheCount.Should().Be(1);
        using (var verifyScope = sp.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.PlatformAvailability.CountAsync(a => a.ShowId == showId)).Should().Be(0);
        }
    }

    [Fact]
    public async Task BackgroundService_CancellationDuringShutdown_DoesNotHangOrRecordCooldown()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var dbName = $"m51-cancel-{Guid.NewGuid():N}";
        using var shutdownCts = new CancellationTokenSource();

        var tmdb = new StubTmdb(
            onGetWatchProviders: _ =>
            {
                shutdownCts.Cancel();
                throw new OperationCanceledException(shutdownCts.Token);
            });

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton(new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList()));
        services.AddSingleton<AvailabilitySyncQueue>();
        services.AddScoped<AvailabilitySyncService>();

        await using var sp = services.BuildServiceProvider();
        var queue = sp.GetRequiredService<AvailabilitySyncQueue>();
        var worker = new AvailabilitySyncBackgroundService(
            queue,
            sp.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<AvailabilitySyncBackgroundService>.Instance);

        Guid showId;
        using (var seedScope = sp.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Shutdown Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() };
            show.AddExternalId(ProviderKind.Tmdb, "999");
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        queue.TryEnqueue(showId).Should().BeTrue();
        await worker.ProcessShowAsync(showId, shutdownCts.Token);
        queue.PendingCount.Should().Be(0);
        queue.CooldownCacheCount.Should().Be(0);
    }

    [Theory]
    [InlineData("{}", HttpStatusCode.OK)]
    [InlineData("""{"id":123,"results":{"US":{"flatrate":[{"provider_id":0,"provider_name":""}]}}}""", HttpStatusCode.OK)]
    [InlineData("""{"id":123,"results":{"INVALID":{"flatrate":[{"provider_id":8,"provider_name":"Netflix"}]}}}""", HttpStatusCode.OK)]
    [InlineData("""{"id":123,"results":{"US":null}}""", HttpStatusCode.OK)]
    [InlineData("""{"id":123,"results":{"US":{"flatrate":[null]}}}""", HttpStatusCode.OK)]
    [InlineData("", HttpStatusCode.NotFound)]
    public async Task TmdbProvider_GetWatchProviders_RejectsMalformedAndNotFoundPayloads_AndPreservesExistingAvailability(
        string responseBody,
        HttpStatusCode statusCode)
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var show = new Show { Title = "Real TMDB Guard Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        show.AddExternalId(ProviderKind.Tmdb, "123");
        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
        db.Shows.Add(show);
        db.StreamingPlatforms.Add(netflix);
        db.PlatformAvailability.Add(new PlatformAvailability
        {
            ShowId = show.Id,
            StreamingPlatformId = netflix.Id,
            CountryCode = "US",
            AvailabilityType = AvailabilityType.Flatrate,
            LastCheckedAt = now.AddDays(-1),
        });
        await db.SaveChangesAsync();

        var opts = Options.Create(new TmdbOptions { ApiKey = "test-key" });
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        using var http = new HttpClient(new StaticJsonHandler(responseBody, statusCode)) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        var provider = new TmdbProvider(http, cache, opts, NullLogger<TmdbProvider>.Instance);
        var svc = new AvailabilitySyncService(
            db,
            new ProviderRegistry(new StubTvMaze(), provider, new StubAniList()),
            clock,
            NullLogger<AvailabilitySyncService>.Instance);

        var act = () => svc.SyncShowDetailedAsync(show.Id, CancellationToken.None);
        await act.Should().ThrowAsync<ProviderUnavailableException>();
        // Existing valid availability MUST remain intact and malformed payload must NOT be cached.
        (await db.PlatformAvailability.CountAsync(a => a.ShowId == show.Id)).Should().Be(1);
        cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task TmdbProvider_GetWatchProviders_AcceptsGenuineEmptyResults()
    {
        var opts = Options.Create(new TmdbOptions { ApiKey = "test-key" });
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });

        using var emptyHttp = new HttpClient(new StaticJsonHandler("""{"id":123,"results":{}}""")) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        var provider = new TmdbProvider(emptyHttp, cache, opts, NullLogger<TmdbProvider>.Instance);
        var items = await provider.GetWatchProvidersAsync("124", CancellationToken.None);
        items.Should().BeEmpty();
    }

    [Fact]
    public async Task AvailabilitySyncService_AllMalformedItems_ThrowsWithoutErasingExistingAvailability()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();

        var show = new Show { Title = "Malformed Items Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        show.AddExternalId(ProviderKind.Tmdb, "321");
        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
        db.Shows.Add(show);
        db.StreamingPlatforms.Add(netflix);
        db.PlatformAvailability.Add(new PlatformAvailability
        {
            ShowId = show.Id,
            StreamingPlatformId = netflix.Id,
            CountryCode = "US",
            AvailabilityType = AvailabilityType.Flatrate,
            LastCheckedAt = now.AddDays(-1),
        });
        await db.SaveChangesAsync();

        var tmdb = new StubTmdb(onGetWatchProviders: _ =>
            [new ProviderAvailability("US", 0, "", null, AvailabilityType.Flatrate)]);
        var svc = new AvailabilitySyncService(
            db,
            new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList()),
            clock,
            NullLogger<AvailabilitySyncService>.Instance);

        var act = () => svc.SyncShowDetailedAsync(show.Id, CancellationToken.None);
        await act.Should().ThrowAsync<ProviderUnavailableException>();
        (await db.PlatformAvailability.CountAsync(a => a.ShowId == show.Id)).Should().Be(1);
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class ThrowingQueue : IAvailabilitySyncQueue
    {
        public bool IsQueuedOrRecentlySynced(Guid showId) => false;
        public bool TryEnqueue(Guid showId) => throw new InvalidOperationException("Simulated queue failure");
    }

    private sealed class StaticJsonHandler(string json, HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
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
        bool isConfigured = true,
        ProviderShowDetails? details = null,
        Func<string, IReadOnlyList<ProviderAvailability>>? onGetWatchProviders = null) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => isConfigured;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult(details);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) =>
            Task.FromResult(onGetWatchProviders is not null ? onGetWatchProviders(tmdbId) : []);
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
