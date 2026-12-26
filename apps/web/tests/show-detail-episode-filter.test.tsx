import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { filterEpisodes } from "@/features/shows/episodeFilter";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type { EpisodeDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeEpisode(overrides: Partial<EpisodeDto> & { id: string; episodeNumber: number }): EpisodeDto {
  return {
    seasonNumber: 1,
    name: `Episode ${overrides.episodeNumber}`,
    overview: null,
    runtime: 45,
    airDate: "2026-01-01",
    isWatched: false,
    releases: [],
    ...overrides,
  };
}

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "66666666-6666-6666-6666-666666666666",
    email: "filter@example.com",
    displayName: "FilterTester",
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

function renderShowDetail(showId: string, episodes: EpisodeDto[], lang: "en" | "tr" = "en") {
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
    http.get(`${BASE}/api/shows/${showId}`, () =>
      HttpResponse.json({
        id: showId,
        sourceKey: "tvmaze:902",
        title: "Filterable Series",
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
            episodeCount: episodes.length,
            watchedCount: episodes.filter((e) => e.isWatched).length,
          },
        ],
        externalIds: [],
        tracking: {
          isFavorite: false,
          trackingStatus: "watching",
          addedAt: "2026-11-10T00:00:00Z",
          watchedCount: episodes.filter((e) => e.isWatched).length,
          totalEpisodes: episodes.length,
          notificationsMuted: false,
        },
        nextRelease: null,
        lastSyncedAt: "2026-11-10T00:00:00Z",
        attribution: [],
      }),
    ),
    http.get(`${BASE}/api/shows/${showId}/episodes`, () => HttpResponse.json(episodes)),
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
  );

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  return render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={[`/shows/${showId}`]}>
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("PROD-003 — filterEpisodes unit tests", () => {
  const sampleEpisodes: EpisodeDto[] = [
    makeEpisode({
      id: "ep-1",
      episodeNumber: 1,
      name: "Pilot",
      overview: "The journey begins in a quiet harbor.",
      isWatched: true,
    }),
    makeEpisode({
      id: "ep-2",
      episodeNumber: 2,
      name: "İstanbul Nights",
      overview: "A clue emerges near the Bosphorus.",
      isWatched: false,
    }),
    makeEpisode({
      id: "ep-3",
      episodeNumber: 3,
      name: "Işıklar Altında",
      overview: null,
      isWatched: false,
    }),
    makeEpisode({
      id: "ep-4",
      episodeNumber: 12,
      name: null,
      overview: null,
      isWatched: true,
    }),
  ];

  it("filters by watch status (all, unwatched, watched)", () => {
    expect(filterEpisodes(sampleEpisodes, "", "all", "en").map((e) => e.id)).toEqual([
      "ep-1",
      "ep-2",
      "ep-3",
      "ep-4",
    ]);
    expect(filterEpisodes(sampleEpisodes, "", "unwatched", "en").map((e) => e.id)).toEqual(["ep-2", "ep-3"]);
    expect(filterEpisodes(sampleEpisodes, "", "watched", "en").map((e) => e.id)).toEqual(["ep-1", "ep-4"]);
  });

  it("matches title case-insensitively including Turkish İ/I folding", () => {
    expect(filterEpisodes(sampleEpisodes, "  pIlOt ", "all", "en").map((e) => e.id)).toEqual(["ep-1"]);
    expect(filterEpisodes(sampleEpisodes, "istanbul", "all", "tr").map((e) => e.id)).toEqual(["ep-2"]);
    expect(filterEpisodes(sampleEpisodes, "ışıklar", "all", "tr").map((e) => e.id)).toEqual(["ep-3"]);
  });

  it("matches episode overview and handles null name/overview safely", () => {
    expect(filterEpisodes(sampleEpisodes, "bosphorus", "all", "en").map((e) => e.id)).toEqual(["ep-2"]);
    expect(filterEpisodes(sampleEpisodes, "S01E12", "all", "en").map((e) => e.id)).toEqual(["ep-4"]);
  });

  it("matches English and Turkish episode codes and episode numbers", () => {
    expect(filterEpisodes(sampleEpisodes, "s01e02", "all", "en").map((e) => e.id)).toEqual(["ep-2"]);
    expect(filterEpisodes(sampleEpisodes, "S01B02", "all", "en").map((e) => e.id)).toEqual(["ep-2"]);
    expect(filterEpisodes(sampleEpisodes, "03", "all", "en").map((e) => e.id)).toEqual(["ep-3"]);
    expect(filterEpisodes(sampleEpisodes, "12", "all", "en").map((e) => e.id)).toEqual(["ep-4"]);
  });

  it("combines search query with watch status filter", () => {
    expect(filterEpisodes(sampleEpisodes, "harbor", "watched", "en").map((e) => e.id)).toEqual(["ep-1"]);
    expect(filterEpisodes(sampleEpisodes, "harbor", "unwatched", "en")).toEqual([]);
  });
});

describe("PROD-003 — ShowDetailPage episode search & watch status filter", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  const seasonEpisodes: EpisodeDto[] = [
    makeEpisode({
      id: "ep-1",
      episodeNumber: 1,
      name: "Winter Arrival",
      overview: "First snow falls across the valley.",
      isWatched: true,
    }),
    makeEpisode({
      id: "ep-2",
      episodeNumber: 2,
      name: "Midnight Signal",
      overview: "An encrypted radio transmission arrives.",
      isWatched: false,
    }),
    makeEpisode({
      id: "ep-3",
      episodeNumber: 3,
      name: "Final Reckoning",
      overview: "Everything comes together at dawn.",
      isWatched: false,
    }),
  ];

  it("renders search input and segmented watch filters with accurate counts, and filters by status", async () => {
    renderShowDetail("show-filter-1", seasonEpisodes);
    const user = userEvent.setup();

    await screen.findByText("Winter Arrival");

    const filterGroup = screen.getByRole("group", { name: "Filter episodes by watch status" });
    const allBtn = within(filterGroup).getByRole("button", { name: "All (3)" });
    const unwatchedBtn = within(filterGroup).getByRole("button", { name: "Unwatched (2)" });
    const watchedBtn = within(filterGroup).getByRole("button", { name: "Watched (1)" });

    expect(allBtn).toHaveAttribute("aria-pressed", "true");
    expect(unwatchedBtn).toHaveAttribute("aria-pressed", "false");
    expect(watchedBtn).toHaveAttribute("aria-pressed", "false");

    // Filter by Unwatched
    await user.click(unwatchedBtn);
    expect(unwatchedBtn).toHaveAttribute("aria-pressed", "true");
    expect(allBtn).toHaveAttribute("aria-pressed", "false");
    expect(screen.queryByText("Winter Arrival")).not.toBeInTheDocument();
    expect(screen.getByText("Midnight Signal")).toBeInTheDocument();
    expect(screen.getByText("Final Reckoning")).toBeInTheDocument();
    expect(screen.getByText("Showing 2 of 3 episodes")).toBeInTheDocument();

    // Filter by Watched — bulk season toggle should STILL say "Mark season watched" (not all 3 watched)
    await user.click(watchedBtn);
    expect(watchedBtn).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByText("Winter Arrival")).toBeInTheDocument();
    expect(screen.queryByText("Midnight Signal")).not.toBeInTheDocument();
    expect(screen.getByText("Showing 1 of 3 episodes")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Mark season watched" })).toBeInTheDocument();
  });

  it("filters by title and episode code (S01E02 / S01B02), clears search, and resets empty-filtered state", async () => {
    renderShowDetail("show-filter-2", seasonEpisodes);
    const user = userEvent.setup();

    await screen.findByText("Midnight Signal");

    const searchInput = screen.getByRole("searchbox", { name: "Search episodes in this season" });

    // Search by English code
    await user.type(searchInput, "S01E02");
    expect(screen.getByText("Midnight Signal")).toBeInTheDocument();
    expect(screen.queryByText("Winter Arrival")).not.toBeInTheDocument();
    expect(screen.getByText("Showing 1 of 3 episodes")).toBeInTheDocument();

    // Clear via clear button
    await user.click(screen.getByRole("button", { name: "Clear episode search" }));
    expect(searchInput).toHaveValue("");
    expect(screen.getByText("Winter Arrival")).toBeInTheDocument();
    expect(screen.getByText("Final Reckoning")).toBeInTheDocument();

    // Search by Turkish code
    await user.type(searchInput, "s01b03");
    expect(screen.getByText("Final Reckoning")).toBeInTheDocument();
    expect(screen.queryByText("Midnight Signal")).not.toBeInTheDocument();

    // Search with no match -> shows empty-filtered state and Reset filters button
    await user.clear(searchInput);
    await user.type(searchInput, "nonexistent-episode-xyz");
    expect(screen.getByText("No episodes match your current search or filter.")).toBeInTheDocument();
    expect(screen.getByText("Showing 0 of 3 episodes")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    expect(searchInput).toHaveValue("");
    expect(screen.getByText("Winter Arrival")).toBeInTheDocument();
    expect(screen.getByText("Midnight Signal")).toBeInTheDocument();
    expect(screen.getByText("Final Reckoning")).toBeInTheDocument();
    // Live region remains mounted in the DOM even after filters are cleared (L-4)
    expect(document.querySelector('[aria-live="polite"]')).toBeInTheDocument();
  });

  it("maintains en/tr localization key parity for shows.detail episode filter keys", () => {
    const requiredKeys = [
      "episodeSearchPlaceholder",
      "episodeSearchAria",
      "episodeFilterGroupAria",
      "filterAllEpisodes",
      "filterUnwatchedEpisodes",
      "filterWatchedEpisodes",
      "filteredEpisodesSummary",
      "noMatchingEpisodes",
      "clearEpisodeSearch",
    ] as const;

    for (const key of requiredKeys) {
      expect(enShows.detail[key]).toBeTruthy();
      expect(trShows.detail[key]).toBeTruthy();
    }
    expect(Object.keys(trShows.detail).sort()).toEqual(Object.keys(enShows.detail).sort());
  });
});
