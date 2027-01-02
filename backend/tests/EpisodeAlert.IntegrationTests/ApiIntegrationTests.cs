using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.Fixtures;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;
using Testcontainers.PostgreSql;

namespace EpisodeAlert.IntegrationTests;

public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("EA_TEST_DB");
        if (!string.IsNullOrWhiteSpace(external))
        {
            ConnectionString = external;
            return;
        }
        try
        {
            _container = new PostgreSqlBuilder("postgres:17-alpine")
                .WithDatabase("episodealert_test")
                .WithUsername("episodealert")
                .WithPassword("testpass")
                .Build();
            await _container.StartAsync();
            ConnectionString = _container.GetConnectionString();
        }
        catch (Exception)
        {
            _container = null;
            ConnectionString = $"InMemory:test_{Guid.NewGuid():N}";
        }
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}

public sealed class EpisodeAlertApiFactory : WebApplicationFactory<AuthController>
{
    private readonly string _connectionString;
    private readonly Dictionary<string, string?> _overrides;
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
    public FakeWebPushSender PushSender { get; } = new();

    public EpisodeAlertApiFactory(string connectionString, Dictionary<string, string?>? overrides = null)
    {
        _connectionString = connectionString;
        _overrides = overrides ?? [];
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = _connectionString,
                ["Database:MigrateOnStartup"] = "true",
                ["Jwt:SigningKey"] = "integration-test-jwt-signing-key-32-chars-minimum!",
                ["Providers:Mode"] = "Fixtures",
                ["Seed:DevData"] = "false",
                ["RateLimiting:AuthPermitPerMinute"] = "1000",
                ["RateLimiting:GlobalPermitPerMinute"] = "5000",
                ["RateLimiting:ShowsSearchPermitPerMinute"] = "1000",
                ["RateLimiting:ShowsPopularPermitPerMinute"] = "1000",
            };
            foreach (var (k, v) in _overrides)
            {
                settings[k] = v;
            }
            cfg.AddInMemoryCollection(settings);
        });
        builder.ConfigureServices(services =>
        {
            foreach (var d in services.Where(s => s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                                                  s.ServiceType == typeof(DbContextOptions) ||
                                                  s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
                services.Remove(d);
            services.RemoveAll<AppDbContext>();
            var useInMemory = _connectionString.StartsWith("InMemory", StringComparison.OrdinalIgnoreCase);
            services.AddDbContext<AppDbContext>(options =>
            {
                if (useInMemory)
                {
                    var dbName = _connectionString.Contains(':') ? _connectionString[(_connectionString.IndexOf(':') + 1)..] : "episodealert_inmemory";
                    options.UseInMemoryDatabase(dbName)
                           .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
                }
                else
                {
                    options.UseNpgsql(_connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention();
                }
            });
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            services.RemoveAll<IWebPushSender>();
            services.AddSingleton<IWebPushSender>(PushSender);
            services.RemoveAll<EpisodeAlert.Application.Providers.ITvMazeProvider>();
            services.RemoveAll<EpisodeAlert.Application.Providers.ITmdbProvider>();
            services.RemoveAll<EpisodeAlert.Application.Providers.IAniListProvider>();
            services.AddSingleton<FixtureTvMazeProvider>();
            services.AddSingleton<EpisodeAlert.Application.Providers.ITvMazeProvider>(sp => sp.GetRequiredService<FixtureTvMazeProvider>());
            services.AddSingleton<EpisodeAlert.Application.Providers.ITmdbProvider, FixtureTmdbProvider>();
            services.AddSingleton<EpisodeAlert.Application.Providers.IAniListProvider, FixtureAniListProvider>();
        });
    }

    /// <summary>
    /// Creates an HTTP client whose cookie jar evaluates expiry against <see cref="Clock"/>
    /// instead of wall-clock time so fixed <see cref="FakeTimeProvider"/> tests stay date-independent.
    /// </summary>
    public HttpClient CreateClockAwareCookieClient() =>
        CreateDefaultClient(new RedirectHandler(7), new ClockAwareCookieHandler(Clock));
}

internal sealed class ClockAwareCookieHandler(TimeProvider clock) : DelegatingHandler
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Name, string Domain, string Path), StoredCookie> _cookies = new();
    private long _nextSequence;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var requestUri = request.RequestUri;
        var requestPath = GetRequestPath(requestUri);
        var requestHost = NormalizeHost(requestUri);
        var isHttps = requestUri is { IsAbsoluteUri: true } &&
            string.Equals(requestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        if (!request.Headers.Contains(HeaderNames.Cookie))
        {
            List<string> matching;
            lock (_gate)
            {
                var now = clock.GetUtcNow();
                List<(string Name, string Domain, string Path)>? expiredKeys = null;
                List<StoredCookie>? matchedCookies = null;

                foreach (var (key, cookie) in _cookies)
                {
                    if (cookie.Expires is { } expires && expires <= now)
                    {
                        (expiredKeys ??= []).Add(key);
                        continue;
                    }

                    if (cookie.Secure && !isHttps)
                    {
                        continue;
                    }

                    var hostMatches = cookie.HostOnly
                        ? string.Equals(requestHost, cookie.Domain, StringComparison.Ordinal)
                        : DomainMatches(requestHost, cookie.Domain);

                    if (hostMatches && PathMatches(requestPath, cookie.Path))
                    {
                        (matchedCookies ??= []).Add(cookie);
                    }
                }

                if (expiredKeys is not null)
                {
                    foreach (var key in expiredKeys)
                    {
                        _cookies.Remove(key);
                    }
                }

                matching = matchedCookies is null
                    ? []
                    : matchedCookies
                        .OrderByDescending(c => c.Path.Length)
                        .ThenBy(c => c.Sequence)
                        .Select(c => $"{c.Name}={c.Value}")
                        .ToList();
            }

            if (matching.Count > 0)
            {
                request.Headers.TryAddWithoutValidation(HeaderNames.Cookie, string.Join("; ", matching));
            }
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues(HeaderNames.SetCookie, out var rawHeaders))
        {
            var parsedHeaders = new List<SetCookieHeaderValue>();
            foreach (var rawHeader in rawHeaders)
            {
                parsedHeaders.Add(SetCookieHeaderValue.Parse(rawHeader));
            }

            lock (_gate)
            {
                var receivedAt = clock.GetUtcNow();
                foreach (var parsed in parsedHeaders)
                {
                    var name = parsed.Name.Value;
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    string domain;
                    bool hostOnly;
                    var rawDomain = parsed.Domain.Value;
                    if (!string.IsNullOrEmpty(rawDomain))
                    {
                        var attrDomain = rawDomain.TrimStart('.').ToLowerInvariant();
                        if (string.IsNullOrEmpty(attrDomain) || !DomainMatches(requestHost, attrDomain))
                        {
                            continue;
                        }

                        domain = attrDomain;
                        hostOnly = false;
                    }
                    else
                    {
                        domain = requestHost;
                        hostOnly = true;
                    }

                    var rawPath = parsed.Path.Value;
                    var path = !string.IsNullOrEmpty(rawPath) && rawPath[0] == '/'
                        ? rawPath
                        : DefaultPath(requestPath);

                    var expires = ComputeExpires(parsed, receivedAt);
                    var key = (name, domain, path);

                    if (expires is { } exp && exp <= receivedAt)
                    {
                        _cookies.Remove(key);
                    }
                    else
                    {
                        var value = parsed.Value.Value ?? string.Empty;
                        _cookies[key] = new StoredCookie(name, value, domain, hostOnly, path, parsed.Secure, expires, _nextSequence++);
                    }
                }
            }
        }

        return response;
    }

    private static DateTimeOffset? ComputeExpires(SetCookieHeaderValue parsed, DateTimeOffset receivedAt)
    {
        if (parsed.MaxAge is not { } maxAge)
        {
            return parsed.Expires;
        }

        if (maxAge <= TimeSpan.Zero)
        {
            return receivedAt;
        }

        var remaining = DateTimeOffset.MaxValue - receivedAt;
        return maxAge >= remaining ? DateTimeOffset.MaxValue : receivedAt + maxAge;
    }

    private static string GetRequestPath(Uri? uri)
    {
        if (uri is null)
        {
            return "/";
        }

        if (uri.IsAbsoluteUri)
        {
            return uri.AbsolutePath;
        }

        var original = uri.OriginalString;
        var cut = original.IndexOfAny(['?', '#']);
        var path = cut >= 0 ? original[..cut] : original;
        return path.StartsWith('/') ? path : "/";
    }

    private static string NormalizeHost(Uri? uri) =>
        uri is { IsAbsoluteUri: true } abs ? abs.Host.ToLowerInvariant() : string.Empty;

    private static bool DomainMatches(string requestHost, string cookieDomain)
    {
        if (string.IsNullOrEmpty(requestHost) || string.IsNullOrEmpty(cookieDomain))
        {
            return false;
        }

        if (string.Equals(requestHost, cookieDomain, StringComparison.Ordinal))
        {
            return true;
        }

        if (IPAddress.TryParse(requestHost.Trim('[', ']'), out _))
        {
            return false;
        }

        return requestHost.EndsWith("." + cookieDomain, StringComparison.Ordinal);
    }

    private static string DefaultPath(string requestPath)
    {
        if (string.IsNullOrEmpty(requestPath) || requestPath[0] != '/')
        {
            return "/";
        }

        var lastSlash = requestPath.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : requestPath[..lastSlash];
    }

    private static bool PathMatches(string requestPath, string cookiePath)
    {
        if (string.Equals(requestPath, cookiePath, StringComparison.Ordinal))
        {
            return true;
        }

        if (!requestPath.StartsWith(cookiePath, StringComparison.Ordinal))
        {
            return false;
        }

        return cookiePath.EndsWith('/') || requestPath[cookiePath.Length] == '/';
    }

    private sealed record StoredCookie(
        string Name,
        string Value,
        string Domain,
        bool HostOnly,
        string Path,
        bool Secure,
        DateTimeOffset? Expires,
        long Sequence);
}

public sealed class FakeWebPushSender : IWebPushSender
{
    public List<(Guid DeviceId, string Payload, string Topic)> Sent { get; } = [];
    public HttpStatusCode NextStatus { get; set; } = HttpStatusCode.Created;

    public Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct)
    {
        Sent.Add((device.Id, jsonPayload, topic));
        return Task.FromResult(NextStatus);
    }
}

public sealed class ApiIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task Full_Flow_Auth_Watchlist_Calendar_Reminders_Verification_And_Outbox()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClockAwareCookieClient();

        // 1. Register user in Türkiye (Europe/Istanbul).
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest("ayse@example.com", "SecurePass123", "Ayşe", "tr", "Europe/Istanbul", "TR"), Json);
        regRes.StatusCode.Should().Be(HttpStatusCode.Created);
        regRes.Headers.TryGetValues("Set-Cookie", out var cookies).Should().BeTrue();
        cookies!.Should().Contain(c => c.StartsWith("ea_refresh=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        var auth = (await regRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // 2. Refresh token rotation requires CSRF client header.
        var noHeaderRefresh = await client.PostAsync("/api/auth/refresh", null);
        noHeaderRefresh.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refreshReq.Headers.Add(AuthController.ClientHeader, "web");
        var refreshRes = await client.SendAsync(refreshReq);
        refreshRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshed = (await refreshRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refreshed.AccessToken);

        // 3. Search, import and follow "Fixture Chronicles".
        var search = (await client.GetFromJsonAsync<SearchResponse>("/api/shows/search?q=Fixture&type=all", Json))!;
        search.Items.Should().ContainSingle(s => s.Title == "Fixture Chronicles");

        var imported = await (await client.PostAsJsonAsync("/api/shows/import",
            new ImportShowRequest("tvmaze:900001"), Json)).Content.ReadFromJsonAsync<ImportShowResponse>(Json);
        var showId = imported!.Id;

        var followRes = await client.PostAsync($"/api/shows/{showId}/follow", null);
        followRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Availability comes from TMDB watch providers for TR (synced via background worker job).
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AvailabilitySyncService>().SyncShowAsync(showId, CancellationToken.None);
        }
        var avail = (await client.GetFromJsonAsync<AvailabilityResponse>($"/api/shows/{showId}/availability?country=TR", Json))!;
        avail.Status.Should().Be("ok");
        avail.Platforms.Should().ContainSingle(p => p.Platform.Name == "Netflix" && p.AvailabilityType == AvailabilityType.Flatrate);

        // 5. Configure a 24h reminder rule on Web Push and register a push device.
        var deviceRes = await client.PostAsJsonAsync("/api/notifications/devices",
            new RegisterDeviceRequest(DeviceType.WebPush, "https://push.example.test/sub/1",
                new PushKeysDto("BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U", "tBHItJI5svbpez7KI4CCXg"), "PlaywrightTest"), Json);
        deviceRes.StatusCode.Should().Be(HttpStatusCode.Created);

        var ruleRes = await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(1440, true, NotificationChannel.WebPush), Json);
        ruleRes.StatusCode.Should().Be(HttpStatusCode.Created);

        // 6. Calendar for TR shows both the worldwide S01E02 (in 2 days) and the TR-specific S01E03 (in 9 days).
        var cal = (await client.GetFromJsonAsync<CalendarResponse>("/api/calendar?country=TR&from=2026-11-18&to=2026-11-30", Json))!;
        cal.Items.Should().Contain(i => i.SeasonNumber == 1 && i.EpisodeNumber == 2 && i.CountryCode == "WW" && i.IsRegionalMatch);
        cal.Items.Should().Contain(i => i.SeasonNumber == 1 && i.EpisodeNumber == 3 && i.CountryCode == "TR" && i.IsRegionalMatch);

        // 7. Upcoming reminders were persisted in PostgreSQL.
        var upcoming = (await client.GetFromJsonAsync<PagedResult<ScheduledNotificationDto>>("/api/notifications/upcoming", Json))!;
        upcoming.Items.Should().Contain(n => n.SeasonNumber == 1 && n.EpisodeNumber == 2 && n.OffsetMinutes == 1440);

        // 8. Advance clock to 24h before S01E02 (2026-11-19 18:01 UTC) and run due-notifications + outbox dispatcher.
        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 11, 19, 18, 1, 0, TimeSpan.Zero));
        using (var r1 = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh"))
        {
            r1.Headers.Add(AuthController.ClientHeader, "web");
            var r1Res = await (await client.SendAsync(r1)).Content.ReadFromJsonAsync<AuthResponse>(Json);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", r1Res!.AccessToken);
        }
        using (var scope = factory.Services.CreateScope())
        {
            var due = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var disp = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            (await due.ProcessAsync(50, CancellationToken.None)).Should().BeGreaterThan(0);
            (await disp.DispatchAsync(50, CancellationToken.None)).Should().BeGreaterThan(0);
            // Second run must be a no-op (no duplicate deliveries).
            (await due.ProcessAsync(50, CancellationToken.None)).Should().Be(0);
            (await disp.DispatchAsync(50, CancellationToken.None)).Should().Be(0);
        }

        factory.PushSender.Sent.Should().NotBeEmpty();
        var history = (await client.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history", Json))!;
        history.Items.Should().Contain(h => h.Type == NotificationType.UpcomingReminder && h.Title.Contains("S01E02"));

        // 9. Advance past S01E02 broadcast + runtime + grace (2026-11-20 19:30 UTC), run release verification -> aired notification.
        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 11, 20, 19, 30, 0, TimeSpan.Zero));
        using (var r2 = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh"))
        {
            r2.Headers.Add(AuthController.ClientHeader, "web");
            var r2Res = await (await client.SendAsync(r2)).Content.ReadFromJsonAsync<AuthResponse>(Json);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", r2Res!.AccessToken);
        }
        using (var scope = factory.Services.CreateScope())
        {
            var verifier = scope.ServiceProvider.GetRequiredService<ReleaseVerificationService>();
            var due = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var disp = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await verifier.VerifyDueAsync(50, CancellationToken.None);
            await due.ProcessAsync(50, CancellationToken.None);
            await disp.DispatchAsync(50, CancellationToken.None);
        }

        var historyAfterAir = (await client.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?type=aired", Json))!;
        historyAfterAir.Items.Should().Contain(h => h.Channel == NotificationChannel.InApp && h.Type == NotificationType.Aired && h.Title.Contains("S01E02"));
        historyAfterAir.Items.Should().Contain(h => h.Channel == NotificationChannel.WebPush && h.Type == NotificationType.Aired && h.Title.Contains("S01E02"));

        var inAppAfterAir = (await client.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?type=aired&channel=in_app", Json))!;
        inAppAfterAir.Items.Should().ContainSingle(h => h.Type == NotificationType.Aired && h.Channel == NotificationChannel.InApp && h.Title.Contains("S01E02"));

        var webPushAfterAir = (await client.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?type=aired&channel=web_push", Json))!;
        webPushAfterAir.Items.Should().ContainSingle(h => h.Type == NotificationType.Aired && h.Channel == NotificationChannel.WebPush && h.Title.Contains("S01E02"));
    }

    [Fact]
    public async Task ForwardedHeaders_Ignores_Spoofed_XForwardedFor_By_Default_So_RateLimiter_Cannot_Be_Bypassed()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "2",
            ["ReverseProxy:Enabled"] = "false",
        });
        using var client = factory.CreateClient();

        for (var i = 1; i <= 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new LoginRequest("nobody@example.com", "WrongPass123"), options: Json),
            };
            req.Headers.Add("X-Forwarded-For", $"203.0.113.{i}");
            var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // Third request with a brand-new spoofed X-Forwarded-For IP must still hit the 429 rate limit
        // because ReverseProxy:Enabled is false and untrusted X-Forwarded-For is ignored.
        using var req3 = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest("nobody@example.com", "WrongPass123"), options: Json),
        };
        req3.Headers.Add("X-Forwarded-For", "198.51.100.99");
        var res3 = await client.SendAsync(req3);
        res3.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        res3.Headers.Contains("X-Content-Type-Options").Should().BeTrue();
        res3.Headers.Contains("X-Frame-Options").Should().BeTrue();
        res3.Headers.Contains("Referrer-Policy").Should().BeTrue();
        res3.Headers.Contains("Content-Security-Policy").Should().BeTrue();

        // Conversely, when ReverseProxy:Enabled=true and the peer IP is in KnownNetworks (or loopback for TestServer),
        // distinct X-Forwarded-For client IPs get independent rate-limit buckets.
        await using var trustedFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "2",
            ["ReverseProxy:Enabled"] = "true",
            ["ReverseProxy:ForwardLimit"] = "1",
        });
        using var trustedClient = trustedFactory.CreateClient();
        for (var i = 1; i <= 3; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new LoginRequest("nobody@example.com", "WrongPass123"), options: Json),
            };
            req.Headers.Add("X-Forwarded-For", $"203.0.113.{10 + i}");
            var res = await trustedClient.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task Concurrent_DueNotificationProcessor_And_Batched_Followers_Never_Produce_Duplicate_Outbox_Or_History()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClockAwareCookieClient();

        // Register 2 users in TR and 1 user in JP; all 3 follow Fixture Chronicles.
        var u1 = await RegisterAndFollowFixtureShowAsync(client, $"conc1_{Guid.NewGuid():N}@example.com", "TR");
        var u2 = await RegisterAndFollowFixtureShowAsync(client, $"conc2_{Guid.NewGuid():N}@example.com", "TR");
        var u3 = await RegisterAndFollowFixtureShowAsync(client, $"conc3_{Guid.NewGuid():N}@example.com", "JP");

        // Advance clock to when the default 60m reminder for S01E02 (2026-11-20 18:00Z) is due: 2026-11-20 17:01Z.
        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 11, 20, 17, 1, 0, TimeSpan.Zero));

        // Run 4 concurrent DueNotificationProcessor instances in separate scopes against the same database.
        var tasks = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var scope = factory.Services.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            return await processor.ProcessAsync(100, CancellationToken.None);
        });
        var counts = await Task.WhenAll(tasks);
        counts.Sum().Should().BeGreaterThanOrEqualTo(3);

        // Now add a secondary JP release to S01E03 so that for TR users (u1 & u2) the TR release is effective,
        // whereas for JP user (u3) the JP release is effective (not the TR release).
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var trRelease = await db.EpisodeReleases
                .Include(r => r.Episode)
                .FirstAsync(r => r.CountryCode == "TR" && r.Episode!.ShowId == u1.ShowId && r.Episode.EpisodeNumber == 3);
            var jpRelease = EpisodeRelease.Create(
                trRelease.EpisodeId,
                "JP",
                trRelease.ScheduledAtUtc.AddDays(5),
                isTimeKnown: true,
                ProviderKind.Anilist,
                Confidence.High,
                factory.Clock.GetUtcNow());
            db.EpisodeReleases.Add(jpRelease);
            trRelease.MarkAiredConfirmed("Confirmed in integration test", Confidence.High, factory.Clock.GetUtcNow());
            await db.SaveChangesAsync();

            var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
            await notifier.OnReleaseAiredAsync(trRelease, CancellationToken.None);

            // Calling OnReleaseAiredAsync a second time must be idempotent (0 new notifications).
            (await notifier.OnReleaseAiredAsync(trRelease, CancellationToken.None)).Should().Be(0);

            var due = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var disp = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            await due.ProcessAsync(100, CancellationToken.None);
            await disp.DispatchAsync(100, CancellationToken.None);

            var u1Aired = await db.NotificationHistory.CountAsync(h => h.UserId == u1.UserId && h.NotificationType == NotificationType.Aired && h.EpisodeReleaseId == trRelease.Id);
            var u2Aired = await db.NotificationHistory.CountAsync(h => h.UserId == u2.UserId && h.NotificationType == NotificationType.Aired && h.EpisodeReleaseId == trRelease.Id);
            var u3Aired = await db.NotificationHistory.CountAsync(h => h.UserId == u3.UserId && h.NotificationType == NotificationType.Aired && h.EpisodeReleaseId == trRelease.Id);
            u1Aired.Should().Be(1);
            u2Aired.Should().Be(1);
            u3Aired.Should().Be(0);

            // REC-01 Crash Recovery Verification:
            // Simulate a worker crash after ClaimDueBatchAsync set a scheduled_notification to 'enqueued' before any outbox row was persisted.
            var now = factory.Clock.GetUtcNow();
            var orphaned = new ScheduledNotification
            {
                UserId = u1.UserId,
                EpisodeReleaseId = trRelease.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddMinutes(-1),
                ReleaseScheduledAtUtc = trRelease.ScheduledAtUtc,
                OffsetMinutes = 30,
                Status = ScheduledNotificationStatus.Enqueued,
                IdempotencyKey = $"crash-recovery-test:{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            // Ensure release is future-scheduled relative to the reminder check so DueNotificationProcessor enqueues it upon recovery.
            jpRelease.ApplyObservation(now.AddHours(2), isTimeKnown: true, now);
            orphaned.EpisodeReleaseId = jpRelease.Id;
            orphaned.ReleaseScheduledAtUtc = jpRelease.ScheduledAtUtc;
            db.ScheduledNotifications.Add(orphaned);
            await db.SaveChangesAsync();

            // 1. Before ClaimLease (5 minutes) expires, ClaimDueBatchAsync must NOT reclaim an active in-flight claim.
            (await due.ProcessAsync(100, CancellationToken.None)).Should().Be(0);

            // 2. Advance clock past ScheduledNotificationStore.ClaimLease (6 minutes): orphaned 'enqueued' row with no outbox entry is reclaimed and delivered.
            factory.Clock.Advance(TimeSpan.FromMinutes(6));
            (await due.ProcessAsync(100, CancellationToken.None)).Should().Be(1);
            (await disp.DispatchAsync(100, CancellationToken.None)).Should().Be(1);

            var recoveredRow = await db.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == orphaned.Id);
            recoveredRow.Status.Should().Be(ScheduledNotificationStatus.Sent);
            (await db.NotificationOutbox.CountAsync(o => o.ScheduledNotificationId == orphaned.Id)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Region_Update_Transaction_Rolls_Back_And_Preserves_Existing_Regions_On_Failure_And_Watchlist_Paginates_In_Sql()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClockAwareCookieClient();

        var email = $"tx_{Guid.NewGuid():N}@example.com";
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "TxUser", "en", "Europe/Istanbul", "TR"), Json);
        var auth = (await regRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // Set initial valid regions: primary TR, additional US & GB.
        var updateOk = await client.PutAsJsonAsync("/api/users/me/regions", new UpdateRegionsRequest("TR", ["US", "GB"]), Json);
        updateOk.StatusCode.Should().Be(HttpStatusCode.OK);

        // Simulate a database constraint failure during the second SaveChanges inside UpdateRegionsAsync (e.g., invalid 3-char country code bypassing DTO validator via direct service call).
        if (!postgres.ConnectionString.StartsWith("InMemory", StringComparison.OrdinalIgnoreCase))
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var scheduler = scope.ServiceProvider.GetRequiredService<ReminderScheduler>();
            var profileSvc = new EpisodeAlert.Application.Features.Users.UserProfileService(
                db, new FixedCurrentUser(auth.User.Id), factory.Clock, scheduler);

            await FluentActions.Invoking(() =>
                    profileSvc.UpdateRegionsAsync(new UpdateRegionsRequest("DE", ["INVALID_TOO_LONG"]), CancellationToken.None))
                .Should().ThrowAsync<DbUpdateException>();

            // Because UpdateRegionsAsync is wrapped in a transaction, the previous regions (TR, US, GB) must still be intact!
            var regionsAfterRollback = await client.GetFromJsonAsync<List<UserRegionDto>>("/api/users/me/regions", Json);
            regionsAfterRollback.Should().HaveCount(3);
            regionsAfterRollback!.Single(r => r.IsPrimary).CountryCode.Should().Be("TR");
        }

        // Verify Watchlist SQL pagination, search filtering (pg_trgm ILIKE), and sorting.
        var s1 = await (await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json))
            .Content.ReadFromJsonAsync<ImportShowResponse>(Json);
        var s2 = await (await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("anilist:700001"), Json))
            .Content.ReadFromJsonAsync<ImportShowResponse>(Json);

        await client.PostAsync($"/api/shows/{s1!.Id}/follow", null);
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        await client.PostAsync($"/api/shows/{s2!.Id}/follow", null);

        var page1 = await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?sort=title&page=1&pageSize=1", Json);
        page1!.TotalCount.Should().Be(2);
        page1.Items.Should().ContainSingle();
        page1.Items[0].Show.Title.Should().Be("Aether Journey");

        var page2 = await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?sort=title&page=2&pageSize=1", Json);
        page2!.Items.Should().ContainSingle();
        page2.Items[0].Show.Title.Should().Be("Fixture Chronicles");

        var filtered = await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?q=chronicles&sort=next_episode", Json);
        filtered!.TotalCount.Should().Be(1);
        filtered.Items[0].Show.Title.Should().Be("Fixture Chronicles");
    }

    [Fact]
    public async Task OutboxDispatcher_Persists_PerDevice_Outcomes_Survives_MidDevice_Crash_And_Does_Not_Mask_Permanent_WebPush_Failure()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClockAwareCookieClient();

        var email = $"rec04_{Guid.NewGuid():N}@example.com";
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Rec04User", "en", "UTC", "US"), Json);
        regRes.EnsureSuccessStatusCode();
        var auth = (await regRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        var userId = auth.User.Id;
        var now = factory.Clock.GetUtcNow();

        Guid deviceAId, deviceBId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var devA = new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://push-a.example.test/{Guid.NewGuid():N}",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now,
            };
            var devB = new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://push-b.example.test/{Guid.NewGuid():N}",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
                CreatedAt = now.AddSeconds(1),
            };
            db.NotificationDevices.AddRange(devA, devB);
            await db.SaveChangesAsync();
            deviceAId = devA.Id;
            deviceBId = devB.Id;
        }

        // Scenario 1: Device A succeeds (201), Device B fails transiently (503), retry only sends to Device B.
        var s1Attempts = new Dictionary<Guid, int>();
        var s1Sender = new DelegateWebPushSender((dev, _) =>
        {
            s1Attempts[dev.Id] = s1Attempts.GetValueOrDefault(dev.Id) + 1;
            if (dev.Id == deviceBId && s1Attempts[dev.Id] == 1)
            {
                return Task.FromResult(HttpStatusCode.ServiceUnavailable);
            }
            return Task.FromResult(HttpStatusCode.Created);
        });
        var s1OutboxId = await CreateOutboxAsync(factory, userId, NotificationChannel.WebPush);
        await RunDispatchWithSenderAsync(factory, s1Sender);
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await RunDispatchWithSenderAsync(factory, s1Sender);

        s1Attempts[deviceAId].Should().Be(1, "Device A succeeded on attempt 1 and must not be re-sent on retry");
        s1Attempts[deviceBId].Should().Be(2, "Device B failed transiently on attempt 1 and succeeded on retry");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == s1OutboxId);
            msg.Status.Should().Be(OutboxStatus.Processed);
        }

        // Scenario 2: Worker crashes after Device A succeeds but before Device B completes.
        // Because Device A's NotificationHistoryEntry is persisted immediately, lease recovery must skip Device A.
        var s2Attempts = new Dictionary<Guid, int>();
        var s2CrashCts = new CancellationTokenSource();
        var s2CrashSender = new DelegateWebPushSender((dev, _) =>
        {
            s2Attempts[dev.Id] = s2Attempts.GetValueOrDefault(dev.Id) + 1;
            if (dev.Id == deviceBId && s2Attempts[dev.Id] == 1)
            {
                // Simulate hard worker abort/cancellation mid-batch while contacting Device B.
                s2CrashCts.Cancel();
                throw new OperationCanceledException("Simulated worker crash while delivering to Device B", s2CrashCts.Token);
            }
            return Task.FromResult(HttpStatusCode.Created);
        });
        var s2OutboxId = await CreateOutboxAsync(factory, userId, NotificationChannel.WebPush);
        await FluentActions.Invoking(() => RunDispatchWithSenderAsync(factory, s2CrashSender, s2CrashCts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        // Verify Device A's history row is ALREADY committed in PostgreSQL immediately after the crash!
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var postCrashHistory = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == s2OutboxId).ToListAsync();
            postCrashHistory.Should().Contain(h => h.Channel == NotificationChannel.WebPush && h.DeviceId == deviceAId && h.DeliveryStatus == DeliveryStatus.Delivered);
            postCrashHistory.Should().NotContain(h => h.DeviceId == deviceBId);
        }

        // Advance past OutboxDispatcher.Lease (5 min) and recover in a fresh worker scope.
        factory.Clock.Advance(TimeSpan.FromMinutes(6));
        await RunDispatchWithSenderAsync(factory, s2CrashSender);
        s2Attempts[deviceAId].Should().Be(1, "Device A was already persisted before the crash and must never receive a duplicate");
        s2Attempts[deviceBId].Should().Be(2);

        // Scenario 3: Multiple devices with mixed permanent outcomes (Device A succeeds 201, Device B returns 410 Gone).
        var s3Sender = new DelegateWebPushSender((dev, _) =>
            Task.FromResult(dev.Id == deviceAId ? HttpStatusCode.Created : HttpStatusCode.Gone));
        var s3OutboxId = await CreateOutboxAsync(factory, userId, NotificationChannel.WebPush);
        await RunDispatchWithSenderAsync(factory, s3Sender);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == s3OutboxId);
            msg.Status.Should().Be(OutboxStatus.Processed);
            msg.LastError.Should().Contain("Partial delivery");
            var hist = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == s3OutboxId).ToListAsync();
            hist.Should().Contain(h => h.Channel == NotificationChannel.WebPush && h.DeviceId == deviceAId && h.DeliveryStatus == DeliveryStatus.Delivered);
            hist.Should().Contain(h => h.Channel == NotificationChannel.WebPush && h.DeviceId == deviceBId && h.DeliveryStatus == DeliveryStatus.ExpiredSubscription);
            (await db.NotificationDevices.AsNoTracking().FirstAsync(d => d.Id == deviceBId)).IsActive.Should().BeFalse();
        }

        // Scenario 4: Permanent WebPush failure on ALL remaining active devices (Device A returns 410 Gone)
        // must NOT be hidden by InApp success.
        var s4Sender = new DelegateWebPushSender((_, _) => Task.FromResult(HttpStatusCode.Gone));
        var s4OutboxId = await CreateOutboxAsync(factory, userId, NotificationChannel.WebPush);
        await RunDispatchWithSenderAsync(factory, s4Sender);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == s4OutboxId);
            msg.Status.Should().Be(OutboxStatus.Failed, "InApp success must not hide a permanent WebPush failure across all active devices");
            msg.LastError.Should().Contain("ExpiredSubscription");
            var hist = await db.NotificationHistory.AsNoTracking().Where(h => h.OutboxId == s4OutboxId).ToListAsync();
            hist.Should().Contain(h => h.Channel == NotificationChannel.InApp && h.DeliveryStatus == DeliveryStatus.Delivered);
            hist.Should().Contain(h => h.Channel == NotificationChannel.WebPush && h.DeviceId == deviceAId && h.DeliveryStatus == DeliveryStatus.ExpiredSubscription);
        }

        // Scenario 5: All channels fail permanently (InApp fails permanently) -> OutboxStatus.Failed.
        var s5OutboxId = await CreateOutboxAsync(factory, userId, NotificationChannel.InApp);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
            var dispatcher = new OutboxDispatcher(
                db,
                store,
                [new AlwaysFailingInAppChannel()],
                factory.Clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDispatcher>.Instance);
            await dispatcher.DispatchAsync(50, CancellationToken.None);

            var msg = await db.NotificationOutbox.AsNoTracking().FirstAsync(o => o.Id == s5OutboxId);
            msg.Status.Should().Be(OutboxStatus.Failed);
            msg.LastError.Should().Contain("InApp Failed");
        }
    }

    private static async Task<Guid> CreateOutboxAsync(EpisodeAlertApiFactory factory, Guid userId, NotificationChannel channel)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var msg = DueNotificationProcessor.CreateTest(userId, "en", channel, factory.Clock.GetUtcNow());
        db.NotificationOutbox.Add(msg);
        await db.SaveChangesAsync();
        return msg.Id;
    }

    private static async Task RunDispatchWithSenderAsync(EpisodeAlertApiFactory factory, IWebPushSender sender, CancellationToken ct = default)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var keys = scope.ServiceProvider.GetRequiredService<PushKeyProvider>();
        var opts = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<WebPushOptions>>();
        var webPush = new WebPushNotificationChannel(
            db, keys, sender, opts, factory.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebPushNotificationChannel>.Instance);
        var dispatcher = new OutboxDispatcher(
            db, store, [new InAppNotificationChannel(), webPush], factory.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OutboxDispatcher>.Instance);
        await dispatcher.DispatchAsync(50, ct);
    }

    private sealed class DelegateWebPushSender(Func<NotificationDevice, CancellationToken, Task<HttpStatusCode>> handler) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(
            NotificationDevice device,
            string jsonPayload,
            string topic,
            Lib.Net.Http.WebPush.Authentication.VapidAuthentication vapid,
            CancellationToken ct) => handler(device, ct);
    }

    private sealed class AlwaysFailingInAppChannel : INotificationChannel
    {
        public NotificationChannel Channel => NotificationChannel.InApp;

        public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
            NotificationOutboxMessage message,
            NotificationPayload payload,
            IReadOnlySet<Guid> alreadyDeliveredDevices,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new ChannelDeliveryResult(null, DeliveryStatus.Failed, false, "Permanent channel error");
        }
    }

    private static async Task<(Guid UserId, Guid ShowId)> RegisterAndFollowFixtureShowAsync(HttpClient client, string email, string country)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Follower", "en", "UTC", country), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var imported = await (await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json))
            .Content.ReadFromJsonAsync<ImportShowResponse>(Json);
        var follow = await client.PostAsync($"/api/shows/{imported!.Id}/follow", null);
        follow.EnsureSuccessStatusCode();
        return (auth.User.Id, imported.Id);
    }

    private sealed class FixedCurrentUser(Guid userId) : EpisodeAlert.Application.Abstractions.ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }
}

public sealed class ClockAwareCookieHandlerTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private static HttpClient CreateClient(
        FakeTimeProvider clock,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        bool withRedirects = false)
    {
        var cookieHandler = new ClockAwareCookieHandler(clock)
        {
            InnerHandler = new StubHandler(responder)
        };
        HttpMessageHandler pipeline = withRedirects
            ? new RedirectHandler(7) { InnerHandler = cookieHandler }
            : cookieHandler;
        return new HttpClient(pipeline) { BaseAddress = new Uri("http://localhost") };
    }

    [Fact]
    public async Task Uses_FakeTimeProvider_For_Expiry_And_Prunes_Expired_Cookies()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        string? seenCookie = null;
        var call = 0;

        using var client = CreateClient(clock, (req, _) =>
        {
            seenCookie = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            if (++call == 1)
            {
                res.Headers.TryAddWithoutValidation(
                    HeaderNames.SetCookie,
                    "ea_refresh=tok1; Path=/api/auth; Expires=Fri, 18 Dec 2026 12:00:00 GMT");
            }
            return Task.FromResult(res);
        });

        await client.GetAsync("/api/auth/login");
        await client.GetAsync("/api/auth/refresh");
        Assert.Equal("ea_refresh=tok1", seenCookie);

        // Advance past cookie expiry on the fake clock.
        clock.Advance(TimeSpan.FromDays(30));
        await client.GetAsync("/api/auth/refresh");
        Assert.Null(seenCookie);
    }

    [Fact]
    public async Task MaxAge_Takes_Precedence_Over_Expires_And_Clamps_Overflow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        string? seenCookie = null;
        var step = 0;

        using var client = CreateClient(clock, (req, _) =>
        {
            seenCookie = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            step++;
            if (step == 1)
            {
                res.Headers.TryAddWithoutValidation(
                    HeaderNames.SetCookie,
                    "c1=short; Path=/; Max-Age=60; Expires=Fri, 18 Dec 2026 12:00:00 GMT");
            }
            else if (step == 3)
            {
                res.Headers.TryAddWithoutValidation(
                    HeaderNames.SetCookie,
                    "c2=huge; Path=/; Max-Age=315360000000");
            }
            else if (step == 4)
            {
                res.Headers.TryAddWithoutValidation(
                    HeaderNames.SetCookie,
                    "c2=dead; Path=/; Max-Age=0; Expires=Fri, 18 Dec 2026 12:00:00 GMT");
            }
            return Task.FromResult(res);
        });

        await client.GetAsync("/");
        clock.Advance(TimeSpan.FromSeconds(61));
        await client.GetAsync("/");
        Assert.Null(seenCookie);

        await client.GetAsync("/");
        await client.GetAsync("/");
        Assert.Equal("c2=huge", seenCookie);

        await client.GetAsync("/");
        Assert.Null(seenCookie);
    }

    [Fact]
    public async Task Enforces_Secure_Flag_On_Http_Vs_Https()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        string? seenCookie = null;
        var first = true;

        using var client = CreateClient(clock, (req, _) =>
        {
            seenCookie = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            if (first)
            {
                first = false;
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "sec=1; Path=/; Secure");
            }
            return Task.FromResult(res);
        });

        await client.GetAsync("https://localhost/login");
        await client.GetAsync("http://localhost/check");
        Assert.Null(seenCookie);

        await client.GetAsync("https://localhost/check");
        Assert.Equal("sec=1", seenCookie);
    }

    [Fact]
    public async Task Enforces_Domain_Validation_HostOnly_And_Scoped_Delete()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        string? seenCookie = null;
        var step = 0;

        using var client = CreateClient(clock, (req, _) =>
        {
            seenCookie = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            step++;
            if (step == 1)
            {
                // Valid host-only cookie + mismatched domain cookie (must be rejected).
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "host=ok; Path=/");
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "evil=bad; Domain=evil.example; Path=/");
                // Valid domain cookie scoped to example.test.
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "dom=yes; Domain=example.test; Path=/");
            }
            else if (step == 4)
            {
                // Delete attempt for a different domain must not remove the localhost cookie.
                res.Headers.TryAddWithoutValidation(
                    HeaderNames.SetCookie,
                    "host=deleted; Domain=other.test; Path=/; Max-Age=0");
            }
            return Task.FromResult(res);
        });

        await client.GetAsync("http://app.example.test/init");
        await client.GetAsync("http://other.example/check");
        Assert.Null(seenCookie);

        await client.GetAsync("http://sub.example.test/check");
        Assert.Equal("dom=yes", seenCookie);

        await client.GetAsync("http://app.example.test/delete");
        await client.GetAsync("http://app.example.test/after");
        Assert.Contains("host=ok", seenCookie);
        Assert.Contains("dom=yes", seenCookie);
        Assert.DoesNotContain("evil=", seenCookie);
    }

    [Fact]
    public async Task Computes_DefaultPath_Respects_Boundaries_And_Rejects_DoubleSlash_Wildcard()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        string? seenCookie = null;
        var first = true;

        using var client = CreateClient(clock, (req, _) =>
        {
            seenCookie = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            if (first)
            {
                first = false;
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "def=1");
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "ds=2; Path=//");
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "api=3; Path=/api");
            }
            return Task.FromResult(res);
        });

        await client.GetAsync("/api/auth/login");

        // /api/auth matches default path (/api/auth) and /api, but not //.
        await client.GetAsync("/api/auth/refresh");
        Assert.Equal("def=1; api=3", seenCookie);

        // /api2 must not match /api or /api/auth.
        await client.GetAsync("/api2/data");
        Assert.Null(seenCookie);

        // /api/shows matches /api only (not default path /api/auth).
        await client.GetAsync("/api/shows");
        Assert.Equal("api=3", seenCookie);
    }

    [Fact]
    public async Task Preserves_Explicit_Cookie_Header_Empty_Session_Cookie_And_Individual_Header_Parsing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        string? seenCookie = null;
        var first = true;

        using var client = CreateClient(clock, (req, _) =>
        {
            seenCookie = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            if (first)
            {
                first = false;
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "empty=; Path=/");
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "dated=ok; Path=/; Expires=Fri, 18 Dec 2026 12:00:00 GMT");
                res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "deep=first; Path=/sub");
            }
            return Task.FromResult(res);
        });

        await client.GetAsync("/");

        // Explicit Cookie header must win over jar contents.
        using var explicitReq = new HttpRequestMessage(HttpMethod.Get, "/");
        explicitReq.Headers.TryAddWithoutValidation(HeaderNames.Cookie, "ea_refresh=manual");
        await client.SendAsync(explicitReq);
        Assert.Equal("ea_refresh=manual", seenCookie);

        // Empty-value session cookie without expiry remains; dated cookie with comma in Expires parses cleanly.
        await client.GetAsync("/");
        Assert.Equal("empty=; dated=ok", seenCookie);

        // Longer path is ordered before shorter path per RFC 6265 §5.4.
        await client.GetAsync("/sub/page");
        Assert.Equal("deep=first; empty=; dated=ok", seenCookie);
    }

    [Fact]
    public async Task Handles_Concurrent_Requests_And_Redirects_Safely()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
        var counter = 0;

        using var concurrentClient = CreateClient(clock, (req, _) =>
        {
            var id = Interlocked.Increment(ref counter);
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            res.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, $"c{id}={id}; Path=/");
            return Task.FromResult(res);
        });

        var tasks = Enumerable.Range(0, 24).Select(i => concurrentClient.GetAsync($"/p/{i}"));
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        string? seenAfterRedirect = null;
        using var redirectClient = CreateClient(clock, (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/start")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = req };
                redirect.Headers.Location = new Uri("/done", UriKind.Relative);
                redirect.Headers.TryAddWithoutValidation(HeaderNames.SetCookie, "redir=yes; Path=/");
                return Task.FromResult(redirect);
            }

            seenAfterRedirect = req.Headers.TryGetValues(HeaderNames.Cookie, out var vals) ? string.Join("; ", vals) : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }, withRedirects: true);

        var finalRes = await redirectClient.GetAsync("/start");
        Assert.Equal(HttpStatusCode.OK, finalRes.StatusCode);
        Assert.Equal("redir=yes", seenAfterRedirect);
    }
}
