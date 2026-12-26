using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.AniList;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using EpisodeAlert.Infrastructure.Providers.TvMaze;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class MemoryAndQueryBoundsUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"ep_m22_bounds_{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public void PageRequest_Prevents_IntegerOverflow_And_Clamps_Boundaries()
    {
        var maxIntPage = new PageRequest(int.MaxValue, 20);
        maxIntPage.SafePage.Should().Be(int.MaxValue);
        maxIntPage.SafePageSize.Should().Be(20);
        maxIntPage.SkipLong.Should().Be(((long)int.MaxValue - 1L) * 20L);
        maxIntPage.Skip.Should().Be(int.MaxValue);
        maxIntPage.Skip.Should().BeGreaterThanOrEqualTo(0);

        var clampedLow = new PageRequest(-10, 0);
        clampedLow.SafePage.Should().Be(1);
        clampedLow.SafePageSize.Should().Be(1);
        clampedLow.SkipLong.Should().Be(0L);
        clampedLow.Skip.Should().Be(0);

        var clampedHighSize = new PageRequest(3, 500);
        clampedHighSize.SafePage.Should().Be(3);
        clampedHighSize.SafePageSize.Should().Be(PageRequest.MaxPageSize);
        clampedHighSize.SkipLong.Should().Be(200L);
        clampedHighSize.Skip.Should().Be(200);

        var paged = new PagedResult<int>([], int.MaxValue, 20, 45);
        paged.TotalPages.Should().Be(3);
    }

    [Fact]
    public void AddInfrastructure_Configures_Bounded_MemoryCache_And_Provider_ResponseSizeCaps()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:bounds_{Guid.NewGuid():N}",
                ["Providers:Mode"] = "Live",
                ["Caching:MemorySizeLimit"] = "128",
                ["Providers:MaxResponseBytes"] = "2097152",
            })
            .Build();
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Development);

        services.AddLogging();
        services.AddInfrastructure(config, env);

        using var sp = services.BuildServiceProvider();
        var cache = sp.GetRequiredService<IMemoryCache>();

        FluentActions.Invoking(() => cache.Set("missing-size", "value"))
            .Should().Throw<InvalidOperationException>("global IMemoryCache must have SizeLimit enabled");
        FluentActions.Invoking(() => cache.Set("explicit-size", "value", new MemoryCacheEntryOptions { Size = 1 }))
            .Should().NotThrow();

        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        httpFactory.CreateClient(TvMazeProvider.ClientName).MaxResponseContentBufferSize.Should().Be(2097152);
        httpFactory.CreateClient(TmdbProvider.ClientName).MaxResponseContentBufferSize.Should().Be(2097152);
        httpFactory.CreateClient(AniListProvider.ClientName).MaxResponseContentBufferSize.Should().Be(2097152);
    }

    [Fact]
    public async Task ProviderCaches_SupplyExplicitSizes_And_RespectMemoryCacheSizeLimit()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = 4,
            CompactionPercentage = 0.25,
            TrackStatistics = true,
        });

        var tvMazeHandler = new RoutingHandler(req =>
        {
            if (req.RequestUri!.PathAndQuery.Contains("missing"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return JsonResponse("""[{"show":{"id":10,"name":"Show Ten","type":"Scripted","language":"English","status":"Running"}}]""");
        });
        using var tvMazeHttp = new HttpClient(tvMazeHandler) { BaseAddress = new Uri("https://api.tvmaze.com/") };
        var tvMaze = new TvMazeProvider(tvMazeHttp, cache, NullLogger<TvMazeProvider>.Instance);

        var r1 = await tvMaze.SearchAsync("ten", CancellationToken.None);
        r1.Should().ContainSingle();
        var notFound = await tvMaze.GetShowDetailsAsync("missing", CancellationToken.None);
        notFound.Should().BeNull();

        var tmdbHandler = new RoutingHandler(_ => JsonResponse("""{"genres":[{"id":18,"name":"Drama"}]}"""));
        using var tmdbHttp = new HttpClient(tmdbHandler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        var tmdb = new TmdbProvider(
            tmdbHttp,
            cache,
            Options.Create(new TmdbOptions { ApiKey = "test-key", Language = "en-US" }),
            NullLogger<TmdbProvider>.Instance);
        var genres = await tmdb.GetGenresAsync(CancellationToken.None);
        genres.Should().ContainSingle();

        var aniListHandler = new RoutingHandler(_ => JsonResponse("""{"data":{"Page":{"media":[{"id":20,"title":{"romaji":"Anime 20"},"genres":["Action"]}]}}}"""));
        using var aniListHttp = new HttpClient(aniListHandler) { BaseAddress = new Uri("https://graphql.anilist.co") };
        var aniList = new AniListProvider(aniListHttp, cache, NullLogger<AniListProvider>.Instance);
        var anime = await aniList.SearchAsync("Anime", CancellationToken.None);
        anime.Should().ContainSingle();

        var stats = cache.GetCurrentStatistics();
        stats.Should().NotBeNull();
        stats!.CurrentEstimatedSize.Should().BeLessThanOrEqualTo(4);
    }

    [Fact]
    public async Task Providers_RejectOversizedContentLength_And_OversizedChunkedStream()
    {
        const long cap = 1024;
        var oversizedJson = "[{\"show\":{\"id\":1,\"name\":\"" + new string('X', 2048) + "\"}}]";

        // 1. Known Content-Length exceeding cap
        var lengthHandler = new RoutingHandler(_ => JsonResponse(oversizedJson));
        using var lengthHttp = new HttpClient(lengthHandler)
        {
            BaseAddress = new Uri("https://api.tvmaze.com/"),
            MaxResponseContentBufferSize = cap,
        };
        using var cache1 = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var tvMazeLen = new TvMazeProvider(lengthHttp, cache1, NullLogger<TvMazeProvider>.Instance);
        await FluentActions.Awaiting(() => tvMazeLen.SearchAsync("big", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();

        // 2. Chunked stream (Content-Length == null) exceeding cap across all 3 providers, stopping early
        var chunkedBytesRead = 0L;
        var chunkedHandler = new RoutingHandler(_ =>
        {
            chunkedBytesRead = 0;
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ChunkedStreamContent(2 * 1024 * 1024, bytes => chunkedBytesRead = bytes),
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return msg;
        });

        using var tvMazeChunkHttp = new HttpClient(chunkedHandler) { BaseAddress = new Uri("https://api.tvmaze.com/"), MaxResponseContentBufferSize = cap };
        var tvMazeChunk = new TvMazeProvider(tvMazeChunkHttp, cache1, NullLogger<TvMazeProvider>.Instance);
        await FluentActions.Awaiting(() => tvMazeChunk.SearchAsync("chunk", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();
        chunkedBytesRead.Should().BeLessThanOrEqualTo(32 * 1024, "reader must abort early without draining the full stream");

        using var tmdbChunkHttp = new HttpClient(chunkedHandler) { BaseAddress = new Uri("https://api.themoviedb.org/3/"), MaxResponseContentBufferSize = cap };
        var tmdbChunk = new TmdbProvider(
            tmdbChunkHttp,
            cache1,
            Options.Create(new TmdbOptions { ApiKey = "test-key" }),
            NullLogger<TmdbProvider>.Instance);
        await FluentActions.Awaiting(() => tmdbChunk.SearchAsync("chunk", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();

        using var aniListChunkHttp = new HttpClient(chunkedHandler) { BaseAddress = new Uri("https://graphql.anilist.co"), MaxResponseContentBufferSize = cap };
        var aniListChunk = new AniListProvider(aniListChunkHttp, cache1, NullLogger<AniListProvider>.Instance);
        await FluentActions.Awaiting(() => aniListChunk.SearchAsync("chunk", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();
    }

    [Fact]
    public async Task Providers_ThrowProviderUnavailable_OnEmpty200Body_WithoutPoisoningCache()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var returnEmpty = true;

        using var tvMazeHttp = new HttpClient(new RoutingHandler(_ => returnEmpty
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }
            : JsonResponse("""[{"show":{"id":10,"name":"Recovered TVmaze","type":"Scripted","language":"English","status":"Running"}}]""")))
        { BaseAddress = new Uri("https://api.tvmaze.com/") };

        using var tmdbHttp = new HttpClient(new RoutingHandler(_ => returnEmpty
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }
            : JsonResponse("""{"genres":[{"id":18,"name":"Drama"}]}""")))
        { BaseAddress = new Uri("https://api.themoviedb.org/3/") };

        using var aniListHttp = new HttpClient(new RoutingHandler(_ => returnEmpty
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }
            : JsonResponse("""{"data":{"Page":{"media":[{"id":20,"title":{"romaji":"Recovered AniList"},"genres":["Action"]}]}}}""")))
        { BaseAddress = new Uri("https://graphql.anilist.co") };

        var tvMaze = new TvMazeProvider(tvMazeHttp, cache, NullLogger<TvMazeProvider>.Instance);
        var tmdb = new TmdbProvider(tmdbHttp, cache, Options.Create(new TmdbOptions { ApiKey = "test-key" }), NullLogger<TmdbProvider>.Instance);
        var aniList = new AniListProvider(aniListHttp, cache, NullLogger<AniListProvider>.Instance);

        await FluentActions.Awaiting(() => tvMaze.SearchAsync("recover", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();
        await FluentActions.Awaiting(() => tmdb.GetGenresAsync(CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();
        await FluentActions.Awaiting(() => aniList.SearchAsync("recover", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();

        returnEmpty = false;
        (await tvMaze.SearchAsync("recover", CancellationToken.None)).Should().ContainSingle(x => x.Title == "Recovered TVmaze");
        (await tmdb.GetGenresAsync(CancellationToken.None)).Should().ContainSingle(x => x.Name == "Drama");
        (await aniList.SearchAsync("recover", CancellationToken.None)).Should().ContainSingle(x => x.Title == "Recovered AniList");
    }

    [Fact]
    public async Task ReleaseVerificationService_BypassesStaleProviderCache_AndUpdatesVerificationState()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });

        var tvmazeUpdated = false;
        var tmdbUpdated = false;
        var anilistUpdated = false;

        var tvMazeHttp = new HttpClient(new RoutingHandler(_ => JsonResponse(tvmazeUpdated
            ? """
              {
                "id": 701, "name": "TVmaze Fresh", "type": "Scripted", "language": "English", "status": "Ended",
                "network": { "name": "NBC", "country": { "code": "US" } },
                "_embedded": {
                  "seasons": [{ "number": 1, "name": "Season 1", "premiereDate": "2026-12-06" }],
                  "episodes": [{ "name": "Ep 1", "season": 1, "number": 1, "airdate": "2026-12-06", "airtime": "01:00", "airstamp": "2026-12-06T01:00:00+00:00", "runtime": 45 }]
                }
              }
              """
            : """
              {
                "id": 701, "name": "TVmaze Fresh", "type": "Scripted", "language": "English", "status": "Running",
                "network": { "name": "NBC", "country": { "code": "US" } },
                "_embedded": {
                  "seasons": [{ "number": 1, "name": "Season 1", "premiereDate": "2026-12-12" }],
                  "episodes": [{ "name": "Ep 1", "season": 1, "number": 1, "airdate": "2026-12-12", "airtime": "01:00", "airstamp": "2026-12-12T01:00:00+00:00", "runtime": 45 }]
                }
              }
              """)))
        { BaseAddress = new Uri("https://api.tvmaze.com/") };

        var tmdbHttp = new HttpClient(new RoutingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/season/1", StringComparison.Ordinal))
            {
                return JsonResponse(tmdbUpdated
                    ? """{"season_number":1,"episodes":[{"season_number":1,"episode_number":1,"name":"Ep 1","air_date":"2026-12-06","vote_count":15}]}"""
                    : """{"season_number":1,"episodes":[{"season_number":1,"episode_number":1,"name":"Ep 1","air_date":"2026-12-06","vote_count":0}]}""");
            }
            return JsonResponse("""{"id":801,"name":"TMDB Fresh","status":"Ended","in_production":false,"origin_country":["US"],"seasons":[{"season_number":1,"name":"S1"}]}""");
        }))
        { BaseAddress = new Uri("https://api.themoviedb.org/3/") };

        var aniListHttp = new HttpClient(new RoutingHandler(_ => JsonResponse(anilistUpdated
            ? """{"data":{"Media":{"id":901,"title":{"romaji":"AniList Fresh"},"status":"FINISHED","episodes":1,"countryOfOrigin":"JP","airingSchedule":{"nodes":[{"id":55,"episode":1,"airingAt":1796518800}]}}}}"""
            : """{"data":{"Media":{"id":901,"title":{"romaji":"AniList Fresh"},"status":"RELEASING","episodes":1,"countryOfOrigin":"JP","nextAiringEpisode":{"episode":1,"airingAt":1797200000},"airingSchedule":{"nodes":[{"id":55,"episode":1,"airingAt":1797200000}]}}}}""")))
        { BaseAddress = new Uri("https://graphql.anilist.co") };

        var tvMaze = new TvMazeProvider(tvMazeHttp, cache, NullLogger<TvMazeProvider>.Instance);
        var tmdb = new TmdbProvider(tmdbHttp, cache, Options.Create(new TmdbOptions { ApiKey = "test-key" }), NullLogger<TmdbProvider>.Instance);
        var aniList = new AniListProvider(aniListHttp, cache, NullLogger<AniListProvider>.Instance);

        // Warm all 3 provider caches with unconfirmed/stale state.
        var warmTv = await tvMaze.GetShowDetailsAsync("701", CancellationToken.None);
        var warmTmdb = await tmdb.GetShowDetailsAsync("801", CancellationToken.None);
        var warmAni = await aniList.GetShowDetailsAsync("901", CancellationToken.None);
        warmTmdb!.Episodes[0].HasPostAirEvidence.Should().BeFalse();
        warmAni!.Episodes[0].HasPostAirEvidence.Should().BeFalse();

        // Seed due followed releases in DB while upstream transitions to confirmed state.
        tvmazeUpdated = true;
        tmdbUpdated = true;
        anilistUpdated = true;

        // Normal cache read still returns the warm stale entry.
        (await tvMaze.GetShowDetailsAsync("701", CancellationToken.None))!.Summary.Status.Should().Be("running");
        (await tmdb.GetShowDetailsAsync("801", CancellationToken.None))!.Episodes[0].HasPostAirEvidence.Should().BeFalse();
        (await aniList.GetShowDetailsAsync("901", CancellationToken.None))!.Episodes[0].HasPostAirEvidence.Should().BeFalse();

        static Show SeedDueShow(AppDbContext ctx, Guid uid, ProviderKind provider, string extId, DateTimeOffset scheduledAt, DateTimeOffset now)
        {
            var s = new Show { Title = $"{provider} Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            s.AddExternalId(provider, extId);
            var season = new Season { ShowId = s.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = s.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = 45 };
            var rel = EpisodeRelease.Create(ep.Id, provider == ProviderKind.Anilist ? "JP" : "US", scheduledAt, provider != ProviderKind.Tmdb, provider, Confidence.High, now.AddDays(-5));
            ep.Releases.Add(rel);
            s.Seasons.Add(season);
            s.Episodes.Add(ep);
            ctx.Shows.Add(s);
            ctx.UserShows.Add(new UserShow { UserId = uid, ShowId = s.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            return s;
        }

        var tvShow = SeedDueShow(db, userId, ProviderKind.Tvmaze, "701", new DateTimeOffset(2026, 12, 6, 1, 0, 0, TimeSpan.Zero), now);
        var tmdbShow = SeedDueShow(db, userId, ProviderKind.Tmdb, "801", new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero), now);
        var aniShow = SeedDueShow(db, userId, ProviderKind.Anilist, "901", DateTimeOffset.FromUnixTimeSeconds(1796518800), now);
        await db.SaveChangesAsync();

        var registry = new ProviderRegistry(tvMaze, tmdb, aniList);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, registry, notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(3);

        var statuses = await db.EpisodeReleases.AsNoTracking()
            .Where(r => r.Episode!.ShowId == tvShow.Id || r.Episode.ShowId == tmdbShow.Id || r.Episode.ShowId == aniShow.Id)
            .Select(r => r.Status)
            .ToListAsync();
        statuses.Should().AllBeEquivalentTo(ReleaseStatus.AiredConfirmed);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("18", true, "18")]
    [InlineData("Sci-Fi", true, "Sci-Fi")]
    [InlineData("Slice of Life", true, "Slice of Life")]
    [InlineData("Action & Adventure", true, "Action & Adventure")]
    [InlineData("  Drama  ", true, "Drama")]
    [InlineData("", false, null)]
    [InlineData("   ", false, null)]
    [InlineData("Drama;DROP", false, null)]
    [InlineData("<script>", false, null)]
    [InlineData("18,19", false, null)]
    [InlineData("-invalid", false, null)]
    public void DiscoveryInputValidation_ValidatesGenreStrictly(string? input, bool expectedValid, string? expectedNormalized)
    {
        var ok = DiscoveryInputValidation.TryNormalizeGenre(input, out var normalized);
        ok.Should().Be(expectedValid);
        normalized.Should().Be(expectedNormalized);

        var tooLong = new string('a', DiscoveryInputValidation.MaxGenreLength + 1);
        DiscoveryInputValidation.TryNormalizeGenre(tooLong, out _).Should().BeFalse();
    }

    [Fact]
    public async Task ShowQueries_GetEpisodesAsync_SkipsTmdbSeasonSync_WhenSeasonDoesNotExist()
    {
        var dbName = $"ep_tmdb_guard_{Guid.NewGuid():N}";
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var tmdb = Substitute.For<ITmdbProvider>();
        tmdb.Kind.Returns(ProviderKind.Tmdb);
        tmdb.IsConfigured.Returns(true);
        tmdb.GetSeasonEpisodesAsync("99001", 1, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns([new ProviderEpisode(1, 1, "Pilot", null, 42, DateOnly.FromDateTime(now.UtcDateTime), null, "tmdb:s1e1", true, "Ended")]);

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o =>
            o.UseInMemoryDatabase(dbName)
             .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ICurrentUser>(new StubCurrentUser(userId));
        services.AddSingleton(Substitute.For<ITvMazeProvider>());
        services.AddSingleton(tmdb);
        services.AddSingleton(Substitute.For<IAniListProvider>());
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

        await using var sp = services.BuildServiceProvider();
        Guid showId;
        await using (var seedScope = sp.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "TMDB Guarded Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            show.AddExternalId(ProviderKind.Tmdb, "99001");
            show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" });
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        await using var queryScope = sp.CreateAsyncScope();
        var queries = queryScope.ServiceProvider.GetRequiredService<ShowQueries>();

        // Nonexistent season 99 -> must skip TMDB outbound call completely.
        var missingSeasonEpisodes = await queries.GetEpisodesAsync(showId, season: 99, CancellationToken.None);
        missingSeasonEpisodes.Should().BeEmpty();
        await tmdb.DidNotReceive().GetSeasonEpisodesAsync(
            Arg.Any<string>(), 99, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        // Existing empty season 1 -> allowed to trigger on-demand TMDB season sync once.
        var s1Episodes = await queries.GetEpisodesAsync(showId, season: 1, CancellationToken.None);
        s1Episodes.Should().ContainSingle(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1);
        await tmdb.Received(1).GetSeasonEpisodesAsync(
            "99001", 1, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class ChunkedStreamContent(int totalBytes, Action<long> reportRead) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new CountingRepeatStream(totalBytes, reportRead));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CountingRepeatStream(int totalBytes, Action<long> reportRead) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = totalBytes - _position;
            if (remaining <= 0) return 0;
            var n = (int)Math.Min(count, Math.Min(4096, remaining));
            Array.Fill(buffer, (byte)'a', offset, n);
            _position += n;
            reportRead(_position);
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubCurrentUser(Guid userId) : EpisodeAlert.Application.Abstractions.ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }
}
