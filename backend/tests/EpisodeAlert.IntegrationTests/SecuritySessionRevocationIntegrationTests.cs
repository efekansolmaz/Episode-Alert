using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;

namespace EpisodeAlert.IntegrationTests;

public sealed class SecuritySessionRevocationIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string SigningKey = "integration-test-jwt-signing-key-32-chars-minimum!";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private static Dictionary<string, string?> HighAuthLimitOverrides => new()
    {
        ["RateLimiting:AuthPermitPerMinute"] = "500",
    };

    [Fact]
    public async Task PriorAccessToken_IsImmediatelyRejected401_AfterLogout_SingleSessionRevoke_LogoutAll_ResetPassword_And_ChangePassword()
    {
        var emailCapture = new CapturingEmailSender();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IEmailSender>();
                s.AddSingleton<IEmailSender>(emailCapture);
            }));

        using var client1 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var client2 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var client3 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"jwt-revoke-{Guid.NewGuid():N}@example.com";
        var (_, access1, cookie1) = await RegisterAsync(client1, email, "Device1");
        var (_, access2, cookie2) = await LoginAsync(client2, email, "Str0ngPass!23", "Device2");
        var (_, access3, _) = await LoginAsync(client3, email, "Str0ngPass!23", "Device3");

        (await CallProfileAsync(client1, access1)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CallProfileAsync(client2, access2)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CallProfileAsync(client3, access3)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 1. Single-device logout revokes only device 4's access token immediately; devices 1 & 2 keep working.
        using var client4 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (_, access4, cookie4) = await LoginAsync(client4, email, "Str0ngPass!23", "Device4");
        (await CallProfileAsync(client4, access4)).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var logoutReq = CreateCsrfPost("/api/auth/logout", cookie4))
        {
            (await client4.SendAsync(logoutReq)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await CallProfileAsync(client4, access4)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await CallProfileAsync(client1, access1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. DELETE /api/auth/sessions/{familyId} revokes device 2's access token immediately while keeping device 1 valid.
        var sessions = await GetSessionsAsync(client1, access1, cookie1);
        var device2Family = sessions.Single(s => s.UserAgent == "Device2").FamilyId;
        using (var revokeReq = CreateAuthorizedJsonRequest(HttpMethod.Delete, $"/api/auth/sessions/{device2Family}", null, access1, cookie1))
        {
            (await client1.SendAsync(revokeReq)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await CallProfileAsync(client2, access2)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await CallProfileAsync(client1, access1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. POST /api/auth/logout-all revokes device 1 & device 3 immediately.
        using (var logoutAllReq = CreateAuthorizedJsonRequest(HttpMethod.Post, "/api/auth/logout-all", null, access1, cookie1))
        {
            (await client1.SendAsync(logoutAllReq)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await CallProfileAsync(client1, access1)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await CallProfileAsync(client3, access3)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 4. Fresh login after logout-all works, and reset-password invalidates that new access token too.
        var (_, accessAfterLogoutAll, cookieAfterLogoutAll) = await LoginAsync(client1, email, "Str0ngPass!23", "Device1B");
        (await CallProfileAsync(client1, accessAfterLogoutAll)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client1.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email), Json))
            .StatusCode.Should().Be(HttpStatusCode.Accepted);
        var resetToken = ExtractResetToken(emailCapture.LastBody);
        (await client1.PostAsJsonAsync("/api/auth/reset-password",
                new ResetPasswordRequest(email, resetToken, "ResetPass!456"), Json))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await CallProfileAsync(client1, accessAfterLogoutAll)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using (var refreshAfterReset = CreateRefreshRequest(cookieAfterLogoutAll))
        {
            (await client1.SendAsync(refreshAfterReset)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // 5. Login on two devices after reset; change-password invalidates ALL prior access tokens,
        //    revokes the other device's refresh token, and lets caller refresh with its rotated cookie.
        var (_, accessPreChange1, cookiePreChange1) = await LoginAsync(client1, email, "ResetPass!456", "Caller");
        var (_, accessPreChange2, cookiePreChange2) = await LoginAsync(client2, email, "ResetPass!456", "OtherDevice");

        using var changeReq = CreateAuthorizedJsonRequest(
            HttpMethod.Post,
            "/api/auth/change-password",
            new ChangePasswordRequest("ResetPass!456", "ChangedPass!789"),
            accessPreChange1,
            cookiePreChange1);
        var changeRes = await client1.SendAsync(changeReq);
        changeRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var rotatedCookie = ExtractRefreshCookie(changeRes);

        (await CallProfileAsync(client1, accessPreChange1)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await CallProfileAsync(client2, accessPreChange2)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using (var otherRefreshReq = CreateRefreshRequest(cookiePreChange2))
        {
            (await client2.SendAsync(otherRefreshReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        using (var oldCallerRefreshReq = CreateRefreshRequest(cookiePreChange1))
        {
            (await client1.SendAsync(oldCallerRefreshReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var callerRefreshReq = CreateRefreshRequest(rotatedCookie);
        var callerRefreshRes = await client1.SendAsync(callerRefreshReq);
        callerRefreshRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshedAuth = (await callerRefreshRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        (await CallProfileAsync(client1, refreshedAuth.AccessToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DirectSecurityStampUpdate_RejectsOldAccessAndRefreshTokens_AndRevokesFamily()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"stamp-rotate-{Guid.NewGuid():N}@example.com";
        var (userId, accessToken, refreshCookie) = await RegisterAsync(client, email, "Agent1");
        (await CallProfileAsync(client, accessToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Rotate User.SecurityStamp directly via UserManager (without touching RefreshTokens rows).
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByIdAsync(userId.ToString());
            user.Should().NotBeNull();
            (await users.UpdateSecurityStampAsync(user!)).Succeeded.Should().BeTrue();
        }

        // Old JWT is immediately rejected at OnTokenValidated, AND old refresh token cannot mint a new access token.
        (await CallProfileAsync(client, accessToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var refreshReq = CreateRefreshRequest(refreshCookie);
        (await client.SendAsync(refreshReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tokens = await db.RefreshTokens.AsNoTracking().Where(t => t.UserId == userId).ToListAsync();
            tokens.Should().NotBeEmpty();
            tokens.Should().OnlyContain(t => t.RevokedAt != null, "security stamp mismatch must revoke the entire token family");
        }
    }

    [Fact]
    public async Task Concurrent_RefreshAsync_And_LogoutAllAsync_NeverLeavesSurvivingOldFamily()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);

        for (var i = 0; i < 5; i++)
        {
            using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterAsync(
                setupClient, $"race-logoutall-{i}-{Guid.NewGuid():N}@example.com", "RaceDevice");

            using var barrier = new CountdownEvent(2);
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var refreshTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateRefreshRequest(refreshCookie);
                barrier.Signal();
                await go.Task;
                using var res = await c.SendAsync(req);
                string? mintedCookie = res.StatusCode == HttpStatusCode.OK ? ExtractRefreshCookie(res) : null;
                return (res.StatusCode, mintedCookie);
            });

            var logoutAllTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateAuthorizedJsonRequest(HttpMethod.Post, "/api/auth/logout-all", null, accessToken, refreshCookie);
                barrier.Signal();
                await go.Task;
                using var res = await c.SendAsync(req);
                return res.StatusCode;
            });

            barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            go.SetResult();
            var refreshResult = await refreshTask;
            var logoutStatus = await logoutAllTask;

            logoutStatus.Should().Be(HttpStatusCode.NoContent);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var activeTokens = await db.RefreshTokens.AsNoTracking()
                    .Where(t => t.UserId == userId && t.RevokedAt == null)
                    .ToListAsync();
                activeTokens.Should().BeEmpty("logout-all race with refresh must never leave an active token");
            }

            if (refreshResult.mintedCookie is not null)
            {
                using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var replayReq = CreateRefreshRequest(refreshResult.mintedCookie);
                (await replayClient.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
        }
    }

    [Fact]
    public async Task Concurrent_RefreshAsync_And_ResetPasswordAsync_NeverLeavesSurvivingOldFamily()
    {
        var emailCapture = new CapturingEmailSender();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IEmailSender>();
                s.AddSingleton<IEmailSender>(emailCapture);
            }));

        for (var i = 0; i < 5; i++)
        {
            using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var email = $"race-reset-{i}-{Guid.NewGuid():N}@example.com";
            var (userId, _, refreshCookie) = await RegisterAsync(setupClient, email, "RaceResetDevice");

            (await setupClient.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email), Json))
                .StatusCode.Should().Be(HttpStatusCode.Accepted);
            var resetToken = ExtractResetToken(emailCapture.LastBody);

            using var barrier = new CountdownEvent(2);
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var refreshTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateRefreshRequest(refreshCookie);
                barrier.Signal();
                await go.Task;
                using var res = await c.SendAsync(req);
                string? mintedCookie = res.StatusCode == HttpStatusCode.OK ? ExtractRefreshCookie(res) : null;
                return (res.StatusCode, mintedCookie);
            });

            var resetTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                barrier.Signal();
                await go.Task;
                using var res = await c.PostAsJsonAsync(
                    "/api/auth/reset-password",
                    new ResetPasswordRequest(email, resetToken, "NewRacePass!999"),
                    Json);
                return res.StatusCode;
            });

            barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            go.SetResult();
            var refreshResult = await refreshTask;
            var resetStatus = await resetTask;

            resetStatus.Should().Be(HttpStatusCode.NoContent);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var activeTokens = await db.RefreshTokens.AsNoTracking()
                    .Where(t => t.UserId == userId && t.RevokedAt == null)
                    .ToListAsync();
                activeTokens.Should().BeEmpty("reset-password race with refresh must never leave an active token");
            }

            if (refreshResult.mintedCookie is not null)
            {
                using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var replayReq = CreateRefreshRequest(refreshResult.mintedCookie);
                (await replayClient.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
        }
    }

    [Fact]
    public async Task Concurrent_RefreshAsync_And_ChangePasswordAsync_NeverLeavesSurvivingOldFamily()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);

        for (var i = 0; i < 5; i++)
        {
            using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var email = $"race-chpw-{i}-{Guid.NewGuid():N}@example.com";
            var (userId, callerAccess, callerCookie) = await RegisterAsync(setupClient, email, "CallerDevice");
            var (_, _, attackerCookie) = await LoginAsync(setupClient, email, "Str0ngPass!23", "OldDevice");

            Guid oldFamilyId;
            using (var setupScope = factory.Services.CreateScope())
            {
                var db = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var attackerHash = AuthService.Hash(attackerCookie);
                oldFamilyId = await db.RefreshTokens.AsNoTracking()
                    .Where(t => t.TokenHash == attackerHash)
                    .Select(t => t.FamilyId)
                    .FirstAsync();
            }

            using var barrier = new CountdownEvent(2);
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var oldRefreshTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateRefreshRequest(attackerCookie);
                barrier.Signal();
                await go.Task;
                using var res = await c.SendAsync(req);
                string? mintedCookie = res.StatusCode == HttpStatusCode.OK ? ExtractRefreshCookie(res) : null;
                return (res.StatusCode, mintedCookie);
            });

            var changePwTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateAuthorizedJsonRequest(
                    HttpMethod.Post,
                    "/api/auth/change-password",
                    new ChangePasswordRequest("Str0ngPass!23", "ChangedRace!456"),
                    callerAccess,
                    callerCookie);
                barrier.Signal();
                await go.Task;
                using var res = await c.SendAsync(req);
                res.StatusCode.Should().Be(HttpStatusCode.NoContent);
                return ExtractRefreshCookie(res);
            });

            barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            go.SetResult();
            var oldRefreshResult = await oldRefreshTask;
            var newCallerCookie = await changePwTask;

            using (var verifyScope = factory.Services.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var userStamp = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstAsync();
                var activeTokens = await db.RefreshTokens.AsNoTracking()
                    .Where(t => t.UserId == userId && t.RevokedAt == null)
                    .ToListAsync();

                activeTokens.Should().ContainSingle("only the caller's newly issued session from change-password may remain active");
                activeTokens[0].FamilyId.Should().NotBe(oldFamilyId);
                activeTokens[0].SecurityStamp.Should().Be(userStamp);
                activeTokens[0].TokenHash.Should().Be(AuthService.Hash(newCallerCookie));
            }

            if (oldRefreshResult.mintedCookie is not null)
            {
                using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var replayReq = CreateRefreshRequest(oldRefreshResult.mintedCookie);
                (await replayClient.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
        }
    }

    [Fact]
    public async Task ChangePassword_WithoutClientHeader_Returns403_And_AuthResponsesIncludeNoStore()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"csrf-chpw-{Guid.NewGuid():N}@example.com";
        var (_, accessToken, cookie) = await RegisterAsync(client, email, "Agent1");

        // Verify login sets Cache-Control: no-store
        using var loginRes = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "Str0ngPass!23"), Json);
        loginRes.StatusCode.Should().Be(HttpStatusCode.OK);
        loginRes.Headers.CacheControl?.NoStore.Should().BeTrue();

        // Missing X-EpisodeAlert-Client -> 403 Forbidden
        using var missingCsrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/change-password")
        {
            Content = JsonContent.Create(new ChangePasswordRequest("Str0ngPass!23", "Updated!123"), options: Json),
        };
        missingCsrfReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        missingCsrfReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookie}");
        (await client.SendAsync(missingCsrfReq)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // With X-EpisodeAlert-Client: web -> 204 & Cache-Control: no-store
        using var validReq = CreateAuthorizedJsonRequest(
            HttpMethod.Post,
            "/api/auth/change-password",
            new ChangePasswordRequest("Str0ngPass!23", "Updated!123"),
            accessToken,
            cookie);
        var validRes = await client.SendAsync(validReq);
        validRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        validRes.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task JwtValidation_RejectsMissingExp_AndFutureNotBefore()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"jwt-lifetime-{Guid.NewGuid():N}@example.com";
        var (userId, _, refreshCookie) = await RegisterAsync(client, email, "Agent1");

        Guid familyId;
        string securityStamp;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hash = AuthService.Hash(refreshCookie);
            familyId = await db.RefreshTokens.AsNoTracking().Where(t => t.TokenHash == hash).Select(t => t.FamilyId).FirstAsync();
            securityStamp = (await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstAsync())!;
        }

        var creds = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, email),
            new Claim(AuthService.FamilyIdClaim, familyId.ToString()),
            new Claim(AuthService.SecurityStampClaim, securityStamp),
        };

        var handler = new JwtSecurityTokenHandler();

        // Token without `exp` must be rejected cleanly by LifetimeValidator.
        var noExpToken = handler.WriteToken(new JwtSecurityToken("episodealert", "episodealert", claims, notBefore: null, expires: null, signingCredentials: creds));
        (await CallProfileAsync(client, noExpToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Token whose `nbf` is 10 minutes in the future must be rejected.
        var futureStart = DateTime.UtcNow.AddMinutes(10);
        var futureNbfToken = handler.WriteToken(new JwtSecurityToken("episodealert", "episodealert", claims, notBefore: futureStart, expires: futureStart.AddMinutes(15), signingCredentials: creds));
        (await CallProfileAsync(client, futureNbfToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Migration_AddRefreshTokenSecurityStamp_BackfillsActiveRows_AndPreservesSessions_OnRealPostgres()
    {
        if (!postgres.ConnectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var pg = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("episodealert_mig_test")
            .WithUsername("episodealert")
            .WithPassword("testpass")
            .Build();
        await pg.StartAsync();
        var connStr = pg.GetConnectionString();

        const string prevMigration = "20261123122547_AddUserCalendarFeeds";
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connStr, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;

        var userId = Guid.CreateVersion7();
        var stamp = "PREMIGRATIONSTAMP123456";
        var activeRaw = "pre-migration-active-refresh-token-value-123";
        var revokedRaw = "pre-migration-revoked-refresh-token-value-456";
        var now = DateTimeOffset.UtcNow;

        // Migrate schema to the prior migration and insert pre-migration rows (active + revoked).
        await using (var dbBefore = new AppDbContext(opts))
        {
            var migrator = dbBefore.GetService<IMigrator>();
            await migrator.MigrateAsync(prevMigration);

            await dbBefore.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO users (id, display_name, created_at, updated_at, user_name, normalized_user_name, email, normalized_email, email_confirmed, security_stamp, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count)
                VALUES ({userId}, 'Migrated User', {now}, {now}, 'mig@example.com', 'MIG@EXAMPLE.COM', 'mig@example.com', 'MIG@EXAMPLE.COM', true, {stamp}, false, false, true, 0);
                """);
            await dbBefore.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO user_preferences (user_id, language, time_zone, default_country_code, theme, quiet_hours_enabled, quiet_hours_start, quiet_hours_end, updated_at)
                VALUES ({userId}, 'en', 'UTC', 'US', 'dark', false, '22:00', '08:00', {now});
                """);
            await dbBefore.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO refresh_tokens (id, user_id, token_hash, family_id, created_at, expires_at, revoked_at)
                VALUES ({Guid.NewGuid()}, {userId}, {AuthService.Hash(activeRaw)}, {Guid.NewGuid()}, {now}, {now.AddDays(30)}, NULL),
                       ({Guid.NewGuid()}, {userId}, {AuthService.Hash(revokedRaw)}, {Guid.NewGuid()}, {now}, {now.AddDays(30)}, {now});
                """);
        }

        // Migrate forward to latest (including 20261203122344_AddRefreshTokenSecurityStamp).
        await using (var dbAfter = new AppDbContext(opts))
        {
            await dbAfter.Database.MigrateAsync();
            dbAfter.Database.HasPendingModelChanges().Should().BeFalse();

            var activeToken = await dbAfter.RefreshTokens.AsNoTracking()
                .FirstAsync(t => t.TokenHash == AuthService.Hash(activeRaw));
            activeToken.SecurityStamp.Should().Be(stamp, "active pre-existing refresh tokens must be backfilled with users.security_stamp");

            var revokedToken = await dbAfter.RefreshTokens.AsNoTracking()
                .FirstAsync(t => t.TokenHash == AuthService.Hash(revokedRaw));
            revokedToken.SecurityStamp.Should().BeNull("already-revoked tokens do not get backfilled");
        }

        // Point API factory at the upgraded DB and prove the pre-existing active session can refresh cleanly.
        await using var apiFactory = new EpisodeAlertApiFactory(connStr, HighAuthLimitOverrides);
        using var client = apiFactory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var refreshReq = CreateRefreshRequest(activeRaw);
        var refreshRes = await client.SendAsync(refreshReq);
        refreshRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var auth = (await refreshRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        (await CallProfileAsync(client, auth.AccessToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> CallProfileAsync(HttpClient client, string accessToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/sessions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(req);
    }

    private static async Task<(Guid UserId, string AccessToken, string Cookie)> RegisterAsync(HttpClient client, string email, string userAgent)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register")
        {
            Content = JsonContent.Create(new RegisterRequest(email, "Str0ngPass!23", "Session Test", "en", "UTC", "US"), options: Json),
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

    private static async Task<List<SessionDto>> GetSessionsAsync(HttpClient client, string accessToken, string cookie)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/sessions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookie}");
        var res = await client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await res.Content.ReadFromJsonAsync<List<SessionDto>>(Json))!;
    }

    private static HttpRequestMessage CreateCsrfPost(string path, string cookie3OrEmpty)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path);
        req.Headers.Add(AuthController.ClientHeader, "web");
        if (!string.IsNullOrEmpty(cookie3OrEmpty))
            req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookie3OrEmpty}");
        return req;
    }

    private static HttpRequestMessage CreateAuthorizedJsonRequest(HttpMethod method, string path, object? body, string accessToken, string cookie)
    {
        var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = JsonContent.Create(body, options: Json);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={cookie}");
        return req;
    }

    private static HttpRequestMessage CreateRefreshRequest(string refreshCookie)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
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

    private static string ExtractResetToken(string htmlBody)
    {
        var m = Regex.Match(htmlBody, "token=([^&\"<]+)");
        m.Success.Should().BeTrue("forgot-password email body must include reset token");
        return Uri.UnescapeDataString(m.Groups[1].Value);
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
}
