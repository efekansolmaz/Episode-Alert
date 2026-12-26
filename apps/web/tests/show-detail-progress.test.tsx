import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { toast } from "sonner";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type { EpisodeDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "55555555-5555-5555-5555-555555555555",
    email: "upto@example.com",
    displayName: "UpToTester",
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

function renderShowDetail(
  showId: string,
  extraHandlers: Parameters<typeof server.use> = [],
  lang: "en" | "tr" = "en",
) {
  setAppLanguage(lang);
  api.setAccessToken("test-access-token");
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
  );
  if (extraHandlers.length > 0) {
    server.use(...extraHandlers);
  }

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });
  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={[`/shows/${showId}`]}>
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("PROD-001 — ShowDetailPage bulk mark watched up to episode", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  it("hides up-to button on S01E01, calls markWatchedUpTo on S01E02, invalidates queries, and shows toast", async () => {
    const showId = "show-upto-1";
    let watchedIds = new Set<string>();
    const receivedBodies: Array<{ episodeId: string }> = [];
    const toastSuccessSpy = vi.spyOn(toast, "success");
    const toastInfoSpy = vi.spyOn(toast, "info");

    const baseEpisodes: EpisodeDto[] = [
      {
        id: "ep-1",
        seasonNumber: 1,
        episodeNumber: 1,
        name: "Pilot",
        overview: null,
        runtime: 45,
        airDate: "2026-01-01",
        isWatched: false,
        releases: [],
      },
      {
        id: "ep-2",
        seasonNumber: 1,
        episodeNumber: 2,
        name: "Second Step",
        overview: null,
        runtime: 45,
        airDate: "2026-01-08",
        isWatched: false,
        releases: [],
      },
      {
        id: "ep-3",
        seasonNumber: 1,
        episodeNumber: 3,
        name: "Third Step",
        overview: null,
        runtime: 45,
        airDate: "2026-01-15",
        isWatched: false,
        releases: [],
      },
    ];

    const { qc } = renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}`, () =>
        HttpResponse.json({
          id: showId,
          sourceKey: "tvmaze:901",
          title: "Catchup Drama",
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
              episodeCount: 3,
              watchedCount: watchedIds.size,
            },
          ],
          externalIds: [],
          tracking: {
            isFavorite: false,
            trackingStatus: "watching",
            addedAt: "2026-11-10T00:00:00Z",
            watchedCount: watchedIds.size,
            totalEpisodes: 3,
            notificationsMuted: false,
          },
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/${showId}/episodes`, () =>
        HttpResponse.json(
          baseEpisodes.map((ep) => ({
            ...ep,
            isWatched: watchedIds.has(ep.id),
          })),
        ),
      ),
      http.get(`${BASE}/api/shows/${showId}/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/${showId}/availability`, () =>
        HttpResponse.json({
          showId,
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/shows/${showId}/progress/up-to`, async ({ request }) => {
        const body = (await request.json()) as { episodeId: string };
        receivedBodies.push(body);
        const before = watchedIds.size;
        watchedIds = new Set(["ep-1", "ep-2"]);
        const affectedCount = watchedIds.size - before;
        return HttpResponse.json({
          showId,
          upToEpisodeId: body.episodeId,
          seasonNumber: 1,
          episodeNumber: 2,
          affectedCount,
          watchedCount: watchedIds.size,
          totalCount: 3,
        });
      }),
    ]);

    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");
    const user = userEvent.setup();

    await screen.findByText("Second Step");

    // S01E01 must NOT render an up-to button; S01E02 and S01E03 must render it.
    expect(screen.queryByRole("button", { name: "Mark watched up to S01E01" })).not.toBeInTheDocument();
    const s01e02Button = screen.getByRole("button", { name: "Mark watched up to S01E02" });
    expect(screen.getByRole("button", { name: "Mark watched up to S01E03" })).toBeInTheDocument();

    await user.click(s01e02Button);

    await waitFor(() => {
      expect(receivedBodies).toEqual([{ episodeId: "ep-2" }]);
    });

    await waitFor(() => {
      expect(toastSuccessSpy).toHaveBeenCalledWith("Marked 2 episodes watched up to S01E02");
    });

    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["shows", "detail", showId] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["shows", "episodes", showId] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["watchlist"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["calendar"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["progress", "up-next"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["users", "stats"] });

    // Second click when already watched triggers info toast (affectedCount === 0).
    await user.click(s01e02Button);
    await waitFor(() => {
      expect(toastInfoSpy).toHaveBeenCalledWith("All episodes up to S01E02 are already marked watched");
    });
  });

  it("uses singular English toast copy for 1 episode and hides up-to button on S00E01", async () => {
    const showId = "22222222-2222-2222-2222-222222222222";
    const toastSuccessSpy = vi.spyOn(toast, "success");
    const specials = [
      {
        id: "sp-1",
        showId,
        seasonNumber: 0,
        episodeNumber: 1,
        name: "OVA 1",
        overview: null,
        runtimeMinutes: 25,
        stillUrl: null,
        isWatched: false,
        releases: [],
      },
      {
        id: "sp-2",
        showId,
        seasonNumber: 0,
        episodeNumber: 2,
        name: "OVA 2",
        overview: null,
        runtimeMinutes: 25,
        stillUrl: null,
        isWatched: false,
        releases: [],
      },
    ];

    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}`, () =>
        HttpResponse.json({
          id: showId,
          sourceKey: "tvmaze:1000",
          title: "Specials Test",
          originalTitle: null,
          overview: null,
          posterUrl: null,
          backdropUrl: null,
          showType: "anime",
          status: "running",
          firstAirDate: "2026-01-01",
          year: 2026,
          genres: ["Action"],
          originCountry: "JP",
          isFollowed: true,
          isDemo: false,
          sources: ["anilist"],
          endDate: null,
          originalLanguage: "ja",
          network: null,
          seasons: [
            {
              id: "s0",
              seasonNumber: 0,
              name: "Specials",
              overview: null,
              airDate: null,
              episodeCount: 2,
              watchedCount: 1,
            },
          ],
          externalIds: [],
          tracking: {
            isFavorite: false,
            trackingStatus: "watching",
            addedAt: "2026-11-10T00:00:00Z",
            watchedCount: 1,
            totalEpisodes: 2,
            notificationsMuted: false,
          },
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/${showId}/episodes`, () => HttpResponse.json(specials)),
      http.get(`${BASE}/api/shows/${showId}/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/${showId}/availability`, () =>
        HttpResponse.json({
          showId,
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/shows/${showId}/progress/up-to`, () =>
        HttpResponse.json({
          showId,
          upToEpisodeId: "sp-2",
          seasonNumber: 0,
          episodeNumber: 2,
          affectedCount: 1,
          watchedCount: 2,
          totalCount: 2,
        }),
      ),
    ]);

    const user = userEvent.setup();
    await screen.findByText("OVA 2");

    expect(screen.queryByRole("button", { name: "Mark watched up to S00E01" })).not.toBeInTheDocument();
    const s00e02Btn = screen.getByRole("button", { name: "Mark watched up to S00E02" });
    await user.click(s00e02Btn);

    await waitFor(() => {
      expect(toastSuccessSpy).toHaveBeenCalledWith("Marked 1 episode watched up to S00E02");
    });
  });

  it("maintains en/tr localization key parity for shows.detail bulk progress keys", () => {
    const requiredKeys = [
      "markWatchedUpToHere",
      "markWatchedUpToAria",
      "markedUpToToast_one",
      "markedUpToToast_other",
      "alreadyWatchedUpToToast",
    ] as const;

    for (const key of requiredKeys) {
      expect(enShows.detail[key]).toBeTruthy();
      expect(trShows.detail[key]).toBeTruthy();
    }
    expect(Object.keys(trShows.detail).sort()).toEqual(Object.keys(enShows.detail).sort());
  });

  it("emits transition confirmation toasts and patches cached status across single, season, and up-to mutations, and skips toast when unfollowed", async () => {
    const showId = "show-transition-detail";
    const toastInfoSpy = vi.spyOn(toast, "info");
    const toastSuccessSpy = vi.spyOn(toast, "success");
    let trackingStatus: "plan_to_watch" | "paused" | "watching" | "completed" = "plan_to_watch";
    let isEp1Watched = false;

    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}`, () =>
        HttpResponse.json({
          id: showId,
          sourceKey: "tvmaze:1200",
          title: "Transition Drama",
          originalTitle: null,
          overview: null,
          posterUrl: null,
          backdropUrl: null,
          showType: "tv",
          status: "ended",
          firstAirDate: "2026-01-01",
          year: 2026,
          genres: ["Drama"],
          originCountry: "US",
          isFollowed: true,
          isDemo: false,
          sources: ["tvmaze"],
          endDate: "2026-03-01",
          originalLanguage: "en",
          network: "HBO",
          seasons: [
            {
              id: "s1",
              seasonNumber: 1,
              name: "Season 1",
              overview: null,
              airDate: null,
              episodeCount: 2,
              watchedCount: isEp1Watched ? 1 : 0,
            },
          ],
          externalIds: [],
          tracking: {
            isFavorite: false,
            trackingStatus,
            addedAt: "2026-11-10T00:00:00Z",
            watchedCount: isEp1Watched ? 1 : 0,
            totalEpisodes: 2,
            notificationsMuted: false,
          },
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/${showId}/episodes`, () =>
        HttpResponse.json([
          {
            id: "t-ep-1",
            seasonNumber: 1,
            episodeNumber: 1,
            name: "First Ep",
            overview: null,
            runtime: 45,
            airDate: "2026-01-01",
            isWatched: isEp1Watched,
            releases: [],
          },
          {
            id: "t-ep-2",
            seasonNumber: 1,
            episodeNumber: 2,
            name: "Final Ep",
            overview: null,
            runtime: 45,
            airDate: "2026-01-08",
            isWatched: false,
            releases: [],
          },
        ]),
      ),
      http.get(`${BASE}/api/shows/${showId}/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/${showId}/availability`, () =>
        HttpResponse.json({
          showId,
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/episodes/t-ep-1/progress`, () => {
        isEp1Watched = true;
        trackingStatus = "watching";
        return HttpResponse.json({
          episodeId: "t-ep-1",
          showId,
          watchedAt: "2026-12-26T18:00:00Z",
          previousTrackingStatus: "plan_to_watch",
          currentTrackingStatus: "watching",
          trackingStatusChanged: true,
        });
      }),
      http.put(`${BASE}/api/shows/${showId}/seasons/1/progress`, () => {
        trackingStatus = "completed";
        return HttpResponse.json({
          showId,
          seasonNumber: 1,
          affectedCount: 1,
          watchedCount: 2,
          totalCount: 2,
          previousTrackingStatus: "watching",
          currentTrackingStatus: "completed",
          trackingStatusChanged: true,
        });
      }),
      http.put(`${BASE}/api/shows/${showId}/progress/up-to`, () => {
        trackingStatus = "watching";
        return HttpResponse.json({
          showId,
          upToEpisodeId: "t-ep-2",
          seasonNumber: 1,
          episodeNumber: 2,
          affectedCount: 1,
          watchedCount: 2,
          totalCount: 2,
          previousTrackingStatus: "paused",
          currentTrackingStatus: "watching",
          trackingStatusChanged: true,
        });
      }),
    ]);

    const user = userEvent.setup();
    await screen.findByText("First Ep");

    // 1. Single-episode mark triggers PlanToWatch -> Watching transition toast.
    await user.click(screen.getAllByRole("button", { name: "Mark watched" })[0]);
    await waitFor(() => {
      expect(toastInfoSpy).toHaveBeenCalledWith("Transition Drama moved to Watching");
    });

    // 2. Season mark triggers Watching -> Completed transition toast.
    await user.click(screen.getByRole("button", { name: "Mark season watched" }));
    await waitFor(() => {
      expect(toastInfoSpy).toHaveBeenCalledWith("Transition Drama marked as Completed");
    });

    // 3. Up-to mark preserves markedUpToToast and adds Paused -> Watching transition toast.
    await user.click(screen.getByRole("button", { name: "Mark watched up to S01E02" }));
    await waitFor(() => {
      expect(toastSuccessSpy).toHaveBeenCalledWith("Marked 1 episode watched up to S01E02");
      expect(toastInfoSpy).toHaveBeenCalledWith("Transition Drama resumed — now Watching");
    });

    // 4. Unfollowed show (trackingStatusChanged=false, null statuses) emits NO transition toast.
    cleanup();
    toastInfoSpy.mockClear();
    const unfollowedId = "show-unfollowed-detail";
    renderShowDetail(unfollowedId, [
      http.get(`${BASE}/api/shows/${unfollowedId}`, () =>
        HttpResponse.json({
          id: unfollowedId,
          sourceKey: "tvmaze:1201",
          title: "Unfollowed Drama",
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
          endDate: null,
          originalLanguage: "en",
          network: "HBO",
          seasons: [
            {
              id: "uf-s1",
              seasonNumber: 1,
              name: "Season 1",
              overview: null,
              airDate: null,
              episodeCount: 1,
              watchedCount: 0,
            },
          ],
          externalIds: [],
          tracking: null,
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/${unfollowedId}/episodes`, () =>
        HttpResponse.json([
          {
            id: "uf-ep-1",
            seasonNumber: 1,
            episodeNumber: 1,
            name: "Unfollowed Ep",
            overview: null,
            runtime: 45,
            airDate: "2026-01-01",
            isWatched: false,
            releases: [],
          },
        ]),
      ),
      http.get(`${BASE}/api/shows/${unfollowedId}/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/${unfollowedId}/availability`, () =>
        HttpResponse.json({
          showId: unfollowedId,
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/episodes/uf-ep-1/progress`, () =>
        HttpResponse.json({
          episodeId: "uf-ep-1",
          showId: unfollowedId,
          watchedAt: "2026-12-26T18:00:00Z",
          previousTrackingStatus: null,
          currentTrackingStatus: null,
          trackingStatusChanged: false,
        }),
      ),
    ]);

    await screen.findByText("Unfollowed Ep");
    await user.click(screen.getByRole("button", { name: "Mark watched" }));
    await waitFor(() => expect(toastInfoSpy).not.toHaveBeenCalled());
  });
});
