using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed partial class MilestoneM23IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task Auth_RefreshToken_Rotation_And_Reuse_Revokes_Entire_Token_Family_And_Enforces_Csrf_Header()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        // Disable automatic cookie jar so we can replay the old rotated cookie explicitly.
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"m23-reuse-{Guid.NewGuid():N}@example.com";
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "ReuseTester", "en", "UTC", "US"), Json);
        regRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var r1 = ExtractRefreshCookie(regRes);

        // Missing CSRF client header must be rejected with 403 Forbidden.
        using (var noHeaderReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh"))
        {
            noHeaderReq.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={r1}");
            var forbidden = await client.SendAsync(noHeaderReq);
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // First valid rotation: R1 -> R2.
        var rot1 = await SendRefreshAsync(client, r1);
        rot1.StatusCode.Should().Be(HttpStatusCode.OK);
        var r2 = ExtractRefreshCookie(rot1);
        r2.Should().NotBe(r1);

        // Replay of already-rotated R1 must fail with 401 and revoke the entire family (including R2).
        var replay = await SendRefreshAsync(client, r1);
        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Previously valid R2 in the same family must now also fail with 401.
        var afterRevoke = await SendRefreshAsync(client, r2);
        afterRevoke.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Auth_Eight_Failed_Logins_Lock_Out_Account_Even_With_Valid_Password()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();

        var email = $"m23-lockout-{Guid.NewGuid():N}@example.com";
        const string password = "SecurePassword123";
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, password, "LockoutTester", "en", "UTC", "US"), Json);
        regRes.StatusCode.Should().Be(HttpStatusCode.Created);

        // 8 consecutive wrong password attempts trigger ASP.NET Identity lockout (MaxFailedAccessAttempts = 8).
        for (var i = 0; i < 8; i++)
        {
            var bad = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "WrongPassword999"), Json);
            bad.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // 9th attempt with the CORRECT password must still be rejected while locked out.
        var lockedOut = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password), Json);
        lockedOut.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Email == email);
        user.LockoutEnd.Should().NotBeNull();
        user.LockoutEnd!.Value.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Auth_PasswordReset_Revokes_All_Active_Refresh_Sessions_And_Avoids_Email_Enumeration()
    {
        var emailSender = new CapturingEmailSender();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString)
            .WithWebHostBuilder(b => b.ConfigureServices(s =>
            {
                s.RemoveAll<IEmailSender>();
                s.AddSingleton<IEmailSender>(emailSender);
            }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"m23-reset-{Guid.NewGuid():N}@example.com";
        const string oldPassword = "OldPassword123";
        const string newPassword = "NewPassword456";

        // Register (session family 1 -> R1) and Login (session family 2 -> R2).
        var regRes = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, oldPassword, "ResetTester", "en", "UTC", "US"), Json);
        regRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var r1 = ExtractRefreshCookie(regRes);

        var loginRes = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, oldPassword), Json);
        loginRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var r2 = ExtractRefreshCookie(loginRes);

        // Unknown email still returns 202 Accepted (no account enumeration) and sends no email.
        var unknownForgot = await client.PostAsJsonAsync("/api/auth/forgot-password",
            new ForgotPasswordRequest($"nobody-{Guid.NewGuid():N}@example.com"), Json);
        unknownForgot.StatusCode.Should().Be(HttpStatusCode.Accepted);
        emailSender.Sent.Should().BeEmpty();

        // Known email returns 202 Accepted and sends reset link with token.
        var forgot = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email), Json);
        forgot.StatusCode.Should().Be(HttpStatusCode.Accepted);
        emailSender.Sent.Should().ContainSingle();

        var match = ResetTokenRegex().Match(emailSender.Sent[0].HtmlBody);
        match.Success.Should().BeTrue("reset email must contain URL-encoded token parameter");
        var resetToken = Uri.UnescapeDataString(match.Groups[1].Value);

        // Invalid token returns 400 BadRequest.
        var badReset = await client.PostAsJsonAsync("/api/auth/reset-password",
            new ResetPasswordRequest(email, "not-a-valid-token", newPassword), Json);
        badReset.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Valid reset succeeds (204) and revokes ALL active refresh token families.
        var okReset = await client.PostAsJsonAsync("/api/auth/reset-password",
            new ResetPasswordRequest(email, resetToken, newPassword), Json);
        okReset.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await SendRefreshAsync(client, r1)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendRefreshAsync(client, r2)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Old password fails; new password succeeds.
        (await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, oldPassword), Json))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, newPassword), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Provider_Tmdb_And_TvMaze_Import_Deduplicates_Via_Imdb_And_Handles_Invalid_SourceKey()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();

        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"m23-prov-{Guid.NewGuid():N}@example.com", "SecurePass123", "ProvUser", "en", "UTC", "US"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // Import via TMDB fixture (tmdb:800001 shares IMDb tt9000010 with tvmaze:900001).
        var fromTmdb = await (await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tmdb:800001"), Json))
            .Content.ReadFromJsonAsync<ImportShowResponse>(Json);
        fromTmdb.Should().NotBeNull();

        // Importing via TVmaze must resolve to the exact same internal ShowId (no duplicate show).
        var fromTvMaze = await (await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json))
            .Content.ReadFromJsonAsync<ImportShowResponse>(Json);
        fromTvMaze!.Id.Should().Be(fromTmdb!.Id);

        // Verify both external IDs are attached to the single internal show.
        var detail = await (await client.GetAsync($"/api/shows/{fromTmdb.Id}"))
            .Content.ReadFromJsonAsync<ShowDetailDto>(Json);
        detail!.ExternalIds.Select(e => e.Provider).Should().Contain(["tmdb", "tvmaze", "imdb"]);

        // Invalid source key returns 400 BadRequest.
        var invalidImport = await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("not-a-valid-key"), Json);
        invalidImport.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Swagger_OpenApi_Document_Is_Accessible_At_Documented_Path()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();

        var res = await client.GetAsync("/swagger/v1/swagger.json");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("\"openapi\"");
        body.Should().Contain("EpisodeAlert API");
    }

    private static string ExtractRefreshCookie(HttpResponseMessage response)
    {
        response.Headers.TryGetValues("Set-Cookie", out var cookies).Should().BeTrue();
        var raw = cookies!.First(c => c.StartsWith($"{AuthController.RefreshCookieName}=", StringComparison.Ordinal));
        var valuePart = raw.Split(';', 2)[0];
        return valuePart[(AuthController.RefreshCookieName.Length + 1)..];
    }

    private static Task<HttpResponseMessage> SendRefreshAsync(HttpClient client, string refreshToken)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshToken}");
        return client.SendAsync(req);
    }

    private sealed class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string HtmlBody)> Sent { get; } = [];

        public Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct)
        {
            Sent.Add((to, subject, htmlBody));
            return Task.CompletedTask;
        }
    }

    [GeneratedRegex(@"token=([^""&]+)")]
    private static partial Regex ResetTokenRegex();
}
