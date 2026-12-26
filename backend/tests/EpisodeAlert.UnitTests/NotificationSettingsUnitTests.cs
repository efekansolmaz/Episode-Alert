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
            History(userId, NotificationType.Aired, NotificationChannel.WebPush, now, readAt: null, title: "WebPush Ignored"),
            History(otherUserId, NotificationType.Aired, NotificationChannel.InApp, now, readAt: null, title: "Other User"));
        await db.SaveChangesAsync();

        var sut = CreateSut(db, userId, now);

        var allInApp = await sut.GetHistoryAsync(null, new PageRequest(1, 20), unreadOnly: false, CancellationToken.None);
        allInApp.TotalCount.Should().Be(4);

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
    public async Task MarkReadAndMarkAllRead_UpdateUnreadFilterResultsAndRemainIdempotent()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        await using var db = CreateDb();

        var first = History(userId, NotificationType.UpcomingReminder, NotificationChannel.InApp, now.AddMinutes(-5), readAt: null, title: "First");
        var second = History(userId, NotificationType.ReleaseChanged, NotificationChannel.InApp, now.AddMinutes(-2), readAt: null, title: "Second");
        var other = History(otherUserId, NotificationType.Aired, NotificationChannel.InApp, now.AddMinutes(-1), readAt: null, title: "Other");
        db.NotificationHistory.AddRange(first, second, other);
        await db.SaveChangesAsync();

        var sut = CreateSut(db, userId, now);

        await FluentActions.Invoking(() => sut.MarkReadAsync(other.Id, CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();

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
