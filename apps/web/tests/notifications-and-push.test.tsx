import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import type {
  DeviceDto,
  NotificationHistoryDto,
  Paged,
  ReminderRuleDto,
  ScheduledNotificationDto,
  UserProfileDto,
} from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enNotifications from "@/locales/en/notifications.json";
import trNotifications from "@/locales/tr/notifications.json";
import enSettings from "@/locales/en/settings.json";
import trSettings from "@/locales/tr/settings.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { Toaster } from "sonner";
import { api } from "@/lib/utils";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "33333333-3333-3333-3333-333333333333",
    email: "notif@example.com",
    displayName: "NotifUser",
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

function collectKeys(obj: unknown, prefix = ""): string[] {
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return [];
  return Object.entries(obj as Record<string, unknown>).flatMap(([key, value]) => {
    const path = prefix ? `${prefix}.${key}` : key;
    return value && typeof value === "object" && !Array.isArray(value) ? collectKeys(value, path) : [path];
  });
}

function RouteControls() {
  const navigate = useNavigate();
  const location = useLocation();
  return (
    <div>
      <span data-testid="loc-search">{location.search}</span>
      <button type="button" onClick={() => void navigate("/notifications?tab=rules")}>
        jump-rules
      </button>
    </div>
  );
}

function renderWithApp(initialEntry: string) {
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
        channels: ["in_app"],
        airedNotificationsEnabled: true,
        releaseChangeNotificationsEnabled: true,
        quietHoursEnabled: false,
        quietHoursStart: "22:00",
        quietHoursEnd: "08:00",
      }),
    ),
  );

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={[initialEntry]}>
            <RouteControls />
            <Toaster />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

const originalNotification = globalThis.Notification;
const originalPushManager = (globalThis as unknown as { PushManager?: unknown }).PushManager;
const originalServiceWorker = navigator.serviceWorker;

afterEach(async () => {
  cleanup();
  await i18n.changeLanguage("en");
  vi.restoreAllMocks();
  Object.defineProperty(globalThis, "Notification", {
    configurable: true,
    writable: true,
    value: originalNotification,
  });
  Object.defineProperty(globalThis, "PushManager", {
    configurable: true,
    writable: true,
    value: originalPushManager,
  });
  Object.defineProperty(navigator, "serviceWorker", {
    configurable: true,
    writable: true,
    value: originalServiceWorker,
  });
});

describe("NotificationsPage & WebPush Hardening (PROD-011)", () => {
  it("supports unread-only toggle, test type filter, history/upcoming pagination, page reset, and URL tab sync", async () => {
    const user = userEvent.setup();
    const historyRequests: URL[] = [];
    const upcomingRequests: URL[] = [];

    const makeUpcomingItem = (idx: number): ScheduledNotificationDto => ({
      id: `up-${idx}`,
      type: "upcoming_reminder",
      channel: "in_app",
      dueAtUtc: "2026-12-03T18:00:00Z",
      status: "pending",
      showId: "show-1",
      showTitle: `Upcoming Show Page Item ${idx}`,
      seasonNumber: 1,
      episodeNumber: idx,
      episodeName: `Episode ${idx}`,
      releaseAtUtc: "2026-12-03T20:00:00Z",
      countryCode: "US",
      offsetMinutes: 60,
    });

    const makeHistoryItem = (id: string, title: string, readAt: string | null): NotificationHistoryDto => ({
      id,
      type: "test",
      channel: "in_app",
      title,
      body: `${title} body`,
      url: null,
      showId: null,
      episodeReleaseId: null,
      sentAt: "2026-12-02T12:00:00Z",
      deliveryStatus: "delivered",
      readAt,
    });

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 3 })),
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/upcoming`, ({ request }) => {
        const url = new URL(request.url);
        upcomingRequests.push(url);
        const page = Number(url.searchParams.get("page") ?? "1");
        const body: Paged<ScheduledNotificationDto> = {
          items: [makeUpcomingItem(page)],
          page,
          pageSize: 20,
          totalCount: 25,
          totalPages: 2,
        };
        return HttpResponse.json(body);
      }),
      http.get(`${BASE}/api/notifications/history`, ({ request }) => {
        const url = new URL(request.url);
        historyRequests.push(url);
        const page = Number(url.searchParams.get("page") ?? "1");
        const unreadOnly = url.searchParams.get("unreadOnly") === "true";
        const type = url.searchParams.get("type");
        const items = [
          makeHistoryItem(
            `hist-${page}`,
            `History p${page} u=${String(unreadOnly)} t=${type ?? "all"}`,
            unreadOnly ? null : "2026-12-02T13:00:00Z",
          ),
        ];
        const body: Paged<NotificationHistoryDto> = {
          items,
          page,
          pageSize: 20,
          totalCount: 30,
          totalPages: 2,
        };
        return HttpResponse.json(body);
      }),
    );

    renderWithApp("/notifications");

    expect(await screen.findByText(/Upcoming Show Page Item 1/i)).toBeInTheDocument();
    expect(upcomingRequests[0].searchParams.get("pageSize")).toBe("20");

    await user.click(screen.getByRole("button", { name: /^Next$/i }));
    expect(await screen.findByText(/Upcoming Show Page Item 2/i)).toBeInTheDocument();

    // Switch tab to History via button -> URL updates cleanly; then paginate, filter, and reset page to 1.
    await user.click(screen.getByRole("button", { name: /Notification history/i }));
    expect(screen.getByTestId("loc-search")).toHaveTextContent("?tab=history");
    expect(await screen.findByText("History p1 u=false t=all")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: /^Next$/i }));
    expect(await screen.findByText("History p2 u=false t=all")).toBeInTheDocument();

    // Changing history type to "test" resets page back to 1.
    const filterSelect = screen.getByLabelText(/All notifications/i);
    await user.selectOptions(filterSelect, "test");
    expect(await screen.findByText("History p1 u=false t=test")).toBeInTheDocument();

    // Navigate to page 2 again, then toggle Unread only -> sends unreadOnly=true and resets page to 1.
    await user.click(screen.getByRole("button", { name: /^Next$/i }));
    expect(await screen.findByText("History p2 u=false t=test")).toBeInTheDocument();

    await user.click(screen.getByRole("switch", { name: /Unread only/i }));
    expect(await screen.findByText("History p1 u=true t=test")).toBeInTheDocument();
    const lastUrl = historyRequests.at(-1)!;
    expect(lastUrl.searchParams.get("unreadOnly")).toBe("true");
    expect(lastUrl.searchParams.get("type")).toBe("test");
    expect(lastUrl.searchParams.get("page")).toBe("1");

    // External URL navigation syncs tab state in the other direction (?tab=rules).
    await user.click(screen.getByRole("button", { name: "jump-rules" }));
    expect(await screen.findByRole("heading", { name: /Custom reminder rules/i })).toBeInTheDocument();
  });

  it("disables Mark all read when unreadCount=0, prevents duplicate presets, and shows error toasts on 500", async () => {
    const user = userEvent.setup();
    const existingRules: ReminderRuleDto[] = [
      {
        id: "rule-24h",
        offsetMinutes: 1440,
        isEnabled: true,
        channel: "in_app",
        createdAt: "2026-12-01T10:00:00Z",
      },
    ];

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json(existingRules)),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/history`, () =>
        HttpResponse.json({
          items: [
            {
              id: "h-1",
              type: "aired",
              channel: "in_app",
              title: "Show aired",
              body: "Ep 1 aired",
              url: null,
              showId: null,
              episodeReleaseId: null,
              sentAt: "2026-12-02T10:00:00Z",
              deliveryStatus: "delivered",
              readAt: null,
            },
          ],
          page: 1,
          pageSize: 20,
          totalCount: 1,
          totalPages: 1,
        }),
      ),
      http.post(`${BASE}/api/notifications/history/:id/read`, () =>
        HttpResponse.json(
          { title: "Failure", status: 500, detail: "Mark read failed on server" },
          { status: 500 },
        ),
      ),
      http.delete(`${BASE}/api/notifications/rules/:id`, () =>
        HttpResponse.json(
          { title: "Failure", status: 500, detail: "Delete rule failed on server" },
          { status: 500 },
        ),
      ),
    );

    renderWithApp("/notifications?tab=history");

    const markAllBtn = await screen.findByRole("button", { name: /Mark all as read/i });
    expect(markAllBtn).toBeDisabled();

    const markReadBtn = await screen.findByRole("button", { name: /^Mark read$/i });
    await user.click(markReadBtn);
    expect((await screen.findAllByText(/Mark read failed on server/i)).length).toBeGreaterThan(0);

    // Switch to rules tab: 24 hours before (in_app) preset must be disabled, and delete 500 shows error alert.
    await user.click(screen.getByRole("button", { name: /Reminder rules/i }));
    const preset24h = await screen.findByRole("button", { name: /24 hours before/i });
    expect(preset24h).toBeDisabled();
    expect(screen.getByRole("button", { name: /2 hours before/i })).toBeEnabled();

    await user.click(screen.getByRole("button", { name: /^Delete$/i }));
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent(/Delete rule failed on server/i));
  });

  it("resets history page back to 1 when totalPages shrinks to 0 after clearing unread items", async () => {
    const user = userEvent.setup();
    let unreadCleared = false;
    const requestedPages: string[] = [];

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () =>
        HttpResponse.json({ count: unreadCleared ? 0 : 25 }),
      ),
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/history`, ({ request }) => {
        const page = new URL(request.url).searchParams.get("page") ?? "1";
        requestedPages.push(page);
        if (unreadCleared) {
          return HttpResponse.json({
            items: [],
            page: Number(page),
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
          });
        }
        return HttpResponse.json({
          items: [
            {
              id: `h-${page}`,
              type: "aired",
              channel: "in_app",
              title: `Item page ${page}`,
              body: "Body",
              url: null,
              showId: null,
              episodeReleaseId: null,
              sentAt: "2026-12-02T10:00:00Z",
              deliveryStatus: "delivered",
              readAt: null,
            },
          ],
          page: Number(page),
          pageSize: 20,
          totalCount: 25,
          totalPages: 2,
        });
      }),
      http.post(`${BASE}/api/notifications/history/read-all`, () => {
        unreadCleared = true;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderWithApp("/notifications?tab=history");

    expect(await screen.findByText("Item page 1")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /^Next$/i }));
    expect(await screen.findByText("Item page 2")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: /Mark all as read/i }));
    expect(await screen.findByText(/No notifications have been delivered yet/i)).toBeInTheDocument();

    await waitFor(() => expect(requestedPages.at(-1)).toBe("1"));
  });

  it("hardens WebPush setup, test notification feedback, and best-effort unsubscribe on device deletion", async () => {
    const user = userEvent.setup();
    let pushEnabled = false;
    let publicKey: string | null = null;
    let permissionResult: NotificationPermission = "denied";
    let failSubscribe = false;
    let failRegisterApi = false;
    let failTestApi = true;

    const unsubscribeSpy = vi.fn().mockRejectedValue(new Error("sw unsubscribe glitch"));
    const getSubscriptionMock = vi.fn().mockResolvedValue({ unsubscribe: unsubscribeSpy });
    const subscribeMock = vi.fn(async () => {
      if (failSubscribe) {
        throw new Error("PushManager blocked");
      }
      return {
        endpoint: "https://push.example.test/sub/new",
        toJSON: () => ({ keys: { p256dh: "p256dh-val", auth: "auth-val" } }),
      };
    });
    const requestPermissionSpy = vi.fn(async () => permissionResult);

    Object.defineProperty(globalThis, "Notification", {
      configurable: true,
      writable: true,
      value: { requestPermission: requestPermissionSpy },
    });
    Object.defineProperty(globalThis, "PushManager", {
      configurable: true,
      writable: true,
      value: function MockPushManager() {},
    });
    Object.defineProperty(navigator, "serviceWorker", {
      configurable: true,
      writable: true,
      value: {
        ready: Promise.resolve({
          pushManager: { subscribe: subscribeMock, getSubscription: getSubscriptionMock },
        }),
        getRegistration: vi.fn().mockResolvedValue({
          pushManager: { subscribe: subscribeMock, getSubscription: getSubscriptionMock },
        }),
      },
    });

    let devices: DeviceDto[] = [
      {
        id: "dev-1",
        deviceType: "web_push",
        isActive: true,
        createdAt: "2026-12-01T10:00:00Z",
        lastUsedAt: null,
        userAgent: navigator.userAgent,
      },
    ];

    server.use(
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json(devices)),
      http.get(`${BASE}/api/notifications/push/config`, () =>
        HttpResponse.json({ enabled: pushEnabled, publicKey }),
      ),
      http.post(`${BASE}/api/notifications/test`, () => {
        if (failTestApi) {
          return HttpResponse.json({ title: "Error", status: 500, detail: "Queue busy" }, { status: 500 });
        }
        return new HttpResponse(null, { status: 202 });
      }),
      http.post(`${BASE}/api/notifications/devices`, () => {
        if (failRegisterApi) {
          return HttpResponse.json(
            { title: "Error", status: 500, detail: "Device save failed" },
            { status: 500 },
          );
        }
        const created: DeviceDto = {
          id: "dev-2",
          deviceType: "web_push",
          isActive: true,
          createdAt: "2026-12-02T12:00:00Z",
          lastUsedAt: null,
          userAgent: navigator.userAgent,
        };
        devices = [...devices, created];
        return HttpResponse.json(created, { status: 201 });
      }),
      http.delete(`${BASE}/api/notifications/devices/:id`, ({ params }) => {
        devices = devices.filter((d) => d.id !== params.id);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { qc } = renderWithApp("/settings");

    // 1. Missing VAPID key checks config BEFORE requesting browser permission.
    const enableBtn = await screen.findByRole("button", { name: /Enable browser push on this device/i });
    await waitFor(() => expect(enableBtn).toBeEnabled());
    await user.click(enableBtn);
    expect((await screen.findAllByText(/Web Push is not configured on this server/i)).length).toBeGreaterThan(
      0,
    );
    expect(requestPermissionSpy).not.toHaveBeenCalled();

    // 2. Test notification failure surfaces feedback.
    await user.click(screen.getByRole("button", { name: /Send test notification/i }));
    expect((await screen.findAllByText(/Queue busy/i)).length).toBeGreaterThan(0);

    // Test notification success invalidates unread-count & history cleanly.
    failTestApi = false;
    const invSpy = vi.spyOn(qc, "invalidateQueries");
    await user.click(screen.getByRole("button", { name: /Send test notification/i }));
    expect((await screen.findAllByText(/Test notification queued/i)).length).toBeGreaterThan(0);
    expect(invSpy).toHaveBeenCalledWith({ queryKey: ["unread-count"] });
    expect(invSpy).toHaveBeenCalledWith({ queryKey: ["notifications", "history"] });

    // 3. Configure VAPID, simulate permission denied -> error shown, registerDevice not called.
    pushEnabled = true;
    publicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U";
    await act(async () => {
      await qc.invalidateQueries({ queryKey: ["notifications", "push-config"] });
    });
    await waitFor(() =>
      expect(
        qc.getQueryData<{ enabled: boolean; publicKey: string | null }>(["notifications", "push-config"])
          ?.enabled,
      ).toBe(true),
    );

    await user.click(enableBtn);
    expect(requestPermissionSpy).toHaveBeenCalledTimes(1);
    expect((await screen.findAllByText(/Notification permission was denied/i)).length).toBeGreaterThan(0);

    // 4. Grant permission, fail pushManager.subscribe -> error caught cleanly and button re-enabled.
    permissionResult = "granted";
    failSubscribe = true;
    await user.click(enableBtn);
    expect(
      (await screen.findAllByText(/Could not enable browser push notifications/i)).length,
    ).toBeGreaterThan(0);
    expect(enableBtn).toBeEnabled();

    // 5. Subscribe succeeds, registerDevice returns 500 -> error surfaced cleanly.
    failSubscribe = false;
    failRegisterApi = true;
    await user.click(enableBtn);
    expect((await screen.findAllByText(/Device save failed/i)).length).toBeGreaterThan(0);
    expect(enableBtn).toBeEnabled();

    // 6. Deleting registered device succeeds even when pushSubscription.unsubscribe() rejects.
    await user.click(screen.getByRole("button", { name: /^Delete$/i }));
    await waitFor(() => {
      expect(unsubscribeSpy).toHaveBeenCalledTimes(1);
      expect(screen.queryByText(/Registered push devices/i)).not.toBeInTheDocument();
    });
  });

  it("maintains exact 1:1 en/tr translation key parity for notifications and settings namespaces", () => {
    expect(collectKeys(trNotifications).sort()).toEqual(collectKeys(enNotifications).sort());
    expect(collectKeys(trSettings).sort()).toEqual(collectKeys(enSettings).sort());
  });
});
