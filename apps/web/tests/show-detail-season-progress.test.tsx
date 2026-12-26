import { afterEach, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Link, MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { PosterArtwork } from "@/components/shared";
import { selectInitialSeason } from "@/features/shows/seasonSelection";
import { api } from "@/lib/utils";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type { SeasonDto, ShowDetailDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeSeason(seasonNumber: number, episodeCount: number, watchedCount: number): SeasonDto {
  return {
    id: `s-${seasonNumber}`,
    seasonNumber,
    name: seasonNumber === 0 ? "Specials" : `Season ${seasonNumber}`,
    overview: null,
    airDate: null,
    episodeCount,
    watchedCount,
  };
}

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "88888888-8888-8888-8888-888888888888",
    email: "prod012@example.com",
    displayName: "SeasonTester",
    createdAt: "2026-11-20T10:00:00Z",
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

function makeDetail(id: string, title: string, seasons: SeasonDto[]): ShowDetailDto {
  const totalEpisodes = seasons.reduce((acc, s) => acc + s.episodeCount, 0);
  const watchedCount = seasons.reduce((acc, s) => acc + s.watchedCount, 0);
  return {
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
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    seasons,
    externalIds: [],
    tracking: {
      isFavorite: false,
      trackingStatus: "watching",
      addedAt: "2026-11-10T00:00:00Z",
      watchedCount,
      totalEpisodes,
      notificationsMuted: false,
    },
    nextRelease: null,
    lastSyncedAt: "2026-11-10T00:00:00Z",
    attribution: [],
  };
}

function collectKeys(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [key, value] of Object.entries(obj)) {
    const path = prefix ? `${prefix}.${key}` : key;
    if (value && typeof value === "object" && !Array.isArray(value)) {
      keys.push(...collectKeys(value as Record<string, unknown>, path));
    } else {
      keys.push(path);
    }
  }
  return keys.sort();
}

describe("PROD-012 — selectInitialSeason algorithm", () => {
  it("handles empty seasons, specials-only, fully watched, partial, missing metadata, and unsorted seasons", () => {
    expect(selectInitialSeason([])).toBeUndefined();
    expect(selectInitialSeason([makeSeason(0, 2, 0)])).toBe(0);
    expect(selectInitialSeason([makeSeason(0, 2, 2)])).toBe(0);
    expect(selectInitialSeason([makeSeason(1, 10, 10), makeSeason(2, 8, 8)])).toBe(2);
    expect(selectInitialSeason([makeSeason(0, 1, 0), makeSeason(1, 10, 10), makeSeason(2, 8, 8)])).toBe(2);
    expect(selectInitialSeason([makeSeason(1, 10, 10), makeSeason(2, 10, 3), makeSeason(3, 10, 0)])).toBe(2);
    expect(selectInitialSeason([makeSeason(0, 2, 0), makeSeason(1, 8, 0)])).toBe(1);
    expect(selectInitialSeason([makeSeason(1, 0, 0), makeSeason(2, 0, 0)])).toBe(1);
    expect(selectInitialSeason([makeSeason(1, 5, 5), makeSeason(2, 0, 0)])).toBe(2);
    expect(
      selectInitialSeason([
        makeSeason(0, 1, 0),
        makeSeason(3, 4, 0),
        makeSeason(1, 3, 3),
        makeSeason(2, 5, 1),
      ]),
    ).toBe(2);
  });
});

describe("PROD-012 — ShowDetailPage season progress, cross-show navigation & error states", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("displays season watched/total tabs, selects the first incomplete season, and resets cleanly when navigating to a shorter show", async () => {
    const requestedSeasonsB: string[] = [];
    const showA = makeDetail("show-a", "Long Epic", [
      makeSeason(1, 10, 10),
      makeSeason(2, 10, 4),
      makeSeason(3, 10, 0),
      makeSeason(4, 10, 0),
      makeSeason(5, 8, 0),
    ]);
    const showB = makeDetail("show-b", "Short Anthology", [makeSeason(1, 4, 4), makeSeason(2, 6, 1)]);

    api.setAccessToken("test-access-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile("en"))),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/shows/:id`, ({ params }) =>
        HttpResponse.json(params.id === "show-a" ? showA : showB),
      ),
      http.get(`${BASE}/api/shows/:id/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/:id/availability`, () =>
        HttpResponse.json({
          showId: "x",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.get(`${BASE}/api/shows/:id/episodes`, ({ params, request }) => {
        const url = new URL(request.url);
        const season = url.searchParams.get("season");
        if (params.id === "show-b" && season) {
          requestedSeasonsB.push(season);
        }
        if (params.id === "show-a") {
          return HttpResponse.json([
            {
              id: `a-s${season}-e1`,
              seasonNumber: Number(season),
              episodeNumber: 1,
              name: `Epic S${season} Pilot`,
              overview: null,
              runtime: 45,
              airDate: "2026-01-01",
              isWatched: Number(season) === 1,
              releases: [],
            },
          ]);
        }
        return HttpResponse.json([
          {
            id: `b-s${season}-e1`,
            seasonNumber: Number(season),
            episodeNumber: 1,
            name: `Anthology S${season} Premiere`,
            overview: null,
            runtime: 40,
            airDate: "2026-02-01",
            isWatched: Number(season) === 1,
            releases: [],
          },
        ]);
      }),
    );

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    const user = userEvent.setup();

    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/shows/show-a"]}>
            <Link to="/shows/show-b">Go to Show B</Link>
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    // Show A starts on Season 2 (first incomplete regular season) and displays watched/total labels.
    expect(await screen.findByText("Epic S2 Pilot")).toBeInTheDocument();
    const s1Tab = screen.getByRole("button", { name: "Season 1: 10 of 10 episodes watched, completed" });
    expect(s1Tab).toHaveTextContent("Season 1 (10/10)");
    expect(screen.getByRole("button", { name: "Season 2: 4 of 10 episodes watched" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );

    // Explicitly switch to Season 5 on Show A.
    await user.click(screen.getByRole("button", { name: "Season 5: 0 of 8 episodes watched" }));
    expect(await screen.findByText("Epic S5 Pilot")).toBeInTheDocument();

    // Navigate to Show B (only 2 seasons): must NEVER query season=5 on Show B, and must land on Season 2.
    await user.click(screen.getByRole("link", { name: "Go to Show B" }));
    expect(await screen.findByText("Anthology S2 Premiere")).toBeInTheDocument();
    expect(requestedSeasonsB).toEqual(["2"]);
    expect(requestedSeasonsB).not.toContain("5");
    expect(screen.getByRole("button", { name: "Season 2: 1 of 6 episodes watched" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
  });

  it("renders error states with retry for availability/releases and empty state for zero-episode season", async () => {
    let availabilityFails = true;
    let releasesFails = true;

    const show = makeDetail("show-err", "Broken Panels Series", [makeSeason(1, 0, 0)]);
    api.setAccessToken("test-access-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile("en"))),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/shows/show-err`, () => HttpResponse.json(show)),
      http.get(`${BASE}/api/shows/show-err/episodes`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-err/availability`, () => {
        if (availabilityFails) {
          return HttpResponse.json({ title: "Server error", status: 500 }, { status: 500 });
        }
        return HttpResponse.json({
          showId: "show-err",
          countryCode: "US",
          status: "available",
          platforms: [
            { platform: { id: "p1", name: "StreamBox", logoUrl: null }, availabilityType: "flatrate" },
          ],
          attribution: null,
        });
      }),
      http.get(`${BASE}/api/shows/show-err/releases`, () => {
        if (releasesFails) {
          return HttpResponse.json({ title: "Server error", status: 500 }, { status: 500 });
        }
        return HttpResponse.json([]);
      }),
    );

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    const user = userEvent.setup();
    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/shows/show-err"]}>
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText("No episodes available for this season yet.")).toBeInTheDocument();

    const retryButtons = await screen.findAllByRole("button", { name: "Retry" });
    expect(retryButtons).toHaveLength(2);

    availabilityFails = false;
    releasesFails = false;
    await user.click(retryButtons[0]);
    await user.click(retryButtons[1]);

    expect(await screen.findByText("StreamBox")).toBeInTheDocument();
    expect(await screen.findByText("No upcoming releases scheduled for this title.")).toBeInTheDocument();
  });

  it("resets PosterArtwork failed fallback when poster URL changes", () => {
    const { rerender } = render(<PosterArtwork url="https://img.example/broken.jpg" title="Alpha" />);
    const img1 = screen.getByRole("img", { name: "Alpha" });
    fireEvent.error(img1);
    expect(screen.queryByRole("img")).toBeNull();

    rerender(<PosterArtwork url="https://img.example/valid.jpg" title="Beta" />);
    const img2 = screen.getByRole("img", { name: "Beta" });
    expect(img2).toHaveAttribute("src", "https://img.example/valid.jpg");
  });

  it("maintains strict en/tr shows.json key parity and renders Turkish season progress labels", async () => {
    expect(collectKeys(enShows)).toEqual(collectKeys(trShows));

    const show = makeDetail("show-tr", "Gece Sinyali", [makeSeason(1, 3, 3), makeSeason(2, 5, 2)]);
    setAppLanguage("tr");
    api.setAccessToken("test-access-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile("tr"))),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/shows/show-tr`, () => HttpResponse.json(show)),
      http.get(`${BASE}/api/shows/show-tr/episodes`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-tr/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-tr/availability`, () =>
        HttpResponse.json({
          showId: "show-tr",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
    );

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/shows/show-tr"]}>
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText("Bu sezon için henüz bölüm bilgisi bulunmuyor.")).toBeInTheDocument();
    await waitFor(() => {
      expect(
        screen.getByRole("button", { name: "Sezon 1: 3 / 3 bölüm izlendi, tamamlandı" }),
      ).toBeInTheDocument();
      expect(screen.getByRole("button", { name: "Sezon 2: 2 / 5 bölüm izlendi" })).toBeInTheDocument();
    });
  });
});
