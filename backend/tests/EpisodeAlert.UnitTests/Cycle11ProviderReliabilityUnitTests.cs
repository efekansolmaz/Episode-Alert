using System.Net;
using System.Text;
using System.Text.Json;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.AniList;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using EpisodeAlert.Infrastructure.Providers.TvMaze;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle11ProviderReliabilityUnitTests
{
    [Theory]
    [InlineData("io")]
    [InlineData("httpio")]
    [InlineData("truncated")]
    public async Task C10NewH8_AllThreeProviders_MapBodyIOAndTruncatedErrors_ToProviderUnavailableException(string failureMode)
    {
        HttpContent MakeContent() => failureMode switch
        {
            "io" => new FailingStreamContent(new IOException("Underlying transport connection dropped")),
            "httpio" => new FailingStreamContent(new HttpIOException(HttpRequestError.ResponseEnded, "Premature response end")),
            _ => new StringContent("{\"id\": 123, \"name\":", Encoding.UTF8, "application/json"),
        };

        var tvHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = MakeContent() });
        var tmdbHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = MakeContent() });
        var aniHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = MakeContent() });

        var tvHttp = new HttpClient(tvHandler) { BaseAddress = new Uri("https://api.tvmaze.com/") };
        var tmdbHttp = new HttpClient(tmdbHandler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        var aniHttp = new HttpClient(aniHandler) { BaseAddress = new Uri("https://graphql.anilist.co") };

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var tv = new TvMazeProvider(tvHttp, cache, NullLogger<TvMazeProvider>.Instance);
        var tmdb = new TmdbProvider(tmdbHttp, cache, Options.Create(new TmdbOptions { ApiKey = "secret-v3-key" }), NullLogger<TmdbProvider>.Instance);
        var ani = new AniListProvider(aniHttp, cache, NullLogger<AniListProvider>.Instance);

        var tvEx = await Assert.ThrowsAsync<ProviderUnavailableException>(() => tv.SearchAsync("test", CancellationToken.None));
        tvEx.Provider.Should().Be(ProviderKind.Tvmaze);

        var tmdbEx = await Assert.ThrowsAsync<ProviderUnavailableException>(() => tmdb.SearchAsync("test", CancellationToken.None));
        tmdbEx.Provider.Should().Be(ProviderKind.Tmdb);
        tmdbEx.Message.Should().NotContain("secret-v3-key");

        var aniEx = await Assert.ThrowsAsync<ProviderUnavailableException>(() => ani.SearchAsync("test", CancellationToken.None));
        aniEx.Provider.Should().Be(ProviderKind.Anilist);
    }

    [Fact]
    public async Task C10NewH8_CallerCancellation_PropagatesOperationCanceledException_NotProviderUnavailable()
    {
        using var cts = new CancellationTokenSource();
        var tvHandler = new StubHttpHandler(_ =>
        {
            cts.Cancel();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new FailingStreamContent(new IOException("Aborted on cancellation")),
            };
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var tv = new TvMazeProvider(
            new HttpClient(tvHandler) { BaseAddress = new Uri("https://api.tvmaze.com/") },
            cache,
            NullLogger<TvMazeProvider>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tv.SearchAsync("test", cts.Token));
    }

    [Fact]
    public async Task C10NewH8_TmdbApiKeyRedactingHandler_RedactsApiKeyFromIOException_HttpRequestException_AndTaskCanceledException()
    {
        const string secret = "my-super-secret-tmdb-key-999";
        var exceptions = new Exception[]
        {
            new IOException($"Read failed while talking to https://api.themoviedb.org/3/tv/1?api_key={secret}"),
            new HttpRequestException($"Request failed for https://api.themoviedb.org/3/tv/1?api_key={secret}"),
            new TaskCanceledException($"Timed out on https://api.themoviedb.org/3/tv/1?api_key={secret}"),
        };

        foreach (var exToThrow in exceptions)
        {
            var inner = new StubHttpHandler(_ => throw exToThrow);
            var redactor = new TmdbApiKeyRedactingHandler(Options.Create(new TmdbOptions { ApiKey = secret }))
            {
                InnerHandler = inner,
            };
            using var invoker = new HttpMessageInvoker(redactor);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.themoviedb.org/3/tv/1?api_key={secret}");

            var thrown = await Assert.ThrowsAsync(exToThrow.GetType(), () => invoker.SendAsync(req, CancellationToken.None));
            thrown.Message.Should().NotContain(secret);
            thrown.Message.Should().Contain("[REDACTED]");
            thrown.InnerException.Should().BeNull();
        }
    }

    [Fact]
    public async Task C10NewH8_AddProviders_OrdersResilienceOutsideRateLimiter_SoRetriesConsumeTokens_AndCircuitBreakerOpens()
    {
        var primaryCalls = 0;
        var primaryHandler = new StubHttpHandler(_ =>
        {
            var attempt = Interlocked.Increment(ref primaryCalls);
            if (attempt <= 2)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            };
        });

        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=episodealert_test;Username=u;Password=p",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-chars-long!",
                ["Tmdb:ApiKey"] = "unit-test-key",
            })
            .Build();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddInfrastructure(config, new FakeHostEnvironment());
        // Attach deterministic fake primary handler to the DI-configured TMDB HttpClient pipeline
        services.AddHttpClient(TmdbProvider.ClientName).ConfigurePrimaryHttpMessageHandler(() => primaryHandler);

        await using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IHttpClientFactory>();
        var registry = sp.GetRequiredService<ProviderRateLimiterRegistry>();
        var client = factory.CreateClient(TmdbProvider.ClientName);

        // First logical call sees two 503s and succeeds on the 3rd attempt (MaxRetryAttempts == 2)
        using var resp = await client.GetAsync("search/tv?query=severance");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        primaryCalls.Should().Be(3);

        // Verify RateLimitingHandler is INSIDE Polly: all 3 attempts (initial + 2 retries) acquire a lease,
        // rather than only 1 lease when RateLimitingHandler was outside Polly.
        var limiter = registry.GetOrCreate(TmdbProvider.ClientName, 20, TimeSpan.FromSeconds(1), 20);
        limiter.GetStatistics()!.TotalSuccessfulLeases.Should().Be(3);

        // Verify circuit breaker opens on sustained failures and TmdbProvider maps BrokenCircuitException to ProviderUnavailableException
        primaryCalls = 0;
        var failingServices = new ServiceCollection();
        failingServices.AddLogging();
        failingServices.AddMemoryCache();
        failingServices.AddInfrastructure(config, new FakeHostEnvironment());
        var failingPrimary = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        failingServices.AddHttpClient(TmdbProvider.ClientName).ConfigurePrimaryHttpMessageHandler(() => failingPrimary);

        await using var failingSp = failingServices.BuildServiceProvider();
        var tmdb = failingSp.GetRequiredService<ITmdbProvider>();
        // 4 calls x 3 attempts = 12 >= MinimumThroughput(10) -> breaks circuit
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<ProviderUnavailableException>(() => tmdb.SearchAsync($"q-{i}", CancellationToken.None));
        }

        var countWhenCircuitOpened = failingPrimary.CallCount;
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => tmdb.SearchAsync("after-open", CancellationToken.None));
        failingPrimary.CallCount.Should().Be(countWhenCircuitOpened, "open circuit breaker must short-circuit without calling primary handler");
    }

    [Fact]
    public async Task C10NewH9_AniListProvider_HandlesBelow100Episodes_Above100Pagination_Deduplication_AndMalformedResponses()
    {
        // 1. < 100 episodes: single request, maps episodes + hasPostAirEvidence
        var smallRequests = 0;
        var smallHandler = new StubHttpHandler(_ =>
        {
            smallRequests++;
            const string json = """
                {
                  "data": {
                    "Media": {
                      "id": 10,
                      "status": "RELEASING",
                      "episodes": 3,
                      "duration": 24,
                      "countryOfOrigin": "JP",
                      "title": { "english": "Short Anime" },
                      "startDate": { "year": 2026, "month": 1, "day": 10 },
                      "nextAiringEpisode": { "id": 502, "episode": 2, "airingAt": 1798000000 },
                      "airingSchedule": {
                        "pageInfo": { "total": 3, "perPage": 100, "currentPage": 1, "lastPage": 1, "hasNextPage": false },
                        "nodes": [
                          { "id": 501, "episode": 1, "airingAt": 1797400000 },
                          { "id": 502, "episode": 2, "airingAt": 1798000000 },
                          { "id": 503, "episode": 3, "airingAt": 1798600000 }
                        ]
                      },
                      "upcomingSchedule": {
                        "pageInfo": { "total": 2, "perPage": 50, "currentPage": 1, "lastPage": 1, "hasNextPage": false },
                        "nodes": [
                          { "id": 502, "episode": 2, "airingAt": 1798000000 },
                          { "id": 503, "episode": 3, "airingAt": 1798600000 }
                        ]
                      }
                    }
                  }
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var smallAni = new AniListProvider(
            new HttpClient(smallHandler) { BaseAddress = new Uri("https://graphql.anilist.co") },
            cache,
            NullLogger<AniListProvider>.Instance);

        var smallDetails = await smallAni.GetShowDetailsAsync("10", CancellationToken.None);
        smallDetails.Should().NotBeNull();
        smallRequests.Should().Be(1);
        smallDetails!.Episodes.Should().HaveCount(3);
        smallDetails.Episodes[0].HasPostAirEvidence.Should().BeTrue();
        smallDetails.Episodes[1].HasPostAirEvidence.Should().BeFalse();

        // 2. > 100 episodes: merges tail history pages, paginated upcomingSchedule, nextAiringEpisode, deduplicates & ignores invalid nodes
        var pageRequests = new List<string>();
        var longHandler = new StubHttpHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            pageRequests.Add(body);
            using var doc = JsonDocument.Parse(body);
            var vars = doc.RootElement.GetProperty("variables");

            string responseJson;
            if (!vars.TryGetProperty("page", out var pageEl))
            {
                // Initial DetailGql: episodes = 1125, page 1 only returns 1..2, lastPage = 12, upcoming page 1 returns 1125 (+hasNextPage=true)
                responseJson = """
                    {
                      "data": {
                        "Media": {
                          "id": 21,
                          "status": "RELEASING",
                          "episodes": 1125,
                          "duration": 24,
                          "countryOfOrigin": "JP",
                          "title": { "english": "Long Anime" },
                          "startDate": { "year": 1999, "month": 10, "day": 20 },
                          "endDate": { "year": 12000, "month": 1, "day": 1 },
                          "nextAiringEpisode": { "id": 91125, "episode": 1125, "airingAt": 1800000500 },
                          "airingSchedule": {
                            "pageInfo": { "total": 1124, "perPage": 100, "currentPage": 1, "lastPage": 12, "hasNextPage": true },
                            "nodes": [
                              { "id": 1, "episode": 1, "airingAt": 940400000 },
                              { "id": -1, "episode": 0, "airingAt": 1800000000 },
                              { "id": 999999, "episode": 2, "airingAt": 99999999999 }
                            ]
                          },
                          "upcomingSchedule": {
                            "pageInfo": { "total": 60, "perPage": 50, "currentPage": 1, "lastPage": 2, "hasNextPage": true },
                            "nodes": [
                              { "id": 91125, "episode": 1125, "airingAt": 1800000000 },
                              { "id": 91126, "episode": 1126, "airingAt": -50 }
                            ]
                          }
                        }
                      }
                    }
                    """;
            }
            else if (vars.TryGetProperty("notYetAired", out var nya) && nya.ValueKind == JsonValueKind.True)
            {
                // Upcoming page 2
                responseJson = """
                    {
                      "data": {
                        "Media": {
                          "airingSchedule": {
                            "pageInfo": { "total": 60, "perPage": 50, "currentPage": 2, "lastPage": 3, "hasNextPage": true },
                            "nodes": [
                              { "id": 91127, "episode": 1127, "airingAt": 1801200000 }
                            ]
                          }
                        }
                      }
                    }
                    """;
            }
            else
            {
                var p = pageEl.GetInt32();
                responseJson = p == 12
                    ? """
                      { "data": { "Media": { "airingSchedule": { "pageInfo": { "lastPage": 12, "hasNextPage": false }, "nodes": [ { "id": 91124, "episode": 1124, "airingAt": 1799400000 } ] } } } }
                      """
                    : """
                      { "data": { "Media": { "airingSchedule": { "pageInfo": { "lastPage": 12, "hasNextPage": true }, "nodes": [ { "id": 91050, "episode": 1050, "airingAt": 1750000000 } ] } } } }
                      """;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(responseJson, Encoding.UTF8, "application/json") };
        });

        var longAni = new AniListProvider(
            new HttpClient(longHandler) { BaseAddress = new Uri("https://graphql.anilist.co") },
            cache,
            NullLogger<AniListProvider>.Instance);

        var longDetails = await longAni.GetShowDetailsAsync("21", CancellationToken.None);
        longDetails.Should().NotBeNull();
        // EndDate year > 9999 safely ignored -> null instead of DateOnly exception
        longDetails!.EndDate.Should().BeNull();
        // Requests capped at 1 initial + 2 tail history (12, 11) + 1 upcoming page (2) = 4
        pageRequests.Should().HaveCount(4);

        // No duplicate episode numbers
        longDetails.Episodes.Select(e => e.EpisodeNumber).Should().OnlyHaveUniqueItems();
        // Upcoming episodes > 100 and > 500 captured
        longDetails.Episodes.Should().Contain(e => e.EpisodeNumber == 1050 && e.Release != null);
        longDetails.Episodes.Should().Contain(e => e.EpisodeNumber == 1124 && e.Release != null);
        // Overlapping nextAiringEpisode(1125) and upcomingSchedule(1125) deduplicated preferring latest timestamp
        var ep1125 = longDetails.Episodes.Single(e => e.EpisodeNumber == 1125);
        ep1125.Release!.ScheduledAtUtc.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1800000500));
        // Negative airingAt timestamp safely produces null Release without throwing
        var ep1126 = longDetails.Episodes.Single(e => e.EpisodeNumber == 1126);
        ep1126.Release.Should().BeNull();
        // Overflow timestamp (>2100) safely yields null Release
        var ep2 = longDetails.Episodes.Single(e => e.EpisodeNumber == 2);
        ep2.Release.Should().BeNull();
        // Episode 0 ignored
        longDetails.Episodes.Should().NotContain(e => e.EpisodeNumber <= 0);
        // Page 2 upcoming episode 1127 captured
        longDetails.Episodes.Should().Contain(e => e.EpisodeNumber == 1127 && e.Release != null);
        // Seasons preserved cleanly
        longDetails.Seasons.Should().ContainSingle(s => s.SeasonNumber == 1);

        // 3. Empty/null media response handled safely
        var nullHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{ "data": { "Media": null } }""", Encoding.UTF8, "application/json"),
        });
        var nullAni = new AniListProvider(
            new HttpClient(nullHandler) { BaseAddress = new Uri("https://graphql.anilist.co") },
            cache,
            NullLogger<AniListProvider>.Instance);
        (await nullAni.GetShowDetailsAsync("99999", CancellationToken.None)).Should().BeNull();
    }

    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "EpisodeAlert.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref CallCount);
            return Task.FromResult(responder(request));
        }
    }

    private sealed class FailingStreamContent(Exception exceptionToThrow) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingReadStream(exceptionToThrow));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(exceptionToThrow);

        protected override bool TryComputeLength(out long length)
        {
            length = 128;
            return true;
        }

        private sealed class ThrowingReadStream(Exception exceptionToThrow) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 128;
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw exceptionToThrow;
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(exceptionToThrow);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
