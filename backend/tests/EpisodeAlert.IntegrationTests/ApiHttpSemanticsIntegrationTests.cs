using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;

namespace EpisodeAlert.IntegrationTests;

public sealed class ApiHttpSemanticsIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for C10-M2/M3/M4 API HTTP semantics verification");
    }

    [Fact]
    public async Task C10M2_EnumQueryModelBinding_RejectsNumericAndMalformed_AndAcceptsValidSnakeCase()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        _ = await RegisterAsync(client, $"c10m2-{Guid.NewGuid():N}@example.com");

        // Invalid numeric, undefined, and malformed underscore enum query values must return 400 validation_failed.
        var invalidUrls = new (string Url, string ErrorKey)[]
        {
            ("/api/calendar?showType=999", "showType"),
            ("/api/users/me/shows?status=0", "status"),
            ("/api/notifications/history?type=42", "type"),
            ("/api/notifications/history?channel=999", "channel"),
            ("/api/notifications/history?channel=sms", "channel"),
            ("/api/shows/popular?type=1", "type"),
            ("/api/users/me/shows?status=plan__to_watch", "status"),
            ("/api/calendar?status=aired___confirmed", "status"),
            ("/api/calendar?showType=-1", "showType"),
        };

        foreach (var (url, errorKey) in invalidUrls)
        {
            var resp = await client.GetAsync(url);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
            AssertNoStoreHeaders(resp);
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
            body.GetProperty("code").GetString().Should().Be("validation_failed");
            body.GetProperty("errors").TryGetProperty(errorKey, out _).Should().BeTrue(url);
        }

        // Valid canonical snake_case enum query values and empty/optional fallbacks must continue working cleanly.
        var validUrls = new[]
        {
            "/api/calendar?showType=tv&status=scheduled",
            "/api/users/me/shows?status=plan_to_watch",
            "/api/notifications/history?type=aired",
            "/api/notifications/history?channel=email",
            "/api/notifications/history?channel=",
            "/api/shows/popular?type=anime",
            "/api/shows/popular?type=",
            "/api/calendar?showType=",
        };

        foreach (var url in validUrls)
        {
            var resp = await client.GetAsync(url);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, url);
            AssertNoStoreHeaders(resp);
        }
    }

    [Fact]
    public async Task C10M3_ApiResponses_DefaultToNoStore_AndPreserveCalendarFeedCachePolicy()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "5000",
            ["RateLimiting:ShowsSearchPermitPerMinute"] = "1",
        });
        using var anonClient = factory.CreateClient();
        using var authedClient = factory.CreateClient();
        _ = await RegisterAsync(authedClient, $"c10m3-{Guid.NewGuid():N}@example.com");

        // 1. Authenticated GET/POST/DELETE endpoints return Cache-Control: no-store and Pragma: no-cache.
        var meResp = await authedClient.GetAsync("/api/users/me");
        meResp.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(meResp);

        var rotateResp = await authedClient.PostAsync("/api/calendar/feed/rotate", content: null);
        rotateResp.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(rotateResp);
        var rotated = (await rotateResp.Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;

        var prefsResp = await authedClient.GetAsync("/api/notifications/preferences");
        prefsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(prefsResp);

        var searchResp = await authedClient.GetAsync("/api/shows/search?q=Fixture&type=all");
        searchResp.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(searchResp);

        // 2. Non-/api/auth 429 rate-limit response (handled via OnStarting) includes no-store + Pragma: no-cache.
        var rateLimited429 = await authedClient.GetAsync("/api/shows/search?q=Fixture&type=tv");
        rateLimited429.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        AssertNoStoreHeaders(rateLimited429);

        // 3. Error & 204 responses (401, 403, unmatched 404, domain 404) must also include no-store + Pragma: no-cache.
        var unauthResp = await anonClient.GetAsync("/api/users/me");
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertNoStoreHeaders(unauthResp);

        var forbidden403 = await anonClient.PostAsync("/api/auth/logout", content: null);
        forbidden403.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        AssertNoStoreHeaders(forbidden403);

        var unmatched404 = await authedClient.GetAsync("/api/nonexistent-endpoint");
        unmatched404.StatusCode.Should().Be(HttpStatusCode.NotFound);
        AssertNoStoreHeaders(unmatched404);

        var domain404 = await authedClient.GetAsync($"/api/shows/{Guid.NewGuid()}");
        domain404.StatusCode.Should().Be(HttpStatusCode.NotFound);
        AssertNoStoreHeaders(domain404);

        // 4. Explicit calendar ICS feed policy must retain private, max-age=300 without Pragma: no-cache.
        var icsResp = await anonClient.GetAsync(rotated.FeedPath);
        icsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        icsResp.Headers.CacheControl.Should().NotBeNull();
        icsResp.Headers.CacheControl!.Private.Should().BeTrue();
        icsResp.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(300));
        icsResp.Headers.CacheControl.NoStore.Should().BeFalse();
        icsResp.Headers.Pragma.Should().BeEmpty();

        // 5. 204 No Content response on /api/* defaults to no-store + Pragma: no-cache.
        var revoke204 = await authedClient.DeleteAsync("/api/calendar/feed");
        revoke204.StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertNoStoreHeaders(revoke204);

        // 6. NotFound on invalid calendar ICS token has no explicit cache policy -> defaults safely to no-store.
        var invalidIcsResp = await anonClient.GetAsync("/api/calendar/feed/invalid_token_1234567890.ics");
        invalidIcsResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        AssertNoStoreHeaders(invalidIcsResp);

        // 7. Non-/api resource does not receive the /api/* no-store middleware policy.
        var swaggerResp = await anonClient.GetAsync("/swagger/v1/swagger.json");
        swaggerResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (swaggerResp.Headers.CacheControl?.NoStore ?? false).Should().BeFalse();
    }

    [Fact]
    public async Task C10M4_ClientAbortAndServerCancellation_Preserve499Vs500SemanticsInFullPipeline()
    {
        RequireRealPostgres();
        var sink = new SignalSerilogSink();
        var blockingTmdb = new BlockingTmdbProvider();
        var cancelInterceptor = new ServerCancelOnShowsInterceptor();

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ILogEventSink>(sink);
            services.RemoveAll<ITmdbProvider>();
            services.AddSingleton<ITmdbProvider>(blockingTmdb);

            foreach (var d in services.Where(s => s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                                                  s.ServiceType == typeof(DbContextOptions) ||
                                                  s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
            {
                services.Remove(d);
            }
            services.RemoveAll<AppDbContext>();
            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                    .UseSnakeCaseNamingConvention()
                    .AddInterceptors(cancelInterceptor));
        }));

        using var client = factory.CreateClient();
        _ = await RegisterAsync(client, $"c10m4-{Guid.NewGuid():N}@example.com");

        // 1. Client-aborted request through the real ASP.NET Core pipeline -> 499, zero Warning/Error/Fatal logs.
        blockingTmdb.Armed = true;
        var abortCompletedSignal = sink.ExpectRequestLog("/api/shows/search");
        using var clientAbortCts = new CancellationTokenSource();
        var abortedTask = client.GetAsync("/api/shows/search?q=AbortTest&type=tv", clientAbortCts.Token);

        await blockingTmdb.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var eventsBeforeAbort = sink.Events.Count;
        await clientAbortCts.CancelAsync();

        await FluentActions.Awaiting(() => abortedTask).Should().ThrowAsync<OperationCanceledException>();
        var requestLog = await abortCompletedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

        requestLog.Properties.Should().ContainKey("StatusCode");
        requestLog.Properties["StatusCode"].Should().BeOfType<ScalarValue>()
            .Which.Value.Should().Be(ApiExceptionHandler.ClientClosedRequestStatusCode);

        var postAbortEvents = sink.Events.Skip(eventsBeforeAbort).ToList();
        postAbortEvents.Should().NotContain(e => e.Level >= LogEventLevel.Warning, "client abort 499 must not emit Warning/Error/Fatal logs");

        // 2. Non-client-aborted OperationCanceledException on server DB query -> 500 internal_error, no-store headers, and Error log.
        blockingTmdb.Armed = false;
        cancelInterceptor.Armed = true;
        var eventsBeforeServerCancel = sink.Events.Count;
        var serverErrResp = await client.GetAsync($"/api/shows/{Guid.NewGuid()}");

        serverErrResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        AssertNoStoreHeaders(serverErrResp);
        var problem = await serverErrResp.Content.ReadFromJsonAsync<JsonElement>(Json);
        problem.GetProperty("code").GetString().Should().Be("internal_error");
        problem.GetProperty("status").GetInt32().Should().Be(500);

        sink.Events.Skip(eventsBeforeServerCancel)
            .Should().Contain(e => e.Level == LogEventLevel.Error && e.RenderMessage().Contains("/api/shows/"));
    }

    private static void AssertNoStoreHeaders(HttpResponseMessage response)
    {
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.Pragma.ToString().Should().Be("no-cache");
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Semantics Tester", "en", "UTC", "US"), Json);
        resp.EnsureSuccessStatusCode();
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private sealed class SignalSerilogSink : ILogEventSink
    {
        private readonly object _gate = new();
        private string? _targetPath;
        private TaskCompletionSource<LogEvent>? _tcs;

        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public TaskCompletionSource<LogEvent> ExpectRequestLog(string pathFragment)
        {
            lock (_gate)
            {
                _targetPath = pathFragment;
                _tcs = new TaskCompletionSource<LogEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _tcs;
            }
        }

        public void Emit(LogEvent logEvent)
        {
            Events.Enqueue(logEvent);
            lock (_gate)
            {
                if (_tcs is not null &&
                    _targetPath is not null &&
                    logEvent.Properties.TryGetValue("SourceContext", out var src) &&
                    src is ScalarValue { Value: string s } &&
                    s.Contains("RequestLoggingMiddleware", StringComparison.Ordinal) &&
                    logEvent.RenderMessage().Contains(_targetPath, StringComparison.Ordinal))
                {
                    _tcs.TrySetResult(logEvent);
                }
            }
        }
    }

    private sealed class BlockingTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public bool Armed { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct)
        {
            if (Armed)
            {
                Entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return [];
        }

        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class ServerCancelOnShowsInterceptor : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("FROM shows", StringComparison.OrdinalIgnoreCase))
            {
                throw new OperationCanceledException("Simulated server-side cancellation.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
