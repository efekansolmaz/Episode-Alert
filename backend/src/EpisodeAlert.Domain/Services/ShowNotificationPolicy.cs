using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Services;

/// <summary>Centralized eligibility and reversible-cancellation rules for show-scoped notifications.</summary>
public static class ShowNotificationPolicy
{
    public const string ReasonShowMuted = "show_muted";
    public const string ReasonTrackingStatusExcluded = "tracking_status_excluded";
    public const string ReasonNotificationsDisabled = "notifications_disabled";
    public const string ReasonRuleChanged = "rule_changed";
    public const string ReasonRuleDisabled = "rule_disabled";
    public const string ReasonRuleRemoved = "rule_removed";
    public const string ReasonUnfollowed = "unfollowed";
    public const string ReasonAlreadyWatched = "already_watched";
    public const string ReasonEmailDisabled = "email_disabled";
    public const string ReasonEmailFeatureDisabled = "email_feature_disabled";
    public const string ReasonEmailUnsubscribed = "email_unsubscribed";
    public const string ReasonEmailUnverified = "email_unverified";
    public const string ReasonEmailSuppressed = "email_suppressed";
    public const string ReasonSmtpNotConfigured = "smtp_not_configured";

    public static bool IsNotifyingStatus(TrackingStatus status) => status == TrackingStatus.Watching;

    public static bool ShouldNotify(TrackingStatus status, bool notificationsMuted) =>
        !notificationsMuted && IsNotifyingStatus(status);

    /// <summary>Returns the suppression reason if a followed show should not notify, or null when eligible.</summary>
    public static string? GetSuppressionReason(TrackingStatus status, bool notificationsMuted)
    {
        if (notificationsMuted) return ReasonShowMuted;
        if (!IsNotifyingStatus(status)) return ReasonTrackingStatusExcluded;
        return null;
    }

    /// <summary>Whether a cancelled scheduled reminder may be reactivated when the user re-enables notifications.</summary>
    public static bool IsReversibleCancelReason(string? cancelReason) =>
        cancelReason is ReasonShowMuted
            or ReasonTrackingStatusExcluded
            or ReasonNotificationsDisabled
            or ReasonRuleChanged
            or ReasonRuleDisabled
            or ReasonUnfollowed
            or ReasonEmailDisabled
            or ReasonEmailSuppressed;

    /// <summary>Whether an inactive scheduled reminder may be reactivated for an eligible upcoming release.</summary>
    public static bool CanReactivate(ScheduledNotificationStatus status, string? cancelReason) =>
        (status == ScheduledNotificationStatus.Cancelled && IsReversibleCancelReason(cancelReason)) ||
        (status == ScheduledNotificationStatus.Skipped && cancelReason == ReasonAlreadyWatched);
}
