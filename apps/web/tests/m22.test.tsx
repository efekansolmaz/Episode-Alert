import { describe, expect, it } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { server } from "./setup";
import type {
  DeviceDto,
  EpisodeDto,
  ReminderRuleDto,
  ShowDetailDto,
  UserProfileDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "22222222-2222-2222-2222-222222222222",
    email: "m22@example.com",
    displayName: "M22Tester",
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

function renderApp(initialEntries: string[]) {
  api.setAccessToken("test-access-token");
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "TR", name: "Türkiye" },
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

describe("Milestone M2.2 — Batch Season Progress & WebPush Device Warning", () => {
  it("ShowDetailPage marks and unmarks an entire season watched via batch endpoints", async () => {
    const showId = "aaaa1111-1111-1111-1111-111111111111";
    let seasonWatched = false;
    let putCalls = 0;
    let deleteCalls = 0;

    const detail: ShowDetailDto = {
      id: showId,
      sourceKey: "tvmaze:900001",
      title: "Batch Progress Chronicles",
      originalTitle: null,
      overview: "Test show for batch season progress.",
      posterUrl: null,
      backdropUrl: null,
      showType: "tv",
      status: "running",
      firstAirDate: "2026-01-01",
      year: 2026,
      genres: ["Drama"],
      originCountry: "US",
      isFollowed: true,
      isDemo: false,
      sources: ["tvmaze"],
      endDate: null,
      originalLanguage: "en",
      network: "HBO",
      seasons: [
        {
          id: "s1",
          seasonNumber: 1,
          name: "Season 1",
          overview: null,
          airDate: "2026-01-01",
          episodeCount: 2,
          watchedCount: 0,
        },
      ],
      externalIds: [],
      tracking: {
        isFavorite: false,
        trackingStatus: "watching",
        addedAt: "2026-11-18T10:00:00Z",
        watchedCount: 0,
        totalEpisodes: 2,
      },
      nextRelease: null,
      lastSyncedAt: "2026-11-18T10:00:00Z",
      attribution: [],
    };

    server.use(
      http.get(`${BASE}/api/shows/${showId}`, () => HttpResponse.json(detail)),
      http.get(`${BASE}/api/shows/${showId}/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/${showId}/availability`, () =>
        HttpResponse.json({ showId, countryCode: "US", status: "no_data", platforms: [], attribution: null }),
      ),
      http.get(`${BASE}/api/shows/${showId}/episodes`, () => {
        const eps: EpisodeDto[] = [
          {
            id: "ep1",
            seasonNumber: 1,
            episodeNumber: 1,
            name: "Ep 1",
            overview: null,
            runtime: 45,
            airDate: "2026-01-01",
            isWatched: seasonWatched,
            releases: [],
          },
          {
            id: "ep2",
            seasonNumber: 1,
            episodeNumber: 2,
            name: "Ep 2",
            overview: null,
            runtime: 45,
            airDate: "2026-01-08",
            isWatched: seasonWatched,
            releases: [],
          },
        ];
        return HttpResponse.json(eps);
      }),
      http.put(`${BASE}/api/shows/${showId}/seasons/1/progress`, () => {
        putCalls++;
        seasonWatched = true;
        return HttpResponse.json({
          showId,
          seasonNumber: 1,
          affectedCount: 2,
          watchedCount: 2,
          totalCount: 2,
        });
      }),
      http.delete(`${BASE}/api/shows/${showId}/seasons/1/progress`, () => {
        deleteCalls++;
        seasonWatched = false;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const user = userEvent.setup();
    renderApp([`/shows/${showId}`]);

    const markBtn = await screen.findByRole("button", { name: /Mark season watched/i });
    await user.click(markBtn);

    await waitFor(() => {
      expect(putCalls).toBe(1);
    });

    const unmarkBtn = await screen.findByRole("button", { name: /Unmark season watched/i });
    await user.click(unmarkBtn);

    await waitFor(() => {
      expect(deleteCalls).toBe(1);
    });
    await screen.findByRole("button", { name: /Mark season watched/i });
  });

  it("NotificationsPage warns when enabled web_push rules exist with zero active push devices", async () => {
    const rules: ReminderRuleDto[] = [
      {
        id: "r1",
        offsetMinutes: 60,
        isEnabled: true,
        channel: "web_push",
        createdAt: "2026-11-18T10:00:00Z",
      },
    ];
    const devices: DeviceDto[] = [
      {
        id: "d1",
        deviceType: "web_push",
        isActive: false,
        createdAt: "2026-11-18T10:00:00Z",
        lastUsedAt: null,
        userAgent: "Chrome",
      },
    ];

    server.use(
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json(rules)),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json(devices)),
    );

    renderApp(["/notifications?tab=rules"]);

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toMatch(/No active WebPush device registered/i);
    expect(screen.getByRole("link", { name: /Open Settings/i }).getAttribute("href")).toBe("/settings");
  });

  it("NotificationsPage hides WebPush device warning when an active push device is registered", async () => {
    const rules: ReminderRuleDto[] = [
      {
        id: "r1",
        offsetMinutes: 60,
        isEnabled: true,
        channel: "web_push",
        createdAt: "2026-11-18T10:00:00Z",
      },
    ];
    const devices: DeviceDto[] = [
      {
        id: "d1",
        deviceType: "web_push",
        isActive: true,
        createdAt: "2026-11-18T10:00:00Z",
        lastUsedAt: null,
        userAgent: "Chrome",
      },
    ];

    server.use(
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json(rules)),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json(devices)),
    );

    renderApp(["/notifications?tab=rules"]);

    await screen.findByText(/before release/i);
    expect(screen.queryByText(/No active WebPush device registered/i)).toBeNull();
  });
});
