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
  Paged,
  ShowSummaryDto,
  UpNextItemDto,
  UserProfileDto,
  UserShowDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "33333333-3333-3333-3333-333333333333",
    email: "m31@example.com",
    displayName: "M31Tester",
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

function renderApp(initialEntries: string[], extraHandlers: Parameters<typeof server.use> = []) {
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
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/shows`, () =>
      HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
    ),
  );
  if (extraHandlers.length > 0) {
    server.use(...extraHandlers);
  }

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

describe("Milestone M3.1 — Up Next, Watchlist Status/Pagination & Discover Pagination", () => {
  it("Dashboard Up Next renders episode info, prevents duplicate submissions, and advances on success", async () => {
    let step = 1;
    let markCalls = 0;
    let resolveMark!: () => void;

    const ep1: UpNextItemDto = {
      showId: "show-1",
      showTitle: "Signal Runners",
      showType: "tv",
      posterUrl: null,
      episodeId: "ep-1",
      seasonNumber: 1,
      episodeNumber: 2,
      episodeName: "Second Signal",
      airDate: "2026-11-15",
      scheduledAtUtc: "2026-11-15T18:00:00Z",
      isTimeKnown: true,
      countryCode: "US",
      releaseStatus: "aired_confirmed",
      remainingAiredUnwatchedCount: 2,
      lastWatchedAt: "2026-11-14T20:00:00Z",
    };
    const ep2: UpNextItemDto = {
      ...ep1,
      episodeId: "ep-2",
      episodeNumber: 3,
      episodeName: "Third Signal",
      remainingAiredUnwatchedCount: 1,
    };

    server.use(
      http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json(step === 1 ? [ep1] : [ep2])),
      http.put(`${BASE}/api/episodes/ep-1/progress`, async () => {
        markCalls++;
        await new Promise<void>((r) => {
          resolveMark = r;
        });
        step = 2;
        return HttpResponse.json({ episodeId: "ep-1", showId: "show-1", watchedAt: "2026-11-22T12:00:00Z" });
      }),
    );

    const user = userEvent.setup();
    renderApp(["/"]);

    await screen.findByRole("link", { name: "Signal Runners" });
    expect(screen.getByText("S01E02")).toBeInTheDocument();
    expect(screen.getByText(/Second Signal/)).toBeInTheDocument();
    expect(screen.getByText(/2 unwatched episodes/i)).toBeInTheDocument();

    const btn = screen.getByRole("button", { name: /Mark watched Signal Runners S01E02/i });
    await user.click(btn);
    // Second rapid click while request is pending must be ignored (disabled button).
    expect(btn).toBeDisabled();
    await user.click(btn);
    expect(markCalls).toBe(1);

    resolveMark();

    await screen.findByText("S01E03");
    expect(screen.getByText(/Third Signal/)).toBeInTheDocument();
    expect(screen.getByText(/1 unwatched episode$/i)).toBeInTheDocument();
  });

  it("Dashboard Up Next does not falsely advance when marking watched fails", async () => {
    const ep1: UpNextItemDto = {
      showId: "show-err",
      showTitle: "Unstable Broadcast",
      showType: "tv",
      posterUrl: null,
      episodeId: "ep-err",
      seasonNumber: 1,
      episodeNumber: 1,
      episodeName: "Pilot",
      airDate: "2026-11-10",
      scheduledAtUtc: "2026-11-10T18:00:00Z",
      isTimeKnown: true,
      countryCode: "US",
      releaseStatus: "aired_confirmed",
      remainingAiredUnwatchedCount: 1,
      lastWatchedAt: null,
    };

    server.use(
      http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([ep1])),
      http.put(`${BASE}/api/episodes/ep-err/progress`, () =>
        HttpResponse.json({ title: "Internal error", status: 500 }, { status: 500 }),
      ),
    );

    const user = userEvent.setup();
    renderApp(["/"]);

    await screen.findByRole("link", { name: "Unstable Broadcast" });
    const btn = screen.getByRole("button", { name: /Mark watched Unstable Broadcast S01E01/i });
    await user.click(btn);

    await waitFor(() => {
      expect(btn).not.toBeDisabled();
    });
    // Still showing S01E01 (not falsely removed or advanced).
    expect(screen.getByText("S01E01")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Unstable Broadcast" })).toBeInTheDocument();
  });

  it("MyShowsPage filters by TrackingStatus, resets pagination on filter change, and preserves filters across pages", async () => {
    const seenRequests: Array<{ status: string | null; page: string | null }> = [];

    const makeEntry = (
      id: string,
      title: string,
      trackingStatus: UserShowDto["trackingStatus"],
    ): UserShowDto => ({
      show: {
        id,
        sourceKey: `tvmaze:${id}`,
        title,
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
        isFollowed: true,
        isDemo: false,
        sources: ["tvmaze"],
      },
      addedAt: "2026-11-18T10:00:00Z",
      isFavorite: false,
      trackingStatus,
      nextRelease: null,
      watchedCount: 1,
      totalEpisodes: 5,
    });

    const showsHandler = http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
      const url = new URL(request.url);
      const status = url.searchParams.get("status");
      const page = Number(url.searchParams.get("page") ?? "1");
      seenRequests.push({ status, page: String(page) });

      let resp: Paged<UserShowDto>;
      if (status === "paused") {
        resp = {
          items: [makeEntry("p1", "Paused Show", "paused")],
          page: 1,
          pageSize: 20,
          totalCount: 1,
          totalPages: 1,
        };
      } else if (status === "dropped") {
        resp = {
          items: [],
          page: 1,
          pageSize: 20,
          totalCount: 0,
          totalPages: 0,
        };
      } else {
        resp = {
          items: [makeEntry(`w${page}`, page === 1 ? "Watch Page One" : "Watch Page Two", "watching")],
          page,
          pageSize: 20,
          totalCount: 21,
          totalPages: 2,
        };
      }
      return HttpResponse.json(resp);
    });

    const user = userEvent.setup();
    renderApp(["/my-shows"], [showsHandler]);

    await screen.findAllByRole("link", { name: "Watch Page One" });
    expect(screen.getByText(/Page 1 of 2/i)).toBeInTheDocument();

    // Go to page 2.
    await user.click(screen.getByRole("button", { name: /Next/i }));
    await screen.findAllByRole("link", { name: "Watch Page Two" });
    expect(screen.getByText(/Page 2 of 2/i)).toBeInTheDocument();

    const beforeFilterCount = seenRequests.length;

    // Change status filter to Paused -> must reset page to 1 immediately without any intermediate page=2 request!
    await user.selectOptions(screen.getByLabelText(/Filter by status/i), "paused");
    await screen.findAllByRole("link", { name: "Paused Show" });
    const afterFilterRequests = seenRequests.slice(beforeFilterCount);
    expect(afterFilterRequests).toEqual([{ status: "paused", page: "1" }]);

    // Filter to Dropped (0 matches) -> shows filtered-empty state with Reset filters instead of empty watchlist.
    await user.selectOptions(screen.getByLabelText(/Filter by status/i), "dropped");
    await screen.findByText(/No shows match your current filters/i);
    expect(screen.getByRole("button", { name: /Reset filters/i })).toBeInTheDocument();
  });

  it("ShowDetailPage and MyShowsPage invalidate Up Next cache on mutations", async () => {
    let upNextCalls = 0;
    let isWatching = true;
    const ep1: UpNextItemDto = {
      showId: "show-inv",
      showTitle: "Invalidation Test Show",
      showType: "tv",
      posterUrl: null,
      episodeId: "ep-inv-1",
      seasonNumber: 1,
      episodeNumber: 1,
      episodeName: "Pilot",
      airDate: "2026-11-10",
      scheduledAtUtc: null,
      isTimeKnown: false,
      countryCode: null,
      releaseStatus: null,
      remainingAiredUnwatchedCount: 1,
      lastWatchedAt: null,
    };

    const extra = [
      http.get(`${BASE}/api/users/me/up-next`, () => {
        upNextCalls++;
        return HttpResponse.json(isWatching ? [ep1] : []);
      }),
      http.get(`${BASE}/api/shows/show-inv`, () =>
        HttpResponse.json({
          id: "show-inv",
          sourceKey: "tvmaze:99",
          title: "Invalidation Test Show",
          originalTitle: null,
          overview: "Overview",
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
              airDate: null,
              episodeCount: 1,
              watchedCount: 0,
            },
          ],
          externalIds: [],
          tracking: {
            isFavorite: false,
            trackingStatus: isWatching ? "watching" : "paused",
            addedAt: "2026-11-10T00:00:00Z",
            watchedCount: 0,
            totalEpisodes: 1,
          },
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/show-inv/episodes`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-inv/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-inv/availability`, () =>
        HttpResponse.json({
          showId: "show-inv",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/users/me/shows/show-inv`, () => {
        isWatching = false;
        return HttpResponse.json({
          show: {
            id: "show-inv",
            sourceKey: "tvmaze:99",
            title: "Invalidation Test Show",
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
          addedAt: "2026-11-10T00:00:00Z",
          isFavorite: false,
          trackingStatus: "paused",
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 1,
        });
      }),
    ];

    const user = userEvent.setup();
    renderApp(["/"], extra);

    // Fallback airDate should be localized (not raw YYYY-MM-DD).
    await screen.findByRole("link", { name: "Invalidation Test Show" });
    expect(screen.queryByText("2026-11-10")).toBeNull();
    expect(upNextCalls).toBe(1);

    // Navigate to show detail and switch status to Paused.
    await user.click(screen.getByRole("link", { name: "Invalidation Test Show" }));
    const statusSelect = await screen.findByLabelText("Tracking status");
    await user.selectOptions(statusSelect, "paused");

    // Navigate back Home -> Up Next must refetch and be empty.
    await user.click(screen.getAllByRole("link", { name: /Home/i })[0]);
    await screen.findByText(/all caught up/i);
    expect(upNextCalls).toBeGreaterThanOrEqual(2);
  });

  it("DiscoverPage preserves loaded pages on next-page failure, retries cleanly, handles end-of-results, and keeps TV/Anime independent", async () => {
    let failTvPage2Once = true;

    const makeShow = (key: string, title: string, showType: "tv" | "anime" = "tv"): ShowSummaryDto => ({
      id: null,
      sourceKey: key,
      title,
      originalTitle: null,
      overview: null,
      posterUrl: null,
      backdropUrl: null,
      showType,
      status: "running",
      firstAirDate: "2026-01-01",
      year: 2026,
      genres: ["Drama"],
      originCountry: "US",
      isFollowed: false,
      isDemo: false,
      sources: [showType === "anime" ? "anilist" : "tmdb"],
    });

    server.use(
      http.get(`${BASE}/api/shows/genres`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/popular`, ({ request }) => {
        const url = new URL(request.url);
        const type = url.searchParams.get("type");
        const page = Number(url.searchParams.get("page") ?? "1");

        if (type === "anime") {
          return HttpResponse.json({
            items:
              page === 1
                ? [makeShow("anilist:1", "Anime One", "anime")]
                : page === 2
                  ? [makeShow("anilist:2", "Anime Two", "anime")]
                  : [],
            providers: [{ provider: "anilist", status: "ok", message: null }],
            source: "anilist",
          });
        }

        if (page === 1) {
          return HttpResponse.json({
            items: [makeShow("tmdb:201", "TV One", "tv")],
            providers: [{ provider: "tmdb", status: "ok", message: null }],
            source: "tmdb",
          });
        }
        if (page === 2) {
          if (failTvPage2Once) {
            failTvPage2Once = false;
            return HttpResponse.json({ title: "Temporary failure", status: 503 }, { status: 503 });
          }
          return HttpResponse.json({
            items: [makeShow("tmdb:201", "TV One", "tv"), makeShow("tmdb:202", "TV Two", "tv")],
            providers: [{ provider: "tmdb", status: "ok", message: null }],
            source: "tmdb",
          });
        }
        return HttpResponse.json({
          items: [],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
          source: "tmdb",
        });
      }),
    );

    const user = userEvent.setup();
    renderApp(["/discover"]);

    await screen.findByRole("heading", { name: "TV One" });
    await screen.findByRole("heading", { name: "Anime One" });

    // Click Load more on TV (first Load more button) -> page 2 fails; TV One must remain visible.
    const loadMoreButtons = screen.getAllByRole("button", { name: /Load more/i });
    await user.click(loadMoreButtons[0]);

    await screen.findByRole("alert");
    expect(screen.getByText(/Could not load additional results/i)).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "TV One" })).toBeInTheDocument();

    // Retry succeeds -> TV Two appears and TV One is not duplicated.
    await user.click(screen.getByRole("button", { name: /Retry/i }));
    await screen.findByRole("heading", { name: "TV Two" });
    expect(screen.getAllByRole("heading", { name: "TV One" })).toHaveLength(1);

    // Next Load more for TV returns [] -> end-of-results message without losing TV One / TV Two.
    await user.click(screen.getAllByRole("button", { name: /Load more/i })[0]);
    await screen.findByText(/reached the end of the results/i);
    expect(screen.getByRole("heading", { name: "TV One" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "TV Two" })).toBeInTheDocument();

    // Popular Anime still independently paginates to page 2!
    await user.click(screen.getByRole("button", { name: /Load more/i }));
    await screen.findByRole("heading", { name: "Anime Two" });
  });

  it("DiscoverPage keeps popular & trending pagination independent and deduplicates appended items", async () => {
    const makeShow = (key: string, title: string): ShowSummaryDto => ({
      id: null,
      sourceKey: key,
      title,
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
      sources: ["tmdb"],
    });

    server.use(
      http.get(`${BASE}/api/shows/genres`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/popular`, ({ request }) => {
        const url = new URL(request.url);
        const type = url.searchParams.get("type");
        const sort = url.searchParams.get("sort");
        const page = Number(url.searchParams.get("page") ?? "1");

        if (type === "anime") {
          return HttpResponse.json({
            items: [],
            providers: [{ provider: "anilist", status: "ok", message: null }],
            source: "anilist",
          });
        }
        if (sort === "trending") {
          return HttpResponse.json({
            items: page === 1 ? [makeShow("tmdb:901", "Trending One")] : [],
            providers: [{ provider: "tmdb", status: "ok", message: null }],
            source: "tmdb",
          });
        }
        // Popular TV: page 2 deliberately repeats tmdb:101 to verify deduplication!
        if (page === 1) {
          return HttpResponse.json({
            items: [makeShow("tmdb:101", "Popular One")],
            providers: [{ provider: "tmdb", status: "ok", message: null }],
            source: "tmdb",
          });
        }
        if (page === 2) {
          return HttpResponse.json({
            items: [makeShow("tmdb:101", "Popular One"), makeShow("tmdb:102", "Popular Two")],
            providers: [{ provider: "tmdb", status: "ok", message: null }],
            source: "tmdb",
          });
        }
        return HttpResponse.json({
          items: [],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
          source: "tmdb",
        });
      }),
    );

    const user = userEvent.setup();
    renderApp(["/discover"]);

    await screen.findByRole("heading", { name: "Popular One" });

    // Load page 2 of Popular TV -> Popular Two appears and Popular One is NOT duplicated.
    await user.click(screen.getByRole("button", { name: /Load more/i }));
    await screen.findByRole("heading", { name: "Popular Two" });
    expect(screen.getAllByRole("heading", { name: "Popular One" })).toHaveLength(1);

    // Switch to Trending -> independent pagination state starting at page 1.
    await user.selectOptions(screen.getByLabelText("Sort"), "trending");
    await screen.findByRole("heading", { name: "Trending One" });
    expect(screen.queryByRole("heading", { name: "Popular Two" })).toBeNull();
  });
});
