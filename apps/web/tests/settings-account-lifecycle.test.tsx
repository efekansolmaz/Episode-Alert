import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import type { SessionDto, UserProfileDto } from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enSettings from "@/locales/en/settings.json";
import trSettings from "@/locales/tr/settings.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "11111111-1111-1111-1111-111111111111",
    email: "lifecycle@example.com",
    displayName: "LifecycleUser",
    createdAt: "2026-11-18T10:00:00Z",
    preferences: {
      language,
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

function renderSettings(sessions: SessionDto[], language: "en" | "tr" = "en") {
  api.setAccessToken("test-access-token");
  if (i18n.language !== language) {
    void i18n.changeLanguage(language);
  }

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(language))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 2 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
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
    http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/push/config`, () =>
      HttpResponse.json({ enabled: false, publicKey: null }),
    ),
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
    http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json(sessions)),
  );

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });
  qc.setQueryData(["watchlist", "cached"], { items: [] });

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/settings"]}>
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

describe("SettingsPage Account Lifecycle & Active Sessions (PROD-015)", () => {
  it("lists active sessions, marks current session, and revokes a single non-current session", async () => {
    const user = userEvent.setup();
    let sessions: SessionDto[] = [
      {
        familyId: "fam-current",
        createdAt: "2026-12-02T09:00:00Z",
        expiresAt: "2027-01-01T09:00:00Z",
        createdByIp: "203.0.113.10",
        userAgent: "Chrome Desktop",
        isCurrent: true,
      },
      {
        familyId: "fam-other",
        createdAt: "2026-12-01T14:00:00Z",
        expiresAt: "2026-12-31T14:00:00Z",
        createdByIp: "198.51.100.7",
        userAgent: "Firefox Android",
        isCurrent: false,
      },
    ];

    renderSettings(sessions);
    server.use(
      http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json(sessions)),
      http.delete(`${BASE}/api/auth/sessions/:familyId`, ({ params }) => {
        expect(params.familyId).toBe("fam-other");
        sessions = sessions.filter((s) => s.familyId !== "fam-other");
        return new HttpResponse(null, { status: 204 });
      }),
    );

    expect(await screen.findByText("Chrome Desktop")).toBeInTheDocument();
    expect(screen.getByText("Current session")).toBeInTheDocument();
    expect(screen.getByText("Firefox Android")).toBeInTheDocument();

    const revokeButtons = screen.getAllByRole("button", { name: /^Revoke$/i });
    await user.click(revokeButtons[1]);

    await waitFor(() => {
      expect(screen.queryByText("Firefox Android")).not.toBeInTheDocument();
    });
    expect(screen.getByText("Chrome Desktop")).toBeInTheDocument();
    expect(api.getAccessToken()).toBe("test-access-token");
  });

  it("logout-all revokes all sessions, clears access token and auth caches, and redirects to LandingPage", async () => {
    const user = userEvent.setup();
    const { qc } = renderSettings([
      {
        familyId: "fam-current",
        createdAt: "2026-12-02T09:00:00Z",
        expiresAt: "2027-01-01T09:00:00Z",
        createdByIp: "203.0.113.10",
        userAgent: "Chrome Desktop",
        isCurrent: true,
      },
    ]);

    server.use(
      http.post(`${BASE}/api/auth/logout-all`, ({ request }) => {
        expect(request.headers.get("X-EpisodeAlert-Client")).toBe("web");
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const logoutAllBtn = await screen.findByRole("button", { name: /Sign out all devices/i });
    await user.click(logoutAllBtn);

    await screen.findByText(/Global TV Series & Anime Release Tracker/i);
    await waitFor(() => {
      expect(api.getAccessToken()).toBeNull();
      expect(qc.getQueryData(["watchlist", "cached"])).toBeUndefined();
      expect(qc.getQueryData(["auth", "sessions"])).toBeUndefined();
    });
  });

  it("shows error when delete-account password is wrong and clears state + redirects on confirmed deletion", async () => {
    const user = userEvent.setup();
    const { qc } = renderSettings([
      {
        familyId: "fam-current",
        createdAt: "2026-12-02T09:00:00Z",
        expiresAt: "2027-01-01T09:00:00Z",
        createdByIp: null,
        userAgent: "Chrome Desktop",
        isCurrent: true,
      },
    ]);

    server.use(
      http.delete(`${BASE}/api/users/me`, async ({ request }) => {
        expect(request.headers.get("X-EpisodeAlert-Client")).toBe("web");
        const body = (await request.json()) as { currentPassword: string };
        if (body.currentPassword !== "ValidPass!23") {
          return HttpResponse.json(
            {
              title: "Validation failed",
              status: 400,
              detail: "Current password is incorrect.",
              code: "validation_failed",
            },
            { status: 400 },
          );
        }
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const passwordInput = await screen.findByLabelText(/Confirm your current password/i);
    await user.type(passwordInput, "WrongPass");
    await user.click(screen.getByRole("button", { name: /^Delete account$/i }));

    expect(await screen.findByRole("alertdialog")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /Yes, delete my account/i }));

    expect(await screen.findByText(/Current password is incorrect/i)).toBeInTheDocument();
    expect(api.getAccessToken()).toBe("test-access-token");

    await user.clear(passwordInput);
    await user.type(passwordInput, "ValidPass!23");
    await user.click(screen.getByRole("button", { name: /^Delete account$/i }));
    await user.click(screen.getByRole("button", { name: /Yes, delete my account/i }));

    await screen.findByText(/Global TV Series & Anime Release Tracker/i);
    await waitFor(() => {
      expect(api.getAccessToken()).toBeNull();
      expect(qc.getQueryData(["me"])).toBeUndefined();
      expect(qc.getQueryData(["auth", "sessions"])).toBeUndefined();
      expect(qc.getQueryData(["watchlist", "cached"])).toBeUndefined();
    });
  });

  it("maintains exact en/tr translation key parity for settings namespace", () => {
    expect(collectKeys(trSettings).sort()).toEqual(collectKeys(enSettings).sort());
  });
});
