import type { DeliveryStatus, NotificationChannel, NotificationHistoryDto } from "@episodealert/shared-types";

export type HistoryChannelFilter = "all" | NotificationChannel;

export const HISTORY_CHANNEL_FILTERS: readonly HistoryChannelFilter[] = [
  "all",
  "in_app",
  "web_push",
  "email",
] as const;

const KNOWN_CHANNELS = new Set<NotificationChannel>(["in_app", "web_push", "email"]);
const KNOWN_DELIVERY_STATUSES = new Set<DeliveryStatus>(["delivered", "failed", "expired_subscription"]);

export function channelSupportsUnreadFilter(channel: HistoryChannelFilter): boolean {
  return channel === "all" || channel === "in_app";
}

export function isUnreadInAppNotification(item: Pick<NotificationHistoryDto, "channel" | "readAt">): boolean {
  return item.channel === "in_app" && !item.readAt;
}

export function getKnownChannel(channel: unknown): NotificationChannel | null {
  if (typeof channel === "string" && KNOWN_CHANNELS.has(channel as NotificationChannel)) {
    return channel as NotificationChannel;
  }
  return null;
}

export function getKnownDeliveryStatus(status: unknown): DeliveryStatus | null {
  if (typeof status === "string" && KNOWN_DELIVERY_STATUSES.has(status as DeliveryStatus)) {
    return status as DeliveryStatus;
  }
  return null;
}

export interface DeliveryRecoveryGuidance {
  messageKey: string;
  linkTo: "/settings#email-notifications" | "/settings#notification-preferences";
  linkLabelKey: string;
  severity: "danger" | "warning";
}

export function getDeliveryRecoveryGuidance(
  item: Pick<NotificationHistoryDto, "channel" | "deliveryStatus">,
): DeliveryRecoveryGuidance | null {
  const status = getKnownDeliveryStatus(item.deliveryStatus);
  if (status !== "failed" && status !== "expired_subscription") {
    return null;
  }

  const channel = getKnownChannel(item.channel);
  if (channel === "email" && status === "failed") {
    return {
      messageKey: "notifications:recovery.emailFailed",
      linkTo: "/settings#email-notifications",
      linkLabelKey: "notifications:recovery.openEmailSettings",
      severity: "danger",
    };
  }

  if (channel === "web_push" && status === "expired_subscription") {
    return {
      messageKey: "notifications:recovery.pushExpired",
      linkTo: "/settings#notification-preferences",
      linkLabelKey: "notifications:recovery.openNotificationSettings",
      severity: "warning",
    };
  }

  if (channel === "web_push" && status === "failed") {
    return {
      messageKey: "notifications:recovery.pushFailed",
      linkTo: "/settings#notification-preferences",
      linkLabelKey: "notifications:recovery.openNotificationSettings",
      severity: "danger",
    };
  }

  return {
    messageKey: "notifications:recovery.genericFailed",
    linkTo: "/settings#notification-preferences",
    linkLabelKey: "notifications:recovery.openNotificationSettings",
    severity: status === "expired_subscription" ? "warning" : "danger",
  };
}
