import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import type {
  Paged,
  SessionDto,
  UserProfileDto,
  UserShowDto,
  UserStatsDto,
} from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { resolveAnimeGenreForDiscover } from "@/features/discover/discoverGenreUtils";
import { api } from "@/lib/utils";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "99999999-9999-9999-9999-999999999999",
    email: "c9task3@example.com",
    displayName: "Task3Tester",
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language: "en",
      timeZone: "UTC",
      defaultCountryCode: "US",
      theme: "dark",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [
      { countryCode: "US", isPrimary: true },
      { countryCode: "GB", isPrimary: false },
    ],
  };
}

function collectKeys(obj: unknown, prefix = ""): string[] {
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return [];
  return Object.entries(obj as Record<string, unknown>).flatMap(([key, value]) => {
    const path = prefix ? `${prefix}.${key}` : key;
    return value && typeof value === "object" && !Array.isArray(value) ? collectKeys(value, path) : [path];
  });
}

function renderWithApp(initialEntry: string, setupHandlers?: () => void) {
  api.setAccessToken("task3-access-token");
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "GB", name: "United Kingdom" },
      ]),
    ),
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
    http.get(`${BASE}/api/notifications/push/config`, () =>
      HttpResponse.json({ enabled: false, publicKey: null }),
    ),
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
    http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
  );

  setupHandlers?.();

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={[initialEntry]}>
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
  if (i18n.language !== "en") {
    await i18n.changeLanguage("en");
  }
  vi.restoreAllMocks();
});

describe("Cycle 9 Task 3 (TD-021 Reliability & A11y + TD-002 Hygiene)", () => {
  it("C9-H5: SettingsPage invalidates and refetches active sessions after password change", async () => {
    const user = userEvent.setup();
    let sessions: SessionDto[] = [
      {
        familyId: "fam-old",
        createdAt: "2026-12-01T10:00:00Z",
        expiresAt: "2026-12-31T10:00:00Z",
        createdByIp: "203.0.113.1",
        userAgent: "Stale Mobile Safari",
        isCurrent: false,
      },
      {
        familyId: "fam-cur",
        createdAt: "2026-12-07T10:00:00Z",
        expiresAt: "2027-01-07T10:00:00Z",
        createdByIp: "203.0.113.2",
        userAgent: "Current Desktop Edge",
        isCurrent: true,
      },
    ];

    renderWithApp("/settings", () => {
      server.use(
        http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json(sessions)),
        http.post(`${BASE}/api/auth/change-password`, () => {
          sessions = [sessions[1]];
          return new HttpResponse(null, { status: 204 });
        }),
      );
    });

    expect(await screen.findByText("Stale Mobile Safari")).toBeInTheDocument();
    expect(screen.getByText("Current Desktop Edge")).toBeInTheDocument();

    await user.type(screen.getByLabelText("Current password"), "OldPass123");
    await user.type(screen.getByLabelText("New password"), "NewPass123!");
    await user.click(screen.getByRole("button", { name: /Update password/i }));

    await waitFor(() => {
      expect(screen.queryByText("Stale Mobile Safari")).not.toBeInTheDocument();
    });
    expect(screen.getByText("Current Desktop Edge")).toBeInTheDocument();
  });

  it("C9-H6: DiscoverPage maps TMDB genre IDs cleanly for AniList and avoids numeric ID leakage", async () => {
    const tvGenres = [
      { id: "18", name: "Drama" },
      { id: "10759", name: "Action & Adventure" },
      { id: "10765", name: "Sci-Fi & Fantasy" },
      { id: "10768", name: "War & Politics" },
      { id: "99", name: "Documentary" },
    ];
    const animeGenres = [
      { id: "Action", name: "Action" },
      { id: "Adventure", name: "Adventure" },
      { id: "Drama", name: "Drama" },
      { id: "Fantasy", name: "Fantasy" },
      { id: "Mecha", name: "Mecha" },
      { id: "Sci-Fi", name: "Sci-Fi" },
    ];

    expect(resolveAnimeGenreForDiscover("18", "all", tvGenres, animeGenres)).toBe("Drama");
    expect(resolveAnimeGenreForDiscover("10759", "all", tvGenres, animeGenres)).toBe("Action");
    expect(resolveAnimeGenreForDiscover("10765", "all", tvGenres, animeGenres)).toBe("Sci-Fi");
    expect(resolveAnimeGenreForDiscover("10768", "all", tvGenres, animeGenres)).toBeNull();
    expect(resolveAnimeGenreForDiscover("99", "all", tvGenres, animeGenres)).toBeNull();
    expect(resolveAnimeGenreForDiscover("99", "all", tvGenres, [])).toBe("Documentary");
    expect(resolveAnimeGenreForDiscover("18", "all", [], [])).toBeNull();
    expect(resolveAnimeGenreForDiscover("Mecha", "anime", tvGenres, animeGenres)).toBe("Mecha");

    const user = userEvent.setup();
    const popularRequests: Array<{ type: string | null; genre: string | null }> = [];

    renderWithApp("/discover", () => {
      server.use(
        http.get(`${BASE}/api/shows/genres`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json(type === "anime" ? animeGenres : tvGenres);
        }),
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const url = new URL(request.url);
          popularRequests.push({
            type: url.searchParams.get("type"),
            genre: url.searchParams.get("genre"),
          });
          return HttpResponse.json({
            items: [],
            providers: [{ provider: "tmdb", status: "ok", message: null }],
            source: "provider",
          });
        }),
      );
    });

    const genreSelect = await screen.findByLabelText("All genres");
    await waitFor(() => expect(screen.getByRole("option", { name: "Drama" })).toBeInTheDocument());

    await user.selectOptions(genreSelect, "18");
    await waitFor(() => {
      expect(popularRequests).toContainEqual({ type: "tv", genre: "18" });
      expect(popularRequests).toContainEqual({ type: "anime", genre: "Drama" });
    });
    expect(popularRequests).not.toContainEqual({ type: "anime", genre: "18" });

    // Selecting TV-only Documentary skips incompatible AniList browse request instead of sending "99".
    const beforeDocCount = popularRequests.filter((r) => r.type === "anime").length;
    await user.selectOptions(genreSelect, "99");
    await waitFor(() => expect(popularRequests).toContainEqual({ type: "tv", genre: "99" }));
    expect(popularRequests.filter((r) => r.type === "anime").length).toBe(beforeDocCount);
    expect(popularRequests).not.toContainEqual({ type: "anime", genre: "99" });

    // Switching to Anime tab loads AniList genres directly.
    await user.click(screen.getByRole("button", { name: /^Anime$/i }));
    await waitFor(() => expect(screen.getByRole("option", { name: "Mecha" })).toBeInTheDocument());
    await user.selectOptions(screen.getByLabelText("All genres"), "Mecha");
    await waitFor(() => expect(popularRequests).toContainEqual({ type: "anime", genre: "Mecha" }));
  });

  it("C9-H7: CalendarPage resets platformId when country changes so stale platform filters are never sent", async () => {
    const user = userEvent.setup();
    const calendarCalls: Array<{ country: string | null; platform: string | null }> = [];

    renderWithApp("/calendar", () => {
      server.use(
        http.get(`${BASE}/api/platforms`, ({ request }) => {
          const c = new URL(request.url).searchParams.get("country");
          if (c === "GB") {
            return HttpResponse.json([{ id: "plat-gb-bbc", name: "BBC iPlayer" }]);
          }
          return HttpResponse.json([{ id: "plat-us-hulu", name: "Hulu" }]);
        }),
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          const url = new URL(request.url);
          calendarCalls.push({
            country: url.searchParams.get("country"),
            platform: url.searchParams.get("platform"),
          });
          return HttpResponse.json({
            country: url.searchParams.get("country") ?? "US",
            timeZone: "UTC",
            from: "2026-12-01",
            to: "2026-12-31",
            items: [],
          });
        }),
      );
    });

    const platformSelect = (await screen.findByLabelText(/^Platform$/i)) as HTMLSelectElement;
    await waitFor(() => expect(screen.getByRole("option", { name: "Hulu" })).toBeInTheDocument());
    await user.selectOptions(platformSelect, "plat-us-hulu");

    await waitFor(() => expect(calendarCalls).toContainEqual({ country: "US", platform: "plat-us-hulu" }));

    const callsBeforeCountrySwitch = calendarCalls.length;
    await user.selectOptions(screen.getByLabelText(/^Region$/i), "GB");

    await waitFor(() =>
      expect(calendarCalls.slice(callsBeforeCountrySwitch)).toContainEqual({
        country: "GB",
        platform: null,
      }),
    );
    expect(calendarCalls.slice(callsBeforeCountrySwitch)).not.toContainEqual({
      country: "GB",
      platform: "plat-us-hulu",
    });
    expect(platformSelect.value).toBe("");
  });

  it("C9-H8 & C9-H9: MyShowsPage handles favorite errors/concurrency/invalidation cleanly and removes nested interactive links", async () => {
    const user = userEvent.setup();
    const resolveRef: { current: (() => void) | null } = { current: null };
    const resolvePending = () => {
      const fn = resolveRef.current;
      resolveRef.current = null;
      fn?.();
    };
    let shouldFail = true;
    let patchCalls = 0;

    const watchlistPage: Paged<UserShowDto> = {
      items: [
        {
          addedAt: "2026-12-01T10:00:00Z",
          isFavorite: false,
          trackingStatus: "watching",
          notificationsMuted: false,
          watchedCount: 1,
          totalEpisodes: 10,
          show: {
            id: "show-fav-1",
            sourceKey: "tvmaze:501",
            title: "Starlight Signal",
            originalTitle: null,
            overview: null,
            posterUrl: null,
            backdropUrl: null,
            showType: "tv",
            status: "returning",
            firstAirDate: "2024-01-01",
            year: 2024,
            genres: ["Drama"],
            originCountry: "US",
            isFollowed: true,
            isDemo: false,
            sources: ["tvmaze"],
          },
          nextRelease: null,
        },
      ],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
    };

    const { qc } = renderWithApp("/my-shows", () => {
      server.use(
        http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(watchlistPage)),
        http.put(`${BASE}/api/users/me/shows/:showId`, async ({ request }) => {
          patchCalls++;
          const body = (await request.json()) as { isFavorite?: boolean };
          await new Promise<void>((resolve) => {
            resolveRef.current = resolve;
          });
          if (shouldFail) {
            return HttpResponse.json(
              { title: "Update error", status: 500, detail: "Favorite update failed on server" },
              { status: 500 },
            );
          }
          watchlistPage.items[0] = { ...watchlistPage.items[0], isFavorite: Boolean(body.isFavorite) };
          return HttpResponse.json(watchlistPage.items[0]);
        }),
      );
    });
    qc.setQueryData(["shows", "detail", "show-fav-1"], { id: "show-fav-1" });
    qc.setQueryData(["users", "stats"], { totalShows: 1 });

    await screen.findByRole("link", { name: "Starlight Signal" });
    const favBtn = screen.getByRole("button", { name: /^Favorite$/i });
    expect(favBtn).toHaveAttribute("aria-pressed", "false");

    // Trigger failure while testing in-flight duplicate click guard.
    await user.click(favBtn);
    expect(favBtn).toBeDisabled();
    await user.click(favBtn);
    expect(patchCalls).toBe(1);

    await waitFor(() => expect(resolveRef.current).not.toBeNull());
    resolvePending();

    await waitFor(() => expect(favBtn).toBeEnabled());
    expect((await screen.findAllByText(/Favorite update failed on server/i)).length).toBeGreaterThan(0);
    expect(favBtn).toHaveAttribute("aria-pressed", "false");

    // Next attempt succeeds and invalidates watchlist, show detail, and user stats queries.
    shouldFail = false;
    const invSpy = vi.spyOn(qc, "invalidateQueries");
    await user.click(favBtn);
    await waitFor(() => expect(resolveRef.current).not.toBeNull());
    resolvePending();

    const removeFavBtn = await screen.findByRole("button", { name: /^Remove favorite$/i });
    expect(removeFavBtn).toHaveAttribute("aria-pressed", "true");
    expect(invSpy).toHaveBeenCalledWith({ queryKey: ["watchlist"] });
    expect(invSpy).toHaveBeenCalledWith({ queryKey: ["shows", "detail", "show-fav-1"] });
    expect(invSpy).toHaveBeenCalledWith({ queryKey: ["users", "stats"] });

    cleanup();

    // C9-H9: Empty states on MyShowsPage and StatsPage render single interactive <Link> without nested <button>.
    renderWithApp("/my-shows", () => {
      server.use(
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
        ),
      );
    });
    const myShowsMain = await screen.findByRole("main");
    const discoverLinkMyShows = await within(myShowsMain).findByRole("link", { name: /^Discover$/i });
    expect(discoverLinkMyShows).toHaveAttribute("href", "/discover");
    expect(discoverLinkMyShows.querySelector("button")).toBeNull();

    cleanup();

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
    renderWithApp("/stats", () => {
      server.use(http.get(`${BASE}/api/users/me/stats`, () => HttpResponse.json(emptyStats)));
    });
    const statsMain = await screen.findByRole("main");
    const discoverLinkStats = await within(statsMain).findByRole("link", { name: /Discover shows/i });
    expect(discoverLinkStats).toHaveAttribute("href", "/discover");
    expect(discoverLinkStats.querySelector("button")).toBeNull();
  });

  it("C9-H10: logout completes local cleanup cleanly without unhandled rejections on 500 or network error", async () => {
    const user = userEvent.setup();
    const unhandled = vi.fn();
    window.addEventListener("unhandledrejection", unhandled);

    try {
      const { qc } = renderWithApp("/", () => {
        server.use(
          http.get(`${BASE}/api/progress/up-next`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/users/me/shows`, () =>
            HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
          ),
          http.post(`${BASE}/api/auth/logout`, () =>
            HttpResponse.json({ title: "Offline", status: 500 }, { status: 500 }),
          ),
        );
      });
      qc.setQueryData(["watchlist", "cached"], { items: [] });

      const signOutBtn = await screen.findByRole("button", { name: /Sign out/i });
      await user.click(signOutBtn);

      await screen.findByText(/Global TV Series & Anime Release Tracker/i);
      expect(
        (await screen.findAllByText(/could not be reached to revoke the session/i)).length,
      ).toBeGreaterThan(0);

      await waitFor(() => {
        expect(api.getAccessToken()).toBeNull();
        expect(qc.getQueryData(["watchlist", "cached"])).toBeUndefined();
      });
      expect(unhandled).not.toHaveBeenCalled();

      cleanup();

      // Network error path
      const second = renderWithApp("/", () => {
        server.use(
          http.get(`${BASE}/api/progress/up-next`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/users/me/shows`, () =>
            HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
          ),
          http.post(`${BASE}/api/auth/logout`, () => HttpResponse.error()),
        );
      });
      second.qc.setQueryData(["watchlist", "cached"], { items: [] });

      await user.click(await screen.findByRole("button", { name: /Sign out/i }));
      await screen.findByText(/Global TV Series & Anime Release Tracker/i);
      await waitFor(() => {
        expect(api.getAccessToken()).toBeNull();
        expect(second.qc.getQueryData(["watchlist", "cached"])).toBeUndefined();
      });
      expect(unhandled).not.toHaveBeenCalled();
    } finally {
      window.removeEventListener("unhandledrejection", unhandled);
    }
  });

  it("maintains exact 1:1 en/tr translation key parity in common namespace", () => {
    expect(collectKeys(trCommon).sort()).toEqual(collectKeys(enCommon).sort());
  });
});
