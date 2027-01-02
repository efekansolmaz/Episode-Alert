import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import type {
  DeliveryStatus,
  NotificationChannel,
  NotificationHistoryDto,
  NotificationType,
  Paged,
  UserProfileDto,
} from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enNotifications from "@/locales/en/notifications.json";
import trNotifications from "@/locales/tr/notifications.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { Toaster } from "sonner";
import { api } from "@/lib/utils";
import {
  channelSupportsUnreadFilter,
  getDeliveryRecoveryGuidance,
  getKnownChannel,
  getKnownDeliveryStatus,
  isUnreadInAppNotification,
} from "@/features/notifications/notificationHistoryHelpers";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function makeProfile(id = "user-a", displayName = "Viewer A"): UserProfileDto {
  return {
    id,
    email: `${id}@example.com`,
    displayName,
    createdAt: "2026-11-18T10:00:00Z",
    preferences: {
      language: "en",
      timeZone: "UTC",
      defaultCountryCode: "US",
      theme: "dark",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: "US", isPrimary: true }],
  };
}

function makeHistoryItem(
  overrides: Partial<NotificationHistoryDto> & { id: string; title: string },
): NotificationHistoryDto {
  return {
    type: "aired" as NotificationType,
    channel: "in_app" as NotificationChannel,
    body: `${overrides.title} body`,
    url: null,
    showId: null,
    episodeReleaseId: null,
    sentAt: "2026-12-02T12:00:00Z",
    deliveryStatus: "delivered" as DeliveryStatus,
    readAt: null,
    ...overrides,
  };
}

function collectKeys(obj: unknown, prefix = ""): string[] {
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return [];
  return Object.entries(obj as Record<string, unknown>).flatMap(([key, value]) => {
    const path = prefix ? `${prefix}.${key}` : key;
    return value && typeof value === "object" && !Array.isArray(value) ? collectKeys(value, path) : [path];
  });
}

function LocationProbe() {
  const loc = useLocation();
  return <div data-testid="loc-full">{`${loc.pathname}${loc.hash}`}</div>;
}

function renderApp(initialEntry = "/notifications?tab=history") {
  api.setAccessToken("test-access-token");
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
    http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/preferences`, () =>
      HttpResponse.json({
        enabled: true,
        channels: ["in_app", "web_push", "email"],
        airedNotificationsEnabled: true,
        releaseChangeNotificationsEnabled: true,
        quietHoursEnabled: false,
        quietHoursStart: "22:00",
        quietHoursEnd: "08:00",
      }),
    ),
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/push/config`, () =>
      HttpResponse.json({ enabled: false, publicKey: null }),
    ),
    http.get(`${BASE}/api/notifications/email/config`, () =>
      HttpResponse.json({
        enabled: false,
        configured: false,
        configurationStatus: "not_configured",
        canDeliver: false,
        availabilityReason: "not_configured",
        cooldownUntil: null,
        requireVerifiedEmail: true,
        emailConfirmed: false,
        unsubscribedAt: null,
        deliverySuppressedAt: null,
        deliverySuppressionReason: null,
        failureCount: 0,
        lastDeliveredAt: null,
      }),
    ),
    http.get(`${BASE}/api/users/me/streaming-services`, () =>
      HttpResponse.json({ countryCode: "US", platformKeys: [], updatedAt: null }),
    ),
    http.get(`${BASE}/api/platforms/discover`, () =>
      HttpResponse.json({ countryCode: "US", source: "catalog", items: [], providers: [] }),
    ),
  );

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={[initialEntry]}>
            <LocationProbe />
            <Toaster />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

afterEach(async () => {
  cleanup();
  await i18n.changeLanguage("en");
  vi.restoreAllMocks();
});

describe("notificationHistoryHelpers", () => {
  it("enforces strict In-App unread semantics and safe channel/status handling", () => {
    expect(channelSupportsUnreadFilter("all")).toBe(true);
    expect(channelSupportsUnreadFilter("in_app")).toBe(true);
    expect(channelSupportsUnreadFilter("web_push")).toBe(false);
    expect(channelSupportsUnreadFilter("email")).toBe(false);

    expect(isUnreadInAppNotification({ channel: "in_app", readAt: null })).toBe(true);
    expect(isUnreadInAppNotification({ channel: "in_app", readAt: "2026-12-02T12:00:00Z" })).toBe(false);
    expect(isUnreadInAppNotification({ channel: "web_push", readAt: null })).toBe(false);
    expect(isUnreadInAppNotification({ channel: "email", readAt: null })).toBe(false);

    expect(getKnownChannel("in_app")).toBe("in_app");
    expect(getKnownChannel("web_push")).toBe("web_push");
    expect(getKnownChannel("email")).toBe("email");
    expect(getKnownChannel("sms")).toBeNull();

    expect(getKnownDeliveryStatus("delivered")).toBe("delivered");
    expect(getKnownDeliveryStatus("failed")).toBe("failed");
    expect(getKnownDeliveryStatus("expired_subscription")).toBe("expired_subscription");
    expect(getKnownDeliveryStatus("unknown_future")).toBeNull();
    expect(getKnownDeliveryStatus(undefined)).toBeNull();

    expect(getDeliveryRecoveryGuidance({ channel: "email", deliveryStatus: "delivered" })).toBeNull();
    expect(getDeliveryRecoveryGuidance({ channel: "email", deliveryStatus: "failed" })?.linkTo).toBe(
      "/settings#email-notifications",
    );
    expect(
      getDeliveryRecoveryGuidance({ channel: "web_push", deliveryStatus: "expired_subscription" })?.linkTo,
    ).toBe("/settings#notification-preferences");
    expect(getDeliveryRecoveryGuidance({ channel: "web_push", deliveryStatus: "failed" })?.linkTo).toBe(
      "/settings#notification-preferences",
    );
  });
});

describe("PROD-021 T2 — Multi-Channel Notification History UI", () => {
  it("filters by channel, omits channel on All, resets page to 1, and prevents invalid unreadOnly + external channel requests", async () => {
    const user = userEvent.setup();
    const historyUrls: URL[] = [];

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 2 })),
      http.get(`${BASE}/api/notifications/history`, ({ request }) => {
        const url = new URL(request.url);
        historyUrls.push(url);
        const channel = url.searchParams.get("channel") ?? "all";
        const page = Number(url.searchParams.get("page") ?? "1");
        const unreadOnly = url.searchParams.get("unreadOnly") === "true";
        const type = url.searchParams.get("type") ?? "any";
        const body: Paged<NotificationHistoryDto> = {
          items: [
            makeHistoryItem({
              id: `row-${channel}-${page}`,
              channel: channel === "all" ? "in_app" : (channel as NotificationChannel),
              title: `Row ch=${channel} p=${page} u=${String(unreadOnly)} t=${type}`,
            }),
          ],
          page,
          pageSize: 20,
          totalCount: 40,
          totalPages: 2,
        };
        return HttpResponse.json(body);
      }),
    );

    renderApp();

    // 1. Default All channels omits channel query parameter.
    expect(await screen.findByText("Row ch=all p=1 u=false t=any")).toBeInTheDocument();
    expect(historyUrls[0].searchParams.has("channel")).toBe(false);

    // Go to page 2 and select type="aired" so we verify channel switch resets page while preserving type.
    await user.click(screen.getByRole("button", { name: /^Next$/i }));
    expect(await screen.findByText("Row ch=all p=2 u=false t=any")).toBeInTheDocument();
    await user.selectOptions(screen.getByLabelText(/All notifications/i), "aired");
    expect(await screen.findByText("Row ch=all p=1 u=false t=aired")).toBeInTheDocument();

    // 2. Switching to In-App sends channel=in_app.
    const filterGroup = screen.getByRole("group", { name: /Filter by channel/i });
    await user.click(within(filterGroup).getByRole("button", { name: /^In-app$/i }));
    expect(await screen.findByText("Row ch=in_app p=1 u=false t=aired")).toBeInTheDocument();
    expect(historyUrls.at(-1)?.searchParams.get("channel")).toBe("in_app");

    // Toggle unread-only ON and advance to page 2.
    const unreadSwitch = screen.getByRole("switch", { name: /Unread only/i });
    await user.click(unreadSwitch);
    expect(await screen.findByText("Row ch=in_app p=1 u=true t=aired")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /^Next$/i }));
    expect(await screen.findByText("Row ch=in_app p=2 u=true t=aired")).toBeInTheDocument();

    // 3. Switching from In-App to Email clears unreadOnly, resets page to 1, disables switch, hides Mark all read.
    await user.click(within(filterGroup).getByRole("button", { name: /^Email$/i }));
    expect(await screen.findByText("Row ch=email p=1 u=false t=aired")).toBeInTheDocument();
    expect(unreadSwitch).toBeDisabled();
    expect(unreadSwitch).toHaveAttribute("aria-checked", "false");
    expect(screen.getByText(/Unread filtering applies only to in-app notifications/i)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Mark all as read/i })).not.toBeInTheDocument();

    // 4. Returning to In-App re-enables switch; enabling and switching to Browser Push also clears unreadOnly.
    await user.click(within(filterGroup).getByRole("button", { name: /^In-app$/i }));
    expect(await screen.findByText("Row ch=in_app p=1 u=false t=aired")).toBeInTheDocument();
    expect(unreadSwitch).toBeEnabled();
    await user.click(unreadSwitch);
    expect(await screen.findByText("Row ch=in_app p=1 u=true t=aired")).toBeInTheDocument();

    await user.click(within(filterGroup).getByRole("button", { name: /^Browser Push$/i }));
    expect(await screen.findByText("Row ch=web_push p=1 u=false t=aired")).toBeInTheDocument();
    expect(unreadSwitch).toBeDisabled();
    expect(unreadSwitch).toHaveAttribute("aria-checked", "false");
    expect(screen.queryByRole("button", { name: /Mark all as read/i })).not.toBeInTheDocument();

    // 5. All channels restores Mark all as read (In-app) label and omits channel param.
    await user.click(within(filterGroup).getByRole("button", { name: /^All channels$/i }));
    expect(await screen.findByText("Row ch=all p=1 u=false t=aired")).toBeInTheDocument();
    expect(historyUrls.at(-1)?.searchParams.has("channel")).toBe(false);
    expect(screen.getByRole("button", { name: /Mark all as read \(In-app\)/i })).toBeInTheDocument();

    // CRITICAL: No request ever combined unreadOnly=true with web_push or email.
    for (const reqUrl of historyUrls) {
      const ch = reqUrl.searchParams.get("channel");
      const u = reqUrl.searchParams.get("unreadOnly");
      if (ch === "web_push" || ch === "email") {
        expect(u).not.toBe("true");
      }
    }
  });

  it("renders channel and delivery status badges, enforces strict In-App unread rules, handles unknown statuses safely, and shows navigation-only recovery links", async () => {
    const user = userEvent.setup();
    const mutations: string[] = [];

    server.use(
      http.put("*", ({ request }) => {
        mutations.push(`PUT ${request.url}`);
        return HttpResponse.json({});
      }),
      http.post("*", ({ request }) => {
        mutations.push(`POST ${request.url}`);
        return HttpResponse.json({});
      }),
      http.delete("*", ({ request }) => {
        mutations.push(`DELETE ${request.url}`);
        return HttpResponse.json({});
      }),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 1 })),
      http.get(`${BASE}/api/notifications/history`, () =>
        HttpResponse.json({
          items: [
            makeHistoryItem({
              id: "in-app-unread",
              channel: "in_app",
              title: "InApp Unread Show",
              deliveryStatus: "delivered",
              readAt: null,
            }),
            makeHistoryItem({
              id: "in-app-read",
              channel: "in_app",
              title: "InApp Read Show",
              deliveryStatus: "delivered",
              readAt: "2026-12-02T12:30:00Z",
            }),
            makeHistoryItem({
              id: "push-expired-null",
              channel: "web_push",
              title: "Push Expired Null ReadAt",
              deliveryStatus: "expired_subscription",
              readAt: null,
            }),
            makeHistoryItem({
              id: "push-failed-nonnull",
              channel: "web_push",
              title: "Push Failed NonNull ReadAt",
              deliveryStatus: "failed",
              readAt: "2026-12-02T12:00:00Z",
            }),
            makeHistoryItem({
              id: "email-failed-null",
              channel: "email",
              title: "Email Failed Null ReadAt",
              deliveryStatus: "failed",
              readAt: null,
            }),
            makeHistoryItem({
              id: "email-unknown-status",
              channel: "email",
              title: "Email Unknown Status",
              deliveryStatus: "unexpected_future_status" as DeliveryStatus,
              readAt: null,
            }),
            makeHistoryItem({
              id: "unknown-channel-row",
              channel: "sms" as NotificationChannel,
              title: "Unknown Channel Fallback",
              deliveryStatus: "delivered",
              readAt: null,
            }),
          ],
          page: 1,
          pageSize: 20,
          totalCount: 6,
          totalPages: 1,
        }),
      ),
    );

    renderApp();

    // In-App unread card has Unread badge + Mark read button + unread border.
    const unreadCard = await screen.findByTestId("history-item-in-app-unread");
    expect(within(unreadCard).getByText("In-app")).toBeInTheDocument();
    expect(within(unreadCard).getByText("Delivered")).toBeInTheDocument();
    expect(within(unreadCard).getByText("Unread")).toBeInTheDocument();
    expect(within(unreadCard).getByRole("button", { name: /^Mark read$/i })).toBeInTheDocument();
    expect(unreadCard.className).toContain("border-violet-500/40");

    // In-App read card has NO Unread badge and NO Mark read button.
    const readCard = screen.getByTestId("history-item-in-app-read");
    expect(within(readCard).queryByText("Unread")).not.toBeInTheDocument();
    expect(within(readCard).queryByRole("button", { name: /^Mark read$/i })).not.toBeInTheDocument();

    // External rows with readAt=null NEVER look unread or show Mark read.
    const pushExpiredCard = screen.getByTestId("history-item-push-expired-null");
    expect(within(pushExpiredCard).getByText("Browser Push")).toBeInTheDocument();
    expect(within(pushExpiredCard).getByText("Subscription expired")).toBeInTheDocument();
    expect(within(pushExpiredCard).queryByText("Unread")).not.toBeInTheDocument();
    expect(within(pushExpiredCard).queryByRole("button", { name: /^Mark read$/i })).not.toBeInTheDocument();
    expect(pushExpiredCard.className).not.toContain("border-violet-500/40");
    expect(
      within(pushExpiredCard).getByRole("link", { name: /Review notification settings/i }),
    ).toHaveAttribute("href", "/settings#notification-preferences");

    const pushFailedCard = screen.getByTestId("history-item-push-failed-nonnull");
    expect(within(pushFailedCard).getByText("Delivery failed")).toBeInTheDocument();
    expect(within(pushFailedCard).queryByRole("button", { name: /^Mark read$/i })).not.toBeInTheDocument();

    const emailFailedCard = screen.getByTestId("history-item-email-failed-null");
    expect(within(emailFailedCard).getByText("Email")).toBeInTheDocument();
    expect(within(emailFailedCard).getByText("Delivery failed")).toBeInTheDocument();
    expect(within(emailFailedCard).queryByText("Unread")).not.toBeInTheDocument();
    expect(within(emailFailedCard).queryByRole("button", { name: /^Mark read$/i })).not.toBeInTheDocument();
    expect(emailFailedCard.className).not.toContain("border-violet-500/40");
    const emailLink = within(emailFailedCard).getByRole("link", { name: /Review email settings/i });
    expect(emailLink).toHaveAttribute("href", "/settings#email-notifications");

    // Unknown delivery status renders safely without inventing a status badge or recovery box.
    const unknownCard = screen.getByTestId("history-item-email-unknown-status");
    expect(within(unknownCard).getByText("Email")).toBeInTheDocument();
    expect(within(unknownCard).queryByText(/unexpected_future_status/i)).not.toBeInTheDocument();
    expect(within(unknownCard).queryByRole("note")).not.toBeInTheDocument();
    expect(within(unknownCard).queryByRole("button", { name: /^Mark read$/i })).not.toBeInTheDocument();

    // Unknown channel falls back safely without showing Mark read or crashing.
    const unknownChannelCard = screen.getByTestId("history-item-unknown-channel-row");
    expect(within(unknownChannelCard).getByText("Notification")).toBeInTheDocument();
    expect(
      within(unknownChannelCard).queryByRole("button", { name: /^Mark read$/i }),
    ).not.toBeInTheDocument();

    // Clicking web_push recovery link navigates to /settings#notification-preferences with zero mutations.
    await user.click(within(pushExpiredCard).getByRole("link", { name: /Review notification settings/i }));
    await waitFor(() =>
      expect(screen.getByTestId("loc-full")).toHaveTextContent("/settings#notification-preferences"),
    );
    expect(document.getElementById("notification-preferences")).toBeInTheDocument();

    // Clicking email recovery link navigates to /settings#email-notifications with ZERO write mutations.
    const mainNav = screen.getByRole("navigation", { name: /Main navigation/i });
    await user.click(within(mainNav).getByRole("link", { name: /Notifications/i }));
    await user.click(await screen.findByRole("button", { name: /Notification history/i }));
    const refreshedEmailCard = await screen.findByTestId("history-item-email-failed-null");
    await user.click(within(refreshedEmailCard).getByRole("link", { name: /Review email settings/i }));
    await waitFor(() =>
      expect(screen.getByTestId("loc-full")).toHaveTextContent("/settings#email-notifications"),
    );
    expect(document.getElementById("email-notifications")).toBeInTheDocument();
    expect(mutations.filter((m) => !m.includes("/api/auth/refresh"))).toEqual([]);
  });

  it("prevents duplicate Mark read and Mark all read requests while pending and refetches history + unread-count preserving filters", async () => {
    const user = userEvent.setup();
    let markReadCalls = 0;
    let markAllCalls = 0;
    let releaseMarkRead!: () => void;
    let releaseMarkAll!: () => void;
    const historyFetches: URL[] = [];
    let unreadCount = 2;

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: unreadCount })),
      http.get(`${BASE}/api/notifications/history`, ({ request }) => {
        historyFetches.push(new URL(request.url));
        return HttpResponse.json({
          items: [
            makeHistoryItem({
              id: "in-1",
              channel: "in_app",
              title: "Pending Item 1",
              readAt: unreadCount === 0 ? "2026-12-02T14:00:00Z" : null,
            }),
          ],
          page: 1,
          pageSize: 20,
          totalCount: 1,
          totalPages: 1,
        });
      }),
      http.post(`${BASE}/api/notifications/history/:id/read`, async () => {
        markReadCalls += 1;
        await new Promise<void>((resolve) => {
          releaseMarkRead = resolve;
        });
        unreadCount = 1;
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${BASE}/api/notifications/history/read-all`, async () => {
        markAllCalls += 1;
        await new Promise<void>((resolve) => {
          releaseMarkAll = resolve;
        });
        unreadCount = 0;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { qc } = renderApp();
    const invSpy = vi.spyOn(qc, "invalidateQueries");

    // Select In-App filter before mutating so we verify filter stays preserved on refetch.
    const filterGroup = await screen.findByRole("group", { name: /Filter by channel/i });
    await user.click(within(filterGroup).getByRole("button", { name: /^In-app$/i }));
    const markReadBtn = await screen.findByRole("button", { name: /^Mark read$/i });

    // Synchronous double-click on Mark read exercises the ref re-entrancy guard before re-render.
    fireEvent.click(markReadBtn);
    fireEvent.click(markReadBtn);
    await waitFor(() => expect(markReadBtn).toBeDisabled());
    await waitFor(() => expect(markReadCalls).toBe(1));

    await act(async () => {
      releaseMarkRead();
    });

    await waitFor(() => expect(invSpy).toHaveBeenCalledWith({ queryKey: ["notifications", "history"] }));
    await waitFor(() => expect(invSpy).toHaveBeenCalledWith({ queryKey: ["unread-count"] }));
    await waitFor(() => expect(historyFetches.at(-1)?.searchParams.get("channel")).toBe("in_app"));

    // Synchronous double-click on Mark all as read exercises markAllInFlightRef before re-render.
    const markAllBtn = screen.getByRole("button", { name: /^Mark all as read$/i });
    await waitFor(() => expect(markAllBtn).toBeEnabled());
    fireEvent.click(markAllBtn);
    fireEvent.click(markAllBtn);
    await waitFor(() => expect(markAllBtn).toBeDisabled());
    await waitFor(() => expect(markAllCalls).toBe(1));

    await act(async () => {
      releaseMarkAll();
    });

    await waitFor(() =>
      expect(screen.queryByRole("button", { name: /^Mark read$/i })).not.toBeInTheDocument(),
    );
    expect(historyFetches.at(-1)?.searchParams.get("channel")).toBe("in_app");
  });

  it("recovers cleanly after a failed Mark read (500) and isolates state across account switches including A -> B -> A", async () => {
    const user = userEvent.setup();
    let failFirstMarkRead = true;
    const markAllResolvers: Array<() => void> = [];
    let currentUserId = "user-a";
    const unreadByUser: Record<string, number> = { "user-a": 1, "user-b": 1 };
    const seenHistoryUrls: URL[] = [];

    server.use(
      http.get(`${BASE}/api/users/me`, () =>
        HttpResponse.json(makeProfile(currentUserId, currentUserId.toUpperCase())),
      ),
      http.post(`${BASE}/api/auth/refresh`, () =>
        HttpResponse.json({
          accessToken: `token-${currentUserId}-${Date.now()}`,
          expiresAt: "2026-12-31T00:00:00Z",
          user: {
            id: currentUserId,
            email: `${currentUserId}@example.com`,
            displayName: currentUserId.toUpperCase(),
            createdAt: "2026-11-18T10:00:00Z",
          },
        }),
      ),
      http.get(`${BASE}/api/notifications/unread-count`, () =>
        HttpResponse.json({ count: unreadByUser[currentUserId] ?? 0 }),
      ),
      http.get(`${BASE}/api/notifications/history`, ({ request }) => {
        seenHistoryUrls.push(new URL(request.url));
        return HttpResponse.json({
          items: [
            makeHistoryItem({
              id: `${currentUserId}-item`,
              channel: "in_app",
              title: `${currentUserId} unread`,
              readAt: null,
            }),
          ],
          page: 1,
          pageSize: 20,
          totalCount: 1,
          totalPages: 1,
        });
      }),
      http.post(`${BASE}/api/notifications/history/:id/read`, () => {
        if (failFirstMarkRead) {
          failFirstMarkRead = false;
          return HttpResponse.json(
            { title: "Error", status: 500, detail: "Temporary mark read error" },
            { status: 500 },
          );
        }
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${BASE}/api/notifications/history/read-all`, async () => {
        await new Promise<void>((resolve) => {
          markAllResolvers.push(resolve);
        });
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderApp();

    // 1. Failed Mark read (500) releases lock so retry succeeds.
    const markReadBtn = await screen.findByRole("button", { name: /^Mark read$/i });
    await user.click(markReadBtn);
    expect((await screen.findAllByText(/Temporary mark read error/i)).length).toBeGreaterThan(0);
    await waitFor(() => expect(markReadBtn).toBeEnabled());

    // 2. Select In-App filter for User A and start a deferred Mark all read (request #1).
    const filterGroupA = screen.getByRole("group", { name: /Filter by channel/i });
    await user.click(within(filterGroupA).getByRole("button", { name: /^In-app$/i }));
    const markAllA1 = await screen.findByRole("button", { name: /^Mark all as read$/i });
    await user.click(markAllA1);
    expect(markAllResolvers).toHaveLength(1);

    // 3. Direct account switch A -> B while A's markAll is pending.
    currentUserId = "user-b";
    await act(async () => {
      await api.auth.refresh();
    });

    // User B gets fresh All channels state (keyed remount) and Mark all read is NOT locked by A's pending request.
    expect(await screen.findByText("user-b unread")).toBeInTheDocument();
    const markAllB = screen.getByRole("button", { name: /Mark all as read \(In-app\)/i });
    expect(markAllB).toBeEnabled();
    await user.click(markAllB);
    expect(markAllResolvers).toHaveLength(2);
    expect(markAllB).toBeDisabled();

    // 4. Switch back B -> A (ABA scenario) and start a NEW Mark all read (request #3).
    currentUserId = "user-a";
    await act(async () => {
      await api.auth.refresh();
    });
    expect(await screen.findByText("user-a unread")).toBeInTheDocument();
    const markAllA2 = screen.getByRole("button", { name: /Mark all as read \(In-app\)/i });
    expect(markAllA2).toBeEnabled();
    await user.click(markAllA2);
    expect(markAllResolvers).toHaveLength(3);
    expect(markAllA2).toBeDisabled();

    // Settling stale request #1 from the FIRST User A instance must NOT unlock the active request #3!
    await act(async () => {
      markAllResolvers[0]();
    });
    expect(markAllA2).toBeDisabled();

    // Cleanup remaining deferred resolvers.
    await act(async () => {
      markAllResolvers[1]();
      markAllResolvers[2]();
    });
    await waitFor(() => expect(markAllA2).toBeEnabled());
    expect(seenHistoryUrls.length).toBeGreaterThan(0);
  });

  it("renders localized empty states for each channel filter, supports Turkish locale, and preserves EN/TR key parity", async () => {
    const user = userEvent.setup();

    expect(collectKeys(trNotifications).sort()).toEqual(collectKeys(enNotifications).sort());

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/notifications/history`, () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
      ),
    );

    renderApp();

    const filterGroup = await screen.findByRole("group", { name: /Filter by channel/i });
    expect(await screen.findByText("No notifications have been delivered yet.")).toBeInTheDocument();

    await user.click(screen.getByRole("switch", { name: /Unread only/i }));
    expect(
      await screen.findByText("You're all caught up — no unread notifications match this filter."),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("switch", { name: /Unread only/i }));

    await user.click(within(filterGroup).getByRole("button", { name: /^In-app$/i }));
    expect(await screen.findByText("No in-app notifications match this filter.")).toBeInTheDocument();

    await user.click(within(filterGroup).getByRole("button", { name: /^Browser Push$/i }));
    expect(
      await screen.findByText("No browser push delivery records match this filter."),
    ).toBeInTheDocument();

    await user.click(within(filterGroup).getByRole("button", { name: /^Email$/i }));
    expect(await screen.findByText("No email delivery records match this filter.")).toBeInTheDocument();

    await act(async () => {
      await i18n.changeLanguage("tr");
    });

    expect(await screen.findByText("Bu filtreye uyan e-posta gönderim kaydı yok.")).toBeInTheDocument();
    expect(
      screen.getByText("Okunmamış filtresi yalnızca uygulama içi bildirimler için geçerlidir."),
    ).toBeInTheDocument();
  });
});
