using System.Collections.Concurrent;
using System.Data.Common;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace EpisodeAlert.IntegrationTests;

public sealed class ApiAuthRateLimitSecurityIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string SigningKey = "integration-test-jwt-signing-key-32-chars-minimum!";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for C10-H4 API security verification");
    }

    [Fact]
    public async Task RateLimited_429_Requests_WithValidOrRevokedJwt_ExecuteZeroDatabaseQueries()
    {
        RequireRealPostgres();

        // 1. Per-user policy ("user_import", limit 1): 1st call succeeds, 2nd & 3rd hit 429 with 0 DB commands.
        var importInterceptor = new CountingDbCommandInterceptor();
        await using (var importBaseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "500",
            ["RateLimiting:UserImportPermitPerMinute"] = "1",
            ["RateLimiting:AuthPermitPerMinute"] = "100",
        }))
        await using (var importFactory = WithCountingInterceptor(importBaseFactory, importInterceptor))
        {
            using var client = importFactory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var email = $"rl-import-{Guid.NewGuid():N}@example.com";
            var (_, validAccessToken, refreshCookie) = await RegisterAsync(client, email);
            var (_, revokedAccessToken, revokedCookie) = await LoginAsync(client, email, "Str0ngPass!23");
            using (var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
            {
                logoutReq.Headers.Add(AuthController.ClientHeader, "web");
                logoutReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={revokedCookie}");
                (await client.SendAsync(logoutReq)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            }

            var importPayload = new UserImportRequest(1, [], []);
            using (var importOk = CreateAuthorizedJsonRequest(HttpMethod.Post, "/api/users/me/import?dryRun=true", importPayload, validAccessToken, refreshCookie))
            {
                (await client.SendAsync(importOk)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            importInterceptor.Reset();
            using (var import429Valid = CreateAuthorizedJsonRequest(HttpMethod.Post, "/api/users/me/import?dryRun=true", importPayload, validAccessToken, refreshCookie))
            {
                await AssertRateLimitedAsync(await client.SendAsync(import429Valid));
            }
            using (var import429Revoked = CreateAuthorizedJsonRequest(HttpMethod.Post, "/api/users/me/import?dryRun=true", importPayload, revokedAccessToken, revokedCookie))
            {
                await AssertRateLimitedAsync(await client.SendAsync(import429Revoked));
            }
            importInterceptor.Count.Should().Be(0, "per-user 429 rejections must occur before JWT session DB validation");
        }

        // 2. GlobalLimiter (limit 4): Register/Login/Logout use ip:anon (3/4); valid JWT uses user:{id} (4 permits),
        //    then subsequent valid & revoked JWT requests hit 429 with 0 DB commands.
        var globalInterceptor = new CountingDbCommandInterceptor();
        await using (var globalBaseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "4",
            ["RateLimiting:AuthPermitPerMinute"] = "100",
        }))
        await using (var globalFactory = WithCountingInterceptor(globalBaseFactory, globalInterceptor))
        {
            using var client = globalFactory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var email = $"rl-global-{Guid.NewGuid():N}@example.com";
            var (_, validAccessToken, _) = await RegisterAsync(client, email);
            var (_, revokedAccessToken, revokedCookie) = await LoginAsync(client, email, "Str0ngPass!23");
            using (var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
            {
                logoutReq.Headers.Add(AuthController.ClientHeader, "web");
                logoutReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={revokedCookie}");
                (await client.SendAsync(logoutReq)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            }

            for (var i = 0; i < 4; i++)
            {
                (await CallGetMeAsync(client, validAccessToken)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            globalInterceptor.Reset();
            await AssertRateLimitedAsync(await CallGetMeAsync(client, validAccessToken));
            await AssertRateLimitedAsync(await CallGetMeAsync(client, revokedAccessToken));
            globalInterceptor.Count.Should().Be(0, "global 429 rejections for valid and revoked JWTs must execute zero DB queries");
        }

        // 3. IP "auth" policy (limit 2): Register (1) + Login (2) consume the 2 permits, then valid & revoked JWTs hit 429 with 0 DB commands.
        var authInterceptor = new CountingDbCommandInterceptor();
        await using var authBaseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "500",
            ["RateLimiting:AuthPermitPerMinute"] = "2",
        });
        await using var authFactory = WithCountingInterceptor(authBaseFactory, authInterceptor);
        using var authClient = authFactory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var authEmail = $"rl-auth-{Guid.NewGuid():N}@example.com";
        var (_, authValidToken, authCookie) = await RegisterAsync(authClient, authEmail); // auth permit 1/2
        var (_, authRevokedToken, authRevokedCookie) = await LoginAsync(authClient, authEmail, "Str0ngPass!23"); // auth permit 2/2

        authInterceptor.Reset();
        using (var chpwValid429 = CreateAuthorizedJsonRequest(
                   HttpMethod.Post,
                   "/api/auth/change-password",
                   new ChangePasswordRequest("Str0ngPass!23", "ChangedPass!456"),
                   authValidToken,
                   authCookie))
        {
            var res = await authClient.SendAsync(chpwValid429);
            await AssertRateLimitedAsync(res);
            res.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
        using (var chpwRevoked429 = CreateAuthorizedJsonRequest(
                   HttpMethod.Post,
                   "/api/auth/change-password",
                   new ChangePasswordRequest("Str0ngPass!23", "ChangedPass!456"),
                   authRevokedToken,
                   authRevokedCookie))
        {
            var res = await authClient.SendAsync(chpwRevoked429);
            await AssertRateLimitedAsync(res);
            res.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
        authInterceptor.Count.Should().Be(0, "auth policy 429 rejections must execute zero DB queries even with valid or revoked JWTs");
    }

    [Fact]
    public async Task AllowAnonymous_And_404_Endpoints_WithBearerJwt_ExecuteZeroJwtSessionQueries()
    {
        RequireRealPostgres();
        var interceptor = new CountingDbCommandInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "2",
        });
        await using var factory = WithCountingInterceptor(baseFactory, interceptor);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"anon-jwt-{Guid.NewGuid():N}@example.com";
        var (_, accessToken, _) = await RegisterAsync(client, email);

        // AllowAnonymous & 404 routes with a valid Bearer JWT must skip JWT validation & DB queries completely.
        interceptor.Reset();
        (await SendWithBearerAsync(client, HttpMethod.Get, "/api/regions", accessToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendWithBearerAsync(client, HttpMethod.Get, "/health/live", accessToken)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendWithBearerAsync(client, HttpMethod.Get, "/api/nonexistent-route-c10h4", accessToken)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        interceptor.Count.Should().Be(0, "AllowAnonymous and unmatched 404 routes must not run JWT DB session validation");

        // POST /api/auth/login (AllowAnonymous) carrying a Bearer JWT must never query refresh_tokens (permit 1 was Register, permit 2 is Login).
        interceptor.Reset();
        using (var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest("nobody@example.com", "WrongPass123"), options: Json),
        })
        {
            loginReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var loginRes = await client.SendAsync(loginReq);
            loginRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            loginRes.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
        interceptor.Commands.Should().NotContain(sql => sql.Contains("refresh_tokens", StringComparison.OrdinalIgnoreCase));

        // 3rd request hits auth 429 with 0 DB commands and Cache-Control: no-store.
        interceptor.Reset();
        using (var login429Req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest("nobody@example.com", "WrongPass123"), options: Json),
        })
        {
            login429Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var login429Res = await client.SendAsync(login429Req);
            await AssertRateLimitedAsync(login429Res);
            login429Res.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
        interceptor.Count.Should().Be(0);
    }

    [Fact]
    public async Task Invalid_Oversized_WrongAlg_And_MissingClaim_Jwts_ExecuteZeroDatabaseQueries()
    {
        RequireRealPostgres();
        var interceptor = new CountingDbCommandInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithCountingInterceptor(baseFactory, interceptor);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"bad-jwt-{Guid.NewGuid():N}@example.com";
        var (userId, validToken, refreshCookie) = await RegisterAsync(client, email);

        Guid familyId;
        string securityStamp;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hash = AuthService.Hash(refreshCookie);
            familyId = await db.RefreshTokens.AsNoTracking().Where(t => t.TokenHash == hash).Select(t => t.FamilyId).FirstAsync();
            securityStamp = (await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstAsync())!;
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
        var hs256 = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var hs384 = new SigningCredentials(key, SecurityAlgorithms.HmacSha384);
        var handler = new JwtSecurityTokenHandler();
        var now = baseFactory.Clock.GetUtcNow().UtcDateTime;

        string Mint(IEnumerable<Claim> claims, SigningCredentials creds) =>
            handler.WriteToken(new JwtSecurityToken("episodealert", "episodealert", claims, now, now.AddMinutes(10), creds));

        var tokens = new[]
        {
            new string('a', ApiAuthSecurity.MaxBearerTokenLength + 1),
            validToken[..^4] + "XXXX",
            Mint(
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, email),
                new Claim(AuthService.FamilyIdClaim, familyId.ToString()),
                new Claim(AuthService.SecurityStampClaim, securityStamp),
            ], hs384),
            Mint(
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, email),
                new Claim(AuthService.SecurityStampClaim, securityStamp),
            ], hs256),
            Mint(
            [
                new Claim(JwtRegisteredClaimNames.Sub, Guid.Empty.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, email),
                new Claim(AuthService.FamilyIdClaim, familyId.ToString()),
                new Claim(AuthService.SecurityStampClaim, securityStamp),
            ], hs256),
            Mint(
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, email),
                new Claim(AuthService.FamilyIdClaim, Guid.Empty.ToString()),
                new Claim(AuthService.SecurityStampClaim, securityStamp),
            ], hs256),
        };

        interceptor.Reset();
        foreach (var badToken in tokens)
        {
            var res = await CallGetMeAsync(client, badToken);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        interceptor.Count.Should().Be(0, "oversized, invalid signature, wrong-alg, and malformed-claim JWTs must be rejected before DB access");
    }

    [Fact]
    public async Task OversizedRefreshCookie_And_OversizedAuthPayloads_AreRejectedBeforeDatabaseAccess()
    {
        RequireRealPostgres();
        var interceptor = new CountingDbCommandInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithCountingInterceptor(baseFactory, interceptor);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"oversize-{Guid.NewGuid():N}@example.com";
        var (_, accessToken, cookie) = await RegisterAsync(client, email);

        // 1. Oversized refresh cookie on /api/auth/refresh -> 401 with 0 DB queries + Cache-Control: no-store.
        interceptor.Reset();
        using (var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh"))
        {
            refreshReq.Headers.Add(AuthController.ClientHeader, "web");
            refreshReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={new string('x', ApiAuthSecurity.MaxRefreshTokenLength + 50)}");
            var res = await client.SendAsync(refreshReq);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            res.Headers.CacheControl?.NoStore.Should().BeTrue();
            (await res.Content.ReadAsStringAsync()).Should().Contain("invalid_refresh_token");
        }
        interceptor.Count.Should().Be(0);

        // 2. Oversized email on /api/auth/reset-password -> 400 with 0 DB queries.
        interceptor.Reset();
        var oversizedEmail = $"{new string('e', 250)}@example.com";
        var resetRes = await client.PostAsJsonAsync("/api/auth/reset-password",
            new ResetPasswordRequest(oversizedEmail, "token-123", "NewPass!123"), Json);
        resetRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        resetRes.Headers.CacheControl?.NoStore.Should().BeTrue();
        interceptor.Count.Should().Be(0);

        // 3. Oversized currentPassword on /api/auth/change-password -> 400 before Identity password check (only session query runs).
        interceptor.Reset();
        using (var chpwReq = CreateAuthorizedJsonRequest(
                   HttpMethod.Post,
                   "/api/auth/change-password",
                   new ChangePasswordRequest(new string('p', 200), "NewPass!123"),
                   accessToken,
                   cookie))
        {
            var res = await client.SendAsync(chpwReq);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            res.Headers.CacheControl?.NoStore.Should().BeTrue();
            var body = await res.Content.ReadAsStringAsync();
            body.Should().Contain("currentPassword");
        }
        interceptor.Commands.Should().OnlyContain(
            sql => sql.Contains("refresh_tokens", StringComparison.OrdinalIgnoreCase),
            "validation must reject oversized currentPassword before UserManager loads or hashes password");

        // 4. DELETE /api/users/me emits Cache-Control: no-store even on 400 or 204.
        using (var delWrong = CreateAuthorizedJsonRequest(
                   HttpMethod.Delete,
                   "/api/users/me",
                   new DeleteAccountRequest("WrongPass123!"),
                   accessToken,
                   cookie))
        {
            var res = await client.SendAsync(delWrong);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            res.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
        using (var delOk = CreateAuthorizedJsonRequest(
                   HttpMethod.Delete,
                   "/api/users/me",
                   new DeleteAccountRequest("Str0ngPass!23"),
                   accessToken,
                   cookie))
        {
            var res = await client.SendAsync(delOk);
            res.StatusCode.Should().Be(HttpStatusCode.NoContent);
            res.Headers.CacheControl?.NoStore.Should().BeTrue();
        }
    }

    [Fact]
    public void ApiAuthSecurity_NormalizesIpv4MappedIpv6_And_PartitionKeys()
    {
        var ipv4Ctx = new DefaultHttpContext();
        ipv4Ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");

        var mappedCtx = new DefaultHttpContext();
        mappedCtx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.5");

        var nullIpCtx = new DefaultHttpContext();

        ApiAuthSecurity.ResolveClientIpKey(ipv4Ctx).Should().Be("203.0.113.5");
        ApiAuthSecurity.ResolveClientIpKey(mappedCtx).Should().Be("203.0.113.5");
        ApiAuthSecurity.ResolveClientIpKey(nullIpCtx).Should().Be("anon");

        var userId = Guid.CreateVersion7();
        var authedCtx = new DefaultHttpContext();
        authedCtx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.5");
        authedCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString("N"))],
            "Bearer"));
        ApiAuthSecurity.ResolveRateLimitPartitionKey(authedCtx).Should().Be($"user:{userId:D}");

        var emptyGuidUserCtx = new DefaultHttpContext();
        emptyGuidUserCtx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.5");
        emptyGuidUserCtx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", Guid.Empty.ToString())],
            "Bearer"));
        ApiAuthSecurity.ResolveRateLimitPartitionKey(emptyGuidUserCtx).Should().Be("ip:203.0.113.5");

        var noEndpointCtx = new DefaultHttpContext();
        ApiAuthSecurity.RequiresAuthentication(noEndpointCtx).Should().BeFalse();

        var allowAnonCtx = new DefaultHttpContext();
        allowAnonCtx.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute(), new AllowAnonymousAttribute()),
            "Mixed"));
        ApiAuthSecurity.RequiresAuthentication(allowAnonCtx).Should().BeFalse();

        var authOnlyCtx = new DefaultHttpContext();
        authOnlyCtx.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AuthorizeAttribute()),
            "Protected"));
        ApiAuthSecurity.RequiresAuthentication(authOnlyCtx).Should().BeTrue();
    }

    private WebApplicationFactory<AuthController> WithCountingInterceptor(
        EpisodeAlertApiFactory baseFactory,
        CountingDbCommandInterceptor interceptor) =>
        baseFactory.WithWebHostBuilder(b => b.ConfigureServices(services =>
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
                    .AddInterceptors(interceptor));
        }));

    private static async Task<HttpResponseMessage> CallGetMeAsync(HttpClient client, string accessToken) =>
        await SendWithBearerAsync(client, HttpMethod.Get, "/api/users/me", accessToken);

    private static async Task<HttpResponseMessage> SendWithBearerAsync(HttpClient client, HttpMethod method, string path, string accessToken)
    {
        using var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(req);
    }

    private static async Task<(Guid UserId, string AccessToken, string Cookie)> RegisterAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Security Tester", "en", "UTC", "US"), Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return (auth.User.Id, auth.AccessToken, ExtractRefreshCookie(res));
    }

    private static async Task<(Guid UserId, string AccessToken, string Cookie)> LoginAsync(HttpClient client, string email, string password)
    {
        var res = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password), Json);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return (auth.User.Id, auth.AccessToken, ExtractRefreshCookie(res));
    }

    private static HttpRequestMessage CreateAuthorizedJsonRequest(
        HttpMethod method,
        string path,
        object? body,
        string accessToken,
        string cookie)
    {
        var req = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            req.Content = JsonContent.Create(body, options: Json);
        }
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookie}");
        return req;
    }

    private static string ExtractRefreshCookie(HttpResponseMessage response)
    {
        var headers = response.Headers.GetValues("Set-Cookie");
        foreach (var h in headers)
        {
            var prefix = $"{AuthController.RefreshCookieName}=";
            if (h.StartsWith(prefix, StringComparison.Ordinal))
            {
                var end = h.IndexOf(';', prefix.Length);
                return end >= 0 ? h[prefix.Length..end] : h[prefix.Length..];
            }
        }
        throw new InvalidOperationException("Refresh cookie missing.");
    }

    private static async Task AssertRateLimitedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        response.Headers.TryGetValues("Retry-After", out var values).Should().BeTrue();
        values!.Should().Contain("60");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("rate_limited");
    }

    private sealed class CountingDbCommandInterceptor : DbCommandInterceptor
    {
        private int _count;
        private readonly ConcurrentQueue<string> _commands = new();

        public int Count => Volatile.Read(ref _count);
        public IReadOnlyCollection<string> Commands => _commands.ToArray();

        public void Reset()
        {
            Interlocked.Exchange(ref _count, 0);
            while (_commands.TryDequeue(out _))
            {
            }
        }

        private void Record(DbCommand command)
        {
            Interlocked.Increment(ref _count);
            _commands.Enqueue(command.CommandText);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Record(command);
            return base.ScalarExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Record(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
