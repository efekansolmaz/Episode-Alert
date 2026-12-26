import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import i18n from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { server } from "./setup";
import type { UserExportDto, UserProfileDto, UserStatsDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "33333333-3333-3333-3333-333333333333",
    email: "m33@example.com",
    displayName: "M33Tester",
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

function renderApp(initialEntries: string[], language: "en" | "tr" = "en", unreadCount = 0) {
  api.setAccessToken("test-access-token");
  if (i18n.language !== language) {
    void i18n.changeLanguage(language);
  }
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(language))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: unreadCount })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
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
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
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

afterEach(async () => {
  cleanup();
  await i18n.changeLanguage("en");
  vi.restoreAllMocks();
});

describe("Milestone M3.3 — Statistics, iCalendar Subscription & Data Export", () => {
  it("StatsPage renders breakdown, runtime unavailable distinction, and recently watched", async () => {
    const stats: UserStatsDto = {
      totalShows: 4,
      favoriteShows: 2,
      mutedShows: 1,
      byStatus: { watching: 2, planToWatch: 1, completed: 1, paused: 0, dropped: 0 },
      byType: { tv: 3, anime: 1 },
      totalWatchedEpisodes: 3,
      totalTrackedEpisodes: 12,
      watchedTrackedEpisodes: 3,
      watchedEpisodesWithRuntime: 0,
      watchedEpisodesWithoutRuntime: 3,
      estimatedWatchTimeMinutes: null,
      upcomingNext7Days: 2,
      upcomingNext30Days: 5,
      recentlyWatched: [
        {
          episodeId: "ep-1",
          showId: "show-1",
          showTitle: "Solar Drift",
          showType: "tv",
          posterUrl: null,
          seasonNumber: 1,
          episodeNumber: 3,
          episodeTitle: "Orbit",
          runtime: null,
          watchedAt: "2026-11-22T18:00:00Z",
        },
      ],
    };

    server.use(http.get(`${BASE}/api/users/me/stats`, () => HttpResponse.json(stats)));

    renderApp(["/stats"]);

    await screen.findByText("Solar Drift");
    expect(screen.getByText("Unavailable")).toBeInTheDocument();
    expect(screen.getByText(/Runtime metadata is unavailable/i)).toBeInTheDocument();
    expect(screen.getByText(/3 of 12 tracked episodes/i)).toBeInTheDocument();
    expect(screen.getByText(/5 in the next 30 days/i)).toBeInTheDocument();
  });

  it("StatsPage renders empty state when user has no shows or watched episodes", async () => {
    const emptyStats: UserStatsDto = {
      totalShows: 0,
      favoriteShows: 0,
      mutedShows: 0,
      byStatus: { watching: 0, planToWatch: 0, completed: 0, paused: 0, dropped: 0 },
      byType: { tv: 0, anime: 0 },
      totalWatchedEpisodes: 0,
      totalTrackedEpisodes: 0,
      watchedTrackedEpisodes: 0,
      watchedEpisodesWithRuntime: 0,
      watchedEpisodesWithoutRuntime: 0,
      estimatedWatchTimeMinutes: 0,
      upcomingNext7Days: 0,
      upcomingNext30Days: 0,
      recentlyWatched: [],
    };
    server.use(http.get(`${BASE}/api/users/me/stats`, () => HttpResponse.json(emptyStats)));

    renderApp(["/stats"]);
    await screen.findByText(/No viewing statistics yet/i);
  });

  it("SettingsPage manages iCalendar feed lifecycle and triggers JSON & CSV exports", async () => {
    const user = userEvent.setup();
    let hasActiveFeed = false;
    let exportJsonCalls = 0;
    let exportCsvCalls = 0;

    // jsdom does not implement URL.createObjectURL / revokeObjectURL
    const createObjectUrlSpy = vi.fn(() => "blob:mock-download");
    const revokeObjectUrlSpy = vi.fn();
    Object.defineProperty(URL, "createObjectURL", { value: createObjectUrlSpy, configurable: true });
    Object.defineProperty(URL, "revokeObjectURL", { value: revokeObjectUrlSpy, configurable: true });

    const sampleExport: UserExportDto = {
      schemaVersion: 1,
      exportedAtUtc: "2026-11-23T12:00:00Z",
      preferences: makeProfile().preferences,
      regions: [{ countryCode: "US", isPrimary: true }],
      watchlist: [],
      watchedEpisodes: [],
      reminderRules: [],
    };

    server.use(
      http.get(`${BASE}/api/calendar/feed`, () =>
        HttpResponse.json({
          hasActiveFeed,
          createdAt: hasActiveFeed ? "2026-11-23T12:00:00Z" : null,
          lastAccessedAt: null,
        }),
      ),
      http.post(`${BASE}/api/calendar/feed/rotate`, () => {
        hasActiveFeed = true;
        return HttpResponse.json({
          feedPath: "/api/calendar/feed/secret-token-abc.ics",
          createdAt: "2026-11-23T12:00:00Z",
        });
      }),
      http.delete(`${BASE}/api/calendar/feed`, () => {
        hasActiveFeed = false;
        return new HttpResponse(null, { status: 204 });
      }),
      http.get(`${BASE}/api/users/me/export`, ({ request }) => {
        const format = new URL(request.url).searchParams.get("format");
        if (format === "csv") {
          exportCsvCalls++;
          return new HttpResponse("record_type,show_title\r\n", {
            status: 200,
            headers: { "content-type": "text/csv; charset=utf-8" },
          });
        }
        exportJsonCalls++;
        return HttpResponse.json(sampleExport);
      }),
    );

    renderApp(["/settings"]);

    // Generate iCalendar feed URL
    const generateBtn = await screen.findByRole("button", { name: /Generate feed URL/i });
    await user.click(generateBtn);

    const urlInput = await screen.findByLabelText(/Private iCalendar subscription URL/i);
    expect((urlInput as HTMLInputElement).value).toContain("/api/calendar/feed/secret-token-abc.ics");

    // Revoke feed
    const revokeBtn = await screen.findByRole("button", { name: /^Revoke$/i });
    await user.click(revokeBtn);
    await waitFor(() => {
      expect(screen.queryByLabelText(/Private iCalendar subscription URL/i)).not.toBeInTheDocument();
    });

    // Export JSON and CSV
    await user.click(screen.getByRole("button", { name: /Download JSON/i }));
    await screen.findByText(/JSON export downloaded/i);
    expect(exportJsonCalls).toBe(1);

    await user.click(screen.getByRole("button", { name: /Download CSV/i }));
    await screen.findByText(/CSV export downloaded/i);
    expect(exportCsvCalls).toBe(1);
    expect(createObjectUrlSpy).toHaveBeenCalledTimes(2);
  });

  it("Mobile navigation keeps Notifications (with unread badge) in bottom nav and Statistics in top header", async () => {
    server.use(
      http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({ items: [], totalCount: 0, page: 1, pageSize: 20 }),
      ),
      http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
    );

    const { container } = renderApp(["/"], "en", 3);

    const mobileNav = await screen.findByRole("navigation", { name: "Mobile navigation" });
    const notifLink = mobileNav.querySelector('a[href="/notifications"]');
    expect(notifLink).not.toBeNull();
    await waitFor(() => {
      expect(notifLink?.textContent).toContain("3");
    });

    const mobileHeader = container.querySelector("header");
    expect(mobileHeader?.querySelector('a[href="/stats"]')).not.toBeNull();
    expect(mobileHeader?.querySelector('a[href="/settings"]')).not.toBeNull();
  });

  it("StatsPage and CalendarAndExportCards surface error and retry states cleanly", async () => {
    const user = userEvent.setup();
    let statsFail = true;
    server.use(
      http.get(`${BASE}/api/users/me/stats`, () => {
        if (statsFail) {
          return HttpResponse.json({ title: "Server error", status: 500 }, { status: 500 });
        }
        return HttpResponse.json({
          totalShows: 0,
          favoriteShows: 0,
          mutedShows: 0,
          byStatus: { watching: 0, planToWatch: 0, completed: 0, paused: 0, dropped: 0 },
          byType: { tv: 0, anime: 0 },
          totalWatchedEpisodes: 0,
          totalTrackedEpisodes: 0,
          watchedTrackedEpisodes: 0,
          watchedEpisodesWithRuntime: 0,
          watchedEpisodesWithoutRuntime: 0,
          estimatedWatchTimeMinutes: 0,
          upcomingNext7Days: 0,
          upcomingNext30Days: 0,
          recentlyWatched: [],
        });
      }),
    );

    renderApp(["/stats"]);
    const retryBtn = await screen.findByRole("button", { name: /Retry/i });
    statsFail = false;
    await user.click(retryBtn);
    await screen.findByText(/No viewing statistics yet/i);
  });

  it("SettingsPage shows accessible error states when feed status, rotation, or export fails", async () => {
    const user = userEvent.setup();
    server.use(
      http.get(`${BASE}/api/calendar/feed`, () =>
        HttpResponse.json({ title: "Feed unavailable", status: 500 }, { status: 500 }),
      ),
      http.post(`${BASE}/api/calendar/feed/rotate`, () =>
        HttpResponse.json({ title: "Rotate failed", status: 500 }, { status: 500 }),
      ),
      http.get(`${BASE}/api/users/me/export`, () =>
        HttpResponse.json({ title: "Export failed", status: 500 }, { status: 500 }),
      ),
    );

    renderApp(["/settings"]);

    // Feed status error with Retry button
    const alerts = await screen.findAllByRole("alert");
    expect(alerts.length).toBeGreaterThan(0);

    // Rotate error
    await user.click(screen.getByRole("button", { name: /Generate feed URL/i }));
    await screen.findByText(/Rotate failed/i);

    // Export error
    await user.click(screen.getByRole("button", { name: /Download JSON/i }));
    await screen.findByText(/Export failed/i);
  });
});
