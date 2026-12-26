using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class RefreshTokenConcurrencyIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task ConcurrentRefresh_AllowsAtMostOneSuccess_PreventsDoubleMinting_AndRevokesFamily()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"refresh-race-{Guid.NewGuid():N}@example.com";
        var (userId, initialCookie) = await RegisterAndExtractRefreshCookieAsync(setupClient, email);

        // Advance clock before the concurrent race so initial vs. replacement CreatedAt ordering is strictly deterministic.
        factory.Clock.SetUtcNow(now.AddSeconds(1));

        const int concurrency = 8;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var req = CreateRefreshRequest(initialCookie);
            ready.Signal();
            await startGate.Task;
            using var res = await client.SendAsync(req);
            string? newCookie = null;
            if (res.StatusCode == HttpStatusCode.OK)
                newCookie = TryExtractRefreshCookie(res);
            return (res.StatusCode, NewCookie: newCookie);
        })).ToArray();

        ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("all concurrent tasks should reach the barrier");
        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        var successes = results.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var unauthorized = results.Where(r => r.StatusCode == HttpStatusCode.Unauthorized).ToList();

        successes.Should().HaveCount(1, "at most one concurrent refresh request may claim a refresh token");
        unauthorized.Should().HaveCount(concurrency - 1, "all losing concurrent requests must receive 401 Unauthorized");

        var winnerCookie = successes[0].NewCookie;
        winnerCookie.Should().NotBeNullOrWhiteSpace();
        winnerCookie.Should().NotBe(initialCookie);

        // Inspect database state: exactly 2 tokens in the family (initial + 1 replacement) and all revoked.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var familyTokens = await db.RefreshTokens
                .AsNoTracking()
                .Where(t => t.UserId == userId)
                .OrderBy(t => t.CreatedAt)
                .ToListAsync();

            familyTokens.Should().HaveCount(2, "no double-minted replacement refresh tokens should be inserted");
            familyTokens.Select(t => t.FamilyId).Distinct().Should().ContainSingle();
            familyTokens[0].ReplacedByTokenId.Should().Be(familyTokens[1].Id);
            familyTokens.Should().OnlyContain(t => t.RevokedAt != null,
                "concurrent reuse detection must revoke the entire token family including the winner's new token");
        }

        // Subsequent refresh with the winner's newly issued token must be rejected because the family was revoked.
        using var followUpReq = CreateRefreshRequest(winnerCookie!);
        var followUpRes = await setupClient.SendAsync(followUpReq);
        followUpRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SequentialRefresh_RotatesTokenAtomically_LinksReplacementAndPreservesFamily()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(t0);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"refresh-seq-{Guid.NewGuid():N}@example.com";
        var (userId, cookie1) = await RegisterAndExtractRefreshCookieAsync(client, email);

        // First sequential rotation
        factory.Clock.SetUtcNow(t0.AddMinutes(5));
        using var req1 = CreateRefreshRequest(cookie1);
        var res1 = await client.SendAsync(req1);
        res1.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookie2 = TryExtractRefreshCookie(res1);
        cookie2.Should().NotBeNullOrWhiteSpace().And.NotBe(cookie1);

        // Second sequential rotation
        factory.Clock.SetUtcNow(t0.AddMinutes(10));
        using var req2 = CreateRefreshRequest(cookie2!);
        var res2 = await client.SendAsync(req2);
        res2.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookie3 = TryExtractRefreshCookie(res2);
        cookie3.Should().NotBeNullOrWhiteSpace().And.NotBe(cookie2);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tokens = await db.RefreshTokens
            .AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderBy(t => t.CreatedAt)
            .ToListAsync();

        tokens.Should().HaveCount(3);
        tokens.Select(t => t.FamilyId).Distinct().Should().ContainSingle();

        tokens[0].RevokedAt.Should().Be(t0.AddMinutes(5));
        tokens[0].ReplacedByTokenId.Should().Be(tokens[1].Id);

        tokens[1].RevokedAt.Should().Be(t0.AddMinutes(10));
        tokens[1].ReplacedByTokenId.Should().Be(tokens[2].Id);

        tokens[2].RevokedAt.Should().BeNull();
        tokens[2].ReplacedByTokenId.Should().BeNull();
    }

    [Fact]
    public async Task ExpiredRefreshToken_ReturnsUnauthorized_WithoutRevokingUnrelatedSession()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(t0);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"refresh-exp-{Guid.NewGuid():N}@example.com";
        var (userId, expiredCookie) = await RegisterAndExtractRefreshCookieAsync(client, email);

        // Create a second independent session (separate token family) later so it remains unexpired.
        factory.Clock.SetUtcNow(t0.AddDays(10));
        var loginRes = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "SecurePass123"), Json);
        loginRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var activeCookie = TryExtractRefreshCookie(loginRes);
        activeCookie.Should().NotBeNullOrWhiteSpace();

        // Advance clock so the first token is expired (>30 days) while the second session is still valid.
        factory.Clock.SetUtcNow(t0.AddDays(31));

        using var expiredReq = CreateRefreshRequest(expiredCookie);
        var expiredRes = await client.SendAsync(expiredReq);
        expiredRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The unrelated active session must still be usable.
        using var activeReq = CreateRefreshRequest(activeCookie!);
        var activeRes = await client.SendAsync(activeReq);
        activeRes.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tokens = await db.RefreshTokens.AsNoTracking().Where(t => t.UserId == userId).ToListAsync();
        tokens.Should().Contain(t => t.RevokedAt == null && t.ExpiresAt > t0.AddDays(31));
    }

    [Fact]
    public async Task SequentialReuseOfRevokedToken_RevokesEntireFamily()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(t0);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"refresh-reuse-{Guid.NewGuid():N}@example.com";
        var (userId, cookie1) = await RegisterAndExtractRefreshCookieAsync(client, email);

        // Rotate cookie1 -> cookie2
        factory.Clock.SetUtcNow(t0.AddMinutes(2));
        using var rotateReq = CreateRefreshRequest(cookie1);
        var rotateRes = await client.SendAsync(rotateReq);
        rotateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookie2 = TryExtractRefreshCookie(rotateRes);
        cookie2.Should().NotBeNullOrWhiteSpace();

        // Replay already-revoked cookie1 -> 401 and whole family revoked
        factory.Clock.SetUtcNow(t0.AddMinutes(3));
        using var replayReq = CreateRefreshRequest(cookie1);
        var replayRes = await client.SendAsync(replayReq);
        replayRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Previously valid cookie2 in the same family must now fail with 401
        using var followUpReq = CreateRefreshRequest(cookie2!);
        var followUpRes = await client.SendAsync(followUpReq);
        followUpRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var familyTokens = await db.RefreshTokens.AsNoTracking().Where(t => t.UserId == userId).ToListAsync();
        familyTokens.Should().HaveCount(2);
        familyTokens.Should().OnlyContain(t => t.RevokedAt != null);
    }

    [Fact]
    public async Task ChangePassword_RevokesAllPriorSessions_RotatesCallerCookie_AndPreservesOtherUsers()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var t0 = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(t0);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        // User 1 registers (Session A) and logs in from a second device (Session B).
        var email = $"pwd-revoke-{Guid.NewGuid():N}@example.com";
        var (userId, accessTokenA, cookieA) = await RegisterWithSessionAsync(client, email);

        factory.Clock.SetUtcNow(t0.AddMinutes(1));
        var loginRes = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "SecurePass123"), Json);
        loginRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var cookieB = TryExtractRefreshCookie(loginRes);
        cookieB.Should().NotBeNullOrWhiteSpace().And.NotBe(cookieA);

        // User 2 registers independently and must remain unaffected.
        var otherEmail = $"pwd-other-{Guid.NewGuid():N}@example.com";
        var (_, _, otherUserCookie) = await RegisterWithSessionAsync(client, otherEmail);

        Guid[] priorFamilies;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            priorFamilies = await db.RefreshTokens.AsNoTracking()
                .Where(t => t.UserId == userId)
                .Select(t => t.FamilyId)
                .Distinct()
                .ToArrayAsync();
            priorFamilies.Should().HaveCount(2);
        }

        // Session A changes password -> 204 No Content with rotated refresh cookie.
        var tChange = t0.AddMinutes(5);
        factory.Clock.SetUtcNow(tChange);
        using var changeReq = CreateChangePasswordRequest(accessTokenA, "SecurePass123", "UpdatedPass456");
        var changeRes = await client.SendAsync(changeReq);
        changeRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rotatedCookie = TryExtractRefreshCookie(changeRes);
        rotatedCookie.Should().NotBeNullOrWhiteSpace()
            .And.NotBe(cookieA)
            .And.NotBe(cookieB);

        // Both pre-change refresh cookies (Session A old cookie & Session B cookie) must fail with 401.
        factory.Clock.SetUtcNow(t0.AddMinutes(6));
        using (var oldAReq = CreateRefreshRequest(cookieA))
        {
            var oldARes = await client.SendAsync(oldAReq);
            oldARes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var oldBReq = CreateRefreshRequest(cookieB!))
        {
            var oldBRes = await client.SendAsync(oldBReq);
            oldBRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // Rotated cookie returned by change-password must succeed on /api/auth/refresh in a brand-new family.
        using (var rotatedReq = CreateRefreshRequest(rotatedCookie!))
        {
            var rotatedRes = await client.SendAsync(rotatedReq);
            rotatedRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Another user's refresh cookie must remain valid.
        using (var otherReq = CreateRefreshRequest(otherUserCookie))
        {
            var otherRes = await client.SendAsync(otherReq);
            otherRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tokens = await db.RefreshTokens.AsNoTracking()
                .Where(t => t.UserId == userId)
                .OrderBy(t => t.CreatedAt)
                .ToListAsync();

            tokens.Where(t => priorFamilies.Contains(t.FamilyId))
                .Should().HaveCount(2)
                .And.OnlyContain(t => t.RevokedAt == tChange);

            var newFamilyTokens = tokens.Where(t => !priorFamilies.Contains(t.FamilyId)).ToList();
            newFamilyTokens.Should().HaveCount(2);
            newFamilyTokens.Select(t => t.FamilyId).Distinct().Should().ContainSingle();
            newFamilyTokens.Should().ContainSingle(t => t.RevokedAt == null);
        }
    }

    [Fact]
    public async Task ChangePassword_WithWrongCurrentPassword_ReturnsBadRequest_SetsNoCookie_AndPreservesSessions()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var t0 = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(t0);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"pwd-wrong-{Guid.NewGuid():N}@example.com";
        var (_, accessToken, initialCookie) = await RegisterWithSessionAsync(client, email);

        factory.Clock.SetUtcNow(t0.AddMinutes(2));
        using var changeReq = CreateChangePasswordRequest(accessToken, "WrongCurrent1", "UpdatedPass456");
        var changeRes = await client.SendAsync(changeReq);
        changeRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        TryExtractRefreshCookie(changeRes).Should().BeNull();

        // Existing refresh cookie must still succeed.
        using var refreshReq = CreateRefreshRequest(initialCookie);
        var refreshRes = await client.SendAsync(refreshReq);
        refreshRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ChangePassword_EnforcesAuthRateLimit_Returns429()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "2",
        });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"pwd-rl-{Guid.NewGuid():N}@example.com";
        // Register consumes permit #1 under "auth" IP policy.
        var (_, accessToken, _) = await RegisterWithSessionAsync(client, email);

        // Request #1 consumes permit #2.
        using var req1 = CreateChangePasswordRequest(accessToken, "WrongPass1!", "UpdatedPass456");
        var res1 = await client.SendAsync(req1);
        res1.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Request #2 exceeds AuthPermitPerMinute=2 -> 429 TooManyRequests with Retry-After and rate_limited code.
        using var req2 = CreateChangePasswordRequest(accessToken, "WrongPass1!", "UpdatedPass456");
        var res2 = await client.SendAsync(req2);
        res2.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        res2.Headers.RetryAfter.Should().NotBeNull();

        using var body = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("code").GetString().Should().Be("rate_limited");
    }

    private static async Task<(Guid UserId, string RefreshCookie)> RegisterAndExtractRefreshCookieAsync(HttpClient client, string email)
    {
        var (userId, _, cookie) = await RegisterWithSessionAsync(client, email);
        return (userId, cookie);
    }

    private static async Task<(Guid UserId, string AccessToken, string RefreshCookie)> RegisterWithSessionAsync(HttpClient client, string email)
    {
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Race User", "en", "UTC", "US"), Json);
        regRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await regRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        var cookie = TryExtractRefreshCookie(regRes);
        cookie.Should().NotBeNullOrWhiteSpace();
        return (auth.User.Id, auth.AccessToken, cookie!);
    }

    private static HttpRequestMessage CreateChangePasswordRequest(string accessToken, string currentPassword, string newPassword)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/change-password")
        {
            Content = JsonContent.Create(new ChangePasswordRequest(currentPassword, newPassword), options: Json),
        };
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return req;
    }

    private static HttpRequestMessage CreateRefreshRequest(string refreshCookieValue)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookieValue}");
        return req;
    }

    private static string? TryExtractRefreshCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return null;

        var prefix = $"{AuthController.RefreshCookieName}=";
        var match = setCookies.FirstOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal));
        if (match is null)
            return null;

        var valuePart = match[prefix.Length..];
        var separatorIndex = valuePart.IndexOf(';');
        return separatorIndex >= 0 ? valuePart[..separatorIndex] : valuePart;
    }
}
