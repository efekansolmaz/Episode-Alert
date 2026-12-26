using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class Cycle11SecurityHotfixIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for Cycle 11 Task 1 security hotfix verification");
    }

    [Fact]
    public async Task C10NewH2_SecurityHeaders_PresentWithoutDuplicates_OnSuccessAndAllErrorResponses()
    {
        RequireRealPostgres();
        var faultInterceptor = new ThrowOnShowsSelectInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "5000",
            ["RateLimiting:ShowsSearchPermitPerMinute"] = "1",
        });
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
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
                    .AddInterceptors(faultInterceptor));
        }));

        using var anonClient = factory.CreateClient();
        using var authedClient = factory.CreateClient();
        var email = $"c11h2-{Guid.NewGuid():N}@example.com";
        await RegisterAsync(authedClient, email);

        // 200 OK
        var ok200 = await authedClient.GetAsync("/api/users/me");
        ok200.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertApiSecurityHeaders(ok200);

        // 204 No Content
        var noContent204 = await authedClient.DeleteAsync("/api/calendar/feed");
        noContent204.StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertApiSecurityHeaders(noContent204);

        // 400 Bad Request (FluentValidation / ModelState)
        var bad400 = await authedClient.PostAsJsonAsync("/api/auth/login", new { email = "not-an-email", password = "" });
        bad400.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        AssertApiSecurityHeaders(bad400);

        // 401 Unauthorized (missing JWT)
        var unauth401Missing = await anonClient.GetAsync("/api/users/me");
        unauth401Missing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertApiSecurityHeaders(unauth401Missing);

        // 403 Forbidden (missing CSRF client header on cookie endpoint)
        var forbidden403 = await anonClient.PostAsync("/api/auth/logout", content: null);
        forbidden403.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        AssertApiSecurityHeaders(forbidden403);

        // 404 Not Found (domain NotFoundException + unmatched route)
        var domain404 = await authedClient.GetAsync($"/api/shows/{Guid.NewGuid()}");
        domain404.StatusCode.Should().Be(HttpStatusCode.NotFound);
        AssertApiSecurityHeaders(domain404);

        var unmatched404 = await authedClient.GetAsync("/api/does-not-exist-anywhere");
        unmatched404.StatusCode.Should().Be(HttpStatusCode.NotFound);
        AssertApiSecurityHeaders(unmatched404);

        // 409 Conflict (duplicate registration)
        var conflict409 = await anonClient.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Duplicate User", "en", "UTC", "US"), Json);
        conflict409.StatusCode.Should().Be(HttpStatusCode.Conflict);
        AssertApiSecurityHeaders(conflict409);

        // 429 Too Many Requests
        var firstSearch = await authedClient.GetAsync("/api/shows/search?q=Fixture&type=tv");
        firstSearch.StatusCode.Should().Be(HttpStatusCode.OK);
        var rateLimited429 = await authedClient.GetAsync("/api/shows/search?q=Fixture&type=anime");
        rateLimited429.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        AssertApiSecurityHeaders(rateLimited429);

        // 500 Internal Server Error (handled by ApiExceptionHandler after Response.Clear)
        faultInterceptor.Armed = true;
        var err500 = await authedClient.GetAsync($"/api/shows/{Guid.NewGuid()}");
        err500.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        AssertApiSecurityHeaders(err500);
        faultInterceptor.Armed = false;

        // 401 Unauthorized via JwtSessionValidationMiddleware (revoked session after logout-all)
        var logoutAll = await authedClient.PostAsync("/api/auth/logout-all", content: null);
        logoutAll.StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertApiSecurityHeaders(logoutAll);

        var revoked401 = await authedClient.GetAsync("/api/users/me");
        revoked401.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertApiSecurityHeaders(revoked401);

        // Non-/api Swagger response preserves 4 non-CSP headers without default-src 'none' CSP
        var swagger200 = await anonClient.GetAsync("/swagger/v1/swagger.json");
        swagger200.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertCommonSecurityHeaders(swagger200);
        swagger200.Headers.Contains("Content-Security-Policy").Should().BeFalse();
    }

    [Fact]
    public async Task C10NewM1_ValidationResponses_HandleDuplicateKeys_AndNeverLeakClrDetails()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        await RegisterAsync(client, $"c11m1-{Guid.NewGuid():N}@example.com");

        // 1. Empty JSON body on non-nullable `request` parameter -> 400 validation_failed (not 500 ArgumentException)
        using var emptyContent = new StringContent("", Encoding.UTF8, "application/json");
        var emptyBodyResp = await client.PostAsync("/api/auth/login", emptyContent);
        emptyBodyResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        AssertApiSecurityHeaders(emptyBodyResp);
        var emptyRaw = await emptyBodyResp.Content.ReadAsStringAsync();
        AssertNoInternalDetailLeak(emptyRaw);
        var emptyJson = JsonSerializer.Deserialize<JsonElement>(emptyRaw, Json);
        emptyJson.GetProperty("code").GetString().Should().Be("validation_failed");
        emptyJson.GetProperty("errors").TryGetProperty("request", out _).Should().BeTrue();

        // 2. Literal JSON `null` body -> 400 validation_failed (not 500)
        using var nullContent = new StringContent("null", Encoding.UTF8, "application/json");
        var nullBodyResp = await client.PostAsync("/api/auth/login", nullContent);
        nullBodyResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        AssertApiSecurityHeaders(nullBodyResp);
        var nullRaw = await nullBodyResp.Content.ReadAsStringAsync();
        AssertNoInternalDetailLeak(nullRaw);
        var nullJson = JsonSerializer.Deserialize<JsonElement>(nullRaw, Json);
        nullJson.GetProperty("code").GetString().Should().Be("validation_failed");

        // 3. Malformed JSON syntax -> 400 without System.Text.Json line/byte or CLR leakage
        using var malformedContent = new StringContent("{\"email\":", Encoding.UTF8, "application/json");
        var malformedResp = await client.PostAsync("/api/auth/login", malformedContent);
        malformedResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var malformedRaw = await malformedResp.Content.ReadAsStringAsync();
        AssertNoInternalDetailLeak(malformedRaw);

        // 4. Invalid enum integer & missing required properties -> 400 with normalized camelCase key and zero CLR details
        using var invalidEnumContent = new StringContent(
            """{"deviceType": 99999, "endpoint": "https://push.example.com/abc", "keys": {"p256dh": "a", "auth": "b"}}""",
            Encoding.UTF8,
            "application/json");
        var enumResp = await client.PostAsync("/api/notifications/devices", invalidEnumContent);
        enumResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var enumRaw = await enumResp.Content.ReadAsStringAsync();
        AssertNoInternalDetailLeak(enumRaw);
        var enumJson = JsonSerializer.Deserialize<JsonElement>(enumRaw, Json);
        enumJson.GetProperty("errors").TryGetProperty("deviceType", out _).Should().BeTrue(enumRaw);

        using var missingPropsContent = new StringContent("{}", Encoding.UTF8, "application/json");
        var missingPropsResp = await client.PostAsync("/api/notifications/devices", missingPropsContent);
        missingPropsResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var missingPropsRaw = await missingPropsResp.Content.ReadAsStringAsync();
        AssertNoInternalDetailLeak(missingPropsRaw);
    }

    private static void AssertCommonSecurityHeaders(HttpResponseMessage response)
    {
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.GetValues("X-Frame-Options").Should().Equal("DENY");
        response.Headers.GetValues("Referrer-Policy").Should().Equal("strict-origin-when-cross-origin");
        response.Headers.GetValues("Permissions-Policy").Should().Equal("camera=(), microphone=(), geolocation=()");
    }

    private static void AssertApiSecurityHeaders(HttpResponseMessage response)
    {
        AssertCommonSecurityHeaders(response);
        response.Headers.GetValues("Content-Security-Policy").Should().Equal("default-src 'none'; frame-ancestors 'none'");
    }

    private static void AssertNoInternalDetailLeak(string payload)
    {
        payload.Should().NotContain("EpisodeAlert.");
        payload.Should().NotContain("System.");
        payload.Should().NotContain("Microsoft.");
        payload.Should().NotContain("LineNumber");
        payload.Should().NotContain("BytePositionInLine");
        payload.Should().NotContain("Path: $");
    }

    private static async Task RegisterAsync(HttpClient client, string email)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Hotfix Tester", "en", "UTC", "US"), Json);
        resp.EnsureSuccessStatusCode();
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        client.DefaultRequestHeaders.Add("X-EpisodeAlert-Client", "web");
    }

    private sealed class ThrowOnShowsSelectInterceptor : DbCommandInterceptor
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
                throw new InvalidOperationException("Simulated internal database exception for C10-NEW-H2 verification.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
