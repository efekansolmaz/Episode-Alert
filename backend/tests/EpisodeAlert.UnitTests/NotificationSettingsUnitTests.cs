using System.Text.Json;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class NotificationSettingsUnitTests
{
    [Fact]
    public async Task GetHistoryAsync_UnreadOnlyAndTypeFilter_ExcludesReadAndAppliesPagination()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        await using var db = CreateDb();

        db.NotificationHistory.AddRange(
            History(userId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-1), readAt: null, title: "Unread Aired 1"),
            History(userId, NotificationType.Test, NotificationChannel.InApp, now.AddMinutes(-2), readAt: null, title: "Unread Test"),
            History(userId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-3), readAt: now.AddMinutes(-1), title: "Read Aired"),
            History(userId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-4), readAt: null, title: "Unread Aired 2"),
            History(userId, NotificationType.Aired, NotificationChannel.WebPush, now, readAt: null, title: "WebPush Aired"),
            History(otherUserId, NotificationType.Aired, NotificationChannel.InApp, now, readAt: null, title: "Other User"));
        await db.SaveChangesAsync();

        var sut = CreateSut(db, userId, now);

        var allChannels = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, CancellationToken.None);
        allChannels.TotalCount.Should().Be(5);
        allChannels.Items.Select(x => x.Title).Should().Contain("WebPush Aired");

        var allInApp = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, NotificationChannel.InApp, CancellationToken.None);
        allInApp.TotalCount.Should().Be(4);
        allInApp.Items.Should().OnlyContain(x => x.Channel == NotificationChannel.InApp);

        var unreadAll = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, CancellationToken.None);
        unreadAll.TotalCount.Should().Be(3);
        unreadAll.Items.Select(x => x.Title).Should().Equal("Unread Aired 1", "Unread Test", "Unread Aired 2");

        var unreadAiredPage1 = await sut.GetHistoryAsync(NotificationType.Aired, new PageRequest(1, 1), unreadOnly: true, CancellationToken.None);
        unreadAiredPage1.TotalCount.Should().Be(2);
        unreadAiredPage1.Items.Should().ContainSingle(x => x.Title == "Unread Aired 1");

        var unreadAiredPage2 = await sut.GetHistoryAsync(NotificationType.Aired, new PageRequest(2, 1), unreadOnly: true, CancellationToken.None);
        unreadAiredPage2.TotalCount.Should().Be(2);
        unreadAiredPage2.Items.Should().ContainSingle(x => x.Title == "Unread Aired 2");
    }

    [Fact]
    public async Task GetHistoryAsync_MultiChannelFiltersAndValidation_EnforceApprovedSemantics()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        await using var db = CreateDb();

        db.NotificationHistory.AddRange(
            History(userId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-1), readAt: null, title: "InApp Delivered", DeliveryStatus.Delivered),
            History(userId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-2), readAt: now.AddMinutes(-1), title: "InApp Read", DeliveryStatus.Delivered),
            History(userId, NotificationType.Aired, NotificationChannel.WebPush, now.AddMinutes(-3), readAt: null, title: "Push Expired", DeliveryStatus.ExpiredSubscription, error: "internal-push-410-endpoint"),
            History(userId, NotificationType.UpcomingReminder, NotificationChannel.Email, now.AddMinutes(-4), readAt: null, title: "Email Delivered", DeliveryStatus.Delivered),
            History(userId, NotificationType.Test, NotificationChannel.Email, now.AddMinutes(-5), readAt: null, title: "Email Failed", DeliveryStatus.Failed, error: "smtp://secret-host:587 auth failed"));
        await db.SaveChangesAsync();

        var sut = CreateSut(db, userId, now);

        // Omitted channel + unreadOnly=false returns all 3 channels and preserves delivery statuses without leaking Error.
        var all = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, channel: null, CancellationToken.None);
        all.TotalCount.Should().Be(5);
        all.Items.Select(x => x.Channel).Distinct().Should().BeEquivalentTo(
            [NotificationChannel.InApp, NotificationChannel.WebPush, NotificationChannel.Email]);
        all.Items.Select(x => x.DeliveryStatus).Distinct().Should().BeEquivalentTo(
            [DeliveryStatus.Delivered, DeliveryStatus.ExpiredSubscription, DeliveryStatus.Failed]);

        var rawJson = JsonSerializer.Serialize(all.Items);
        rawJson.Should().NotContain("internal-push-410-endpoint");
        rawJson.Should().NotContain("smtp://secret-host:587");
        rawJson.Should().NotContain("\"Error\"");
        rawJson.Should().NotContain("\"error\"");

        // Explicit channel filters.
        var inApp = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, NotificationChannel.InApp, CancellationToken.None);
        inApp.Items.Select(x => x.Title).Should().Equal("InApp Delivered", "InApp Read");

        var webPush = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, NotificationChannel.WebPush, CancellationToken.None);
        webPush.Items.Should().ContainSingle(x => x.Title == "Push Expired" && x.DeliveryStatus == DeliveryStatus.ExpiredSubscription);

        var email = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, NotificationChannel.Email, CancellationToken.None);
        email.Items.Select(x => x.Title).Should().Equal("Email Delivered", "Email Failed");

        // unreadOnly=true without channel returns unread InApp only (excludes WebPush/Email even when ReadAt is null).
        var unreadImplicit = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, channel: null, CancellationToken.None);
        unreadImplicit.Items.Should().ContainSingle(x => x.Title == "InApp Delivered");

        // unreadOnly=true with explicit InApp works.
        var unreadExplicitInApp = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, NotificationChannel.InApp, CancellationToken.None);
        unreadExplicitInApp.Items.Should().ContainSingle(x => x.Title == "InApp Delivered");

        // unreadOnly=true with WebPush or Email throws AppValidationException.
        var pushEx = await FluentActions.Invoking(() =>
                sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, NotificationChannel.WebPush, CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();
        pushEx.Which.Errors.Should().ContainKey("unreadOnly");

        var emailEx = await FluentActions.Invoking(() =>
                sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, NotificationChannel.Email, CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();
        emailEx.Which.Errors.Should().ContainKey("unreadOnly");

        // Undefined enum value throws AppValidationException.
        var undefinedEx = await FluentActions.Invoking(() =>
                sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, (NotificationChannel)999, CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();
        undefinedEx.Which.Errors.Should().ContainKey("channel");
    }

    [Fact]
    public async Task GetHistoryAsync_IdenticalSentAt_UsesIdTieBreakerDeterministicallyAcrossPages()
    {
        var sameSentAt = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        await using var db = CreateDb();

        var entries = Enumerable.Range(0, 4)
            .Select(i => History(userId, NotificationType.Test, NotificationChannel.InApp, sameSentAt, readAt: null, title: $"Tie {i}"))
            .ToArray();
        db.NotificationHistory.AddRange(entries);
        await db.SaveChangesAsync();

        var expectedIds = entries.Select(e => e.Id).OrderByDescending(id => id).ToArray();
        var sut = CreateSut(db, userId, sameSentAt);
        var page1 = await sut.GetHistoryAsync(null, new PageRequest(1, 2), unreadOnly: true, CancellationToken.None);
        var page2 = await sut.GetHistoryAsync(null, new PageRequest(2, 2), unreadOnly: true, CancellationToken.None);

        page1.Items.Select(x => x.Id).Should().Equal(expectedIds[0], expectedIds[1]);
        page2.Items.Select(x => x.Id).Should().Equal(expectedIds[2], expectedIds[3]);
    }

    [Fact]
    public async Task MarkReadAndMarkAllRead_UpdateOnlyInAppRowsAndRemainIdempotent()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        await using var db = CreateDb();

        var first = History(userId, NotificationType.UpcomingReminder, NotificationChannel.InApp, now.AddMinutes(-5), readAt: null, title: "First");
        var second = History(userId, NotificationType.ReleaseChanged, NotificationChannel.InApp, now.AddMinutes(-2), readAt: null, title: "Second");
        var webPush = History(userId, NotificationType.Aired, NotificationChannel.WebPush, now.AddMinutes(-1), readAt: null, title: "WebPush");
        var email = History(userId, NotificationType.Test, NotificationChannel.Email, now.AddMinutes(-3), readAt: null, title: "Email", DeliveryStatus.Failed, error: "smtp-internal-error");
        var other = History(otherUserId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-1), readAt: null, title: "Other");
        db.NotificationHistory.AddRange(first, second, webPush, email, other);
        await db.SaveChangesAsync();

        var sut = CreateSut(db, userId, now);

        await FluentActions.Invoking(() => sut.MarkReadAsync(other.Id, CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();

        await FluentActions.Invoking(() => sut.MarkReadAsync(Guid.NewGuid(), CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();

        var pushMarkEx = await FluentActions.Invoking(() => sut.MarkReadAsync(webPush.Id, CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();
        pushMarkEx.Which.Errors.Should().ContainKey("channel");

        var emailMarkEx = await FluentActions.Invoking(() => sut.MarkReadAsync(email.Id, CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();
        emailMarkEx.Which.Errors.Should().ContainKey("channel");

        (await db.NotificationHistory.FindAsync(webPush.Id))!.ReadAt.Should().BeNull();
        (await db.NotificationHistory.FindAsync(email.Id))!.ReadAt.Should().BeNull();

        await sut.MarkReadAsync(first.Id, CancellationToken.None);
        var afterOne = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, CancellationToken.None);
        afterOne.Items.Should().ContainSingle(x => x.Id == second.Id);

        await sut.MarkAllReadAsync(CancellationToken.None);
        await sut.MarkAllReadAsync(CancellationToken.None);

        var unread = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: true, CancellationToken.None);
        unread.TotalCount.Should().Be(0);
        unread.Items.Should().BeEmpty();

        var count = await sut.GetUnreadCountAsync(CancellationToken.None);
        count.Count.Should().Be(0);

        (await db.NotificationHistory.FindAsync(webPush.Id))!.ReadAt.Should().BeNull();
        (await db.NotificationHistory.FindAsync(email.Id))!.ReadAt.Should().BeNull();
    }

    private static NotificationSettingsService CreateSut(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        return new NotificationSettingsService(db, new FakeCurrentUser(userId), clock, scheduler, new FakePushConfig());
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static NotificationHistoryEntry History(
        Guid userId,
        NotificationType type,
        NotificationChannel channel,
        DateTimeOffset sentAt,
        DateTimeOffset? readAt,
        string title,
        DeliveryStatus deliveryStatus = DeliveryStatus.Delivered,
        string? error = null) => new()
        {
            UserId = userId,
            OutboxId = Guid.NewGuid(),
            NotificationType = type,
            Channel = channel,
            Title = title,
            Body = $"{title} body",
            SentAt = sentAt,
            DeliveryStatus = deliveryStatus,
            Error = error,
            ReadAt = readAt,
        };

    private sealed class FakeCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePushConfig : IPushConfiguration
    {
        public Task<string?> GetPublicKeyAsync(CancellationToken ct) => Task.FromResult<string?>("BTestPublicKey");
    }
}
