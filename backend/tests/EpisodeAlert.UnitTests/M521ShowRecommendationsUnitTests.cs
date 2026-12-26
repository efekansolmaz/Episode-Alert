using System.Net;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.AniList;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class M521ShowRecommendationsUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"m521-recs-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static TmdbProvider CreateTmdbProvider(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        TmdbOptions? options = null)
    {
        var http = new HttpClient(new StubHandler(handler)) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new TmdbProvider(
            http,
            cache,
            Options.Create(options ?? new TmdbOptions { ApiReadAccessToken = "test-bearer-token" }),
            NullLogger<TmdbProvider>.Instance);
    }

    private static AniListProvider CreateAniListProvider(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var http = new HttpClient(new StubHandler(handler)) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new AniListProvider(http, cache, NullLogger<AniListProvider>.Instance);
    }

    [Fact]
    public async Task Tmdb_GetRecommendations_MapsFiltersDeduplicatesAndBoundsTo12()
    {
        var items = new List<object>
        {
            new { id = 100, name = "Source Show", media_type = "tv", adult = false, first_air_date = "2020-01-01" },
            new { id = 200, name = "Adult Series", media_type = "tv", adult = true, first_air_date = "2021-01-01" },
            new { id = 201, name = "Some Movie", media_type = "movie", adult = false, first_air_date = "2022-01-01" },
            new { id = 202, name = "   ", media_type = "tv", adult = false, first_air_date = "2022-01-01" },
            new { id = 0, name = "Zero Id", media_type = "tv", adult = false, first_air_date = "2022-01-01" },
            new
            {
                id = 301,
                name = "Valid First",
                original_name = "Original First",
                overview = "Great show",
                poster_path = "/poster1.jpg",
                backdrop_path = "/backdrop1.jpg",
                media_type = "tv",
                adult = false,
                first_air_date = "2024-05-10",
                genre_ids = new[] { 18, 10765 },
                origin_country = new[] { "US" },
                popularity = 88.5,
            },
            new { id = 301, name = "Duplicate First", media_type = "tv", adult = false, first_air_date = "2024-05-10" },
        };

        for (var i = 2; i <= 16; i++)
        {
            items.Add(new
            {
                id = 300 + i,
                name = $"Valid Show {i}",
                media_type = "tv",
                adult = false,
                first_air_date = "2023-02-01",
                genre_ids = new[] { 18 },
                origin_country = new[] { "GB" },
                popularity = 50.0 - i,
            });
        }

        var tmdb = CreateTmdbProvider(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("tv/100/recommendations"))
            {
                return JsonResponse(new { results = items });
            }
            if (path.Contains("genre/tv/list"))
            {
                return JsonResponse(new
                {
                    genres = new[]
                    {
                        new { id = 18, name = "Drama" },
                        new { id = 10765, name = "Sci-Fi & Fantasy" },
                    },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await tmdb.GetRecommendationsAsync("100", 20, CancellationToken.None);

        result.Should().HaveCount(12);
        result.Should().OnlyContain(r => r.RelationType == RecommendationRelationType.Similar);
        result.Select(r => r.Summary.ExternalId).Should().NotContain(["100", "200", "201", "202", "0"]);
        result.Select(r => r.Summary.ExternalId).Should().OnlyHaveUniqueItems();

        var first = result[0].Summary;
        first.Provider.Should().Be(ProviderKind.Tmdb);
        first.SourceKey.Should().Be("tmdb:301");
        first.Title.Should().Be("Valid First");
        first.OriginalTitle.Should().Be("Original First");
        first.PosterUrl.Should().Be("https://image.tmdb.org/t/p/w500/poster1.jpg");
        first.BackdropUrl.Should().Be("https://image.tmdb.org/t/p/w1280/backdrop1.jpg");
        first.FirstAirDate.Should().Be(new DateOnly(2024, 5, 10));
        first.Genres.Should().Equal("Drama", "Sci-Fi & Fantasy");
        first.OriginCountry.Should().Be("US");
    }

    [Fact]
    public async Task Tmdb_GetRecommendations_DegradesGracefullyWhenGenresFail()
    {
        var tmdb = CreateTmdbProvider(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path.Contains("tv/55/recommendations"))
            {
                return JsonResponse(new
                {
                    results = new[]
                    {
                        new { id = 77, name = "No Genre Show", media_type = "tv", adult = false, genre_ids = new[] { 18 } },
                    },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var result = await tmdb.GetRecommendationsAsync("55", 12, CancellationToken.None);

        result.Should().ContainSingle();
        result[0].Summary.ExternalId.Should().Be("77");
        result[0].Summary.Genres.Should().BeEmpty();
    }

    [Theory]
    [InlineData("not_found")]
    [InlineData("missing_results")]
    [InlineData("all_malformed")]
    [InlineData("server_error")]
    [InlineData("timeout")]
    public async Task Tmdb_GetRecommendations_ThrowsProviderUnavailableOnFailureOrMalformedPayload(string mode)
    {
        var tmdb = CreateTmdbProvider(_ => mode switch
        {
            "not_found" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "missing_results" => JsonResponse(new { page = 1 }),
            "all_malformed" => JsonResponse(new { results = new object?[] { null, new { id = 0, name = "Bad" }, new { id = 5, name = "" } } }),
            "server_error" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "timeout" => throw new TaskCanceledException("Simulated timeout"),
            _ => throw new InvalidOperationException(),
        });

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => tmdb.GetRecommendationsAsync("123", 12, CancellationToken.None));
        ex.Provider.Should().Be(ProviderKind.Tmdb);
    }

    [Fact]
    public async Task Tmdb_GetRecommendations_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var tmdb = CreateTmdbProvider(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tmdb.GetRecommendationsAsync("123", 12, cts.Token));
    }

    [Fact]
    public async Task AniList_GetRecommendations_MapsAllowedRelationsFiltersDisallowedAndAdultAndDeduplicates()
    {
        object MakeNode(int id, string title, string type = "ANIME", bool isAdult = false, string[]? genres = null) => new
        {
            id,
            idMal = id + 1000,
            type,
            isAdult,
            title = new { english = title, romaji = title, native = title },
            description = "<b>Summary</b>",
            coverImage = new { extraLarge = $"https://img/{id}.jpg", large = (string?)null },
            bannerImage = (string?)null,
            status = "FINISHED",
            startDate = new { year = 2024, month = 4, day = 1 },
            genres = genres ?? ["Action"],
            countryOfOrigin = "JP",
            popularity = 100.0,
        };

        var payload = new
        {
            data = new
            {
                Media = new
                {
                    id = 500,
                    relations = new
                    {
                        edges = new object?[]
                        {
                            null,
                            new { relationType = "SEQUEL", node = MakeNode(500, "Self Loop") },
                            new { relationType = "SEQUEL", node = MakeNode(501, "True Sequel") },
                            new { relationType = "PREQUEL", node = MakeNode(502, "True Prequel") },
                            new { relationType = "SIDE_STORY", node = MakeNode(503, "True Side Story") },
                            new { relationType = "SPIN_OFF", node = MakeNode(504, "True Spin-off") },
                            new { relationType = "ADAPTATION", node = MakeNode(505, "Manga Adaptation", type: "MANGA") },
                            new { relationType = "CHARACTER", node = MakeNode(506, "Character Cameo") },
                            new { relationType = "SUMMARY", node = MakeNode(507, "Recap Summary") },
                            new { relationType = "OTHER", node = MakeNode(508, "Other Link") },
                            new { relationType = "ALTERNATIVE", node = MakeNode(509, "Alternative") },
                            new { relationType = "PARENT", node = MakeNode(510, "Parent") },
                            new { relationType = "SEQUEL", node = MakeNode(511, "Adult Sequel", isAdult: true) },
                            new { relationType = "SPIN_OFF", node = MakeNode(512, "Hentai Genre Spin-off", genres: ["Hentai"]) },
                            new { relationType = "SEQUEL", node = MakeNode(513, "Manga Sequel", type: "MANGA") },
                            new { relationType = "PREQUEL", node = (object?)null },
                        },
                    },
                    recommendations = new
                    {
                        edges = new object?[]
                        {
                            null,
                            new { node = (object?)null },
                            new { node = new { rating = 99, mediaRecommendation = (object?)null } },
                            // Already present as SEQUEL -> must NOT be duplicated as Similar
                            new { node = new { rating = 95, mediaRecommendation = MakeNode(501, "True Sequel") } },
                            // Adult recommendation -> excluded
                            new { node = new { rating = 94, mediaRecommendation = MakeNode(601, "Adult Rec", isAdult: true) } },
                            // Missing/null isAdult -> fail closed and exclude
                            new { node = new { rating = 94, mediaRecommendation = new { id = 605, type = "ANIME", isAdult = (bool?)null, title = new { english = "Unknown Adult Flag" }, genres = new[] { "Action" } } } },
                            // Hentai genre recommendation -> excluded
                            new { node = new { rating = 93, mediaRecommendation = MakeNode(602, "Hentai Rec", genres: ["Hentai"]) } },
                            // Source self-reference -> excluded
                            new { node = new { rating = 92, mediaRecommendation = MakeNode(500, "Self Rec") } },
                            // Non-anime -> excluded
                            new { node = new { rating = 91, mediaRecommendation = MakeNode(603, "Manga Rec", type: "MANGA") } },
                            // Nameless malformed -> excluded
                            new { node = new { rating = 90, mediaRecommendation = new { id = 604, type = "ANIME", isAdult = false, title = new { english = " ", romaji = "", native = (string?)null } } } },
                            // Valid similar recommendations
                            new { node = new { rating = 89, mediaRecommendation = MakeNode(701, "Similar One") } },
                            new { node = new { rating = 88, mediaRecommendation = MakeNode(702, "Similar Two") } },
                        },
                    },
                },
            },
        };

        var aniList = CreateAniListProvider(_ => JsonResponse(payload));
        var result = await aniList.GetRecommendationsAsync("500", 12, CancellationToken.None);

        result.Select(r => (r.Summary.ExternalId, r.RelationType)).Should().Equal(
            ("501", RecommendationRelationType.Sequel),
            ("502", RecommendationRelationType.Prequel),
            ("503", RecommendationRelationType.SideStory),
            ("504", RecommendationRelationType.SpinOff),
            ("701", RecommendationRelationType.Similar),
            ("702", RecommendationRelationType.Similar));
        result[0].Summary.Overview.Should().Be("Summary");
        result[0].Summary.PosterUrl.Should().Be("https://img/501.jpg");
    }

    [Fact]
    public async Task Providers_RejectNonNumericSignedIds_AndAniListRespectsSmallLimit()
    {
        var tmdbCalled = false;
        var tmdb = CreateTmdbProvider(_ =>
        {
            tmdbCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        (await tmdb.GetRecommendationsAsync("+123", 12, CancellationToken.None)).Should().BeEmpty();
        (await tmdb.GetRecommendationsAsync(" 123 ", 12, CancellationToken.None)).Should().BeEmpty();
        tmdbCalled.Should().BeFalse();

        object MakeNode(int id, string title) => new
        {
            id,
            type = "ANIME",
            isAdult = false,
            title = new { english = title },
            startDate = new { year = 2024, month = 1, day = 1 },
            genres = new[] { "Action" },
            countryOfOrigin = "JP",
        };

        var aniCalled = false;
        var aniList = CreateAniListProvider(_ =>
        {
            aniCalled = true;
            return JsonResponse(new
            {
                data = new
                {
                    Media = new
                    {
                        id = 10,
                        relations = new
                        {
                            edges = Enumerable.Range(1, 6)
                                .Select(i => new { relationType = "SIDE_STORY", node = MakeNode(800 + i, $"Side {i}") })
                                .ToArray(),
                        },
                        recommendations = new
                        {
                            edges = Enumerable.Range(1, 6)
                                .Select(i => new { node = new { rating = 100 - i, mediaRecommendation = MakeNode(900 + i, $"Sim {i}") } })
                                .ToArray(),
                        },
                    },
                },
            });
        });

        (await aniList.GetRecommendationsAsync("+10", 3, CancellationToken.None)).Should().BeEmpty();
        aniCalled.Should().BeFalse();

        var smallLimit = await aniList.GetRecommendationsAsync("10", 3, CancellationToken.None);
        smallLimit.Should().HaveCount(3);
        smallLimit.Count(r => r.RelationType == RecommendationRelationType.SideStory).Should().Be(2);
        smallLimit.Count(r => r.RelationType == RecommendationRelationType.Similar).Should().Be(1);
    }

    [Fact]
    public async Task AniList_GetRecommendations_BoundsTo12WhilePreservingRelationQuota()
    {
        object MakeNode(int id, string title) => new
        {
            id,
            type = "ANIME",
            isAdult = false,
            title = new { english = title },
            startDate = new { year = 2024, month = 1, day = 1 },
            genres = new[] { "Action" },
            countryOfOrigin = "JP",
        };

        var relationEdges = Enumerable.Range(1, 8)
            .Select(i => new { relationType = "SIDE_STORY", node = MakeNode(800 + i, $"Side {i}") })
            .ToArray();
        var recEdges = Enumerable.Range(1, 10)
            .Select(i => new { node = new { rating = 100 - i, mediaRecommendation = MakeNode(900 + i, $"Sim {i}") } })
            .ToArray();

        var aniList = CreateAniListProvider(_ => JsonResponse(new
        {
            data = new
            {
                Media = new
                {
                    id = 10,
                    relations = new { edges = relationEdges },
                    recommendations = new { edges = recEdges },
                },
            },
        }));

        var result = await aniList.GetRecommendationsAsync("10", 12, CancellationToken.None);

        result.Should().HaveCount(12);
        result.Count(r => r.RelationType == RecommendationRelationType.SideStory).Should().Be(6);
        result.Count(r => r.RelationType == RecommendationRelationType.Similar).Should().Be(6);
    }

    [Theory]
    [InlineData("null_media")]
    [InlineData("graphql_error")]
    [InlineData("timeout")]
    public async Task AniList_GetRecommendations_ThrowsProviderUnavailableOnFailure(string mode)
    {
        var aniList = CreateAniListProvider(_ => mode switch
        {
            "null_media" => JsonResponse(new { data = new { Media = (object?)null } }),
            "graphql_error" => JsonResponse(new { errors = new[] { new { message = "Upstream failure", status = 500 } } }),
            "timeout" => throw new TaskCanceledException("Simulated timeout"),
            _ => throw new InvalidOperationException(),
        });

        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => aniList.GetRecommendationsAsync("500", 12, CancellationToken.None));
        ex.Provider.Should().Be(ProviderKind.Anilist);
    }

    [Fact]
    public async Task AniList_GetRecommendations_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var aniList = CreateAniListProvider(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aniList.GetRecommendationsAsync("500", 12, cts.Token));
    }

    [Fact]
    public async Task Service_HydratesLocalCatalogAndFollowState_DoesNotMergeSimilarTitles_AndExcludesSourceCrossRefs()
    {
        await using var db = CreateInMemoryDb();
        var now = DateTimeOffset.UtcNow;
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        var source = new Show { Title = "Origin Series", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        source.AddExternalId(ProviderKind.Tmdb, "100");
        source.AddExternalId(ProviderKind.Imdb, "tt100");

        var localRec = new Show { Title = "Existing Local Rec", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        localRec.AddExternalId(ProviderKind.Tmdb, "201");

        db.Shows.AddRange(source, localRec);
        db.UserShows.Add(new UserShow { UserId = userA, ShowId = localRec.Id, AddedAt = now });
        await db.SaveChangesAsync();

        var tmdbStub = new StubTmdb(
            configured: true,
            onGetRecs: (_, _) =>
            [
                // Cross-ref matches source show -> excluded
                new(MakeSummary(ProviderKind.Tmdb, "999", "Source Alias", new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt100" }), RecommendationRelationType.Similar),
                // Matches localRec in DB -> hydrates Id & IsFollowed per user
                new(MakeSummary(ProviderKind.Tmdb, "201", "Existing Local Rec"), RecommendationRelationType.Similar),
                // Same title as 201 but DIFFERENT provider ID -> MUST NOT be deduplicated/merged by title
                new(MakeSummary(ProviderKind.Tmdb, "202", "Existing Local Rec"), RecommendationRelationType.Similar),
                // Unimported item
                new(MakeSummary(ProviderKind.Tmdb, "203", "Unimported Show"), RecommendationRelationType.Similar),
            ]);

        var registry = new ProviderRegistry(new StubTvMaze(), tmdbStub, new StubAniList(false));

        var serviceA = new ShowRecommendationsService(db, new TestCurrentUser(userA), registry, NullLogger<ShowRecommendationsService>.Instance);
        var resA = await serviceA.GetRecommendationsAsync(source.Id, CancellationToken.None);

        resA.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        resA.Items.Should().HaveCount(3);
        resA.Items[0].Id.Should().Be(localRec.Id);
        resA.Items[0].IsFollowed.Should().BeTrue();
        resA.Items[1].SourceKey.Should().Be("tmdb:202");
        resA.Items[1].Id.Should().BeNull();
        resA.Items[1].IsFollowed.Should().BeFalse();
        resA.Items[2].SourceKey.Should().Be("tmdb:203");
        resA.Items[2].Id.Should().BeNull();

        // User B must NOT see User A's follow state
        var serviceB = new ShowRecommendationsService(db, new TestCurrentUser(userB), registry, NullLogger<ShowRecommendationsService>.Instance);
        var resB = await serviceB.GetRecommendationsAsync(source.Id, CancellationToken.None);
        resB.Items.Should().OnlyContain(i => !i.IsFollowed);
    }

    [Fact]
    public async Task Service_HandlesNotFound_DevSeed_TvMazeOnly_NotConfigured_Fallback_AndTotalFailure()
    {
        await using var db = CreateInMemoryDb();
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();

        var devSeed = new Show { Title = "Seed", ShowType = ShowType.Tv, DataOrigin = DataOrigin.DevSeed, CreatedAt = now, UpdatedAt = now };
        devSeed.AddExternalId(ProviderKind.Tmdb, "1");
        var tvMazeOnly = new Show { Title = "TvMaze Only", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        tvMazeOnly.AddExternalId(ProviderKind.Tvmaze, "123");
        var animeBoth = new Show { Title = "Dual Anime", ShowType = ShowType.Anime, CreatedAt = now, UpdatedAt = now };
        animeBoth.AddExternalId(ProviderKind.Anilist, "500");
        animeBoth.AddExternalId(ProviderKind.Tmdb, "600");
        db.Shows.AddRange(devSeed, tvMazeOnly, animeBoth);
        await db.SaveChangesAsync();

        var unconfiguredRegistry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(false), new StubAniList(false));
        var svcUnconfigured = new ShowRecommendationsService(db, new TestCurrentUser(userId), unconfiguredRegistry, NullLogger<ShowRecommendationsService>.Instance);

        await Assert.ThrowsAsync<NotFoundException>(() => svcUnconfigured.GetRecommendationsAsync(Guid.NewGuid(), CancellationToken.None));
        (await svcUnconfigured.GetRecommendationsAsync(devSeed.Id, CancellationToken.None)).Items.Should().BeEmpty();
        (await svcUnconfigured.GetRecommendationsAsync(tvMazeOnly.Id, CancellationToken.None)).Items.Should().BeEmpty();

        var notConfiguredRes = await svcUnconfigured.GetRecommendationsAsync(animeBoth.Id, CancellationToken.None);
        notConfiguredRes.Items.Should().BeEmpty();
        notConfiguredRes.Providers.Should().OnlyContain(p => p.Status == "not_configured");

        // Primary (AniList) fails -> falls back to secondary (TMDB)
        var fallbackRegistry = new ProviderRegistry(
            new StubTvMaze(),
            new StubTmdb(true, (_, _) => [new(MakeSummary(ProviderKind.Tmdb, "777", "Fallback Rec"), RecommendationRelationType.Similar)]),
            new StubAniList(true, (_, _) => throw new ProviderUnavailableException(ProviderKind.Anilist, "down")));
        var svcFallback = new ShowRecommendationsService(db, new TestCurrentUser(userId), fallbackRegistry, NullLogger<ShowRecommendationsService>.Instance);
        var fallbackRes = await svcFallback.GetRecommendationsAsync(animeBoth.Id, CancellationToken.None);
        fallbackRes.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:777");
        fallbackRes.Providers.Should().HaveCount(2);
        fallbackRes.Providers[0].Should().BeEquivalentTo(new { Provider = "anilist", Status = "unavailable" });
        fallbackRes.Providers[1].Should().BeEquivalentTo(new { Provider = "tmdb", Status = "ok" });

        // All configured providers fail -> throws ProviderUnavailableException
        var failingRegistry = new ProviderRegistry(
            new StubTvMaze(),
            new StubTmdb(true, (_, _) => throw new ProviderUnavailableException(ProviderKind.Tmdb, "down")),
            new StubAniList(true, (_, _) => throw new ProviderUnavailableException(ProviderKind.Anilist, "down")));
        var svcFailing = new ShowRecommendationsService(db, new TestCurrentUser(userId), failingRegistry, NullLogger<ShowRecommendationsService>.Instance);
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => svcFailing.GetRecommendationsAsync(animeBoth.Id, CancellationToken.None));
    }

    private static ProviderShowSummary MakeSummary(
        ProviderKind provider,
        string externalId,
        string title,
        IReadOnlyDictionary<ProviderKind, string>? crossRefs = null) =>
        new(provider, externalId, title, null, null, null, null, ShowType.Tv, "running", new DateOnly(2025, 1, 1), ["Drama"], "US", 50,
            crossRefs ?? new Dictionary<ProviderKind, string>());

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class TestCurrentUser(Guid? userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId ?? throw new UnauthorizedException("Required");
        public bool IsAuthenticated => userId is not null;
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

    private sealed class StubTmdb(
        bool configured,
        Func<string, int, IReadOnlyList<ProviderRecommendation>>? onGetRecs = null) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => configured;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct) =>
            Task.FromResult(onGetRecs?.Invoke(tmdbId, limit) ?? []);
    }

    private sealed class StubAniList(
        bool configured,
        Func<string, int, IReadOnlyList<ProviderRecommendation>>? onGetRecs = null) : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => configured;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string externalId, int limit, CancellationToken ct) =>
            Task.FromResult(onGetRecs?.Invoke(externalId, limit) ?? []);
    }
}
