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
        Guid webPushOnlyId;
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
            webPushOnlyId = webPushOnly.Id;
            userBEntryId = otherUser.Id;
            (expectedTie1Title, expectedTie2Title) = tieA.Id.CompareTo(tieB.Id) > 0
                ? (tieA.Title, tieB.Title)
                : (tieB.Title, tieA.Title);
        }

        // Omitted channel returns all channels; explicit channel=in_app filters to InApp only; unreadOnly=true is InApp only.
        var allHistory = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?page=1&pageSize=20", Json))!;
        allHistory.TotalCount.Should().Be(7);

        var inAppHistory = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?channel=in_app&page=1&pageSize=20", Json))!;
        inAppHistory.TotalCount.Should().Be(6);
        inAppHistory.Items.Should().OnlyContain(h => h.Channel == NotificationChannel.InApp);

        var unreadAll = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>(
            "/api/notifications/history?unreadOnly=true&page=1&pageSize=20", Json))!;
        unreadAll.TotalCount.Should().Be(5);
        unreadAll.Items.Should().OnlyContain(h => h.ReadAt == null && h.Channel == NotificationChannel.InApp);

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

        // Read-all is idempotent, resets unread-count to 0 for User A only, and leaves WebPush rows untouched.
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

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var webPushRow = await db.NotificationHistory.FindAsync(webPushOnlyId);
            webPushRow.Should().NotBeNull();
            webPushRow!.ReadAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task History_MultiChannelDeliveryIsolationOrderingAndErrorSafety_WorkEndToEndOnPostgres()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userAId = await RegisterAsync(clientA, $"mch-a-{Guid.NewGuid():N}@example.com");
        var userBId = await RegisterAsync(clientB, $"mch-b-{Guid.NewGuid():N}@example.com");

        const string secretSmtpError = "secret-smtp-error: 535 Authentication failed for smtp.internal";
        const string secretPushError = "secret-push-error: 410 Gone https://push.internal/sub/999";

        Guid inAppUnreadId;
        Guid pushExpiredId;
        Guid emailFailedId;
        Guid userBEmailId;
        string expectedTieFirst;
        string expectedTieSecond;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var tieTime = now.AddMinutes(-3);
            var sharedOutboxId = Guid.NewGuid();
            var device1 = new NotificationDevice
            {
                UserId = userAId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://push.example.test/mch-1/{Guid.NewGuid():N}",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = true,
            };
            var device2 = new NotificationDevice
            {
                UserId = userAId,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = $"https://push.example.test/mch-2/{Guid.NewGuid():N}",
                PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
                AuthKey = "tBHItJI5svbpez7KI4CCXg",
                IsActive = false,
            };

            db.NotificationDevices.AddRange(device1, device2);

            var inAppUnread = MakeHistory(userAId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-1), null, "InApp Aired", outboxId: sharedOutboxId);
            var pushDevice1 = MakeHistory(userAId, NotificationType.Aired, NotificationChannel.WebPush, now.AddMinutes(-2), null, "Push Delivered", DeliveryStatus.Delivered, deviceId: device1.Id, outboxId: sharedOutboxId);
            var pushExpired = MakeHistory(userAId, NotificationType.Aired, NotificationChannel.WebPush, tieTime, null, "Push Expired", DeliveryStatus.ExpiredSubscription, secretPushError, deviceId: device2.Id, outboxId: sharedOutboxId);
            var emailDelivered = MakeHistory(userAId, NotificationType.UpcomingReminder, NotificationChannel.Email, tieTime, readAt: tieTime, "Email Delivered", DeliveryStatus.Delivered);
            var emailFailed = MakeHistory(userAId, NotificationType.Aired, NotificationChannel.Email, now.AddMinutes(-4), null, "Email Failed", DeliveryStatus.Failed, secretSmtpError, outboxId: sharedOutboxId);
            var userBEmail = MakeHistory(userBId, NotificationType.Aired, NotificationChannel.Email, now, null, "User B Email", DeliveryStatus.Delivered);

            db.NotificationHistory.AddRange(inAppUnread, pushDevice1, pushExpired, emailDelivered, emailFailed, userBEmail);
            await db.SaveChangesAsync();

            inAppUnreadId = inAppUnread.Id;
            pushExpiredId = pushExpired.Id;
            emailFailedId = emailFailed.Id;
            userBEmailId = userBEmail.Id;
            (expectedTieFirst, expectedTieSecond) = pushExpired.Id.CompareTo(emailDelivered.Id) > 0
                ? (pushExpired.Title, emailDelivered.Title)
                : (emailDelivered.Title, pushExpired.Title);
        }

        // Raw JSON inspection: snake_case channel & deliveryStatus, zero internal error leakage, cross-user isolation.
        var allResp = await clientA.GetAsync("/api/notifications/history?page=1&pageSize=20");
        allResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var allRaw = await allResp.Content.ReadAsStringAsync();
        allRaw.Should().NotContain(secretSmtpError);
        allRaw.Should().NotContain(secretPushError);
        allRaw.Should().NotContain("User B Email");
        using (var doc = JsonDocument.Parse(allRaw))
        {
            var items = doc.RootElement.GetProperty("items");
            items.GetArrayLength().Should().Be(5);
            doc.RootElement.GetProperty("totalCount").GetInt32().Should().Be(5);

            var channels = items.EnumerateArray().Select(e => e.GetProperty("channel").GetString()).ToArray();
            channels.Should().BeEquivalentTo(["in_app", "web_push", "web_push", "email", "email"]);

            var statuses = items.EnumerateArray().Select(e => e.GetProperty("deliveryStatus").GetString()).ToArray();
            statuses.Should().BeEquivalentTo(["delivered", "delivered", "expired_subscription", "delivered", "failed"]);

            foreach (var item in items.EnumerateArray())
            {
                item.TryGetProperty("error", out _).Should().BeFalse();
                item.TryGetProperty("deviceId", out _).Should().BeFalse();
            }

            var titles = items.EnumerateArray().Select(e => e.GetProperty("title").GetString()).ToArray();
            titles.Should().Equal("InApp Aired", "Push Delivered", expectedTieFirst, expectedTieSecond, "Email Failed");
        }

        // Pagination across mixed channels respects deterministic ordering and handles out-of-range pages.
        var page1 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?page=1&pageSize=2", Json))!;
        var page2 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?page=2&pageSize=2", Json))!;
        var page3 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?page=3&pageSize=2", Json))!;
        var page4 = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?page=4&pageSize=2", Json))!;
        page1.Items.Select(i => i.Title).Should().Equal("InApp Aired", "Push Delivered");
        page2.Items.Select(i => i.Title).Should().Equal(expectedTieFirst, expectedTieSecond);
        page3.Items.Select(i => i.Title).Should().Equal("Email Failed");
        page4.Items.Should().BeEmpty();
        page4.TotalCount.Should().Be(5);

        // Channel filtering and type + channel combination.
        var pushOnly = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?channel=web_push", Json))!;
        pushOnly.Items.Select(i => i.Title).Should().Equal("Push Delivered", "Push Expired");

        var emailAired = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?channel=email&type=aired", Json))!;
        emailAired.Items.Should().ContainSingle(i => i.Title == "Email Failed" && i.DeliveryStatus == DeliveryStatus.Failed);

        // Unread count before read-all excludes external-channel rows even when their ReadAt is null.
        var unreadCountBefore = (await clientA.GetFromJsonAsync<CountDto>("/api/notifications/unread-count", Json))!;
        unreadCountBefore.Count.Should().Be(1);

        // unreadOnly semantics.
        var unreadImplicit = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?unreadOnly=true", Json))!;
        unreadImplicit.Items.Should().ContainSingle(i => i.Id == inAppUnreadId);

        var unreadAired = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?type=aired&unreadOnly=true", Json))!;
        unreadAired.Items.Should().ContainSingle(i => i.Id == inAppUnreadId);

        var unreadInApp = (await clientA.GetFromJsonAsync<PagedResult<NotificationHistoryDto>>("/api/notifications/history?unreadOnly=true&channel=in_app", Json))!;
        unreadInApp.Items.Should().ContainSingle(i => i.Id == inAppUnreadId);

        foreach (var badUrl in new[]
                 {
                     "/api/notifications/history?unreadOnly=true&channel=web_push",
                     "/api/notifications/history?unreadOnly=true&channel=email",
                     "/api/notifications/history?unreadOnly=true&channel=sms",
                     "/api/notifications/history?channel=sms",
                     "/api/notifications/history?channel=999",
                 })
        {
            var badResp = await clientA.GetAsync(badUrl);
            badResp.StatusCode.Should().Be(HttpStatusCode.BadRequest, badUrl);
            var badBody = await badResp.Content.ReadFromJsonAsync<JsonElement>(Json);
            badBody.GetProperty("code").GetString().Should().Be("validation_failed", badUrl);
        }

        // MarkRead rejects external channels with 400 validation_failed; cross-user returns 404.
        var markPushResp = await clientA.PostAsync($"/api/notifications/history/{pushExpiredId}/read", null);
        markPushResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await markPushResp.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("code").GetString().Should().Be("validation_failed");

        var markEmailResp = await clientA.PostAsync($"/api/notifications/history/{emailFailedId}/read", null);
        markEmailResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await markEmailResp.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("code").GetString().Should().Be("validation_failed");

        var markOtherResp = await clientA.PostAsync($"/api/notifications/history/{userBEmailId}/read", null);
        markOtherResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // MarkAllRead updates only unread InApp rows in PostgreSQL.
        var markAllResp = await clientA.PostAsync("/api/notifications/history/read-all", null);
        markAllResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var unreadCount = (await clientA.GetFromJsonAsync<CountDto>("/api/notifications/unread-count", Json))!;
        unreadCount.Count.Should().Be(0);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.NotificationHistory.FindAsync(inAppUnreadId))!.ReadAt.Should().NotBeNull();
            (await db.NotificationHistory.FindAsync(pushExpiredId))!.ReadAt.Should().BeNull();
            (await db.NotificationHistory.FindAsync(emailFailedId))!.ReadAt.Should().BeNull();
            (await db.NotificationHistory.FindAsync(userBEmailId))!.ReadAt.Should().BeNull();
        }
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
        string title,
        DeliveryStatus deliveryStatus = DeliveryStatus.Delivered,
        string? error = null,
        Guid? deviceId = null,
        Guid? outboxId = null) => new()
        {
            UserId = userId,
            OutboxId = outboxId ?? Guid.NewGuid(),
            NotificationType = type,
            Channel = channel,
            DeviceId = deviceId,
            Title = title,
            Body = $"{title} body",
            SentAt = sentAt,
            DeliveryStatus = deliveryStatus,
            Error = error,
            ReadAt = readAt,
        };
}
