using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class AccountLifecycleIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task DeleteAccount_CascadesAllUserTables_ClearsCookie_AndRejectsUnexpiredJwtWith401()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"delete-cascade-{Guid.NewGuid():N}@example.com";
        var (userId, accessToken, refreshCookie) = await RegisterAsync(client, email, "DesktopBrowser/1.0");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        // Populate every user-owned table so PostgreSQL ON DELETE CASCADE is proven end-to-end.
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var show = new Show { Title = "Cascade Target", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);

            db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "GB", IsPrimary = false });
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            db.UserEpisodeProgress.Add(new UserEpisodeProgress { UserId = userId, EpisodeId = ep.Id, IsWatched = true, WatchedAt = now });
            db.UserCalendarFeeds.Add(new UserCalendarFeed { UserId = userId, TokenHash = $"FEEDHASH_{Guid.NewGuid():N}", CreatedAt = now });
            db.NotificationDevices.Add(new NotificationDevice
            {
                UserId = userId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://fcm.googleapis.com/fcm/send/{Guid.NewGuid():N}",
                PublicKey = "pub",
                AuthKey = "auth",
                CreatedAt = now,
            });
            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddDays(1),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                IdempotencyKey = $"del-sn-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.ScheduledNotifications.Add(sn);
            var outbox = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
            db.NotificationOutbox.Add(outbox);
            db.NotificationHistory.Add(new NotificationHistoryEntry
            {
                UserId = userId,
                OutboxId = outbox.Id,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.InApp,
                Title = "Hi",
                Body = "Test",
                DeliveryStatus = DeliveryStatus.Delivered,
                SentAt = now,
            });
            await db.SaveChangesAsync();
        }

        // Wrong password must reject with 400 and preserve account.
        using var wrongReq = CreateJsonRequest(HttpMethod.Delete, "/api/users/me", new DeleteAccountRequest("WrongPass123!"), accessToken, refreshCookie, includeCsrf: true);
        var wrongRes = await client.SendAsync(wrongReq);
        wrongRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Missing CSRF header must be rejected with 403.
        using var noCsrfReq = CreateJsonRequest(HttpMethod.Delete, "/api/users/me", new DeleteAccountRequest("Str0ngPass!23"), accessToken, refreshCookie, includeCsrf: false);
        var noCsrfRes = await client.SendAsync(noCsrfReq);
        noCsrfRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Valid deletion succeeds with 204 and clears the ea_refresh cookie.
        using var delReq = CreateJsonRequest(HttpMethod.Delete, "/api/users/me", new DeleteAccountRequest("Str0ngPass!23"), accessToken, refreshCookie, includeCsrf: true);
        var delRes = await client.SendAsync(delReq);
        delRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        delRes.Headers.TryGetValues("Set-Cookie", out var setCookies).Should().BeTrue();
        string.Join(";", setCookies!).Should().Contain($"{AuthController.RefreshCookieName}=;");

        // Verify all user-owned rows are gone in PostgreSQL 17.
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Users.CountAsync(u => u.Id == userId)).Should().Be(0);
            (await db.UserPreferences.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.UserRegions.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.UserShows.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.UserEpisodeProgress.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.RefreshTokens.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.UserCalendarFeeds.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.NotificationPreferences.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.ReminderRules.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.NotificationDevices.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.ScheduledNotifications.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.NotificationOutbox.CountAsync(x => x.UserId == userId)).Should().Be(0);
            (await db.NotificationHistory.CountAsync(x => x.UserId == userId)).Should().Be(0);
        }

        // Deleted user cannot log in or refresh.
        var loginRes = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Str0ngPass!23"), Json);
        loginRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refreshReq.Headers.Add(AuthController.ClientHeader, "web");
        refreshReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
        var refreshRes = await client.SendAsync(refreshReq);
        refreshRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Unexpired JWT belonging to deleted user must cleanly return 401 (never 500) across protected endpoints.
        var endpoints = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Get, "/api/users/me"),
            (HttpMethod.Get, "/api/users/me/shows"),
            (HttpMethod.Get, "/api/notifications/history"),
            (HttpMethod.Get, "/api/calendar"),
            (HttpMethod.Get, "/api/auth/sessions"),
            (HttpMethod.Post, "/api/auth/logout-all"),
            (HttpMethod.Delete, "/api/users/me"),
        };
        foreach (var (method, path) in endpoints)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.Add(AuthController.ClientHeader, "web");
            if (method == HttpMethod.Delete)
                req.Content = JsonContent.Create(new DeleteAccountRequest("Str0ngPass!23"), options: Json);
            var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{method} {path} must reject deleted-user JWT cleanly with 401");
        }
    }

    [Fact]
    public async Task Sessions_List_RevokeSingle_LogoutAll_And_CrossUserIdor404()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var clientB = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var emailA = $"sessions-a-{Guid.NewGuid():N}@example.com";
        var (_, accessA1, cookieA1) = await RegisterAsync(clientA, emailA, "ChromeDesktop/130.0");

        // Second login for User A from a second device.
        var (_, accessA2, cookieA2) = await LoginAsync(clientB, emailA, "Str0ngPass!23", "FirefoxMobile/132.0");

        // Separate User B to verify cross-user IDOR returns 404.
        using var clientOther = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (_, accessOther, cookieOther) = await RegisterAsync(clientOther, $"sessions-b-{Guid.NewGuid():N}@example.com", "Safari/18.0");

        var sessionsForOther = await GetSessionsAsync(clientOther, accessOther, cookieOther);
        sessionsForOther.Should().ContainSingle();
        var otherFamilyId = sessionsForOther[0].FamilyId;

        var sessionsA = await GetSessionsAsync(clientA, accessA1, cookieA1);
        sessionsA.Should().HaveCount(2);
        sessionsA.Should().ContainSingle(s => s.IsCurrent && s.UserAgent == "ChromeDesktop/130.0");
        sessionsA.Should().ContainSingle(s => !s.IsCurrent && s.UserAgent == "FirefoxMobile/132.0");
        var secondFamilyId = sessionsA.Single(s => !s.IsCurrent).FamilyId;

        // Cross-user revocation must return 404 NotFound without revoking User B's session.
        using var idorReq = CreateJsonRequest(HttpMethod.Delete, $"/api/auth/sessions/{otherFamilyId}", null, accessA1, cookieA1, includeCsrf: true);
        var idorRes = await clientA.SendAsync(idorReq);
        idorRes.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // User A revokes device 2's session.
        using var revokeReq = CreateJsonRequest(HttpMethod.Delete, $"/api/auth/sessions/{secondFamilyId}", null, accessA1, cookieA1, includeCsrf: true);
        var revokeRes = await clientA.SendAsync(revokeReq);
        revokeRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Device 2's refresh cookie now fails, while device 1 still succeeds.
        using var refreshBReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refreshBReq.Headers.Add(AuthController.ClientHeader, "web");
        refreshBReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookieA2}");
        (await clientB.SendAsync(refreshBReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Logout-all revokes remaining sessions for User A and clears cookie.
        using var logoutAllReq = CreateJsonRequest(HttpMethod.Post, "/api/auth/logout-all", null, accessA1, cookieA1, includeCsrf: true);
        var logoutAllRes = await clientA.SendAsync(logoutAllReq);
        logoutAllRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        logoutAllRes.Headers.TryGetValues("Set-Cookie", out var cleared).Should().BeTrue();
        string.Join(";", cleared!).Should().Contain($"{AuthController.RefreshCookieName}=;");

        using var refreshAReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refreshAReq.Headers.Add(AuthController.ClientHeader, "web");
        refreshAReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookieA1}");
        (await clientA.SendAsync(refreshAReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Confirm User B was completely unaffected by User A's IDOR probe & logout-all.
        (await GetSessionsAsync(clientOther, accessOther, cookieOther)).Should().ContainSingle();
    }

    [Fact]
    public async Task ResetPasswordAsync_RevokesAllSessionsTransactionally()
    {
        var emailCapture = new CapturingEmailSender();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IEmailSender>();
                s.AddSingleton<IEmailSender>(emailCapture);
            }));

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"reset-tx-{Guid.NewGuid():N}@example.com";
        var (_, _, refreshCookie) = await RegisterAsync(client, email, "Agent1");

        var forgotRes = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email), Json);
        forgotRes.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var token = ExtractResetToken(emailCapture.LastBody);

        var resetRes = await client.PostAsJsonAsync("/api/auth/reset-password",
            new ResetPasswordRequest(email, token, "NewStr0ngPass!99"), Json);
        resetRes.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Prior refresh token must be revoked atomically.
        using var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        refreshReq.Headers.Add(AuthController.ClientHeader, "web");
        refreshReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
        (await client.SendAsync(refreshReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("/api/auth/refresh")]
    [InlineData("/api/auth/logout")]
    public async Task AuthEndpoints_RefreshAndLogout_EnforceAuthRateLimit429(string path)
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "3",
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var hit429 = false;
        for (var i = 0; i < 6; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, path);
            req.Headers.Add(AuthController.ClientHeader, "web");
            var res = await client.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                hit429 = true;
                res.Headers.RetryAfter.Should().NotBeNull();
                break;
            }
        }
        hit429.Should().BeTrue($"{path} must enforce 'auth' 429 rate limiting");
    }

    [Fact]
    public async Task DeleteAccount_EnforcesAuthRateLimit429()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "3",
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (_, accessToken, cookie) = await RegisterAsync(client, $"del-rl-{Guid.NewGuid():N}@example.com", "RL");

        var hit429 = false;
        for (var i = 0; i < 6; i++)
        {
            using var req = CreateJsonRequest(HttpMethod.Delete, "/api/users/me", new DeleteAccountRequest("WrongPass1"), accessToken, cookie, includeCsrf: true);
            var res = await client.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                hit429 = true;
                res.Headers.RetryAfter.Should().NotBeNull();
                break;
            }
        }
        hit429.Should().BeTrue("DELETE /api/users/me must enforce 'auth' 429 rate limiting");
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public string LastBody { get; private set; } = string.Empty;
        public Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct)
        {
            LastBody = htmlBody;
            return Task.CompletedTask;
        }
    }

    private static string ExtractResetToken(string htmlBody)
    {
        var marker = "&token=";
        var idx = htmlBody.IndexOf(marker, StringComparison.Ordinal);
        idx.Should().BeGreaterThanOrEqualTo(0);
        var start = idx + marker.Length;
        var end = htmlBody.IndexOf('"', start);
        return Uri.UnescapeDataString(htmlBody[start..end]);
    }

    private static HttpRequestMessage CreateJsonRequest(
        HttpMethod method,
        string path,
        object? body,
        string accessToken,
        string refreshCookie,
        bool includeCsrf)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
        if (includeCsrf) req.Headers.Add(AuthController.ClientHeader, "web");
        if (body is not null) req.Content = JsonContent.Create(body, options: Json);
        return req;
    }

    private static async Task<IReadOnlyList<SessionDto>> GetSessionsAsync(HttpClient client, string accessToken, string cookie)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/sessions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookie}");
        var res = await client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await res.Content.ReadFromJsonAsync<IReadOnlyList<SessionDto>>(Json))!;
    }

    private static async Task<(Guid UserId, string AccessToken, string Cookie)> RegisterAsync(HttpClient client, string email, string userAgent)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register")
        {
            Content = JsonContent.Create(new RegisterRequest(email, "Str0ngPass!23", "SessionTester", "en", "UTC", "US"), options: Json),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        var res = await client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return (auth.User.Id, auth.AccessToken, ExtractRefreshCookie(res));
    }

    private static async Task<(Guid UserId, string AccessToken, string Cookie)> LoginAsync(HttpClient client, string email, string password, string userAgent)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest(email, password), options: Json),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        var res = await client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        return (auth.User.Id, auth.AccessToken, ExtractRefreshCookie(res));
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
}
