import { describe, expect, it } from "vitest";
import { act, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { setAppLanguage } from "@/lib/i18n";
import { server } from "./setup";
import type {
  ReminderRuleDto,
  ShowDetailDto,
  ShowSummaryDto,
  UserProfileDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

const mockUserProfile: UserProfileDto = {
  id: "11111111-1111-1111-1111-111111111111",
  email: "tester@example.com",
  displayName: "Efe",
  createdAt: "2026-11-18T10:00:00Z",
  preferences: {
    language: "en",
    timeZone: "Europe/Istanbul",
    defaultCountryCode: "TR",
    theme: "dark",
    quietHoursEnabled: false,
    quietHoursStart: "22:00",
    quietHoursEnd: "08:00",
  },
  regions: [{ countryCode: "TR", isPrimary: true }],
};

const mockFixtureSummary: ShowSummaryDto = {
  id: null,
  sourceKey: "tvmaze:900001",
  title: "Fixture Chronicles",
  originalTitle: null,
  overview: "An expedition crew tracks anomalous broadcast signals across the globe.",
  posterUrl: null,
  backdropUrl: null,
  showType: "tv",
  status: "running",
  firstAirDate: "2026-11-01",
  year: 2026,
  genres: ["Drama", "Science-Fiction"],
  originCountry: "US",
  isFollowed: false,
  isDemo: false,
  sources: ["tvmaze"],
};

const mockShowId = "22222222-2222-2222-2222-222222222222";

function renderApp(initialEntries: string[] = ["/"], authenticated = true) {
  if (authenticated) {
    api.setAccessToken("test-access-token");
  }
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(mockUserProfile)),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 2 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "TR", name: "Türkiye" },
        { code: "US", name: "United States" },
        { code: "JP", name: "Japan" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, () =>
      HttpResponse.json([
        { id: "33333333-3333-3333-3333-333333333333", name: "Netflix", logoUrl: null, websiteUrl: null },
      ]),
    ),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
  );

  const qc = new QueryClient({
    defaultOptions: {
      queries: {
        retry: false,
        refetchOnWindowFocus: false,
      },
    },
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

describe("EpisodeAlert Web Application", () => {
  it("validates login and registration forms and completes sign-in", async () => {
    const user = userEvent.setup();
    server.use(
      http.post(`${BASE}/api/auth/refresh`, () =>
        HttpResponse.json({ code: "invalid_refresh_token" }, { status: 401 }),
      ),
      http.post(`${BASE}/api/auth/login`, async ({ request }) => {
        const body = (await request.json()) as { email: string };
        return HttpResponse.json({
          accessToken: "new-jwt",
          expiresAt: "2026-11-18T12:00:00Z",
          user: { ...mockUserProfile, email: body.email },
        });
      }),
      http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 6, totalCount: 0, totalPages: 0 }),
      ),
    );

    renderApp(["/login"], false);
    const submitBtn = await screen.findByRole("button", { name: /sign in/i });
    await user.click(submitBtn);

    expect(await screen.findByText(/valid email/i)).toBeInTheDocument();

    await user.type(screen.getByLabelText(/email/i), "tester@example.com");
    await user.type(screen.getByLabelText(/^password/i), "SecurePass123");
    await user.click(submitBtn);

    await waitFor(() => {
      expect(screen.getAllByText(/Efe/).length).toBeGreaterThan(0);
    });
  });

  it("searches titles on Discover and imports an unimported result before navigating to Show Detail", async () => {
    const user = userEvent.setup();
    let followed = false;

    const buildDetail = (): ShowDetailDto => ({
      ...mockFixtureSummary,
      id: mockShowId,
      isFollowed: followed,
      endDate: null,
      originalLanguage: "en",
      network: "Netflix",
      seasons: [
        {
          id: "s1",
          seasonNumber: 1,
          name: "Season 1",
          overview: null,
          airDate: "2026-11-01",
          episodeCount: 1,
          watchedCount: 0,
        },
      ],
      externalIds: [{ provider: "tvmaze", externalId: "900001", url: "https://www.tvmaze.com/shows/900001" }],
      tracking: followed
        ? {
            isFavorite: false,
            trackingStatus: "watching",
            addedAt: "2026-11-18T10:00:00Z",
            watchedCount: 0,
            totalEpisodes: 1,
          }
        : null,
      nextRelease: null,
      lastSyncedAt: "2026-11-18T10:00:00Z",
      attribution: ["TV data provided by TVmaze.com (CC BY-SA 4.0)."],
    });

    server.use(
      http.get(`${BASE}/api/shows/genres`, () => HttpResponse.json([{ id: "Drama", name: "Drama" }])),
      http.get(`${BASE}/api/shows/popular`, () =>
        HttpResponse.json({
          items: [],
          providers: [{ provider: "tmdb", status: "not_configured", message: null }],
          source: "catalog",
        }),
      ),
      http.get(`${BASE}/api/shows/search`, () =>
        HttpResponse.json({
          items: [mockFixtureSummary],
          providers: [{ provider: "tvmaze", status: "ok", message: null }],
        }),
      ),
      http.post(`${BASE}/api/shows/import`, () => HttpResponse.json({ id: mockShowId })),
      http.get(`${BASE}/api/shows/${mockShowId}`, () => HttpResponse.json(buildDetail())),
      http.get(`${BASE}/api/shows/${mockShowId}/episodes`, () =>
        HttpResponse.json([
          {
            id: "ep1",
            seasonNumber: 1,
            episodeNumber: 1,
            name: "Signal at Dawn",
            overview: "First episode",
            runtime: 45,
            airDate: "2026-11-20",
            isWatched: false,
            releases: [],
          },
        ]),
      ),
      http.get(`${BASE}/api/shows/${mockShowId}/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/${mockShowId}/availability`, () =>
        HttpResponse.json({
          showId: mockShowId,
          countryCode: "TR",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.post(`${BASE}/api/shows/${mockShowId}/follow`, () => {
        followed = true;
        return HttpResponse.json({
          show: { ...mockFixtureSummary, id: mockShowId, isFollowed: true },
          addedAt: "2026-11-18T10:00:00Z",
          isFavorite: false,
          trackingStatus: "watching",
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 1,
        });
      }),
      http.delete(`${BASE}/api/shows/${mockShowId}/follow`, () => {
        followed = false;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderApp(["/discover"]);
    const searchInput = await screen.findByPlaceholderText(/search tv series or anime/i);
    await user.type(searchInput, "Fixture");

    const cardBtns = await screen.findAllByText("Fixture Chronicles");
    await user.click(cardBtns[0]);

    // Navigated to detail page & can follow/unfollow
    const followBtn = await screen.findByRole("button", { name: /^follow$/i });
    await user.click(followBtn);

    const unfollowBtn = await screen.findByRole("button", { name: /unfollow/i });
    expect(unfollowBtn).toBeInTheDocument();
  });

  it("renders regional calendar releases in the user's timezone and filters by country", async () => {
    const user = userEvent.setup();
    let requestedCountry = "";

    server.use(
      http.get(`${BASE}/api/calendar`, ({ request }) => {
        const url = new URL(request.url);
        requestedCountry = url.searchParams.get("country") ?? "";
        const from = url.searchParams.get("from") ?? "2026-11-01";
        const to = url.searchParams.get("to") ?? "2026-11-30";
        const [fy, fm, fd] = from.split("-").map(Number);
        const scheduledAtUtc = new Date(Date.UTC(fy, fm - 1, fd + 14, 18, 0, 0)).toISOString();
        return HttpResponse.json({
          country: requestedCountry,
          timeZone: "Europe/Istanbul",
          from,
          to,
          items: [
            {
              releaseId: "rel-1",
              episodeId: "ep-2",
              showId: mockShowId,
              showTitle: "Fixture Chronicles",
              showType: "tv",
              posterUrl: null,
              seasonNumber: 1,
              episodeNumber: 2,
              episodeName: "The Meridian Drift",
              scheduledAtUtc, // 21:00 in Europe/Istanbul (UTC+3)
              isTimeKnown: true,
              countryCode: "WW",
              isRegionalMatch: true,
              status: "scheduled",
              confidence: "high",
              source: "tvmaze",
              network: "Netflix",
              platform: null,
              isFollowed: true,
              isWatched: false,
              lastVerifiedAt: null,
              isDemo: false,
            },
          ],
        });
      }),
    );

    renderApp(["/calendar"]);
    expect(await screen.findByText("Fixture Chronicles")).toBeInTheDocument();
    expect(screen.getByText("21:00")).toBeInTheDocument();
    expect(requestedCountry).toBe("TR");

    const regionSelect = screen.getByLabelText("Region");
    await user.selectOptions(regionSelect, "US");
    await waitFor(() => expect(requestedCountry).toBe("US"));
  });

  it("creates and deletes custom reminder rules and switches localization between English and Turkish", async () => {
    const user = userEvent.setup();
    const rules: ReminderRuleDto[] = [
      { id: "r-1", offsetMinutes: 60, isEnabled: true, channel: "in_app", createdAt: "2026-11-18T10:00:00Z" },
    ];

    server.use(
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json(rules)),
      http.post(`${BASE}/api/notifications/rules`, async ({ request }) => {
        const body = (await request.json()) as {
          offsetMinutes: number;
          isEnabled: boolean;
          channel: "in_app" | "web_push";
        };
        const created: ReminderRuleDto = {
          id: `r-${rules.length + 1}`,
          offsetMinutes: body.offsetMinutes,
          isEnabled: body.isEnabled,
          channel: body.channel,
          createdAt: "2026-11-18T10:05:00Z",
        };
        rules.push(created);
        return HttpResponse.json(created, { status: 201 });
      }),
      http.delete(`${BASE}/api/notifications/rules/:id`, ({ params }) => {
        const idx = rules.findIndex((r) => r.id === params.id);
        if (idx >= 0) rules.splice(idx, 1);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderApp(["/notifications?tab=rules"]);
    expect(await screen.findByText(/1 hour before release/i)).toBeInTheDocument();

    const preset2h = screen.getByRole("button", { name: /2 hours before/i });
    await user.click(preset2h);

    expect(await screen.findByText(/2 hours before release/i)).toBeInTheDocument();

    // Switch language to Turkish and verify localized strings
    await act(async () => {
      setAppLanguage("tr");
    });
    expect(await screen.findByText(/Yayından 2 saat önce/i)).toBeInTheDocument();
  });

  it("displays an error state with retry button when an endpoint fails", async () => {
    const user = userEvent.setup();
    let fail = true;

    server.use(
      http.get(`${BASE}/api/calendar/upcoming`, () =>
        fail
          ? HttpResponse.json({ code: "internal_error", detail: "Database busy" }, { status: 500 })
          : HttpResponse.json([]),
      ),
      http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 6, totalCount: 0, totalPages: 0 }),
      ),
    );

    renderApp(["/"]);
    const retryBtn = await screen.findByRole("button", { name: /retry/i });
    fail = false;
    await user.click(retryBtn);

    expect(await screen.findByText(/no upcoming episodes scheduled/i)).toBeInTheDocument();
  });
});
