import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import type {
  DiscoverPlatformDto,
  DiscoverPlatformsResponse,
  GenreDto,
  PopularShowsResponse,
  ShowDetailDto,
  ShowSummaryDto,
  UserProfileDto,
} from "@episodealert/shared-types";
import i18n, { setAppLanguage } from "@/lib/i18n";
import enDiscover from "@/locales/en/discover.json";
import trDiscover from "@/locales/tr/discover.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import {
  buildDiscoverSearchParams,
  canonicalizeDiscoverAvailability,
  canonicalizeDiscoverPlatforms,
  hasActiveDiscoverFilters,
  normalizeDiscoverPlatformKey,
  parseDiscoverSearchParams,
  parseDiscoverStreamingParams,
} from "@/features/discover/discoverUrlState";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function collectKeyPaths(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [k, v] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      keys.push(...collectKeyPaths(v as Record<string, unknown>, full));
    } else {
      keys.push(full);
    }
  }
  return keys.sort();
}

function collectPlaceholders(obj: Record<string, unknown>, prefix = ""): Map<string, string[]> {
  const map = new Map<string, string[]>();
  for (const [k, v] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      for (const [ck, cv] of collectPlaceholders(v as Record<string, unknown>, full)) {
        map.set(ck, cv);
      }
    } else if (typeof v === "string") {
      const vars = Array.from(v.matchAll(/\{\{(\w+)\}\}/g))
        .map((m) => m[1])
        .sort();
      map.set(full, vars);
    }
  }
  return map;
}

function makeProfile(primaryCountry = "US", language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "m523-user-1",
    email: "m523@example.com",
    displayName: "M523User",
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language,
      timeZone: "UTC",
      defaultCountryCode: primaryCountry,
      theme: "dark",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: primaryCountry, isPrimary: true }],
  };
}

function makeShow(overrides: Partial<ShowSummaryDto> = {}): ShowSummaryDto {
  return {
    id: "show-1",
    sourceKey: "tmdb:800001",
    title: "Fixture Chronicles",
    originalTitle: null,
    overview: "Overview",
    posterUrl: null,
    backdropUrl: null,
    showType: "tv",
    status: "running",
    firstAirDate: "2026-10-01",
    year: 2026,
    genres: ["Drama"],
    originCountry: "US",
    isFollowed: false,
    isDemo: false,
    sources: ["tmdb"],
    ...overrides,
  };
}

function makeDetail(id: string, title: string): ShowDetailDto {
  return {
    ...makeShow({ id, title }),
    id,
    endDate: null,
    originalLanguage: "en",
    network: "Netflix",
    seasons: [],
    externalIds: [],
    tracking: null,
    nextRelease: null,
    lastSyncedAt: "2026-12-24T00:00:00Z",
    attribution: [],
  };
}

function makePlatform(overrides: Partial<DiscoverPlatformDto> = {}): DiscoverPlatformDto {
  return {
    key: "tmdb:8",
    id: "plat-netflix",
    tmdbProviderId: 8,
    name: "Netflix",
    logoUrl: null,
    websiteUrl: "https://www.netflix.com",
    displayPriority: 1,
    ...overrides,
  };
}

const REGIONS = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Turkey" },
  { code: "GB", name: "United Kingdom" },
];

const TV_GENRES: GenreDto[] = [
  { id: "18", name: "Drama" },
  { id: "35", name: "Comedy" },
];

const ANIME_GENRES: GenreDto[] = [
  { id: "Adventure", name: "Adventure" },
  { id: "Fantasy", name: "Fantasy" },
];

function LocationObserver({ onLocation }: { onLocation: (search: string, pathname: string) => void }) {
  const loc = useLocation();
  const navigate = useNavigate();
  onLocation(loc.search, loc.pathname);
  return (
    <div className="sr-only">
      <button type="button" onClick={() => void navigate(-1)}>
        NavBack
      </button>
      <button type="button" onClick={() => void navigate(1)}>
        NavForward
      </button>
    </div>
  );
}

function renderDiscover(
  initialEntries: string[],
  options: {
    profile?: UserProfileDto;
    onLocation?: (search: string, pathname: string) => void;
    setupHandlers?: () => void;
  } = {},
) {
  const profile = options.profile ?? makeProfile("TR", "en");
  api.setAccessToken("m523-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/shows/genres`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json(type === "anime" ? ANIME_GENRES : TV_GENRES);
    }),
    http.get(`${BASE}/api/users/me/recommendations`, () =>
      HttpResponse.json({
        mode: "personalized",
        items: [
          {
            ...makeShow({ id: "rec-1", sourceKey: "tmdb:9001", title: "Rec Pick Alpha" }),
            reason: {
              type: "because_you_follow",
              sourceShowId: "seed-1",
              sourceShowTitle: "Seed Show",
              relationType: null,
              genre: null,
            },
          },
        ],
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      }),
    ),
    http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
      const countryCode = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
      const items: DiscoverPlatformDto[] =
        countryCode === "TR"
          ? [
              makePlatform({ key: "tmdb:8", name: "Netflix", displayPriority: 1 }),
              makePlatform({
                key: "tmdb:337",
                id: "plat-disney",
                tmdbProviderId: 337,
                name: "Disney+",
                displayPriority: 2,
              }),
              makePlatform({
                key: "tmdb:341",
                id: "plat-blutv",
                tmdbProviderId: 341,
                name: "BluTV",
                displayPriority: 3,
              }),
            ]
          : [
              makePlatform({ key: "tmdb:8", name: "Netflix", displayPriority: 1 }),
              makePlatform({
                key: "tmdb:15",
                id: "plat-hulu",
                tmdbProviderId: 15,
                name: "Hulu",
                displayPriority: 2,
              }),
            ];
      const payload: DiscoverPlatformsResponse = {
        countryCode,
        source: "tmdb",
        items,
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      };
      return HttpResponse.json(payload);
    }),
    http.get(`${BASE}/api/shows/popular`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type") === "anime" ? "anime" : "tv";
      const payload: PopularShowsResponse = {
        items:
          type === "anime"
            ? [
                makeShow({
                  id: "anime-1",
                  sourceKey: "tmdb:800004",
                  title: "Starlight Anime",
                  showType: "anime",
                  originCountry: "JP",
                }),
              ]
            : [makeShow({ id: "show-1", sourceKey: "tmdb:800001", title: "Fixture Chronicles" })],
        providers: [{ provider: "tmdb", status: "ok", message: null }],
        source: "tmdb",
      };
      return HttpResponse.json(payload);
    }),
  );

  options.setupHandlers?.();

  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  });

  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={initialEntries}>
        <AuthProvider>
          <Toaster />
          {options.onLocation && <LocationObserver onLocation={options.onLocation} />}
          <AppRoutes />
        </AuthProvider>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe("M5.2-3 Task 2 — Discover regional streaming platform UI", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("parses, validates, deduplicates, caps, and serializes streaming URL state cleanly", () => {
    expect(normalizeDiscoverPlatformKey("TMDB:8")).toBe("tmdb:8");
    expect(normalizeDiscoverPlatformKey("tmdb:08")).toBeNull();
    expect(normalizeDiscoverPlatformKey("tmdb:0")).toBeNull();
    expect(normalizeDiscoverPlatformKey("local:00000000-0000-0000-0000-000000000000")).toBeNull();
    expect(normalizeDiscoverPlatformKey("LOCAL:AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA")).toBe(
      "local:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
    );

    const parsed = parseDiscoverStreamingParams(
      new URLSearchParams(
        "watchRegion=tr&platforms=TMDB:337,bad:1,tmdb:8,tmdb:8,tmdb:0,local:00000000-0000-0000-0000-000000000000&availability=buy,invalid,flatrate,FLATRATE,0",
      ),
    );
    expect(parsed).toEqual({
      watchRegion: "TR",
      platforms: ["tmdb:337", "tmdb:8"],
      availability: ["flatrate", "buy"],
    });

    // Cap at 10 platforms.
    expect(canonicalizeDiscoverPlatforms(Array.from({ length: 14 }, (_, i) => `tmdb:${i + 1}`))).toHaveLength(
      10,
    );
    expect(canonicalizeDiscoverAvailability(["rent", "ads", "free", "buy", "flatrate"])).toEqual([
      "flatrate",
      "free",
      "ads",
      "rent",
      "buy",
    ]);

    const params = buildDiscoverSearchParams(
      {
        q: "",
        type: "tv",
        sort: "popular",
        genre: "18",
        country: "US",
        watchRegion: "TR",
        platforms: ["tmdb:8", "tmdb:337"],
        availability: ["rent", "flatrate"],
      },
      { defaultWatchRegion: "TR" },
    );
    // watchRegion omitted when matching user's defaultWatchRegion.
    expect(params.toString()).toBe(
      "type=tv&genre=18&country=US&platforms=tmdb%3A337%2Ctmdb%3A8&availability=flatrate%2Crent",
    );

    // Existing parseDiscoverSearchParams return shape stays strictly unchanged.
    expect(
      parseDiscoverSearchParams(new URLSearchParams("q=Dark&type=tv&watchRegion=TR&platforms=tmdb:8")),
    ).toEqual({
      q: "Dark",
      type: "tv",
      sort: "popular",
      genre: "",
      country: "",
    });

    expect(
      hasActiveDiscoverFilters({
        q: "",
        type: "all",
        sort: "popular",
        genre: "",
        country: "",
        platforms: ["tmdb:8"],
      }),
    ).toBe(true);
    expect(
      hasActiveDiscoverFilters({
        q: "",
        type: "all",
        sort: "popular",
        genre: "",
        country: "",
        platforms: [],
        availability: [],
      }),
    ).toBe(false);
  });

  it("defaults streaming region to primaryCountry, supports multi-platform OR & availability filters, keeps origin country distinct, and hides recommendations when active", async () => {
    const user = userEvent.setup();
    const popularRequests: URL[] = [];
    let latestSearch = "";

    renderDiscover(["/discover"], {
      profile: makeProfile("TR"),
      onLocation: (search) => {
        latestSearch = search;
      },
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/shows/popular`, ({ request }) => {
            const url = new URL(request.url);
            popularRequests.push(url);
            const type = url.searchParams.get("type") === "anime" ? "anime" : "tv";
            return HttpResponse.json({
              items:
                type === "anime"
                  ? [
                      makeShow({
                        id: "anime-1",
                        sourceKey: "tmdb:800004",
                        title: "Starlight Anime",
                        showType: "anime",
                      }),
                    ]
                  : [makeShow({ id: "show-1", sourceKey: "tmdb:800001", title: "Fixture Chronicles" })],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
              source: "tmdb",
            });
          }),
        );
      },
    });

    // Recommendations visible on default unfiltered Discover.
    expect(await screen.findByRole("heading", { name: "Recommended for You" })).toBeInTheDocument();

    const regionSelect = (await screen.findByLabelText("Streaming in")) as HTMLSelectElement;
    expect(regionSelect.value).toBe("TR");

    // Multi-select Netflix + Disney+ and Subscription + Rent.
    const netflixChip = await screen.findByRole("button", { name: "Netflix" });
    const disneyChip = screen.getByRole("button", { name: "Disney+" });
    await user.click(netflixChip);
    await user.click(disneyChip);
    await user.click(screen.getByRole("button", { name: "Subscription" }));
    await user.click(screen.getByRole("button", { name: "Rent" }));

    // Origin country US stays independent from streaming region TR.
    await user.selectOptions(screen.getByLabelText("All origin countries"), "US");

    expect(netflixChip).toHaveAttribute("aria-pressed", "true");
    expect(disneyChip).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("button", { name: "Subscription" })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("button", { name: "Rent" })).toHaveAttribute("aria-pressed", "true");

    // Recommendations must be hidden while streaming filters are active.
    await waitFor(() => {
      expect(screen.queryByRole("heading", { name: "Recommended for You" })).not.toBeInTheDocument();
    });

    await waitFor(() => {
      const matched = popularRequests.find(
        (u) =>
          u.searchParams.get("type") === "tv" &&
          u.searchParams.get("watchRegion") === "TR" &&
          u.searchParams.get("country") === "US" &&
          u.searchParams.get("platforms") === "tmdb:337,tmdb:8" &&
          u.searchParams.get("availability") === "flatrate,rent",
      );
      expect(matched).toBeDefined();
    });

    expect(new URLSearchParams(latestSearch).get("platforms")).toBe("tmdb:337,tmdb:8");
    expect(new URLSearchParams(latestSearch).get("availability")).toBe("flatrate,rent");
    expect(new URLSearchParams(latestSearch).get("country")).toBe("US");
    const streamingRegion = screen.getByRole("region", { name: "Streaming availability" });
    expect(
      within(streamingRegion).getByText(/Streaming availability data provided by JustWatch\./i),
    ).toBeInTheDocument();

    // Selecting All clears availability filter only.
    await user.click(screen.getByRole("button", { name: "All", pressed: false }));
    await waitFor(() => {
      expect(new URLSearchParams(latestSearch).has("availability")).toBe(false);
      expect(new URLSearchParams(latestSearch).get("platforms")).toBe("tmdb:337,tmdb:8");
    });

    // Clear streaming filters preserves origin country and restores recommendations if otherwise unfiltered.
    await user.click(screen.getByRole("button", { name: "Clear streaming filters" }));
    await waitFor(() => {
      expect(new URLSearchParams(latestSearch).has("platforms")).toBe(false);
      expect(new URLSearchParams(latestSearch).get("country")).toBe("US");
    });

    // Full Reset filters clears everything and brings back Recommended for You.
    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    await waitFor(() => {
      expect(latestSearch).toBe("");
      expect(screen.getByRole("heading", { name: "Recommended for You" })).toBeInTheDocument();
    });
  });

  it("refreshes catalog and prunes region-only platforms cleanly on region switch without sending stale platform requests", async () => {
    const user = userEvent.setup();
    const discoverCountries: string[] = [];
    const popularRequests: URL[] = [];

    renderDiscover(["/discover?platforms=tmdb:341,tmdb:8"], {
      profile: makeProfile("TR"),
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
            const countryCode = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
            discoverCountries.push(countryCode);
            return HttpResponse.json({
              countryCode,
              source: "tmdb",
              items:
                countryCode === "TR"
                  ? [
                      makePlatform({ key: "tmdb:8", name: "Netflix", displayPriority: 1 }),
                      makePlatform({
                        key: "tmdb:341",
                        id: "plat-blutv",
                        tmdbProviderId: 341,
                        name: "BluTV",
                        displayPriority: 2,
                      }),
                    ]
                  : [
                      makePlatform({ key: "tmdb:8", name: "Netflix", displayPriority: 1 }),
                      makePlatform({
                        key: "tmdb:15",
                        id: "plat-hulu",
                        tmdbProviderId: 15,
                        name: "Hulu",
                        displayPriority: 2,
                      }),
                    ],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
            });
          }),
          http.get(`${BASE}/api/shows/popular`, ({ request }) => {
            popularRequests.push(new URL(request.url));
            return HttpResponse.json({
              items: [makeShow()],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
              source: "tmdb",
            });
          }),
        );
      },
    });

    await screen.findByRole("button", { name: "BluTV" });
    await user.selectOptions(screen.getByLabelText("Streaming in"), "US");

    // BluTV pruned, Netflix retained, Hulu now shown, polite notice announced.
    expect(await screen.findByRole("button", { name: "Hulu" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "BluTV" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Netflix" })).toHaveAttribute("aria-pressed", "true");
    expect(
      await screen.findByText(/Removed 1 platform filter not available in United States/i),
    ).toBeInTheDocument();
    expect(discoverCountries).toContain("US");

    // Never sent stale BluTV (tmdb:341) for US.
    const staleUsCall = popularRequests.find(
      (u) =>
        u.searchParams.get("watchRegion") === "US" && (u.searchParams.get("platforms") ?? "").includes("341"),
    );
    expect(staleUsCall).toBeUndefined();
  });

  it("expands/collapses beyond 12 platforms, enforces max 10 cap, and supports keyboard selection", async () => {
    const user = userEvent.setup();
    const manyPlatforms: DiscoverPlatformDto[] = Array.from({ length: 15 }, (_, i) =>
      makePlatform({
        key: `tmdb:${i + 1}`,
        id: `plat-${i + 1}`,
        tmdbProviderId: i + 1,
        name: `Platform ${i + 1}`,
        displayPriority: i + 1,
      }),
    );

    renderDiscover(["/discover"], {
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/platforms/discover`, () =>
            HttpResponse.json({
              countryCode: "TR",
              source: "tmdb",
              items: manyPlatforms,
              providers: [{ provider: "tmdb", status: "ok", message: null }],
            }),
          ),
        );
      },
    });

    expect(await screen.findByRole("button", { name: "Platform 12" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Platform 13" })).not.toBeInTheDocument();

    const expandBtn = screen.getByRole("button", { name: /Show 3 more platforms/i });
    expect(expandBtn).toHaveAttribute("aria-expanded", "false");
    await user.click(expandBtn);
    expect(await screen.findByRole("button", { name: "Platform 15" })).toBeInTheDocument();

    // Select 10 platforms using clicks and keyboard Enter; 11th becomes disabled.
    for (let i = 1; i <= 9; i++) {
      await user.click(screen.getByRole("button", { name: `Platform ${i}` }));
    }
    const tenth = screen.getByRole("button", { name: "Platform 10" });
    tenth.focus();
    await user.keyboard("{Enter}");
    expect(tenth).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("button", { name: "Platform 11" })).toBeDisabled();
    expect(screen.getByText(/up to 10 platforms/i)).toBeInTheDocument();
  });

  it("resets pagination to page 1 on filter change and preserves ?country={watchRegion} on Show Detail navigation", async () => {
    const user = userEvent.setup();
    const pagesSeen: Array<{ page: string; platforms: string }> = [];
    let latestPath = "";
    let latestSearch = "";

    renderDiscover(["/discover"], {
      profile: makeProfile("TR"),
      onLocation: (search, pathname) => {
        latestSearch = search;
        latestPath = pathname;
      },
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/shows/popular`, ({ request }) => {
            const url = new URL(request.url);
            const page = url.searchParams.get("page") ?? "1";
            const type = url.searchParams.get("type") === "anime" ? "anime" : "tv";
            if (type === "tv") {
              pagesSeen.push({ page, platforms: url.searchParams.get("platforms") ?? "" });
            }
            return HttpResponse.json({
              items:
                page === "1"
                  ? [
                      type === "tv"
                        ? makeShow({ id: "detail-1", sourceKey: "tmdb:800001", title: "Page One Show" })
                        : makeShow({
                            id: "anime-1",
                            sourceKey: "tmdb:800004",
                            title: "Page One Anime",
                            showType: "anime",
                          }),
                    ]
                  : [],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
              source: "tmdb",
            });
          }),
          http.get(`${BASE}/api/shows/detail-1`, () =>
            HttpResponse.json(makeDetail("detail-1", "Page One Show")),
          ),
          http.get(`${BASE}/api/shows/detail-1/releases`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/shows/detail-1/availability`, () =>
            HttpResponse.json({
              showId: "detail-1",
              countryCode: "TR",
              status: "no_data",
              platforms: [],
              attribution: null,
            }),
          ),
        );
      },
    });

    await screen.findByRole("heading", { level: 3, name: "Page One Show" });
    await user.click(screen.getAllByRole("button", { name: "Load more" })[0]);
    await waitFor(() => expect(pagesSeen.some((p) => p.page === "2" && p.platforms === "")).toBe(true));

    // Selecting a platform triggers a fresh page=1 request.
    await user.click(await screen.findByRole("button", { name: "Netflix" }));
    await waitFor(() => expect(pagesSeen.some((p) => p.page === "1" && p.platforms === "tmdb:8")).toBe(true));

    // Opening a show preserves ?country=TR.
    await user.click(await screen.findByRole("heading", { level: 3, name: "Page One Show" }));
    await waitFor(() => {
      expect(latestPath).toBe("/shows/detail-1");
      expect(new URLSearchParams(latestSearch).get("country")).toBe("TR");
    });

    // Browser Back restores filtered Discover state.
    await user.click(screen.getByRole("button", { name: "NavBack" }));
    await waitFor(() => {
      expect(latestPath).toBe("/discover");
      expect(new URLSearchParams(latestSearch).get("platforms")).toBe("tmdb:8");
    });
  });

  it("renders honest local catalog fallback, TMDB unavailable, empty, error+retry, search limitation, and anime limitation notices", async () => {
    const user = userEvent.setup();
    let failPlatformsOnce = true;

    renderDiscover(["/discover?platforms=tmdb:8&availability=flatrate"], {
      profile: makeProfile("TR"),
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/platforms/discover`, () => {
            if (failPlatformsOnce) {
              failPlatformsOnce = false;
              return HttpResponse.json({ title: "Error", status: 500 }, { status: 500 });
            }
            return HttpResponse.json({
              countryCode: "TR",
              source: "catalog",
              items: [makePlatform({ key: "tmdb:8", name: "Netflix", displayPriority: 1 })],
              providers: [{ provider: "tmdb", status: "not_configured", message: null }],
            });
          }),
          http.get(`${BASE}/api/shows/popular`, ({ request }) => {
            const type = new URL(request.url).searchParams.get("type");
            if (type === "tv") {
              return HttpResponse.json({
                items: [],
                providers: [{ provider: "tmdb", status: "not_configured", message: null }],
                source: "catalog",
              });
            }
            return HttpResponse.json({
              items: [
                makeShow({
                  id: "anime-1",
                  sourceKey: "tmdb:800004",
                  title: "Local Anime",
                  showType: "anime",
                }),
              ],
              providers: [{ provider: "tmdb", status: "not_configured", message: "AniList limitation" }],
              source: "catalog",
            });
          }),
        );
      },
    });

    // Platform catalog error -> retry -> honest local catalog fallback.
    const alert = await screen.findByRole("alert");
    expect(within(alert).getByText(/Could not load streaming platforms/i)).toBeInTheDocument();
    await user.click(within(alert).getByRole("button", { name: "Retry" }));
    expect(
      await screen.findByText(
        /Showing platforms from locally stored availability data instead of live regional TMDB data/i,
      ),
    ).toBeInTheDocument();

    // Results catalog fallback + empty filtered TV + anime limitation notice.
    expect(
      await screen.findByText(/Showing results from locally stored availability data in (Turkey|Türkiye)/i),
    ).toBeInTheDocument();
    expect(
      screen.getByText(/No titles match the selected streaming filters in (Turkey|Türkiye)/i),
    ).toBeInTheDocument();
    expect(screen.getByText(/AniList does not support regional streaming filters/i)).toBeInTheDocument();

    // Text search hides the platform filter bar and explains filters are not applied to text search.
    server.use(http.get(`${BASE}/api/shows/search`, () => HttpResponse.json({ items: [], providers: [] })));
    await user.type(screen.getByPlaceholderText(/Search TV series or anime/i), "Severance");
    expect(
      await screen.findByText(
        /Streaming platform and availability filters are not applied while searching by text/i,
      ),
    ).toBeInTheDocument();
    expect(screen.queryByLabelText("Streaming in")).not.toBeInTheDocument();
  });

  it("maintains exact 1:1 EN/TR discover locale key and placeholder parity and renders Turkish UI", async () => {
    expect(collectKeyPaths(trDiscover as Record<string, unknown>)).toEqual(
      collectKeyPaths(enDiscover as Record<string, unknown>),
    );
    expect(collectPlaceholders(trDiscover as Record<string, unknown>)).toEqual(
      collectPlaceholders(enDiscover as Record<string, unknown>),
    );

    await act(async () => {
      await i18n.changeLanguage("tr");
    });

    renderDiscover(["/discover?platforms=tmdb:8&type=anime"], {
      profile: makeProfile("TR", "tr"),
    });

    expect(await screen.findByLabelText("Yayın bölgesi")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Abonelik" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Ücretsiz" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Reklamlı" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Kirala" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Satın al" })).toBeInTheDocument();
    expect(
      await screen.findByText(/AniList bölgesel yayın filtrelerini desteklemediği için/i),
    ).toBeInTheDocument();
  });

  it("prunes all stale platforms when switching to an empty regional catalog, avoids leaking raw keys in activeSummary, and pins >12th selected platform when collapsed", async () => {
    const user = userEvent.setup();
    const popularRequests: URL[] = [];
    const thirteenPlatforms: DiscoverPlatformDto[] = Array.from({ length: 13 }, (_, i) =>
      makePlatform({
        key: `tmdb:${i + 1}`,
        id: `plat-${i + 1}`,
        tmdbProviderId: i + 1,
        name: `Plat ${i + 1}`,
        displayPriority: i + 1,
      }),
    );

    renderDiscover(["/discover?platforms=tmdb:999999"], {
      profile: makeProfile("TR"),
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
            const countryCode = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
            return HttpResponse.json({
              countryCode,
              source: "tmdb",
              items: countryCode === "TR" ? thirteenPlatforms : [],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
            });
          }),
          http.get(`${BASE}/api/shows/popular`, ({ request }) => {
            popularRequests.push(new URL(request.url));
            return HttpResponse.json({
              items: [makeShow()],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
              source: "tmdb",
            });
          }),
        );
      },
    });

    // Deep-linked unknown key displays friendly count rather than raw tmdb:999999.
    const region = await screen.findByRole("region", { name: "Streaming availability" });
    expect(await within(region).findByText(/1 selected platform/i)).toBeInTheDocument();
    expect(within(region).queryByText(/tmdb:999999/)).not.toBeInTheDocument();

    // Singular pluralization ("Show 1 more platform") + pin selected 13th platform when collapsed.
    const expandBtn = within(region).getByRole("button", { name: "Show 1 more platform" });
    await user.click(expandBtn);
    await user.click(await within(region).findByRole("button", { name: "Plat 13" }));
    await user.click(within(region).getByRole("button", { name: "Show fewer platforms" }));
    expect(within(region).getByRole("button", { name: "Plat 13" })).toHaveAttribute("aria-pressed", "true");

    // Switching to US (empty platform catalog) prunes all stale platforms and never sends them for US.
    await user.selectOptions(within(region).getByLabelText("Streaming in"), "US");
    expect(
      await within(region).findByText(/Removed 2 platform filters not available in United States/i),
    ).toBeInTheDocument();
    expect(
      popularRequests.find(
        (u) => u.searchParams.get("watchRegion") === "US" && u.searchParams.has("platforms"),
      ),
    ).toBeUndefined();
  });

  it("handles 429 rate limits, regions error retry, and non-outage local-only platform limitation notices without falsely claiming TMDB outage", async () => {
    const user = userEvent.setup();
    let failRegionsOnce = true;

    renderDiscover(["/discover?platforms=local:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"], {
      profile: makeProfile("TR"),
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/regions`, () => {
            if (failRegionsOnce) {
              failRegionsOnce = false;
              return HttpResponse.json({ status: 500 }, { status: 500 });
            }
            return HttpResponse.json(REGIONS);
          }),
          http.get(`${BASE}/api/platforms/discover`, () =>
            HttpResponse.json(
              { title: "Too many requests", status: 429 },
              { status: 429, headers: { "retry-after": "60" } },
            ),
          ),
          http.get(`${BASE}/api/shows/popular`, () =>
            HttpResponse.json({
              items: [],
              providers: [
                {
                  provider: "tmdb",
                  status: "unavailable",
                  message:
                    "One or more selected platforms are only known in the local catalog; showing local catalog matches.",
                },
              ],
              source: "catalog",
            }),
          ),
        );
      },
    });

    // Regions error + Retry regions recovery.
    expect(await screen.findByText(/Could not load supported regions/i)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Retry regions" }));
    await waitFor(() =>
      expect(screen.queryByText(/Could not load supported regions/i)).not.toBeInTheDocument(),
    );

    // 429 message rendered on platform catalog error.
    expect(await screen.findByText(/Too many requests right now/i)).toBeInTheDocument();

    // Non-outage local-only limitation message (NOT "TMDB is temporarily unavailable").
    expect(
      await screen.findByText(/One or more selected platforms are only known in the local catalog/i),
    ).toBeInTheDocument();
    expect(screen.queryByText(/TMDB is temporarily unavailable/i)).not.toBeInTheDocument();
  });

  it("supports browser Forward navigation back to filtered Discover results", async () => {
    const user = userEvent.setup();
    let latestPath = "";
    let latestSearch = "";

    renderDiscover(["/discover?platforms=tmdb:8"], {
      profile: makeProfile("TR"),
      onLocation: (search, pathname) => {
        latestSearch = search;
        latestPath = pathname;
      },
      setupHandlers: () => {
        server.use(
          http.get(`${BASE}/api/shows/show-1`, () =>
            HttpResponse.json(makeDetail("show-1", "Fixture Chronicles")),
          ),
          http.get(`${BASE}/api/shows/show-1/releases`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/shows/show-1/availability`, () =>
            HttpResponse.json({
              showId: "show-1",
              countryCode: "TR",
              status: "no_data",
              platforms: [],
              attribution: null,
            }),
          ),
        );
      },
    });

    await user.click(await screen.findByRole("heading", { level: 3, name: "Fixture Chronicles" }));
    await waitFor(() => {
      expect(latestPath).toBe("/shows/show-1");
      expect(new URLSearchParams(latestSearch).get("country")).toBe("TR");
    });

    await user.click(screen.getByRole("button", { name: "NavBack" }));
    await waitFor(() => {
      expect(latestPath).toBe("/discover");
      expect(new URLSearchParams(latestSearch).get("platforms")).toBe("tmdb:8");
    });

    await user.click(screen.getByRole("button", { name: "NavForward" }));
    await waitFor(() => {
      expect(latestPath).toBe("/shows/show-1");
      expect(new URLSearchParams(latestSearch).get("country")).toBe("TR");
    });
  });
});
