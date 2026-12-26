import * as React from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import {
  api,
  getLocalDateKeyInTimeZone,
  getLocalHourInTimeZone,
  parseLocalDateKeyToCalendarDate,
} from "@/lib/utils";
import {
  ChunkErrorBoundary,
  clearAppOwnedCaches,
  lazyWithRetry,
  resetLazyRetryStateForTesting,
} from "@/lib/lazy";
import { server } from "./setup";
import type { ShowSummaryDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(timeZone = "Europe/Istanbul", country = "TR"): UserProfileDto {
  return {
    id: "11111111-1111-1111-1111-111111111111",
    email: "m21@example.com",
    displayName: "M21Tester",
    createdAt: "2026-11-18T10:00:00Z",
    preferences: {
      language: "en",
      timeZone,
      defaultCountryCode: country,
      theme: "dark",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: country, isPrimary: true }],
  };
}

function renderWithRouter(initialEntries: string[], profile = makeProfile(), authenticated = true) {
  if (authenticated) {
    api.setAccessToken("test-access-token");
  }
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "TR", name: "Türkiye" },
        { code: "US", name: "United States" },
        { code: "JP", name: "Japan" },
        { code: "BR", name: "Brazil" },
        { code: "ES", name: "Spain" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
  );

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });
  return render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("Milestone M2.1 — Timezone & DST Date Calculations (P2-UX-01 / P2-UX-03)", () => {
  it("calculates YYYY-MM-DD local date keys accurately across UTC day boundaries", () => {
    const instant = new Date("2026-11-22T23:30:00Z");
    expect(getLocalDateKeyInTimeZone(instant, "UTC")).toBe("2026-11-22");
    expect(getLocalDateKeyInTimeZone(instant, "America/Los_Angeles")).toBe("2026-11-22");
    expect(getLocalDateKeyInTimeZone(instant, "Europe/Istanbul")).toBe("2026-11-23");
    expect(getLocalDateKeyInTimeZone(instant, "Asia/Tokyo")).toBe("2026-11-23");
  });

  it("handles DST spring-forward and fall-back boundaries in America/New_York and Europe/London", () => {
    // 2026-03-08 America/New_York springs forward at 02:00 EST (07:00 UTC) -> 03:00 EDT
    expect(getLocalHourInTimeZone(new Date("2026-03-08T06:30:00Z"), "America/New_York")).toBe(1);
    expect(getLocalHourInTimeZone(new Date("2026-03-08T07:30:00Z"), "America/New_York")).toBe(3);
    expect(getLocalDateKeyInTimeZone(new Date("2026-03-08T04:30:00Z"), "America/New_York")).toBe(
      "2026-03-07",
    );
    expect(getLocalDateKeyInTimeZone(new Date("2026-03-08T05:30:00Z"), "America/New_York")).toBe(
      "2026-03-08",
    );

    // 2026-11-01 America/New_York falls back at 02:00 EDT (06:00 UTC) -> 01:00 EST
    expect(getLocalHourInTimeZone(new Date("2026-11-01T05:30:00Z"), "America/New_York")).toBe(1);
    expect(getLocalHourInTimeZone(new Date("2026-11-01T06:30:00Z"), "America/New_York")).toBe(1);

    // 2026-03-29 Europe/London springs forward at 01:00 GMT (01:00 UTC) -> 02:00 BST
    expect(getLocalHourInTimeZone(new Date("2026-03-29T00:30:00Z"), "Europe/London")).toBe(0);
    expect(getLocalHourInTimeZone(new Date("2026-03-29T01:30:00Z"), "Europe/London")).toBe(2);

    // Invalid timezone safely falls back to UTC
    expect(getLocalDateKeyInTimeZone(new Date("2026-11-22T23:30:00Z"), "Invalid/Zone")).toBe("2026-11-22");
    const noon = parseLocalDateKeyToCalendarDate("2026-03-08");
    expect(noon.getFullYear()).toBe(2026);
    expect(noon.getMonth()).toBe(2);
    expect(noon.getDate()).toBe(8);
  });

  it("highlights today in Calendar Month view using the user's configured IANA timezone and keeps 7-column grid", async () => {
    const profile = makeProfile("Asia/Tokyo", "JP");
    const expectedTodayKey = getLocalDateKeyInTimeZone(new Date(), "Asia/Tokyo");
    server.use(
      http.get(`${BASE}/api/calendar`, () =>
        HttpResponse.json({
          countryCode: "JP",
          timeZone: "Asia/Tokyo",
          from: "2026-11-01",
          to: "2026-11-30",
          items: [],
        }),
      ),
    );

    const { container } = renderWithRouter(["/calendar"], profile);
    await waitFor(
      () => {
        const todayCell = container.querySelector(`[data-date="${expectedTodayKey}"][data-today="true"]`);
        expect(todayCell).not.toBeNull();
      },
      { timeout: 5000 },
    );
    const grid = container.querySelector(".grid.grid-cols-7");
    expect(grid).not.toBeNull();
    expect(container.querySelectorAll('[data-empty="true"]').length).toBeGreaterThan(20);
  });
});

describe("Milestone M2.1 — Lazy Chunk Retry & App-Owned Cache Cleanup (P2-FE-01)", () => {
  afterEach(() => {
    resetLazyRetryStateForTesting();
    vi.restoreAllMocks();
  });

  it("clears only application-owned Service Worker caches and preserves unrelated caches", async () => {
    const deleted: string[] = [];
    const fakeCaches = {
      keys: vi
        .fn()
        .mockResolvedValue(["workbox-precache-v2-abc", "episodealert-static-v1", "unrelated-cache"]),
      delete: vi.fn().mockImplementation(async (name: string) => {
        deleted.push(name);
        return true;
      }),
    };
    vi.stubGlobal("caches", fakeCaches);

    await clearAppOwnedCaches();

    expect(deleted).toEqual(["workbox-precache-v2-abc", "episodealert-static-v1"]);
    expect(deleted).not.toContain("unrelated-cache");
    vi.unstubAllGlobals();
  });

  it("handles unavailable sessionStorage safely, reloads once on ChunkLoadError, and shows fallback without looping", async () => {
    const throwingStorage: Pick<Storage, "getItem" | "setItem" | "removeItem"> = {
      getItem: () => {
        throw new Error("SecurityError: storage disabled");
      },
      setItem: () => {
        throw new Error("SecurityError: storage disabled");
      },
      removeItem: () => {
        throw new Error("SecurityError: storage disabled");
      },
    };
    const reload = vi.fn();
    const clearCaches = vi.fn().mockResolvedValue(undefined);
    const failingFactory = () =>
      Promise.reject(new Error("Failed to fetch dynamically imported module: /assets/Broken.js"));

    // First mount: triggers one reload + cache cleanup
    const FirstLazy = lazyWithRetry(failingFactory, "test-chunk-key", {
      storage: throwingStorage,
      reload,
      clearAppCaches: clearCaches,
    });
    render(
      <ChunkErrorBoundary>
        <React.Suspense fallback={<div>Loading chunk...</div>}>
          <FirstLazy />
        </React.Suspense>
      </ChunkErrorBoundary>,
    );

    await waitFor(() => {
      expect(clearCaches).toHaveBeenCalledTimes(1);
      expect(reload).toHaveBeenCalledTimes(1);
    });

    // Second mount for the same chunkKey: in-memory guard blocks a second reload and renders ChunkErrorBoundary
    const consoleSpy = vi.spyOn(console, "error").mockImplementation(() => {});
    const SecondLazy = lazyWithRetry(failingFactory, "test-chunk-key", {
      storage: throwingStorage,
      reload,
      clearAppCaches: clearCaches,
    });
    render(
      <ChunkErrorBoundary>
        <React.Suspense fallback={<div>Loading chunk...</div>}>
          <SecondLazy />
        </React.Suspense>
      </ChunkErrorBoundary>,
    );

    expect(await screen.findByText(/page failed to load/i)).toBeInTheDocument();
    expect(reload).toHaveBeenCalledTimes(1);
    consoleSpy.mockRestore();
  });
});

describe("Milestone M2.1 — Discover Import Error, Watchlist Confirm, Settings Countries & Reset Token", () => {
  it("displays an accessible error alert when Discover show import fails (P2-FE-02)", async () => {
    const user = userEvent.setup();
    const summary: ShowSummaryDto = {
      id: null,
      sourceKey: "tvmaze:555",
      title: "Broken Signal",
      originalTitle: null,
      overview: null,
      posterUrl: null,
      backdropUrl: null,
      showType: "tv",
      status: "running",
      firstAirDate: "2026-01-01",
      year: 2026,
      genres: ["Drama"],
      originCountry: "US",
      isFollowed: false,
      isDemo: false,
      sources: ["tvmaze"],
    };
    server.use(
      http.get(`${BASE}/api/shows/genres`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/popular`, () =>
        HttpResponse.json({ items: [], providers: [], source: "catalog" }),
      ),
      http.get(`${BASE}/api/shows/search`, () =>
        HttpResponse.json({
          items: [summary],
          providers: [{ provider: "tvmaze", status: "ok", message: null }],
        }),
      ),
      http.post(`${BASE}/api/shows/import`, () =>
        HttpResponse.json(
          { title: "Provider unavailable", detail: "Upstream provider timed out." },
          { status: 503 },
        ),
      ),
    );

    renderWithRouter(["/discover"]);
    const input = await screen.findByPlaceholderText(/search tv series or anime/i);
    await user.type(input, "Broken");

    const btns = await screen.findAllByText("Broken Signal");
    await user.click(btns[0]);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/upstream provider timed out/i);
  });

  it("requires confirmation before unfollowing on My Shows and supports Cancel + Confirm (P2-UX-02)", async () => {
    const user = userEvent.setup();
    let deleteCount = 0;
    const showId = "44444444-4444-4444-4444-444444444444";

    server.use(
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({
          items: [
            {
              show: {
                id: showId,
                sourceKey: "tvmaze:1",
                title: "Confirm Me",
                originalTitle: null,
                overview: null,
                posterUrl: null,
                backdropUrl: null,
                showType: "tv",
                status: "running",
                firstAirDate: "2026-01-01",
                year: 2026,
                genres: [],
                originCountry: "US",
                isFollowed: true,
                isDemo: false,
                sources: ["tvmaze"],
              },
              addedAt: "2026-11-18T10:00:00Z",
              isFavorite: false,
              trackingStatus: "watching",
              nextRelease: null,
              watchedCount: 0,
              totalEpisodes: 5,
            },
          ],
          page: 1,
          pageSize: 100,
          totalCount: 1,
          totalPages: 1,
        }),
      ),
      http.delete(`${BASE}/api/shows/${showId}/follow`, () => {
        deleteCount++;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderWithRouter(["/my-shows"]);
    const removeBtn = await screen.findByRole("button", { name: /^remove$/i });
    await user.click(removeBtn);

    expect(await screen.findByRole("alertdialog")).toBeInTheDocument();
    expect(deleteCount).toBe(0);

    // Cancel aborts removal
    await user.click(screen.getByRole("button", { name: /cancel/i }));
    expect(screen.queryByRole("alertdialog")).not.toBeInTheDocument();
    expect(deleteCount).toBe(0);

    // Confirm executes DELETE
    await user.click(removeBtn);
    const dialog = await screen.findByRole("alertdialog");
    const confirmBtn = dialog.querySelector("button:last-child") as HTMLButtonElement;
    await user.click(confirmBtn);

    await waitFor(() => {
      expect(deleteCount).toBe(1);
    });
  });

  it("allows selecting any supported country in Settings additional regions and hides reset token input when ?token= is in URL (P2-UX-03)", async () => {
    const user = userEvent.setup();
    server.use(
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
      http.get(`${BASE}/api/notifications/push/config`, () =>
        HttpResponse.json({ enabled: false, publicKey: null }),
      ),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
    );

    const { unmount } = renderWithRouter(["/settings"]);
    const addSelect = await screen.findByLabelText(/additional followed countries/i);
    await waitFor(() => {
      expect(addSelect.querySelector('option[value="BR"]')).not.toBeNull();
    });
    await user.selectOptions(addSelect, "BR");
    expect(await screen.findByRole("button", { name: /remove BR/i })).toBeInTheDocument();
    unmount();

    // Reset password with ?token= hides raw token input and submits the URL token
    let submittedToken = "";
    server.use(
      http.post(`${BASE}/api/auth/refresh`, () => HttpResponse.json({}, { status: 401 })),
      http.post(`${BASE}/api/auth/reset-password`, async ({ request }) => {
        const body = (await request.json()) as { token: string };
        submittedToken = body.token;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderWithRouter(["/reset-password?email=m21@example.com&token=url-secret-token"], makeProfile(), false);
    const newPasswordInput = await screen.findByLabelText(/new password/i);
    expect(screen.queryByLabelText(/reset token/i)).not.toBeInTheDocument();
    await user.type(newPasswordInput, "NewSecurePass123");
    await user.click(screen.getByRole("button", { name: /reset password/i }));

    await waitFor(() => {
      expect(submittedToken).toBe("url-secret-token");
    });
  });
});
