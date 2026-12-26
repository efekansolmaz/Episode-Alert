using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class Prod019WatchlistUnwatchedUnitTests
{
    [Fact]
    public async Task Evaluator_RespectsRegionalReleasePrecedence_Primary_WW_Additional_OriginalFallback()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "TR", ["DE"]);

        var show = SeedShow(db, "Regional Precedence Show", now);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });

        // Ep 1: Primary (TR) is future, WW and US are past -> TR wins -> NOT aired.
        var ep1 = AddEpisode(db, show, 1, 1, "Primary Future");
        AddRelease(db, ep1, "TR", now.AddDays(2), true, ReleaseStatus.Scheduled, now);
        AddRelease(db, ep1, RegionCodes.Worldwide, now.AddDays(-1), true, ReleaseStatus.Scheduled, now);
        AddRelease(db, ep1, "US", now.AddDays(-3), true, ReleaseStatus.AiredConfirmed, now);

        // Ep 2: No TR, WW is past, additional (DE) is future -> WW wins over additional -> AIRED.
        var ep2 = AddEpisode(db, show, 1, 2, "WW Past Beats DE");
        AddRelease(db, ep2, RegionCodes.Worldwide, now.AddHours(-2), true, ReleaseStatus.Scheduled, now);
        AddRelease(db, ep2, "DE", now.AddDays(2), true, ReleaseStatus.Scheduled, now);

        // Ep 3: No TR, no WW, additional (DE) is future, original (US) is past -> DE wins -> NOT aired.
        var ep3 = AddEpisode(db, show, 1, 3, "DE Future Beats US");
        AddRelease(db, ep3, "DE", now.AddDays(1), true, ReleaseStatus.Scheduled, now);
        AddRelease(db, ep3, "US", now.AddDays(-2), true, ReleaseStatus.AiredConfirmed, now);

        // Ep 4: No TR/WW/DE -> original broadcast fallback (JP past) -> AIRED.
        var ep4 = AddEpisode(db, show, 1, 4, "Original Fallback Past");
        AddRelease(db, ep4, "JP", now.AddHours(-5), true, ReleaseStatus.Scheduled, now);

        await db.SaveChangesAsync();

        var ctx = await new UserContextLoader(db).LoadAsync(userId, CancellationToken.None);
        var result = await AiredEpisodeEvaluator.EvaluateByShowAsync(
            db, userId, [show.Id], ctx, now, AiredEpisodeEvaluationPolicy.Watchlist, CancellationToken.None);

        result.Should().ContainKey(show.Id);
        result[show.Id].AiredUnwatchedCount.Should().Be(2);
        result[show.Id].NextEpisode.EpisodeId.Should().Be(ep2.Id);
        result[show.Id].NextEpisode.CountryCode.Should().Be(RegionCodes.Worldwide);
    }

    [Fact]
    public async Task Evaluator_AppliesTimestampedAndDateOnlyCutoffs_AndAiredConfirmed()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "US", []);

        var show = SeedShow(db, "Cutoff Show", now);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });

        // Exact boundary timestamp == now -> AIRED.
        var epExactNow = AddEpisode(db, show, 1, 1, "Exact Now");
        AddRelease(db, epExactNow, "US", now, true, ReleaseStatus.Scheduled, now);

        // 1 minute in the future (EpisodeRelease.Normalize truncates seconds) -> NOT aired.
        var epOneMinFuture = AddEpisode(db, show, 1, 2, "Future 1m");
        AddRelease(db, epOneMinFuture, "US", now.AddMinutes(1), true, ReleaseStatus.Scheduled, now);

        // Date-only today with Scheduled -> NOT aired.
        var epDateTodaySched = AddEpisode(db, show, 1, 3, "Date Only Today Scheduled");
        AddRelease(db, epDateTodaySched, "US", ToDateOnlyUtc(today), false, ReleaseStatus.Scheduled, now);

        // Date-only today with AiredConfirmed -> AIRED.
        var epDateTodayConfirmed = AddEpisode(db, show, 1, 4, "Date Only Today Confirmed");
        AddRelease(db, epDateTodayConfirmed, "US", ToDateOnlyUtc(today), false, ReleaseStatus.AiredConfirmed, now);

        // Date-only yesterday with Scheduled -> AIRED.
        var epDateYesterdaySched = AddEpisode(db, show, 1, 5, "Date Only Yesterday Scheduled");
        AddRelease(db, epDateYesterdaySched, "US", ToDateOnlyUtc(today.AddDays(-1)), false, ReleaseStatus.Scheduled, now);

        // Future scheduled episode with AiredConfirmed -> AIRED (matches explicit confirmed semantics).
        var epFutureConfirmed = AddEpisode(db, show, 1, 6, "Future Confirmed");
        AddRelease(db, epFutureConfirmed, "US", now.AddDays(3), true, ReleaseStatus.AiredConfirmed, now);

        // Unknown status even in the past -> NOT aired.
        var epUnknown = AddEpisode(db, show, 1, 7, "Unknown Past");
        AddRelease(db, epUnknown, "US", now.AddDays(-2), true, ReleaseStatus.Unknown, now);

        // Future Scheduled episode -> NOT aired.
        var epFutureSched = AddEpisode(db, show, 1, 8, "Future Scheduled");
        AddRelease(db, epFutureSched, "US", now.AddDays(5), true, ReleaseStatus.Scheduled, now);

        await db.SaveChangesAsync();

        var ctx = await new UserContextLoader(db).LoadAsync(userId, CancellationToken.None);
        var result = await AiredEpisodeEvaluator.EvaluateByShowAsync(
            db, userId, [show.Id], ctx, now, AiredEpisodeEvaluationPolicy.Watchlist, CancellationToken.None);

        result[show.Id].AiredUnwatchedCount.Should().Be(4); // ep1, ep4, ep5, ep6
        result[show.Id].NextEpisode.EpisodeId.Should().Be(epExactNow.Id);
    }

    [Fact]
    public async Task Watchlist_ExcludesDelayed_WhileUpNext_PreservesExistingDelayedBehavior()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "US", []);

        var show = SeedShow(db, "Delayed Semantics Show", now);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });

        var epDelayedPast = AddEpisode(db, show, 1, 1, "Delayed Past");
        AddRelease(db, epDelayedPast, "US", now.AddDays(-1), true, ReleaseStatus.Delayed, now);

        var epUnknownPast = AddEpisode(db, show, 1, 2, "Unknown Past");
        AddRelease(db, epUnknownPast, "US", now.AddDays(-1), true, ReleaseStatus.Unknown, now);

        await db.SaveChangesAsync();

        var watchlistService = CreateWatchlistService(db, userId, now);
        var progressService = CreateProgressService(db, userId, now);

        // Watchlist excludes Delayed (count = 0, nextUnwatchedEpisode = null) and unwatchedOnly omits the show.
        var watchlist = await watchlistService.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20)),
            CancellationToken.None);
        watchlist.Items.Should().ContainSingle();
        watchlist.Items[0].AiredUnwatchedCount.Should().Be(0);
        watchlist.Items[0].NextUnwatchedEpisode.Should().BeNull();

        var watchlistFiltered = await watchlistService.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), UnwatchedOnly: true),
            CancellationToken.None);
        watchlistFiltered.Items.Should().BeEmpty();
        watchlistFiltered.TotalCount.Should().Be(0);

        // Regression guard: Up Next keeps existing behavior (past Delayed episode still appears; Unknown excluded).
        var upNext = await progressService.GetUpNextAsync(CancellationToken.None);
        upNext.Should().ContainSingle();
        upNext[0].EpisodeId.Should().Be(epDelayedPast.Id);
        upNext[0].ReleaseStatus.Should().Be(ReleaseStatus.Delayed);
        upNext[0].RemainingAiredUnwatchedCount.Should().Be(1);
    }

    [Fact]
    public async Task Evaluator_HandlesAirDateFallback_WatchedVsUnwatched_AndSeason0Ordering()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "US", []);

        var showRegularAndSpecial = SeedShow(db, "Season Zero Show", now);
        var showSpecialOnly = SeedShow(db, "Specials Only Remaining", now);
        var showCaughtUp = SeedShow(db, "Caught Up Show", now);
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = showRegularAndSpecial.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) },
            new UserShow { UserId = userId, ShowId = showSpecialOnly.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) },
            new UserShow { UserId = userId, ShowId = showCaughtUp.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });

        // Show 1: AirDate fallback (no releases): past aired, today excluded, null excluded.
        // Season 0 special aired earlier than S01E02, but S01E02 must outrank S00E01.
        var s0e1 = AddEpisode(db, showRegularAndSpecial, 0, 1, "OVA 1", airDate: today.AddDays(-10));
        var s1e1Watched = AddEpisode(db, showRegularAndSpecial, 1, 1, "S1E1 Watched", airDate: today.AddDays(-9));
        var s1e2UnwatchedFlag = AddEpisode(db, showRegularAndSpecial, 1, 2, "S1E2 Explicitly Unwatched", airDate: today.AddDays(-2));
        _ = AddEpisode(db, showRegularAndSpecial, 1, 3, "S1E3 AirDate Today", airDate: today);
        _ = AddEpisode(db, showRegularAndSpecial, 1, 4, "S1E4 AirDate Null", airDate: null);

        db.UserEpisodeProgress.AddRange(
            new UserEpisodeProgress { UserId = userId, EpisodeId = s1e1Watched.Id, IsWatched = true, WatchedAt = now.AddDays(-1) },
            new UserEpisodeProgress { UserId = userId, EpisodeId = s1e2UnwatchedFlag.Id, IsWatched = false, WatchedAt = now.AddDays(-1) });

        // Show 2: Only aired Season 0 special remains unwatched -> selected deterministically.
        var onlySpecial1 = AddEpisode(db, showSpecialOnly, 0, 1, "Special 1", airDate: today.AddDays(-5));
        var onlySpecial2 = AddEpisode(db, showSpecialOnly, 0, 2, "Special 2", airDate: today.AddDays(-4));

        // Show 3: All aired episodes watched, only future episode remains -> count 0, null nextUnwatchedEpisode.
        var cuEp1 = AddEpisode(db, showCaughtUp, 1, 1, "Watched 1", airDate: today.AddDays(-5));
        var cuEp2Future = AddEpisode(db, showCaughtUp, 1, 2, "Future 2", airDate: today.AddDays(5));
        AddRelease(db, cuEp2Future, "US", now.AddDays(5), true, ReleaseStatus.Scheduled, now);
        db.UserEpisodeProgress.Add(new UserEpisodeProgress { UserId = userId, EpisodeId = cuEp1.Id, IsWatched = true, WatchedAt = now.AddDays(-2) });

        await db.SaveChangesAsync();

        var watchlistService = CreateWatchlistService(db, userId, now);
        var page = await watchlistService.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20)),
            CancellationToken.None);

        var byTitle = page.Items.ToDictionary(x => x.Show.Title);

        // Season Zero Show: s0e1 + s1e2UnwatchedFlag aired & unwatched (s1e1 watched, s1e3 today, s1e4 null excluded).
        byTitle["Season Zero Show"].AiredUnwatchedCount.Should().Be(2);
        byTitle["Season Zero Show"].NextUnwatchedEpisode!.EpisodeId.Should().Be(s1e2UnwatchedFlag.Id);
        byTitle["Season Zero Show"].NextUnwatchedEpisode!.EpisodeId.Should().NotBe(s0e1.Id);
        byTitle["Season Zero Show"].NextUnwatchedEpisode!.ReleaseStatus.Should().BeNull();
        byTitle["Season Zero Show"].NextUnwatchedEpisode!.AirDate.Should().Be(today.AddDays(-2));

        // Specials Only Remaining: S00E01 beats S00E02 deterministically.
        byTitle["Specials Only Remaining"].AiredUnwatchedCount.Should().Be(2);
        byTitle["Specials Only Remaining"].NextUnwatchedEpisode!.EpisodeId.Should().Be(onlySpecial1.Id);
        byTitle["Specials Only Remaining"].NextUnwatchedEpisode!.EpisodeId.Should().NotBe(onlySpecial2.Id);

        // Caught Up Show: 0 aired unwatched, null nextUnwatchedEpisode.
        byTitle["Caught Up Show"].AiredUnwatchedCount.Should().Be(0);
        byTitle["Caught Up Show"].NextUnwatchedEpisode.Should().BeNull();
    }

    private static DateTimeOffset ToDateOnlyUtc(DateOnly date) =>
        new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    private static AppDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prod019-unit-{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(opts);
    }

    private static void SeedUserContext(AppDbContext db, Guid userId, string primaryCountry, string[] additionalCountries)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = "UTC",
            DefaultCountryCode = primaryCountry,
        });
        db.UserRegions.Add(new UserRegion
        {
            UserId = userId,
            CountryCode = primaryCountry,
            IsPrimary = true,
        });
        foreach (var code in additionalCountries)
        {
            db.UserRegions.Add(new UserRegion
            {
                UserId = userId,
                CountryCode = code,
                IsPrimary = false,
            });
        }
    }

    private static Show SeedShow(AppDbContext db, string title, DateTimeOffset now)
    {
        var show = new Show
        {
            Title = title,
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            CreatedAt = now,
            UpdatedAt = now,
        };
        show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 0, Name = "Specials" });
        show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" });
        db.Shows.Add(show);
        return show;
    }

    private static Episode AddEpisode(AppDbContext db, Show show, int seasonNumber, int episodeNumber, string name, DateOnly? airDate = null)
    {
        var season = show.Seasons.First(s => s.SeasonNumber == seasonNumber);
        var episode = new Episode
        {
            ShowId = show.Id,
            SeasonId = season.Id,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            Name = name,
            AirDate = airDate,
        };
        db.Episodes.Add(episode);
        return episode;
    }

    private static void AddRelease(
        AppDbContext db,
        Episode episode,
        string countryCode,
        DateTimeOffset scheduledAtUtc,
        bool isTimeKnown,
        ReleaseStatus status,
        DateTimeOffset now)
    {
        var release = EpisodeRelease.Create(
            episode.Id, countryCode, scheduledAtUtc, isTimeKnown, ProviderKind.Tvmaze, Confidence.High, now);
        if (status == ReleaseStatus.AiredConfirmed)
        {
            release.MarkAiredConfirmed("verified", Confidence.High, now);
        }
        else if (status == ReleaseStatus.Delayed)
        {
            release.ForceStatus(ReleaseStatus.Delayed);
        }
        else if (status == ReleaseStatus.Unknown)
        {
            release.MarkUnknown("unknown", now);
        }
        db.EpisodeReleases.Add(release);
    }

    private static WatchlistService CreateWatchlistService(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        var user = new TestCurrentUser(userId);
        var ctx = new UserContextLoader(db);
        var releases = new ReleaseQueries(db);
        var reminders = new ReminderScheduler(db, ctx, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, ctx, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var providers = new ProviderRegistry(new StubTvMaze(), new StubTmdb(), new StubAniList());
        var sync = new ShowSyncService(db, providers, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        return new WatchlistService(db, user, ctx, releases, sync, reminders, clock, NullLogger<WatchlistService>.Instance);
    }

    private static ProgressService CreateProgressService(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        return new ProgressService(db, new TestCurrentUser(userId), new UserContextLoader(db), clock);
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class StubTvMaze : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTmdb : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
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
