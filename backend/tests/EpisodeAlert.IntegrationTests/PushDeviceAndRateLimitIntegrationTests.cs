using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class PushDeviceAndRateLimitIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string ValidP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U";
    private const string ValidAuth = "tBHItJI5svbpez7KI4CCXg";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task RegisterDevice_ValidatesWebPushKeys_EnforcesDeviceCap_AndHandlesConcurrentSameEndpoint()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:NotificationsDevicesPermitPerMinute"] = "100",
        });
        using var client = factory.CreateClient();
        await RegisterAsync(client, $"td018-cap-{Guid.NewGuid():N}@example.com");

        // 1. Invalid key bytes -> 400 validation_failed.
        var badKeyRes = await client.PostAsJsonAsync("/api/notifications/devices",
            new RegisterDeviceRequest(DeviceType.WebPush, "https://push.example.test/bad-key",
                new PushKeysDto("not-a-valid-p256dh-key", "bad-auth"), "TestUA"), Json);
        badKeyRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 2. Register up to MaxDevicesPerUser (20) -> 201 Created; 21st -> 409 device_limit_reached.
        for (var i = 0; i < NotificationDevice.MaxDevicesPerUser; i++)
        {
            var res = await client.PostAsJsonAsync("/api/notifications/devices",
                new RegisterDeviceRequest(DeviceType.WebPush, $"https://push.example.test/cap/{Guid.NewGuid():N}/{i}",
                    new PushKeysDto(ValidP256dh, ValidAuth), $"UA/{i}"), Json);
            res.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var overflowRes = await client.PostAsJsonAsync("/api/notifications/devices",
            new RegisterDeviceRequest(DeviceType.WebPush, $"https://push.example.test/cap/overflow-{Guid.NewGuid():N}",
                new PushKeysDto(ValidP256dh, ValidAuth), "UA/overflow"), Json);
        overflowRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var overflowBody = await overflowRes.Content.ReadAsStringAsync();
        overflowBody.Should().Contain("device_limit_reached");

        // 3. Concurrent registration of the exact same new endpoint for another user does not 500.
        using var client2 = factory.CreateClient();
        await RegisterAsync(client2, $"td018-conc-{Guid.NewGuid():N}@example.com");
        var sharedEndpoint = $"https://push.example.test/concurrent/{Guid.NewGuid():N}";
        using var barrier = new Barrier(4);
        var tasks = Enumerable.Range(0, 4).Select(idx => Task.Run(async () =>
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            return await client2.PostAsJsonAsync("/api/notifications/devices",
                new RegisterDeviceRequest(DeviceType.WebPush, sharedEndpoint,
                    new PushKeysDto(ValidP256dh, ValidAuth), $"ConcurrentUA/{idx}"), Json);
        })).ToArray();

        var responses = await Task.WhenAll(tasks);
        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.NotificationDevices.CountAsync(d => d.PushEndpoint == sharedEndpoint)).Should().Be(1);
    }

    [Fact]
    public async Task HighCostEndpoints_EnforcePerUserRateLimits_With429AndRetryAfter()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:NotificationsTestPermitPerMinute"] = "2",
            ["RateLimiting:NotificationsDevicesPermitPerMinute"] = "2",
            ["RateLimiting:ShowsImportPermitPerMinute"] = "2",
        });

        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        await RegisterAsync(clientA, $"td018-rl-a-{Guid.NewGuid():N}@example.com");
        await RegisterAsync(clientB, $"td018-rl-b-{Guid.NewGuid():N}@example.com");

        // 1. POST /api/notifications/test
        (await clientA.PostAsync("/api/notifications/test", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await clientA.PostAsync("/api/notifications/test", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var testLimited = await clientA.PostAsync("/api/notifications/test", null);
        await AssertRateLimitedAsync(testLimited);
        // User B has an independent per-user partition.
        (await clientB.PostAsync("/api/notifications/test", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        // 2. POST /api/notifications/devices
        for (var i = 0; i < 2; i++)
        {
            var res = await clientA.PostAsJsonAsync("/api/notifications/devices",
                new RegisterDeviceRequest(DeviceType.WebPush, $"https://push.example.test/rl/{Guid.NewGuid():N}/{i}",
                    new PushKeysDto(ValidP256dh, ValidAuth), "RL"), Json);
            res.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        var deviceLimited = await clientA.PostAsJsonAsync("/api/notifications/devices",
            new RegisterDeviceRequest(DeviceType.WebPush, $"https://push.example.test/rl/{Guid.NewGuid():N}/3",
                new PushKeysDto(ValidP256dh, ValidAuth), "RL"), Json);
        await AssertRateLimitedAsync(deviceLimited);
        var userBDevice = await clientB.PostAsJsonAsync("/api/notifications/devices",
            new RegisterDeviceRequest(DeviceType.WebPush, $"https://push.example.test/rl-b/{Guid.NewGuid():N}",
                new PushKeysDto(ValidP256dh, ValidAuth), "RL"), Json);
        userBDevice.StatusCode.Should().Be(HttpStatusCode.Created);

        // 3. POST /api/shows/import
        (await clientA.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await clientA.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        var importLimited = await clientA.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json);
        await AssertRateLimitedAsync(importLimited);
        (await clientB.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task AssertRateLimitedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        response.Headers.TryGetValues("Retry-After", out var values).Should().BeTrue();
        values!.Should().Contain("60");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("rate_limited");
    }

    private static async Task RegisterAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass!23", "RateLimitTester", "en", "UTC", "US"),
            Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
    }
}
