using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class NotificationSettingsIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task History_UnreadOnlyTypePagination_And_ReadMutations_WorkEndToEndOnPostgres()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userAId = await RegisterAsync(clientA, $"notif-a-{Guid.NewGuid():N}@example.com");
        var userBId = await RegisterAsync(clientB, $"notif-b-{Guid.NewGuid():N}@example.com");

        Guid unreadTest1Id;
        Guid userBEntryId;
        string expectedTie1Title;
        string expectedTie2Title;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var unreadTest1 = MakeHistory(userAId, NotificationType.Test, NotificationChannel.InApp, now.AddMinutes(-1), readAt: null, "Unread Test 1");
            var unreadTest2 = MakeHistory(userAId, NotificationType.Test, NotificationChannel.InApp, now.AddMinutes(-2), readAt: null, "Unread Test 2");
            var tieA = MakeHistory(userAId, NotificationType.Test, NotificationChannel.InApp, now.AddMinutes(-5), readAt: null, "Tie Alpha");
            var tieB = MakeHistory(userAId, NotificationType.Test, NotificationChannel.InApp, now.AddMinutes(-5), readAt: null, "Tie Beta");
            var readTest = MakeHistory(userAId, NotificationType.Test, NotificationChannel.InApp, now.AddMinutes(-3), readAt: now.AddMinutes(-1), "Read Test");
            var unreadAired = MakeHistory(userAId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-4), readAt: null, "Unread Aired");
            var webPushOnly = MakeHistory(userAId, NotificationType.Aired, NotificationChannel.WebPush, now, readAt: null, "WebPush Row");
            var otherUser = MakeHistory(userBId, NotificationType.Test, NotificationChannel.InApp, now, readAt: null, "User B Row");

            db.NotificationHistory.AddRange(unreadTest1, unreadTest2, tieA, tieB, readTest, unreadAired, webPushOnly, otherUser);
            await db.SaveChangesAsync();

            unreadTest1Id = unreadTest1.Id;
            userBEntryId = otherUser.Id;
            (expectedTie1Title, expectedTie2Title) = tieA.Id.CompareTo(tieB.Id) > 0
                ? (tieA.Title, tieB.Title)
                : (tieB.Title, tieA.Title);
        }

        // All InApp rows vs unreadOnly=true.
        var allHistory = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?page=1&pageSize=20", Json))!;
        allHistory.TotalCount.Should().Be(6);

        var unreadAll = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?unreadOnly=true&page=1&pageSize=20", Json))!;
        unreadAll.TotalCount.Should().Be(5);
        unreadAll.Items.Should().OnlyContain(h => h.ReadAt == null);

        // Combined type=test & unreadOnly=true with page=1..4 (proves Id tie-breaker ordering on identical SentAt).
        var testUnreadPage1 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?type=test&unreadOnly=true&page=1&pageSize=1", Json))!;
        testUnreadPage1.TotalCount.Should().Be(4);
        testUnreadPage1.TotalPages.Should().Be(4);
        testUnreadPage1.Items.Should().ContainSingle(h => h.Title == "Unread Test 1");

        var testUnreadPage2 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?type=test&unreadOnly=true&page=2&pageSize=1", Json))!;
        testUnreadPage2.TotalCount.Should().Be(4);
        testUnreadPage2.Items.Should().ContainSingle(h => h.Title == "Unread Test 2");

        var testUnreadPage3 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?type=test&unreadOnly=true&page=3&pageSize=1", Json))!;
        testUnreadPage3.Items.Should().ContainSingle(h => h.Title == expectedTie1Title);

        var testUnreadPage4 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?type=test&unreadOnly=true&page=4&pageSize=1", Json))!;
        testUnreadPage4.Items.Should().ContainSingle(h => h.Title == expectedTie2Title);

        // Cross-user IDOR check on MarkRead -> 404.
        var idorMark = await clientA.PostAsync($"/api/notifications/history/{userBEntryId}/read", null);
        idorMark.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Marking unreadTest1 read excludes it from subsequent unreadOnly=true queries.
        var markOne = await clientA.PostAsync($"/api/notifications/history/{unreadTest1Id}/read", null);
        markOne.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterMarkOne = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?type=test&unreadOnly=true&page=1&pageSize=20", Json))!;
        afterMarkOne.Items.Select(h => h.Title).Should().Equal("Unread Test 2", expectedTie1Title, expectedTie2Title);

        // Read-all is idempotent and resets unread-count to 0 for User A only.
        var readAll1 = await clientA.PostAsync("/api/notifications/history/read-all", null);
        readAll1.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var readAll2 = await clientA.PostAsync("/api/notifications/history/read-all", null);
        readAll2.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var unreadAfterAll = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?unreadOnly=true&page=1&pageSize=20", Json))!;
        unreadAfterAll.TotalCount.Should().Be(0);

        var countA = (await clientA.GetFromJsonAsync<CountDto>("/api/notifications/unread-count", Json))!;
        countA.Count.Should().Be(0);

        var countB = (await clientB.GetFromJsonAsync<CountDto>("/api/notifications/unread-count", Json))!;
        countB.Count.Should().Be(1);
    }

    [Fact]
    public async Task Devices_RegisterDeleteAndCrossUserIdor_EnforceOwnership()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        await RegisterAsync(clientA, $"dev-a-{Guid.NewGuid():N}@example.com");
        await RegisterAsync(clientB, $"dev-b-{Guid.NewGuid():N}@example.com");

        var createRes = await clientA.PostAsJsonAsync(
            "/api/notifications/devices",
            new RegisterDeviceRequest(
                DeviceType.WebPush,
                $"https://push.example.test/sub/{Guid.NewGuid():N}",
                new PushKeysDto(
                    "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                    "tBHItJI5svbpez7KI4CCXg"),
                "IntegrationBrowser/1.0"),
            Json);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var device = (await createRes.Content.ReadFromJsonAsync<DeviceDto>(Json))!;

        var listA = (await clientA.GetFromJsonAsync<List<DeviceDto>>("/api/notifications/devices", Json))!;
        listA.Should().ContainSingle(d => d.Id == device.Id && d.UserAgent == "IntegrationBrowser/1.0");

        // Another user cannot delete User A's push device -> 404.
        var idorDelete = await clientB.DeleteAsync($"/api/notifications/devices/{device.Id}");
        idorDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var delA = await clientA.DeleteAsync($"/api/notifications/devices/{device.Id}");
        delA.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listAfter = (await clientA.GetFromJsonAsync<List<DeviceDto>>("/api/notifications/devices", Json))!;
        listAfter.Should().BeEmpty();
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass!23", "NotifTester", "en", "UTC", "US"),
            Json);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private static NotificationHistoryEntry MakeHistory(
        Guid userId,
        NotificationType type,
        NotificationChannel channel,
        DateTimeOffset sentAt,
        DateTimeOffset? readAt,
        string title) => new()
        {
            UserId = userId,
            OutboxId = Guid.NewGuid(),
            NotificationType = type,
            Channel = channel,
            Title = title,
            Body = $"{title} body",
            SentAt = sentAt,
            DeliveryStatus = DeliveryStatus.Delivered,
            ReadAt = readAt,
        };
}
