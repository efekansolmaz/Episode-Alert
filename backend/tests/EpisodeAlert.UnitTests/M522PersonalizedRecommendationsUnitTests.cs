using System.Net;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class M522PersonalizedRecommendationsUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"m522-recs-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static PersonalizedRecommendationsService CreateService(
        AppDbContext db,
        Guid userId,
        ITmdbProvider? tmdb = null,
        IAniListProvider? aniList = null,
        FakeTimeProvider? clock = null)
    {
        var registry = new ProviderRegistry(
            new StubTvMazeProvider(),
            tmdb ?? new StubTmdbProvider(),
            aniList ?? new StubAniListProvider());
        return new PersonalizedRecommendationsService(
            db,
            new StubCurrentUser(userId),
            registry,
            clock ?? new FakeTimeProvider(Now),
            NullLogger<PersonalizedRecommendationsService>.Instance);
    }

    private static Show AddShow(
        AppDbContext db,
        string title,
        ShowType type = ShowType.Tv,
        DataOrigin origin = DataOrigin.Provider,
        DateOnly? firstAirDate = null,
        List<string>? genres = null,
        double? popularity = 50.0,
        params (ProviderKind Provider, string ExternalId)[] externalIds)
    {
        var show = new Show
        {
            Title = title,
            ShowType = type,
            DataOrigin = origin,
            FirstAirDate = firstAirDate,
            Genres = genres ?? [],
            Popularity = popularity,
            CreatedAt = Now.AddDays(-60),
            UpdatedAt = Now,
        };
        foreach (var (provider, extId) in externalIds)
        {
            show.AddExternalId(provider, extId);
        }
        db.Shows.Add(show);
        return show;
    }

    private static void AddFollow(
        AppDbContext db,
        Guid userId,
        Show show,
        TrackingStatus status = TrackingStatus.Watching,
        bool isFavorite = false,
        DateTimeOffset? addedAt = null)
    {
        db.UserShows.Add(new UserShow
        {
            UserId = userId,
            ShowId = show.Id,
            TrackingStatus = status,
            IsFavorite = isFavorite,
            AddedAt = addedAt ?? Now.AddDays(-5),
        });
    }

    private static void AddWatchedEpisodes(AppDbContext db, Guid userId, Show show, int count, DateTimeOffset lastWatchedAt)
    {
        var season = new Season { ShowId = show.Id, SeasonNumber = 1 };
        db.Seasons.Add(season);
        for (var i = 1; i <= count; i++)
        {
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = i };
            db.Episodes.Add(ep);
            db.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userId,
                EpisodeId = ep.Id,
                IsWatched = true,
                WatchedAt = i == count ? lastWatchedAt : lastWatchedAt.AddDays(-i),
            });
        }
    }

    private static ProviderShowSummary Summary(
        ProviderKind provider,
        string id,
        string title,
        ShowType type = ShowType.Tv,
        DateOnly? firstAirDate = null,
        IReadOnlyList<string>? genres = null,
        double? popularity = 50.0,
        IReadOnlyDictionary<ProviderKind, string>? crossRefs = null) =>
        new(
            provider,
            id,
            title,
            null,
            $"Overview for {title}",
            null,
            null,
            type,
            "running",
            firstAirDate,
            genres ?? ["Drama"],
            type == ShowType.Anime ? "JP" : "US",
            popularity,
            crossRefs ?? new Dictionary<ProviderKind, string>());

    [Fact]
    public async Task EmptyWatchlist_ReturnsEmptyWatchlistMode_WithZeroProviderCalls()
    {
        await using var db = CreateInMemoryDb();
        var tmdb = new StubTmdbProvider();
        var aniList = new StubAniListProvider();
        var svc = CreateService(db, Guid.NewGuid(), tmdb, aniList);

        var result = await svc.GetRecommendationsAsync(12, CancellationToken.None);

        result.Mode.Should().Be(PersonalizedRecommendationMode.EmptyWatchlist);
        result.Items.Should().BeEmpty();
        result.Providers.Should().BeEmpty();
        tmdb.RecCalls.Should().BeEmpty();
        tmdb.DiscoverCalls.Should().BeEmpty();
        aniList.RecCalls.Should().BeEmpty();
        aniList.BrowseCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task AllDroppedWatchlist_ReturnsPersonalizedEmpty_WithZeroProviderCalls()
    {
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        var s1 = AddShow(db, "Dropped One", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "101"));
        var s2 = AddShow(db, "Dropped Two", type: ShowType.Anime, genres: ["Action"], externalIds: (ProviderKind.Anilist, "201"));
        AddFollow(db, userId, s1, TrackingStatus.Dropped, isFavorite: true);
        AddFollow(db, userId, s2, TrackingStatus.Dropped);
        AddShow(db, "Unfollowed Popular", genres: ["Drama"], popularity: 99, externalIds: (ProviderKind.Tmdb, "999"));
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider();
        var aniList = new StubAniListProvider();
        var svc = CreateService(db, userId, tmdb, aniList);

        var result = await svc.GetRecommendationsAsync(12, CancellationToken.None);

        result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
        result.Items.Should().BeEmpty();
        result.Providers.Should().BeEmpty();
        tmdb.RecCalls.Should().BeEmpty();
        tmdb.DiscoverCalls.Should().BeEmpty();
        aniList.RecCalls.Should().BeEmpty();
        aniList.BrowseCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task NoPositiveSignals_DevSeedAndGenrelessTvmaze_ReturnsEmptyWithZeroCalls()
    {
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        var devSeed = AddShow(db, "Demo Show", origin: DataOrigin.DevSeed, genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "101"));
        var tvMazeOnly = AddShow(db, "TVmaze Stub", genres: [], externalIds: (ProviderKind.Tvmaze, "500"));
        AddFollow(db, userId, devSeed, TrackingStatus.Watching, isFavorite: true);
        AddFollow(db, userId, tvMazeOnly, TrackingStatus.Watching);
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider();
        var aniList = new StubAniListProvider();
        var svc = CreateService(db, userId, tmdb, aniList);

        var result = await svc.GetRecommendationsAsync(12, CancellationToken.None);

        result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
        result.Items.Should().BeEmpty();
        result.Providers.Should().BeEmpty();
        tmdb.RecCalls.Should().BeEmpty();
        aniList.RecCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task SeedScoring_PrefersFavorites_Watching_Progress_AndRecentActivity_WithDeterministicTieBreaks()
    {
        var favRecentScore = PersonalizedRecommendationsService.ScoreSeed(
            new PersonalizedRecommendationsService.UserShowSignal(
                Guid.NewGuid(), TrackingStatus.Watching, true, Now.AddDays(-60), "Fav", ShowType.Tv, [], null, DataOrigin.Provider),
            watchedCount: 25,
            lastWatchedAt: Now.AddDays(-2),
            now: Now);
        var plainOldPlanScore = PersonalizedRecommendationsService.ScoreSeed(
            new PersonalizedRecommendationsService.UserShowSignal(
                Guid.NewGuid(), TrackingStatus.PlanToWatch, false, Now.AddDays(-60), "Plan", ShowType.Tv, [], null, DataOrigin.Provider),
            watchedCount: 0,
            lastWatchedAt: null,
            now: Now);
        var newFollowNoWatchScore = PersonalizedRecommendationsService.ScoreSeed(
            new PersonalizedRecommendationsService.UserShowSignal(
                Guid.NewGuid(), TrackingStatus.Watching, false, Now.AddDays(-3), "NewFollow", ShowType.Tv, [], null, DataOrigin.Provider),
            watchedCount: 0,
            lastWatchedAt: null,
            now: Now);

        favRecentScore.Should().Be(100.0); // 40 + 25 + 20 + 15
        plainOldPlanScore.Should().Be(8.0); // 0 + 8 + 0 + 0
        newFollowNoWatchScore.Should().Be(35.0); // 0 + 25 + 0 + 10

        // Verify deterministic seed selection chooses top 3 TMDB seeds (fav + active progress + recent add).
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        var oldPlan = AddShow(db, "Old Plan", externalIds: (ProviderKind.Tmdb, "1"));
        var fav = AddShow(db, "Fav Show", externalIds: (ProviderKind.Tmdb, "2"));
        var progressed = AddShow(db, "Progressed Show", externalIds: (ProviderKind.Tmdb, "3"));
        var recentAdd = AddShow(db, "Recent Add", externalIds: (ProviderKind.Tmdb, "4"));
        var paused = AddShow(db, "Paused Show", externalIds: (ProviderKind.Tmdb, "5"));

        AddFollow(db, userId, oldPlan, TrackingStatus.PlanToWatch, addedAt: Now.AddDays(-90));
        AddFollow(db, userId, fav, TrackingStatus.Completed, isFavorite: true, addedAt: Now.AddDays(-90));
        AddFollow(db, userId, progressed, TrackingStatus.Watching, addedAt: Now.AddDays(-90));
        AddWatchedEpisodes(db, userId, progressed, count: 12, lastWatchedAt: Now.AddDays(-1));
        AddFollow(db, userId, recentAdd, TrackingStatus.Watching, addedAt: Now.AddDays(-2));
        AddFollow(db, userId, paused, TrackingStatus.Paused, addedAt: Now.AddDays(-40));
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider();
        var svc = CreateService(db, userId, tmdb);
        await svc.GetRecommendationsAsync(12, CancellationToken.None);

        tmdb.RecCalls.Should().Equal("2", "3", "4");
    }

    [Fact]
    public async Task Budgets_EnforceMax4Total_Max3Tmdb_Max2AniList_IncludingBackfill()
    {
        // Case 1: TV-only with 4 seeds -> max 3 TMDB rec calls, 0 backfill.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            for (var i = 1; i <= 4; i++)
            {
                var show = AddShow(db, $"TV {i}", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, $"{i}"));
                AddFollow(db, userId, show);
            }
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider();
            var aniList = new StubAniListProvider();
            await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            tmdb.RecCalls.Should().HaveCount(3);
            tmdb.DiscoverCalls.Should().BeEmpty();
            aniList.RecCalls.Should().BeEmpty();
            aniList.BrowseCalls.Should().BeEmpty();
        }

        // Case 2: Anime-only with 3 seeds -> max 2 AniList rec calls, 0 backfill.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            for (var i = 1; i <= 3; i++)
            {
                var show = AddShow(db, $"Anime {i}", ShowType.Anime, genres: ["Action"], externalIds: (ProviderKind.Anilist, $"{i}"));
                AddFollow(db, userId, show);
            }
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider();
            var aniList = new StubAniListProvider();
            await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            aniList.RecCalls.Should().HaveCount(2);
            aniList.BrowseCalls.Should().BeEmpty();
            tmdb.RecCalls.Should().BeEmpty();
        }

        // Case 3: Mixed 3 TV + 3 Anime -> 2 TMDB + 2 AniList = 4 total, 0 backfill.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            for (var i = 1; i <= 3; i++)
            {
                AddFollow(db, userId, AddShow(db, $"TV {i}", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, $"t{i}")));
                AddFollow(db, userId, AddShow(db, $"Anime {i}", ShowType.Anime, genres: ["Action"], externalIds: (ProviderKind.Anilist, $"a{i}")));
            }
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider();
            var aniList = new StubAniListProvider();
            await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            tmdb.RecCalls.Should().HaveCount(2);
            tmdb.DiscoverCalls.Should().BeEmpty();
            aniList.RecCalls.Should().HaveCount(2);
            aniList.BrowseCalls.Should().BeEmpty();
        }

        // Case 4: 1 TV + 1 Anime sparse results -> 1 rec + 1 backfill on each = 2 TMDB + 2 AniList = 4 total.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV 1", genres: ["Science-Fiction"], externalIds: (ProviderKind.Tmdb, "t1")));
            AddFollow(db, userId, AddShow(db, "Anime 1", ShowType.Anime, genres: ["Fantasy"], externalIds: (ProviderKind.Anilist, "a1")));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                GenresList = [new("10765", "Sci-Fi & Fantasy")],
                DiscoverItems = [Summary(ProviderKind.Tmdb, "d1", "Backfill TV", genres: ["Sci-Fi & Fantasy"])],
            };
            var aniList = new StubAniListProvider
            {
                BrowseItems = [Summary(ProviderKind.Anilist, "b1", "Backfill Anime", ShowType.Anime, genres: ["Fantasy"])],
            };
            var result = await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            tmdb.RecCalls.Should().HaveCount(1);
            tmdb.DiscoverCalls.Should().HaveCount(1);
            tmdb.DiscoverCalls[0].Genre.Should().Be("10765");
            aniList.RecCalls.Should().HaveCount(1);
            aniList.BrowseCalls.Should().HaveCount(1);
            aniList.BrowseCalls[0].Genre.Should().Be("Fantasy");
            result.Items.Should().Contain(i => i.SourceKey == "tmdb:d1" && i.Reason.Type == PersonalizedRecommendationReasonType.GenreMatch);
            result.Items.Should().Contain(i => i.SourceKey == "anilist:b1" && i.Reason.Type == PersonalizedRecommendationReasonType.GenreMatch);
        }

        // Case 5: TVmaze-only TV + 2 AniList seeds -> TMDB gets 1 backfill, AniList gets 2 seeds and 0 backfill.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TVmaze TV", genres: ["Drama"], externalIds: (ProviderKind.Tvmaze, "99")));
            AddFollow(db, userId, AddShow(db, "Anime 1", ShowType.Anime, genres: ["Action"], externalIds: (ProviderKind.Anilist, "a1")));
            AddFollow(db, userId, AddShow(db, "Anime 2", ShowType.Anime, genres: ["Action"], externalIds: (ProviderKind.Anilist, "a2")));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider { GenresList = [new("18", "Drama")] };
            var aniList = new StubAniListProvider();
            await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            tmdb.RecCalls.Should().BeEmpty();
            tmdb.DiscoverCalls.Should().HaveCount(1);
            aniList.RecCalls.Should().HaveCount(2);
            aniList.BrowseCalls.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task ColdCache_GetGenresAsync_ExecutesExtraHttpCallOnce_AndIsCachedAcrossRequests()
    {
        var httpCalls = new List<string>();
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            httpCalls.Add(path);
            if (path.Contains("genre/tv/list"))
            {
                return JsonResponse(new { genres = new[] { new { id = 18, name = "Drama" } } });
            }
            if (path.Contains("discover/tv"))
            {
                return JsonResponse(new
                {
                    results = new[]
                    {
                        new { id = 500, name = "Drama Hit", genre_ids = new[] { 18 }, first_air_date = "2024-03-01", popularity = 80.0 },
                    },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://api.themoviedb.org/3/"),
        };
        var cache = new MemoryCache(new MemoryCacheOptions());
        var tmdb = new TmdbProvider(
            http,
            cache,
            Options.Create(new TmdbOptions { ApiReadAccessToken = "token" }),
            NullLogger<TmdbProvider>.Instance);

        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        AddFollow(db, userId, AddShow(db, "TVmaze Drama", genres: ["Drama"], externalIds: (ProviderKind.Tvmaze, "123")));
        await db.SaveChangesAsync();

        var svc = CreateService(db, userId, tmdb);
        var first = await svc.GetRecommendationsAsync(12);
        var second = await svc.GetRecommendationsAsync(12);

        first.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:500");
        second.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:500");
        // Cold boot: 1 HTTP call for genre/tv/list + 1 HTTP call for discover/tv; 2nd request hits cache for both (0 extra HTTP calls).
        httpCalls.Count(p => p.Contains("genre/tv/list")).Should().Be(1);
        httpCalls.Count(p => p.Contains("discover/tv")).Should().Be(1);
    }

    [Fact]
    public async Task PerProviderShortCircuit_OnOutage_SkipsRemainingSeedsAndBackfill_While404Continues()
    {
        // Outage short-circuits immediately
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "S1", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "1")));
            AddFollow(db, userId, AddShow(db, "S2", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "2")));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                GenresList = [new("18", "Drama")],
                RecHandler = (_, _) => throw new ProviderUnavailableException(ProviderKind.Tmdb, "500 boom"),
            };
            var act = () => CreateService(db, userId, tmdb).GetRecommendationsAsync(12);
            await act.Should().ThrowAsync<ProviderUnavailableException>();
            tmdb.RecCalls.Should().HaveCount(1);
            tmdb.DiscoverCalls.Should().BeEmpty();
        }

        // Per-show 404 does NOT mark provider unavailable and continues to next seed
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            var missingSeed = AddShow(db, "Missing Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "404"));
            AddFollow(db, userId, missingSeed, isFavorite: true);
            AddFollow(db, userId, AddShow(db, "Valid Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "200")));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                RecHandler = (id, _) => id == "404"
                    ? throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB recommendations returned 404 for tv/404.", isNotFound: true)
                    : Task.FromResult<IReadOnlyList<ProviderRecommendation>>([new(Summary(ProviderKind.Tmdb, "900", "Alive"), RecommendationRelationType.Similar)]),
            };
            var result = await CreateService(db, userId, tmdb).GetRecommendationsAsync(12);

            tmdb.RecCalls.Should().Equal("404", "200");
            result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
            result.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:900");
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        }

        // All seeds returning 404 (even with local catalog available) -> 200 Personalized, provider "ok", never FallbackCatalog or 503
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "Missing Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "404")));
            AddShow(db, "Unfollowed Local", genres: ["Drama"], popularity: 50, externalIds: (ProviderKind.Tmdb, "local-1"));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                RecHandler = (_, _) => throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB recommendations returned 404 for tv/404.", isNotFound: true),
            };
            var result = await CreateService(db, userId, tmdb).GetRecommendationsAsync(12);

            result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
            result.Items.Should().ContainSingle(i => i.Title == "Unfollowed Local");
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        }

        // Exception with "was not returned" wording but IsNotFound=false MUST be treated as outage and short-circuit
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "Seed 1", externalIds: (ProviderKind.Anilist, "1")));
            AddFollow(db, userId, AddShow(db, "Seed 2", externalIds: (ProviderKind.Anilist, "2")));
            await db.SaveChangesAsync();

            var aniList = new StubAniListProvider
            {
                RecHandler = (_, _) => throw new ProviderUnavailableException(ProviderKind.Anilist, "AniList media 1 was not returned when loading recommendations."),
            };
            var act = () => CreateService(db, userId, aniList: aniList).GetRecommendationsAsync(12);
            await act.Should().ThrowAsync<ProviderUnavailableException>();
            aniList.RecCalls.Should().HaveCount(1);
        }
    }

    [Fact]
    public async Task PartialAndTotalProviderFailures_FollowExactFallbackSemantics()
    {
        // Partial outage: TMDB fails, AniList succeeds -> 200 with AniList items + honest provider statuses
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1")));
            AddFollow(db, userId, AddShow(db, "Anime", ShowType.Anime, genres: ["Fantasy"], externalIds: (ProviderKind.Anilist, "a1")));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                RecHandler = (_, _) => throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB outage"),
            };
            var aniList = new StubAniListProvider
            {
                RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>([new(Summary(ProviderKind.Anilist, "a2", "Surviving Anime", ShowType.Anime), RecommendationRelationType.Similar)]),
            };
            var result = await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
            result.Items.Should().ContainSingle(i => i.SourceKey == "anilist:a2");
            result.Providers.Should().Contain(p => p.Provider == "tmdb" && p.Status == "unavailable");
            result.Providers.Should().Contain(p => p.Provider == "anilist" && p.Status == "ok");
        }

        // Total outage with local catalog candidates -> 200 FallbackCatalog
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1")));
            AddShow(db, "Local Drama", genres: ["Drama"], popularity: 80, externalIds: (ProviderKind.Tmdb, "local1"));
            AddShow(db, "Local Comedy", genres: ["Comedy"], popularity: 95, externalIds: (ProviderKind.Tmdb, "local2"));
            AddShow(db, "DevSeed Ignored", origin: DataOrigin.DevSeed, genres: ["Drama"], popularity: 999);
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                RecHandler = (_, _) => throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB outage"),
            };
            var result = await CreateService(db, userId, tmdb).GetRecommendationsAsync(12);

            result.Mode.Should().Be(PersonalizedRecommendationMode.FallbackCatalog);
            result.Items.Select(i => i.Title).Should().Equal("Local Drama", "Local Comedy");
            result.Items[0].Reason.Type.Should().Be(PersonalizedRecommendationReasonType.GenreMatch);
            result.Items[0].Reason.Genre.Should().Be("Drama");
            result.Items[1].Reason.Type.Should().Be(PersonalizedRecommendationReasonType.CatalogPopular);
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "unavailable");
        }

        // Successful empty provider response -> 200, never 503
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1")));
            await db.SaveChangesAsync();

            var result = await CreateService(db, userId, new StubTmdbProvider()).GetRecommendationsAsync(12);
            result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
            result.Items.Should().BeEmpty();
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        }

        // All providers unconfigured with local catalog -> 200 FallbackCatalog
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1")));
            AddShow(db, "Catalog Rescue", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "c1"));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider { IsConfigured = false };
            var aniList = new StubAniListProvider { IsConfigured = false };
            var result = await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

            result.Mode.Should().Be(PersonalizedRecommendationMode.FallbackCatalog);
            result.Items.Should().ContainSingle(i => i.Title == "Catalog Rescue");
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "not_configured");
        }
    }

    [Fact]
    public async Task Internal12sTimeout_DegradesGracefully_WhileCallerCancellationPropagates()
    {
        // Internal 12s timeout triggered deterministically via FakeTimeProvider
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "Slow Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1")));
            AddShow(db, "Timeout Fallback", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "f1"));
            await db.SaveChangesAsync();

            var clock = new FakeTimeProvider(Now);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tmdb = new StubTmdbProvider
            {
                RecHandler = async (_, ct) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return [];
                },
            };

            var task = CreateService(db, userId, tmdb, clock: clock).GetRecommendationsAsync(12, CancellationToken.None);
            await started.Task;
            clock.Advance(PersonalizedRecommendationsService.ProviderPhaseTimeout);

            var result = await task;
            result.Mode.Should().Be(PersonalizedRecommendationMode.FallbackCatalog);
            result.Items.Should().ContainSingle(i => i.Title == "Timeout Fallback");
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "unavailable");
        }

        // Caller cancellation propagates unchanged and never returns partial results
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV Seed", genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1")));
            AddFollow(db, userId, AddShow(db, "Anime Seed", ShowType.Anime, genres: ["Action"], externalIds: (ProviderKind.Anilist, "a1")));
            await db.SaveChangesAsync();

            using var callerCts = new CancellationTokenSource();
            var tmdbStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tmdb = new StubTmdbProvider
            {
                RecHandler = async (_, ct) =>
                {
                    tmdbStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return [];
                },
            };
            var aniList = new StubAniListProvider
            {
                RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>([new(Summary(ProviderKind.Anilist, "a2", "Fast Anime", ShowType.Anime), RecommendationRelationType.Similar)]),
            };

            var task = CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12, callerCts.Token);
            await tmdbStarted.Task;
            callerCts.Cancel();

            var act = async () => await task;
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task Exclusions_BlockFollowedAndDropped_ViaShowId_PrimaryKey_CrossRef_AndTitleYearRules()
    {
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();

        var seed = AddShow(db, "Seed TV", externalIds: (ProviderKind.Tmdb, "10"));
        var dropped = AddShow(db, "Dropped Show", firstAirDate: new DateOnly(2023, 5, 1), externalIds: [(ProviderKind.Tmdb, "20"), (ProviderKind.Mal, "777")]);
        var nullYearStub = AddShow(db, "Mystery Title", firstAirDate: null, externalIds: (ProviderKind.Tvmaze, "300"));
        var nullYearWithTmdb = AddShow(db, "Other Null Year", firstAirDate: null, externalIds: (ProviderKind.Tmdb, "400"));

        AddFollow(db, userId, seed, TrackingStatus.Watching);
        AddFollow(db, userId, dropped, TrackingStatus.Dropped);
        AddFollow(db, userId, nullYearStub, TrackingStatus.Watching);
        AddFollow(db, userId, nullYearWithTmdb, TrackingStatus.Watching);
        // Unfollowed local show whose cross-ref matches nothing excluded -> MUST stay.
        AddShow(db, "Fresh Local", externalIds: (ProviderKind.Tmdb, "900"));
        // Cross-product trap: (Anilist, "900") exists locally and is followed, while candidate is (Tmdb, "900").
        var animeTrap = AddShow(db, "Trap Anime", ShowType.Anime, externalIds: (ProviderKind.Anilist, "900"));
        AddFollow(db, userId, animeTrap, TrackingStatus.Watching);
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider
        {
            RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(
            [
                new(Summary(ProviderKind.Tmdb, "20", "Dropped Show Copy"), RecommendationRelationType.Similar), // primary key
                new(Summary(ProviderKind.Tmdb, "21", "CrossRef Dropped", crossRefs: new Dictionary<ProviderKind, string> { [ProviderKind.Mal] = "777" }), RecommendationRelationType.Similar), // cross-ref
                new(Summary(ProviderKind.Tmdb, "22", "Dropped Show!", firstAirDate: new DateOnly(2023, 8, 1)), RecommendationRelationType.Similar), // title+year
                new(Summary(ProviderKind.Tmdb, "23", "Mystery Title", firstAirDate: null), RecommendationRelationType.Similar), // null-year match for TVmaze-only
                new(Summary(ProviderKind.Tmdb, "24", "Other Null Year", firstAirDate: null), RecommendationRelationType.Similar), // null-year allowed since followed show has TMDB ID
                new(Summary(ProviderKind.Tmdb, "900", "Fresh Local", firstAirDate: new DateOnly(2025, 2, 1)), RecommendationRelationType.Similar), // must survive cross-product check
            ]),
        };

        var result = await CreateService(db, userId, tmdb).GetRecommendationsAsync(12);

        result.Items.Select(i => i.SourceKey).Should().BeEquivalentTo(["tmdb:24", "tmdb:900"]);
    }

    [Fact]
    public async Task Deduplication_ProtectsTvVsAnimeCollision_NullYears_AndSameProviderDistinctIds_AndMergesCrossProvider()
    {
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        AddFollow(db, userId, AddShow(db, "TV Seed", ShowType.Tv, externalIds: (ProviderKind.Tmdb, "t1")));
        AddFollow(db, userId, AddShow(db, "Anime Seed", ShowType.Anime, externalIds: (ProviderKind.Anilist, "a1")));
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider
        {
            RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(
            [
                // Same title & year as anime below, different ShowType -> MUST NOT merge
                new(Summary(ProviderKind.Tmdb, "100", "One Piece", ShowType.Tv, new DateOnly(2023, 8, 31)), RecommendationRelationType.Similar),
                // Same provider, distinct IDs, same title & year -> MUST NOT merge
                new(Summary(ProviderKind.Tmdb, "101", "Twin Name", ShowType.Tv, new DateOnly(2024, 1, 1)), RecommendationRelationType.Similar),
                new(Summary(ProviderKind.Tmdb, "102", "Twin Name", ShowType.Tv, new DateOnly(2024, 1, 1)), RecommendationRelationType.Similar),
                // Cross-provider matching (Anime, title, year) -> MUST merge with AniList canonical summary
                new(Summary(ProviderKind.Tmdb, "103", "Shared Anime", ShowType.Anime, new DateOnly(2024, 4, 1), popularity: 40), RecommendationRelationType.Similar),
                // Null year across providers -> MUST NOT merge
                new(Summary(ProviderKind.Tmdb, "104", "Unknown Year", ShowType.Tv, null), RecommendationRelationType.Similar),
            ]),
        };
        var aniList = new StubAniListProvider
        {
            RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(
            [
                new(Summary(ProviderKind.Anilist, "200", "One Piece", ShowType.Anime, new DateOnly(2023, 8, 31)), RecommendationRelationType.Similar),
                new(Summary(ProviderKind.Anilist, "201", "Shared Anime", ShowType.Anime, new DateOnly(2024, 4, 1), popularity: 90), RecommendationRelationType.Sequel),
                new(Summary(ProviderKind.Anilist, "202", "Unknown Year", ShowType.Tv, null), RecommendationRelationType.Similar),
            ]),
        };

        var result = await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);

        result.Items.Should().Contain(i => i.SourceKey == "tmdb:100" && i.ShowType == ShowType.Tv);
        result.Items.Should().Contain(i => i.SourceKey == "anilist:200" && i.ShowType == ShowType.Anime);
        result.Items.Should().Contain(i => i.SourceKey == "tmdb:101");
        result.Items.Should().Contain(i => i.SourceKey == "tmdb:102");
        result.Items.Should().Contain(i => i.SourceKey == "tmdb:104");
        result.Items.Should().Contain(i => i.SourceKey == "anilist:202");

        var merged = result.Items.Single(i => i.Title == "Shared Anime");
        merged.SourceKey.Should().Be("anilist:201");
        merged.Sources.Should().BeEquivalentTo(["tmdb", "anilist"]);
        merged.Reason.Type.Should().Be(PersonalizedRecommendationReasonType.RelatedToFollowed);
        merged.Reason.RelationType.Should().Be(RecommendationRelationType.Sequel);
    }

    [Fact]
    public async Task ReviewRegressions_TransitiveTriangle_UnmatchedGenre_GenreFailure_RelationAlignment_AndCatalogNullPopularity()
    {
        // 1. Transitive triangle (Tmdb:101, AniList:201, Tmdb:102) MUST NOT collapse Tmdb:101 and Tmdb:102.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TV Seed", ShowType.Tv, externalIds: (ProviderKind.Tmdb, "t1")));
            AddFollow(db, userId, AddShow(db, "Anime Seed", ShowType.Anime, externalIds: (ProviderKind.Anilist, "a1")));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider
            {
                RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(
                [
                    new(Summary(ProviderKind.Tmdb, "101", "Triangle X", ShowType.Anime, new DateOnly(2024, 1, 1)), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "102", "Triangle X", ShowType.Anime, new DateOnly(2024, 1, 1)), RecommendationRelationType.Similar),
                ]),
            };
            var aniList = new StubAniListProvider
            {
                RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(
                [
                    new(Summary(ProviderKind.Anilist, "201", "Triangle X", ShowType.Anime, new DateOnly(2024, 1, 1)), RecommendationRelationType.Similar),
                ]),
            };

            var result = await CreateService(db, userId, tmdb, aniList).GetRecommendationsAsync(12);
            result.Items.Should().HaveCount(2);
            result.Items.Should().Contain(i => i.SourceKey == "tmdb:101" || i.SourceKey == "tmdb:102");
            result.Items.Should().Contain(i => i.SourceKey == "anilist:201");
        }

        // 2. Unmatched genre in TMDB GetGenresAsync backfill still records tmdb="ok" and mode=Personalized.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TVmaze Reality", genres: ["Reality"], externalIds: (ProviderKind.Tvmaze, "77")));
            AddShow(db, "Local Unfollowed", genres: ["Drama"], popularity: 50, externalIds: (ProviderKind.Tmdb, "loc-1"));
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider { GenresList = [new("18", "Drama")] };
            var result = await CreateService(db, userId, tmdb).GetRecommendationsAsync(12);

            result.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
            tmdb.DiscoverCalls.Should().BeEmpty();
        }

        // 3. GetGenresAsync failure during TVmaze-only backfill marks tmdb="unavailable" and falls back.
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            AddFollow(db, userId, AddShow(db, "TVmaze Drama", genres: ["Drama"], externalIds: (ProviderKind.Tvmaze, "88")));
            AddShow(db, "Local Rescue", genres: ["Drama"], popularity: 20, externalIds: (ProviderKind.Tmdb, "loc-2"));
            AddShow(db, "Null Pop Local", genres: ["Drama"], popularity: null, externalIds: (ProviderKind.Tmdb, "loc-3"));
            AddShow(db, "TVmaze Drama", genres: ["Drama"], popularity: 999, externalIds: (ProviderKind.Tmdb, "dup-tvmaze")); // unlinked dup excluded
            await db.SaveChangesAsync();

            var tmdb = new StubTmdbProvider { GenresException = new ProviderUnavailableException(ProviderKind.Tmdb, "Genres down") };
            var result = await CreateService(db, userId, tmdb).GetRecommendationsAsync(12);

            result.Mode.Should().Be(PersonalizedRecommendationMode.FallbackCatalog);
            result.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "unavailable");
            result.Items.Select(i => i.Title).Should().Equal("Local Rescue", "Null Pop Local");
        }

        // 4. Multi-seed Prequel vs SpinOff aligns bonus and Reason.RelationType (SpinOff wins over Prequel).
        {
            await using var db = CreateInMemoryDb();
            var userId = Guid.NewGuid();
            var seedA = AddShow(db, "Seed A", ShowType.Anime, externalIds: (ProviderKind.Anilist, "1"));
            var seedB = AddShow(db, "Seed B", ShowType.Anime, externalIds: (ProviderKind.Anilist, "2"));
            AddFollow(db, userId, seedA, TrackingStatus.Watching, isFavorite: true);
            AddFollow(db, userId, seedB, TrackingStatus.Watching);
            await db.SaveChangesAsync();

            var aniList = new StubAniListProvider
            {
                RecHandler = (id, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(id switch
                {
                    "1" => [new(Summary(ProviderKind.Anilist, "50", "Aligned Title", ShowType.Anime), RecommendationRelationType.Prequel)],
                    "2" => [new(Summary(ProviderKind.Anilist, "50", "Aligned Title", ShowType.Anime), RecommendationRelationType.SpinOff)],
                    _ => [],
                }),
            };

            var result = await CreateService(db, userId, aniList: aniList).GetRecommendationsAsync(12);
            var item = result.Items.Single(i => i.SourceKey == "anilist:50");
            item.Reason.Type.Should().Be(PersonalizedRecommendationReasonType.RelatedToFollowed);
            item.Reason.RelationType.Should().Be(RecommendationRelationType.SpinOff);
            item.Reason.SourceShowId.Should().Be(seedB.Id);
        }
    }

    [Fact]
    public async Task Ranking_Consensus_Explainability_TierOrdering_Balancing_DiversityPass2_AndDeterminism()
    {
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        var favTv = AddShow(db, "Fav TV", ShowType.Tv, genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t1"));
        var secondTv = AddShow(db, "Second TV", ShowType.Tv, genres: ["Drama"], externalIds: (ProviderKind.Tmdb, "t2"));
        var animeSeed = AddShow(db, "Fav Anime", ShowType.Anime, genres: ["Fantasy"], externalIds: (ProviderKind.Anilist, "a1"));
        AddFollow(db, userId, favTv, TrackingStatus.Watching, isFavorite: true);
        AddFollow(db, userId, secondTv, TrackingStatus.Watching);
        AddFollow(db, userId, animeSeed, TrackingStatus.Watching, isFavorite: true);
        await db.SaveChangesAsync();

        // Mixed 2 TV + 1 Anime => budget allocates 2 TMDB + 2 AniList.
        // t1 emits 7 items (testing diversity cap + pass 2 filling remaining slots before Tier 2).
        // "Consensus Pick" is recommended by both t1 and t2 -> big consensus bonus.
        var tmdb = new StubTmdbProvider
        {
            RecHandler = (id, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(id switch
            {
                "t1" =>
                [
                    new(Summary(ProviderKind.Tmdb, "solo-1", "Solo 1", popularity: 80), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "solo-2", "Solo 2", popularity: 79), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "solo-3", "Solo 3", popularity: 78), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "solo-4", "Solo 4", popularity: 77), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "solo-5", "Solo 5", popularity: 76), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "consensus", "Consensus Pick", popularity: 60), RecommendationRelationType.Similar),
                    new(Summary(ProviderKind.Tmdb, "solo-6", "Solo 6", popularity: 75), RecommendationRelationType.Similar),
                ],
                "t2" =>
                [
                    new(Summary(ProviderKind.Tmdb, "consensus", "Consensus Pick", popularity: 60), RecommendationRelationType.Similar),
                ],
                _ => [],
            }),
        };
        var aniList = new StubAniListProvider
        {
            GenresList = [new("Fantasy", "Fantasy")],
            RecHandler = (_, _) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>(
            [
                new(Summary(ProviderKind.Anilist, "an-seq", "Anime Sequel", ShowType.Anime, genres: ["Fantasy"], popularity: 70), RecommendationRelationType.Sequel),
            ]),
            BrowseItems =
            [
                new(ProviderKind.Anilist, "tier2-anime", "Tier 2 Anime", null, null, null, null, ShowType.Anime, "running", new DateOnly(2025, 1, 1), ["Fantasy"], "JP", 500, new Dictionary<ProviderKind, string>()),
            ],
        };

        var svc = CreateService(db, userId, tmdb, aniList);
        var run1 = await svc.GetRecommendationsAsync(12);
        var run2 = await svc.GetRecommendationsAsync(12);

        // Deterministic across repeated runs
        run1.Should().BeEquivalentTo(run2, o => o.WithStrictOrdering());

        // Top items include both TV and Anime
        run1.Items.Take(6).Should().Contain(i => i.ShowType == ShowType.Tv);
        run1.Items.Take(6).Should().Contain(i => i.ShowType == ShowType.Anime);

        // Consensus pick outranks solo TV items and cites Fav TV (higher seedScore than Second TV)
        var consensus = run1.Items.First(i => i.SourceKey == "tmdb:consensus");
        consensus.Reason.Type.Should().Be(PersonalizedRecommendationReasonType.BecauseYouFollow);
        consensus.Reason.SourceShowId.Should().Be(favTv.Id);
        consensus.Reason.SourceShowTitle.Should().Be("Fav TV");
        run1.Items.ToList().FindIndex(i => i.SourceKey == "tmdb:consensus")
            .Should().BeLessThan(run1.Items.ToList().FindIndex(i => i.SourceKey == "tmdb:solo-1"));

        // Anime sequel uses RelatedToFollowed reason
        var seq = run1.Items.Single(i => i.SourceKey == "anilist:an-seq");
        seq.Reason.Type.Should().Be(PersonalizedRecommendationReasonType.RelatedToFollowed);
        seq.Reason.RelationType.Should().Be(RecommendationRelationType.Sequel);
        seq.Reason.SourceShowId.Should().Be(animeSeed.Id);

        // Diversity pass 2 keeps ALL deferred Tier 1 items strictly ahead of Tier 2 genre backfill
        var tier2Idx = run1.Items.ToList().FindIndex(i => i.SourceKey == "anilist:tier2-anime");
        tier2Idx.Should().Be(run1.Items.Count - 1);
        run1.Items.Take(tier2Idx).Should().OnlyContain(i =>
            i.Reason.Type == PersonalizedRecommendationReasonType.BecauseYouFollow ||
            i.Reason.Type == PersonalizedRecommendationReasonType.RelatedToFollowed);
        run1.Items[tier2Idx].Reason.Type.Should().Be(PersonalizedRecommendationReasonType.GenreMatch);
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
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

    private sealed class StubTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured { get; set; } = true;
        public List<string> RecCalls { get; } = [];
        public List<DiscoverQuery> DiscoverCalls { get; } = [];
        public IReadOnlyList<ProviderGenre> GenresList { get; set; } = [];
        public Exception? GenresException { get; set; }
        public IReadOnlyList<ProviderShowSummary> DiscoverItems { get; set; } = [];
        public Func<string, CancellationToken, Task<IReadOnlyList<ProviderRecommendation>>>? RecHandler { get; set; }

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct)
        {
            DiscoverCalls.Add(query);
            return Task.FromResult(DiscoverItems);
        }
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) =>
            GenresException is not null ? Task.FromException<IReadOnlyList<ProviderGenre>>(GenresException) : Task.FromResult(GenresList);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct)
        {
            RecCalls.Add(tmdbId);
            return RecHandler is not null
                ? RecHandler(tmdbId, ct)
                : Task.FromResult<IReadOnlyList<ProviderRecommendation>>([]);
        }
    }

    private sealed class StubAniListProvider : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured { get; set; } = true;
        public List<string> RecCalls { get; } = [];
        public List<DiscoverQuery> BrowseCalls { get; } = [];
        public IReadOnlyList<ProviderGenre> GenresList { get; set; } = [new("Action", "Action"), new("Fantasy", "Fantasy")];
        public IReadOnlyList<ProviderShowSummary> BrowseItems { get; set; } = [];
        public Func<string, CancellationToken, Task<IReadOnlyList<ProviderRecommendation>>>? RecHandler { get; set; }
        public IReadOnlyList<ProviderGenre> Genres => GenresList;

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct)
        {
            BrowseCalls.Add(query);
            return Task.FromResult(BrowseItems);
        }
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string externalId, int limit, CancellationToken ct)
        {
            RecCalls.Add(externalId);
            return RecHandler is not null
                ? RecHandler(externalId, ct)
                : Task.FromResult<IReadOnlyList<ProviderRecommendation>>([]);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
}
