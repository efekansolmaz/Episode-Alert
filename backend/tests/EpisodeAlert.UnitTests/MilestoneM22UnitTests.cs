using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class MilestoneM22UnitTests
{
    [Fact]
    public async Task TmdbSeasonSyncCoordinator_Coalesces_Concurrent_Requests_To_Single_Fetch()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var coordinator = new TmdbSeasonSyncCoordinator(clock);
        var showId = Guid.NewGuid();
        var fetchCalls = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 8).Select(_ =>
            coordinator.ExecuteSingleFlightAsync(showId, 1, async ct =>
            {
                Interlocked.Increment(ref fetchCalls);
                await gate.Task.WaitAsync(ct);
                return 10;
            }, CancellationToken.None)).ToArray();

        // Give all tasks a moment to join the in-flight entry.
        await Task.Delay(50);
        gate.SetResult(true);
        await Task.WhenAll(tasks);

        fetchCalls.Should().Be(1);
        coordinator.IsEmptyCached(showId, 1).Should().BeFalse();
    }

    [Fact]
    public async Task TmdbSeasonSyncCoordinator_Caches_Empty_Season_With_Bounded_Ttl_And_Retries_After_Expiry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var coordinator = new TmdbSeasonSyncCoordinator(clock) { EmptySeasonTtl = TimeSpan.FromHours(2) };
        var showId = Guid.NewGuid();
        var calls = 0;

        // First call returns 0 episodes -> cached as empty for 2 hours.
        await coordinator.ExecuteSingleFlightAsync(showId, 2, _ =>
        {
            calls++;
            return Task.FromResult(0);
        }, CancellationToken.None);

        calls.Should().Be(1);
        coordinator.IsEmptyCached(showId, 2).Should().BeTrue();

        // Second call within TTL -> skipped completely.
        clock.Advance(TimeSpan.FromHours(1));
        await coordinator.ExecuteSingleFlightAsync(showId, 2, _ =>
        {
            calls++;
            return Task.FromResult(5);
        }, CancellationToken.None);

        calls.Should().Be(1);

        // Third call after TTL expiry -> re-fetches and clears empty cache when episodes arrive.
        clock.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromMinutes(1)));
        await coordinator.ExecuteSingleFlightAsync(showId, 2, _ =>
        {
            calls++;
            return Task.FromResult(5);
        }, CancellationToken.None);

        calls.Should().Be(2);
        coordinator.IsEmptyCached(showId, 2).Should().BeFalse();
    }

    [Fact]
    public async Task TmdbSeasonSyncCoordinator_Does_Not_Cache_Provider_Failure_And_Allows_Retry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var coordinator = new TmdbSeasonSyncCoordinator(clock);
        var showId = Guid.NewGuid();
        var attempts = 0;

        await FluentActions.Invoking(() =>
            coordinator.ExecuteSingleFlightAsync(showId, 3, _ =>
            {
                attempts++;
                throw new ProviderUnavailableException(ProviderKind.Tmdb, "503 Service Unavailable");
            }, CancellationToken.None)).Should().ThrowAsync<ProviderUnavailableException>();

        attempts.Should().Be(1);
        coordinator.IsEmptyCached(showId, 3).Should().BeFalse();

        // Retry immediately succeeds because failure was not cached as empty.
        await coordinator.ExecuteSingleFlightAsync(showId, 3, _ =>
        {
            attempts++;
            return Task.FromResult(6);
        }, CancellationToken.None);

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task TmdbSeasonSyncCoordinator_Enforces_Strict_MaxTrackedEmptyEntries_Under_Concurrent_Insertions()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var coordinator = new TmdbSeasonSyncCoordinator(clock) { MaxTrackedEmptyEntries = 64 };
        var showId = Guid.NewGuid();

        var tasks = Enumerable.Range(1, 250).Select(season =>
            coordinator.ExecuteSingleFlightAsync(showId, season, _ => Task.FromResult(0), CancellationToken.None)).ToArray();

        await Task.WhenAll(tasks);

        coordinator.EmptyCacheCount.Should().BeLessThanOrEqualTo(64);
        coordinator.EmptyCacheCount.Should().Be(64);
        // Most recent entries remain cached; oldest were evicted.
        coordinator.IsEmptyCached(showId, 1).Should().BeFalse();
    }

    [Fact]
    public async Task TmdbSeasonSyncCoordinator_Refreshes_Expired_Entry_Concurrently_Without_Duplicate_Provider_Calls()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var coordinator = new TmdbSeasonSyncCoordinator(clock) { EmptySeasonTtl = TimeSpan.FromHours(1) };
        var showId = Guid.NewGuid();
        var calls = 0;

        await coordinator.ExecuteSingleFlightAsync(showId, 4, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(0);
        }, CancellationToken.None);
        calls.Should().Be(1);
        coordinator.IsEmptyCached(showId, 4).Should().BeTrue();

        // Advance past TTL and fire 8 concurrent requests; only 1 refresh fetch should execute.
        clock.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromSeconds(1)));
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshTasks = Enumerable.Range(0, 8).Select(_ =>
            coordinator.ExecuteSingleFlightAsync(showId, 4, async ct =>
            {
                Interlocked.Increment(ref calls);
                await gate.Task.WaitAsync(ct);
                return 3;
            }, CancellationToken.None)).ToArray();

        await Task.Delay(50);
        gate.SetResult(true);
        await Task.WhenAll(refreshTasks);

        calls.Should().Be(2);
        coordinator.IsEmptyCached(showId, 4).Should().BeFalse();
    }

    [Fact]
    public async Task TmdbSeasonSyncService_Survives_Initiating_Caller_Cancellation_And_Disposes_Independent_Scope()
    {
        var dbName = Guid.NewGuid().ToString();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var fakeTmdb = new StubTmdbProvider();
        var fetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFetchFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeTmdb.OnGetSeasonAsync = async ct =>
        {
            fetchStarted.TrySetResult(true);
            await allowFetchFinish.Task.WaitAsync(ct);
        };
        fakeTmdb.SeasonEpisodes[1] =
        [
            new ProviderEpisode(1, 1, "Pilot", "Desc", 45, new DateOnly(2020, 1, 1),
                new ProviderReleaseInfo("US", new DateTimeOffset(2020, 1, 1, 12, 0, 0, TimeSpan.Zero), false, Confidence.Low, "HBO", null),
                "tmdb:tv:777:s1e1", true, "Ended"),
        ];

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ITvMazeProvider>(new StubTvMazeProvider());
        services.AddSingleton<ITmdbProvider>(fakeTmdb);
        services.AddSingleton<IAniListProvider>(new StubAniListProvider());
        services.AddScoped<ProviderRegistry>();
        services.AddScoped<UserContextLoader>();
        services.AddScoped<ReminderScheduler>();
        services.AddScoped<ReleaseEventNotifier>();
        services.AddScoped<ShowSyncService>();
        services.AddSingleton<TmdbSeasonSyncCoordinator>();
        services.AddSingleton<TmdbSeasonSyncService>();
        services.AddLogging();
        await using var rootProvider = services.BuildServiceProvider();

        Guid showId;
        await using (var seedScope = rootProvider.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "Cancel Safe Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow(),
            };
            show.AddExternalId(ProviderKind.Tmdb, "777");
            show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" });
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        var syncService = rootProvider.GetRequiredService<TmdbSeasonSyncService>();
        using var callerACts = new CancellationTokenSource();

        // Caller A starts the sync; wait until provider fetch is in-flight.
        var callerATask = syncService.SyncSeasonAsync(showId, 1, callerACts.Token);
        await fetchStarted.Task;

        // Caller B joins the same single-flight sync.
        var callerBTask = syncService.SyncSeasonAsync(showId, 1, CancellationToken.None);

        // Caller A cancels immediately.
        callerACts.Cancel();
        await FluentActions.Invoking(() => callerATask).Should().ThrowAsync<OperationCanceledException>();

        // Release provider fetch; Caller B must still succeed without ObjectDisposedException.
        allowFetchFinish.SetResult(true);
        await callerBTask;

        fakeTmdb.GetSeasonCalls.Should().Be(1);
        await using (var verifyScope = rootProvider.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Episodes.CountAsync(e => e.ShowId == showId && e.SeasonNumber == 1)).Should().Be(1);
        }
    }

    [Fact]
    public async Task ShowQueries_GetEpisodesAsync_LazySyncs_Older_Tmdb_Season_And_Caches_Empty_Season()
    {
        var dbName = Guid.NewGuid().ToString();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();

        var fakeTmdb = new StubTmdbProvider();
        fakeTmdb.SeasonEpisodes[1] =
        [
            new ProviderEpisode(1, 1, "Pilot", "First episode", 45, new DateOnly(2020, 1, 10),
                new ProviderReleaseInfo("US", new DateTimeOffset(2020, 1, 10, 12, 0, 0, TimeSpan.Zero), false, Confidence.Low, "HBO", null),
                "tmdb:tv:55501:s1e1", true, "Ended"),
            new ProviderEpisode(1, 2, "Second", "Second episode", 46, new DateOnly(2020, 1, 17),
                new ProviderReleaseInfo("US", new DateTimeOffset(2020, 1, 17, 12, 0, 0, TimeSpan.Zero), false, Confidence.Low, "HBO", null),
                "tmdb:tv:55501:s1e2", true, "Ended"),
        ];
        fakeTmdb.SeasonEpisodes[2] = []; // Synchronized empty season

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ICurrentUser>(new TestCurrentUser(userId));
        services.AddSingleton<ITvMazeProvider>(new StubTvMazeProvider());
        services.AddSingleton<ITmdbProvider>(fakeTmdb);
        services.AddSingleton<IAniListProvider>(new StubAniListProvider());
        services.AddScoped<ProviderRegistry>();
        services.AddScoped<UserContextLoader>();
        services.AddScoped<ReleaseQueries>();
        services.AddScoped<ReminderScheduler>();
        services.AddScoped<ReleaseEventNotifier>();
        services.AddScoped<ShowSyncService>();
        services.AddSingleton<TmdbSeasonSyncCoordinator>();
        services.AddSingleton<TmdbSeasonSyncService>();
        services.AddScoped<ShowQueries>();
        services.AddLogging();
        await using var rootProvider = services.BuildServiceProvider();

        Guid showId;
        await using (var scope = rootProvider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "Long Running TMDB Drama",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow(),
                LastSyncedAt = clock.GetUtcNow(),
            };
            show.AddExternalId(ProviderKind.Tmdb, "55501");
            show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" });
            show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 2, Name = "Season 2" });
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        await using var queryScope = rootProvider.CreateAsyncScope();
        var queries = queryScope.ServiceProvider.GetRequiredService<ShowQueries>();

        // Season 1 lazy-syncs on first read.
        var s1First = await queries.GetEpisodesAsync(showId, 1, CancellationToken.None);
        s1First.Should().HaveCount(2);
        fakeTmdb.GetSeasonCalls.Should().Be(1);

        // Subsequent read of Season 1 hits DB only.
        var s1Second = await queries.GetEpisodesAsync(showId, 1, CancellationToken.None);
        s1Second.Should().HaveCount(2);
        fakeTmdb.GetSeasonCalls.Should().Be(1);

        // Season 2 returns empty from TMDB -> synced once, then cached within TTL.
        var s2First = await queries.GetEpisodesAsync(showId, 2, CancellationToken.None);
        s2First.Should().BeEmpty();
        fakeTmdb.GetSeasonCalls.Should().Be(2);

        var s2Second = await queries.GetEpisodesAsync(showId, 2, CancellationToken.None);
        s2Second.Should().BeEmpty();
        fakeTmdb.GetSeasonCalls.Should().Be(2);
    }

    [Fact]
    public void ReleaseRegionResolver_Resolves_Conflicting_Provider_Dates_Deterministically()
    {
        var epId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);

        // Same country conflict: TMDB Low vs TVmaze High vs AniList High on different dates.
        var tmdb = EpisodeRelease.Create(epId, "JP", now.AddDays(3), false, ProviderKind.Tmdb, Confidence.Low, now);
        var tvmaze = EpisodeRelease.Create(epId, "JP", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now);
        var anilist = EpisodeRelease.Create(epId, "JP", now.AddDays(1), true, ProviderKind.Anilist, Confidence.High, now);

        var chosen = ReleaseRegionResolver.Resolve([tmdb, tvmaze, anilist], "JP", [], includeOriginal: true);
        chosen.Should().BeSameAs(anilist, "AniList has highest source priority when confidence ties");

        var chosenWithoutAnilist = ReleaseRegionResolver.Resolve([tmdb, tvmaze], "JP", [], includeOriginal: true);
        chosenWithoutAnilist.Should().BeSameAs(tvmaze, "TVmaze High confidence beats TMDB Low confidence");
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class StubTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public int GetSeasonCalls { get; private set; }
        public Func<CancellationToken, Task>? OnGetSeasonAsync { get; set; }
        public Dictionary<int, IReadOnlyList<ProviderEpisode>?> SeasonEpisodes { get; } = new();

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public async Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
            string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct)
        {
            GetSeasonCalls++;
            if (OnGetSeasonAsync is not null) await OnGetSeasonAsync(ct);
            return SeasonEpisodes.TryGetValue(seasonNumber, out var eps) ? eps : null;
        }
    }

    private sealed class StubTvMazeProvider : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubAniListProvider : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
