using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using FluentAssertions;

namespace EpisodeAlert.UnitTests;

public sealed class MilestoneM32UnitTests
{
    [Theory]
    [InlineData(TrackingStatus.Watching, false, true, null)]
    [InlineData(TrackingStatus.Watching, true, false, ShowNotificationPolicy.ReasonShowMuted)]
    [InlineData(TrackingStatus.PlanToWatch, false, false, ShowNotificationPolicy.ReasonTrackingStatusExcluded)]
    [InlineData(TrackingStatus.PlanToWatch, true, false, ShowNotificationPolicy.ReasonShowMuted)]
    [InlineData(TrackingStatus.Completed, false, false, ShowNotificationPolicy.ReasonTrackingStatusExcluded)]
    [InlineData(TrackingStatus.Paused, false, false, ShowNotificationPolicy.ReasonTrackingStatusExcluded)]
    [InlineData(TrackingStatus.Dropped, false, false, ShowNotificationPolicy.ReasonTrackingStatusExcluded)]
    public void ShowNotificationPolicy_Evaluates_Status_And_Mute_Matrix(
        TrackingStatus status, bool muted, bool expectedNotify, string? expectedReason)
    {
        ShowNotificationPolicy.ShouldNotify(status, muted).Should().Be(expectedNotify);
        ShowNotificationPolicy.GetSuppressionReason(status, muted).Should().Be(expectedReason);
    }

    [Theory]
    [InlineData(ShowNotificationPolicy.ReasonShowMuted, true)]
    [InlineData(ShowNotificationPolicy.ReasonTrackingStatusExcluded, true)]
    [InlineData(ShowNotificationPolicy.ReasonNotificationsDisabled, true)]
    [InlineData(ShowNotificationPolicy.ReasonRuleChanged, true)]
    [InlineData(ShowNotificationPolicy.ReasonRuleDisabled, true)]
    [InlineData(ShowNotificationPolicy.ReasonUnfollowed, true)]
    [InlineData(ShowNotificationPolicy.ReasonRuleRemoved, false)]
    [InlineData("release_changed", false)]
    [InlineData(ShowNotificationPolicy.ReasonAlreadyWatched, false)]
    [InlineData(null, false)]
    public void ScheduledNotification_Reactivate_Only_Allows_Reversible_Cancel_Reasons(string? reason, bool shouldReactivate)
    {
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var sn = new ScheduledNotification
        {
            UserId = Guid.NewGuid(),
            EpisodeReleaseId = Guid.NewGuid(),
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddHours(2),
            ReleaseScheduledAtUtc = now.AddHours(4),
            IdempotencyKey = "rem:test",
            CreatedAt = now,
            UpdatedAt = now,
        };
        sn.Cancel(reason ?? string.Empty, now);
        if (reason is null) sn.CancelReason = null;

        var ok = sn.Reactivate(now.AddHours(3), NotificationChannel.WebPush, 60, now.AddMinutes(5));
        ok.Should().Be(shouldReactivate);
        if (shouldReactivate)
        {
            sn.Status.Should().Be(ScheduledNotificationStatus.Pending);
            sn.CancelReason.Should().BeNull();
            sn.ProcessedAt.Should().BeNull();
            sn.DueAtUtc.Should().Be(now.AddHours(3));
            sn.Channel.Should().Be(NotificationChannel.WebPush);
            sn.OffsetMinutes.Should().Be(60);
        }
        else
        {
            sn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            sn.Channel.Should().Be(NotificationChannel.InApp);
        }
    }

    [Theory]
    [InlineData(ScheduledNotificationStatus.Sent)]
    [InlineData(ScheduledNotificationStatus.Enqueued)]
    [InlineData(ScheduledNotificationStatus.Skipped)]
    [InlineData(ScheduledNotificationStatus.Failed)]
    [InlineData(ScheduledNotificationStatus.Pending)]
    public void ScheduledNotification_Reactivate_Refuses_NonCancelled_Statuses(ScheduledNotificationStatus status)
    {
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var sn = new ScheduledNotification
        {
            Status = status,
            CancelReason = ShowNotificationPolicy.ReasonShowMuted,
            DueAtUtc = now.AddHours(2),
        };

        sn.Reactivate(now.AddHours(3), NotificationChannel.WebPush, 30, now.AddMinutes(1)).Should().BeFalse();
        sn.Status.Should().Be(status);
    }

    [Theory]
    [InlineData(ShowNotificationPolicy.ReasonAlreadyWatched, true)]
    [InlineData("release_passed", false)]
    [InlineData("release_not_scheduled", false)]
    [InlineData(ShowNotificationPolicy.ReasonShowMuted, false)]
    [InlineData(null, false)]
    public void ScheduledNotification_Reactivate_Only_Allows_AlreadyWatched_When_Skipped(string? reason, bool shouldReactivate)
    {
        var now = new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
        var sn = new ScheduledNotification
        {
            UserId = Guid.NewGuid(),
            EpisodeReleaseId = Guid.NewGuid(),
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddHours(2),
            ReleaseScheduledAtUtc = now.AddHours(4),
            OffsetMinutes = 120,
            IdempotencyKey = "rem:test:skipped",
            CreatedAt = now,
            UpdatedAt = now,
        };
        sn.Skip(reason ?? string.Empty, now);
        if (reason is null) sn.CancelReason = null;

        var ok = sn.Reactivate(now.AddHours(3), NotificationChannel.WebPush, 60, now.AddMinutes(5));
        ok.Should().Be(shouldReactivate);
        if (shouldReactivate)
        {
            sn.Status.Should().Be(ScheduledNotificationStatus.Pending);
            sn.CancelReason.Should().BeNull();
            sn.ProcessedAt.Should().BeNull();
            sn.DueAtUtc.Should().Be(now.AddHours(3));
            sn.Channel.Should().Be(NotificationChannel.WebPush);
            sn.OffsetMinutes.Should().Be(60);
        }
        else
        {
            sn.Status.Should().Be(ScheduledNotificationStatus.Skipped);
        }
    }
}
