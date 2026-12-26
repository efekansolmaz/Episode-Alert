import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { delay, http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import {
  EMPTY_GUID,
  getCanonicalVisibleShowIds,
  normalizePlatformId,
  parsePlatformIdParam,
} from "@/features/shows/myShowsUrlState";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type {
  Paged,
  PlatformDto,
  RegionDto,
  ShowDetailDto,
  ShowPlatformsDto,
  TrackingStatus,
  UserProfileDto,
  UserShowDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

const PLATFORM_NETFLIX = "11111111-1111-4111-8111-111111111111";
const PLATFORM_HULU = "22222222-2222-4222-8222-222222222222";
const PLATFORM_BLUTV = "33333333-3333-4333-8333-333333333333";
const PLATFORM_APPLE = "44444444-4444-4444-8444-444444444444";
const PLATFORM_PRIME = "55555555-5555-4555-8555-555555555555";
const PLATFORM_MAX = "66666666-6666-4666-8666-666666666666";
const PLATFORM_UNKNOWN = "99999999-9999-4999-8999-999999999999";

const SHOW_A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const SHOW_B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const SHOW_C = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const SHOW_D = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";

const NETFLIX: PlatformDto = {
  id: PLATFORM_NETFLIX,
  name: "Netflix",
  logoUrl: "https://image.tmdb.org/t/p/w92/netflix.jpg",
  websiteUrl: "https://www.netflix.com",
};

const HULU: PlatformDto = {
  id: PLATFORM_HULU,
  name: "Hulu",
  logoUrl: null,
  websiteUrl: "https://www.hulu.com",
};

const BLUTV: PlatformDto = {
  id: PLATFORM_BLUTV,
  name: "BluTV",
  logoUrl: "https://image.tmdb.org/t/p/w92/blutv.jpg",
  websiteUrl: "https://www.blutv.com",
};

const APPLE: PlatformDto = {
  id: PLATFORM_APPLE,
  name: "Apple TV+",
  logoUrl: "https://image.tmdb.org/t/p/w92/apple.jpg",
  websiteUrl: "https://tv.apple.com",
};

const PRIME: PlatformDto = {
  id: PLATFORM_PRIME,
  name: "Prime Video",
  logoUrl: "https://image.tmdb.org/t/p/w92/prime.jpg",
  websiteUrl: "javascript:alert(1)",
};

const MAX: PlatformDto = {
  id: PLATFORM_MAX,
  name: "Max",
  logoUrl: "https://image.tmdb.org/t/p/w92/max.jpg",
  websiteUrl: "https://www.max.com",
};

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
  { code: "DE", name: "Germany" },
];

const PLATFORMS_BY_COUNTRY: Record<string, PlatformDto[]> = {
  US: [NETFLIX, HULU, APPLE, PRIME, MAX],
  TR: [NETFLIX, BLUTV],
  DE: [NETFLIX, APPLE],
};

function collectKeys(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [k, v] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      keys.push(...collectKeys(v as Record<string, unknown>, full));
    } else {
      keys.push(full);
    }
  }
  return keys.sort();
}

function makeProfile(
  language: "en" | "tr" = "en",
  primaryCountry = "US",
  additionalCountries: string[] = [],
): UserProfileDto {
  return {
    id: "77777777-7777-7777-7777-777777777777",
    email: "myshows@example.com",
    displayName: "MyShowsTester",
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
    regions: [
      { countryCode: primaryCountry, isPrimary: true },
      ...additionalCountries.map((countryCode) => ({ countryCode, isPrimary: false })),
    ],
  };
}

function makeEntry(overrides: {
  id: string;
  title: string;
  showType?: "tv" | "anime";
  trackingStatus?: TrackingStatus;
  isFavorite?: boolean;
  notificationsMuted?: boolean;
  watchedCount?: number;
  totalEpisodes?: number;
}): UserShowDto {
  return {
    show: {
      id: overrides.id,
      sourceKey: `tmdb:tv:${overrides.id}`,
      title: overrides.title,
      originalTitle: null,
      overview: null,
      posterUrl: null,
      backdropUrl: null,
      showType: overrides.showType ?? "tv",
      status: "running",
      firstAirDate: "2026-01-01",
      year: 2026,
      genres: ["Drama"],
      originCountry: "US",
      isFollowed: true,
      isDemo: false,
      sources: ["tmdb"],
    },
    addedAt: "2026-12-01T10:00:00Z",
    isFavorite: overrides.isFavorite ?? false,
    trackingStatus: overrides.trackingStatus ?? "watching",
    nextRelease: null,
    watchedCount: overrides.watchedCount ?? 2,
    totalEpisodes: overrides.totalEpisodes ?? 10,
    notificationsMuted: overrides.notificationsMuted ?? false,
  };
}

function makeDetail(id: string, title: string): ShowDetailDto {
  return {
    ...makeEntry({ id, title }).show,
    id,
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    seasons: [],
    externalIds: [],
    tracking: {
      isFavorite: false,
      trackingStatus: "watching",
      addedAt: "2026-12-01T10:00:00Z",
      watchedCount: 2,
      totalEpisodes: 10,
      notificationsMuted: false,
    },
    nextRelease: null,
    lastSyncedAt: "2026-12-01T10:00:00Z",
    attribution: [],
  };
}

function RouterProbe() {
  const location = useLocation();
  const navigate = useNavigate();
  return (
    <div className="sr-only">
      <div data-testid="location-probe">{`${location.pathname}${location.search}`}</div>
      <button type="button" onClick={() => void navigate(-1)}>
        TestBack
      </button>
      <button type="button" onClick={() => void navigate(1)}>
        TestForward
      </button>
    </div>
  );
}

function renderMyShowsApp(options: {
  initialEntries?: string[];
  initialIndex?: number;
  lang?: "en" | "tr";
  primaryCountry?: string;
  handlers?: Parameters<typeof server.use>;
}) {
  const lang = options.lang ?? "en";
  const primaryCountry = options.primaryCountry ?? "US";
  setAppLanguage(lang);
  api.setAccessToken("test-access-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang, primaryCountry))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/platforms`, ({ request }) => {
      const country = (new URL(request.url).searchParams.get("country") ?? primaryCountry).toUpperCase();
      return HttpResponse.json(PLATFORMS_BY_COUNTRY[country] ?? []);
    }),
    http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
  );
  if (options.handlers && options.handlers.length > 0) {
    server.use(...options.handlers);
  }

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const view = render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter
          initialEntries={options.initialEntries ?? ["/my-shows"]}
          initialIndex={options.initialIndex}
        >
          <RouterProbe />
          <Toaster />
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );

  return { qc, ...view };
}

describe("M5.1-T2 Task 3 — myShowsUrlState helpers", () => {
  it("normalizes valid GUIDs, rejects invalid or empty GUIDs, and canonicalizes visible show IDs", () => {
    expect(normalizePlatformId(`  ${PLATFORM_NETFLIX.toUpperCase()}  `)).toBe(PLATFORM_NETFLIX);
    expect(normalizePlatformId("not-a-guid")).toBeNull();
    expect(normalizePlatformId(EMPTY_GUID)).toBeNull();
    expect(normalizePlatformId("")).toBeNull();
    expect(normalizePlatformId(null)).toBeNull();

    const available = new Set([PLATFORM_NETFLIX, PLATFORM_HULU]);
    expect(parsePlatformIdParam(new URLSearchParams(`platformId=${PLATFORM_NETFLIX}`), available)).toBe(
      PLATFORM_NETFLIX,
    );
    expect(parsePlatformIdParam(new URLSearchParams(`platformId=${PLATFORM_BLUTV}`), available)).toBeNull();
    expect(parsePlatformIdParam(new URLSearchParams("platformId=invalid"), available)).toBeNull();

    const entries = [
      makeEntry({ id: SHOW_C, title: "Gamma" }),
      makeEntry({ id: SHOW_A, title: "Alpha" }),
      makeEntry({ id: SHOW_C, title: "Gamma Duplicate" }),
      makeEntry({ id: SHOW_B, title: "Beta" }),
    ];
    expect(getCanonicalVisibleShowIds(entries)).toEqual([SHOW_A, SHOW_B, SHOW_C]);
    expect(getCanonicalVisibleShowIds(undefined)).toEqual([]);
    expect(getCanonicalVisibleShowIds([])).toEqual([]);
  });
});

describe("M5.1-T2 Task 3 — MyShowsPage streaming availability & platform filtering", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  it("fetches availability in one batch request with zero N+1 per-show calls, avoids unnecessary refetches on favorite/sort, and caches across pagination", async () => {
    const batchRequests: Array<{ country: string | null; showIds: string | null }> = [];
    let perShowAvailabilityCalls = 0;

    const showA = makeEntry({ id: SHOW_A, title: "Alpha Show", isFavorite: false });
    const showB = makeEntry({ id: SHOW_B, title: "Beta Show" });
    const showC = makeEntry({ id: SHOW_C, title: "Gamma Show" });
    const showD = makeEntry({ id: SHOW_D, title: "Delta Page Two" });

    renderMyShowsApp({
      handlers: [
        http.get(`${BASE}/api/shows/:id/availability`, () => {
          perShowAvailabilityCalls += 1;
          return HttpResponse.json({
            showId: "never",
            countryCode: "US",
            status: "no_data",
            platforms: [],
            attribution: null,
          });
        }),
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          const page = Number(sp.get("page") ?? "1");
          const sort = sp.get("sort") ?? "title";
          if (page === 2) {
            return HttpResponse.json<Paged<UserShowDto>>({
              items: [showD],
              page: 2,
              pageSize: 20,
              totalCount: 21,
              totalPages: 2,
            });
          }
          const items = sort === "added_desc" ? [showC, showB, showA] : [showA, showB, showC];
          return HttpResponse.json<Paged<UserShowDto>>({
            items,
            page: 1,
            pageSize: 20,
            totalCount: 21,
            totalPages: 2,
          });
        }),
        http.put(`${BASE}/api/users/me/shows/${SHOW_A}`, async ({ request }) => {
          const body = (await request.json()) as { isFavorite?: boolean };
          if (body.isFavorite !== undefined) showA.isFavorite = body.isFavorite;
          return HttpResponse.json(showA);
        }),
        http.get(`${BASE}/api/platforms/availability`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          batchRequests.push({ country: sp.get("country"), showIds: sp.get("showIds") });
          const ids = (sp.get("showIds") ?? "").split(",").filter(Boolean);
          const payload: ShowPlatformsDto[] = ids.map((showId) => ({
            showId,
            platforms:
              showId === SHOW_A
                ? [{ platform: NETFLIX, availabilityType: "flatrate" }]
                : showId === SHOW_D
                  ? [{ platform: APPLE, availabilityType: "rent" }]
                  : [],
          }));
          return HttpResponse.json(payload);
        }),
      ],
    });

    await screen.findByRole("link", { name: "Alpha Show" });
    await screen.findByRole("link", { name: "Open Netflix website (opens in a new tab)" });
    expect(batchRequests).toEqual([{ country: "US", showIds: [SHOW_A, SHOW_B, SHOW_C].join(",") }]);
    expect(perShowAvailabilityCalls).toBe(0);

    // Toggle favorite on Alpha Show -> watchlist updates but availability batch must NOT refetch.
    const user = userEvent.setup();
    const favoriteBtns = screen.getAllByRole("button", { name: /^Favorite$/i });
    await user.click(favoriteBtns[0]);
    await waitFor(() => expect(showA.isFavorite).toBe(true));
    expect(batchRequests).toHaveLength(1);

    // Change sort on same page (reordered items, identical show ID set) -> no extra batch request.
    await user.selectOptions(screen.getByLabelText("Sort"), "added_desc");
    await waitFor(() => {
      const links = screen.getAllByRole("link", { name: /Show$/ });
      expect(links[0]).toHaveTextContent("Gamma Show");
    });
    expect(batchRequests).toHaveLength(1);

    // Navigate to page 2 -> fetches one batch request for SHOW_D.
    await user.click(screen.getByRole("button", { name: /Next/i }));
    await screen.findByRole("link", { name: "Delta Page Two" });
    await screen.findByRole("link", { name: "Open Apple TV+ website (opens in a new tab)" });
    expect(batchRequests).toEqual([
      { country: "US", showIds: [SHOW_A, SHOW_B, SHOW_C].join(",") },
      { country: "US", showIds: SHOW_D },
    ]);

    // Return to page 1 -> served from cache with no extra batch request.
    await user.click(screen.getByRole("button", { name: /Previous/i }));
    await screen.findByRole("link", { name: "Alpha Show" });
    expect(batchRequests).toHaveLength(2);
    expect(perShowAvailabilityCalls).toBe(0);
  });

  it("does not request batch availability when the watchlist page is empty", async () => {
    let availabilityCalls = 0;

    renderMyShowsApp({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [],
            page: 1,
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
          }),
        ),
        http.get(`${BASE}/api/platforms/availability`, () => {
          availabilityCalls += 1;
          return HttpResponse.json([]);
        }),
      ],
    });

    expect(await screen.findByText(/Your watchlist is empty/i)).toBeInTheDocument();
    expect(availabilityCalls).toBe(0);
  });

  it("renders logos, monogram fallbacks (null and broken image), safe website links, and overflow badge", async () => {
    renderMyShowsApp({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [makeEntry({ id: SHOW_A, title: "Multi Platform Drama" })],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
        http.get(`${BASE}/api/platforms/availability`, () =>
          HttpResponse.json<ShowPlatformsDto[]>([
            {
              showId: SHOW_A,
              platforms: [
                { platform: NETFLIX, availabilityType: "flatrate" },
                { platform: HULU, availabilityType: "flatrate" },
                { platform: APPLE, availabilityType: "rent" },
                { platform: PRIME, availabilityType: "buy" },
                { platform: MAX, availabilityType: "flatrate" },
              ],
            },
          ]),
        ),
      ],
    });

    await screen.findByRole("link", { name: "Multi Platform Drama" });
    const netflixLink = await screen.findByRole("link", {
      name: "Open Netflix website (opens in a new tab)",
    });
    expect(netflixLink).toHaveAttribute("href", "https://www.netflix.com/");
    expect(netflixLink).toHaveAttribute("rel", "noopener noreferrer");

    const netflixImg = netflixLink.querySelector("img");
    expect(netflixImg).not.toBeNull();
    expect(netflixImg).toHaveAttribute("src", NETFLIX.logoUrl);
    expect(netflixImg).toHaveAttribute("alt", "");
    expect(netflixImg).toHaveAttribute("aria-hidden", "true");

    // Broken image falls back to monogram "N".
    fireEvent.error(netflixImg!);
    expect(netflixLink.querySelector("img")).toBeNull();
    expect(within(netflixLink).getByText("N")).toBeInTheDocument();

    // Null logoUrl (Hulu) renders monogram "H" immediately.
    const huluLink = screen.getByRole("link", { name: "Open Hulu website (opens in a new tab)" });
    expect(within(huluLink).getByText("H")).toBeInTheDocument();

    // Unsafe javascript: websiteUrl (Prime Video) renders without anchor link.
    const platformsList = screen.getByRole("list", { name: "Streaming platforms" });
    expect(within(platformsList).queryByRole("link", { name: /Prime Video/i })).not.toBeInTheDocument();
    expect(within(platformsList).getByText("Prime Video")).toBeInTheDocument();

    // 5th platform (Max) is collapsed into accessible overflow badge.
    expect(within(platformsList).queryByText("Max")).not.toBeInTheDocument();
    expect(within(platformsList).getByText("+1 more")).toHaveAttribute("aria-hidden", "true");
    expect(within(platformsList).getByText("1 additional streaming platforms")).toHaveClass("sr-only");
  });

  it("handles availability loading, error, retry, empty per-show state, and regions/platforms error retry", async () => {
    let failRegions = true;
    let failPlatforms = true;
    let failAvailability = true;

    renderMyShowsApp({
      handlers: [
        http.get(`${BASE}/api/regions`, async () => {
          await delay(30);
          if (failRegions) {
            return HttpResponse.json({ status: 500 }, { status: 500 });
          }
          return HttpResponse.json(REGIONS);
        }),
        http.get(`${BASE}/api/platforms`, async () => {
          await delay(30);
          if (failPlatforms) {
            return HttpResponse.json({ status: 500 }, { status: 500 });
          }
          return HttpResponse.json(PLATFORMS_BY_COUNTRY.US);
        }),
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [
              makeEntry({ id: SHOW_A, title: "Has Platform" }),
              makeEntry({ id: SHOW_B, title: "No Platform" }),
            ],
            page: 1,
            pageSize: 20,
            totalCount: 2,
            totalPages: 1,
          }),
        ),
        http.get(`${BASE}/api/platforms/availability`, async () => {
          await delay(80);
          if (failAvailability) {
            return HttpResponse.json({ status: 500 }, { status: 500 });
          }
          return HttpResponse.json<ShowPlatformsDto[]>([
            { showId: SHOW_A, platforms: [{ platform: NETFLIX, availabilityType: "flatrate" }] },
            { showId: SHOW_B, platforms: [] },
          ]);
        }),
      ],
    });

    // Loading state is announced once via sr-only status element.
    expect(await screen.findByText("Loading streaming availability for United States...")).toHaveAttribute(
      "role",
      "status",
    );

    // Non-blocking error notices appear for regions, platforms, and batch availability.
    expect(
      await screen.findByText("Could not load the full region list. Showing fallback regions."),
    ).toBeInTheDocument();
    expect(
      await screen.findByText("Could not load streaming platforms for United States."),
    ).toBeInTheDocument();
    const availAlert = await screen.findByRole("alert");
    expect(availAlert).toHaveTextContent("Could not load streaming availability for United States.");

    // Retry all three and verify recovery.
    const user = userEvent.setup();
    failRegions = false;
    failPlatforms = false;
    failAvailability = false;

    await user.click(screen.getByRole("button", { name: "Retry loading regions" }));
    await user.click(screen.getByRole("button", { name: "Retry loading platforms" }));
    await user.click(screen.getByRole("button", { name: "Retry availability" }));

    expect(
      await screen.findByRole("link", { name: "Open Netflix website (opens in a new tab)" }),
    ).toBeInTheDocument();
    expect(screen.getByText("No streaming availability in United States")).toBeInTheDocument();
    expect(
      within(screen.getByLabelText("Filter by streaming platform")).getByRole("option", { name: "Hulu" }),
    ).toBeInTheDocument();
  });

  it("filters via backend platformId & country params, clears via All/Clear/Reset, and resets pagination with zero intermediate page=2 calls", async () => {
    const watchlistRequests: Array<{
      platformId: string | null;
      country: string | null;
      page: string | null;
    }> = [];

    const showA = makeEntry({ id: SHOW_A, title: "Netflix Page One" });
    const showB = makeEntry({ id: SHOW_B, title: "Netflix Page Two" });
    const showC = makeEntry({ id: SHOW_C, title: "Hulu Exclusive" });

    renderMyShowsApp({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          const platformId = sp.get("platformId");
          const country = sp.get("country");
          const page = Number(sp.get("page") ?? "1");
          watchlistRequests.push({ platformId, country, page: String(page) });

          if (platformId === PLATFORM_HULU) {
            return HttpResponse.json<Paged<UserShowDto>>({
              items: [showC],
              page: 1,
              pageSize: 20,
              totalCount: 1,
              totalPages: 1,
            });
          }
          if (platformId === PLATFORM_APPLE) {
            return HttpResponse.json<Paged<UserShowDto>>({
              items: [],
              page: 1,
              pageSize: 20,
              totalCount: 0,
              totalPages: 0,
            });
          }
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [page === 2 ? showB : showA],
            page,
            pageSize: 20,
            totalCount: 21,
            totalPages: 2,
          });
        }),
        http.get(`${BASE}/api/platforms/availability`, ({ request }) => {
          const ids = (new URL(request.url).searchParams.get("showIds") ?? "").split(",").filter(Boolean);
          return HttpResponse.json<ShowPlatformsDto[]>(
            ids.map((showId) => ({
              showId,
              platforms:
                showId === SHOW_C
                  ? [{ platform: HULU, availabilityType: "flatrate" }]
                  : [{ platform: NETFLIX, availabilityType: "flatrate" }],
            })),
          );
        }),
      ],
    });

    await screen.findByRole("link", { name: "Netflix Page One" });
    expect(watchlistRequests[0]).toEqual({ platformId: null, country: null, page: "1" });

    const user = userEvent.setup();
    const platformSelect = screen.getByRole("combobox", { name: "Filter by streaming platform" });

    // Move to page 2.
    await user.click(screen.getByRole("button", { name: /Next/i }));
    await screen.findByRole("link", { name: "Netflix Page Two" });
    expect(screen.getByText(/Page 2 of 2/i)).toBeInTheDocument();

    // Selecting Netflix from page 2 MUST reset page to 1 immediately with ZERO page=2 filtered request!
    const beforeSelect = watchlistRequests.length;
    await user.selectOptions(platformSelect, PLATFORM_NETFLIX);
    await screen.findByRole("link", { name: "Netflix Page One" });
    expect(watchlistRequests.slice(beforeSelect)).toEqual([
      { platformId: PLATFORM_NETFLIX, country: "US", page: "1" },
    ]);
    expect(screen.getByTestId("location-probe")).toHaveTextContent(
      `/my-shows?platformId=${PLATFORM_NETFLIX}`,
    );

    // Go to page 2 under Netflix, then change platform to Hulu -> must reset to page 1 immediately.
    await user.click(screen.getByRole("button", { name: /Next/i }));
    await screen.findByRole("link", { name: "Netflix Page Two" });
    const beforeChange = watchlistRequests.length;
    await user.selectOptions(platformSelect, PLATFORM_HULU);
    await screen.findByRole("link", { name: "Hulu Exclusive" });
    expect(watchlistRequests.slice(beforeChange)).toEqual([
      { platformId: PLATFORM_HULU, country: "US", page: "1" },
    ]);

    // Clear platform via Clear platform button -> restores unfiltered watchlist and returns focus to platform select.
    await user.click(screen.getByRole("button", { name: "Clear platform" }));
    await screen.findByRole("link", { name: "Netflix Page One" });
    expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows$/);
    expect(watchlistRequests.at(-1)).toEqual({ platformId: null, country: null, page: "1" });
    expect(platformSelect).toHaveFocus();

    // Selecting a platform with no matches renders filtered-empty state with Reset filters.
    await user.selectOptions(platformSelect, PLATFORM_APPLE);
    await screen.findByText("No shows match your current filters.");
    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    await screen.findByRole("link", { name: "Netflix Page One" });
    expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows$/);
    expect(platformSelect).toHaveValue("");

    // Select Netflix -> move to page 2 -> switch country to TR -> must reset to page 1 with ZERO page=2 TR request.
    await user.selectOptions(platformSelect, PLATFORM_NETFLIX);
    await screen.findByRole("link", { name: "Netflix Page One" });
    await user.click(screen.getByRole("button", { name: /Next/i }));
    await screen.findByRole("link", { name: "Netflix Page Two" });

    const beforeCountry = watchlistRequests.length;
    await user.selectOptions(
      screen.getByRole("combobox", { name: "Select region for streaming availability and platform filter" }),
      "TR",
    );
    await screen.findByRole("link", { name: "Netflix Page One" });
    expect(watchlistRequests.slice(beforeCountry)).toEqual([
      { platformId: PLATFORM_NETFLIX, country: "TR", page: "1" },
    ]);
  });

  it("keeps country consistent across filtering & availability and clears country-specific platformId when switching regions", async () => {
    const watchlistRequests: Array<{ platformId: string | null; country: string | null }> = [];
    const availabilityCountries: string[] = [];

    renderMyShowsApp({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          watchlistRequests.push({ platformId: sp.get("platformId"), country: sp.get("country") });
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [makeEntry({ id: SHOW_A, title: "Cross Region Drama" })],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          });
        }),
        http.get(`${BASE}/api/platforms/availability`, ({ request }) => {
          const c = new URL(request.url).searchParams.get("country") ?? "";
          availabilityCountries.push(c);
          return HttpResponse.json<ShowPlatformsDto[]>([
            {
              showId: SHOW_A,
              platforms:
                c === "TR"
                  ? [{ platform: BLUTV, availabilityType: "flatrate" }]
                  : [{ platform: HULU, availabilityType: "flatrate" }],
            },
          ]);
        }),
      ],
    });

    const user = userEvent.setup();
    const regionSelect = await screen.findByRole("combobox", {
      name: "Select region for streaming availability and platform filter",
    });
    const platformSelect = screen.getByRole("combobox", { name: "Filter by streaming platform" });
    await within(platformSelect).findByRole("option", { name: "Hulu" });

    // Select Hulu (US-only), verify both watchlist & availability use US.
    await user.selectOptions(platformSelect, PLATFORM_HULU);
    await screen.findByRole("link", { name: "Open Hulu website (opens in a new tab)" });
    expect(watchlistRequests.at(-1)).toEqual({ platformId: PLATFORM_HULU, country: "US" });
    expect(availabilityCountries.at(-1)).toBe("US");

    // Switch region to TR -> Hulu is not offered in TR, so platformId is removed WITHOUT sending Hulu+TR.
    await user.selectOptions(regionSelect, "TR");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows\?country=TR$/);
      expect(platformSelect).toHaveValue("");
    });
    expect(
      await screen.findByRole("link", { name: "Open BluTV website (opens in a new tab)" }),
    ).toBeInTheDocument();
    expect(watchlistRequests.some((r) => r.platformId === PLATFORM_HULU && r.country === "TR")).toBe(false);
    expect(availabilityCountries.at(-1)).toBe("TR");
  });

  it("restores valid URL params (including uppercase GUID) and gracefully sanitizes invalid or unsupported params", async () => {
    const seenWatchlist: Array<{ platformId: string | null; country: string | null }> = [];
    const seenAvailabilityCountries: string[] = [];

    renderMyShowsApp({
      initialEntries: [`/my-shows?country=tr&platformId=${PLATFORM_BLUTV.toUpperCase()}`],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          seenWatchlist.push({ platformId: sp.get("platformId"), country: sp.get("country") });
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [makeEntry({ id: SHOW_A, title: "Restored Turkish Show" })],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          });
        }),
        http.get(`${BASE}/api/platforms/availability`, ({ request }) => {
          seenAvailabilityCountries.push(new URL(request.url).searchParams.get("country") ?? "");
          return HttpResponse.json<ShowPlatformsDto[]>([
            { showId: SHOW_A, platforms: [{ platform: BLUTV, availabilityType: "flatrate" }] },
          ]);
        }),
      ],
    });

    const regionSelect = await screen.findByRole("combobox", {
      name: "Select region for streaming availability and platform filter",
    });
    const platformSelect = screen.getByRole("combobox", { name: "Filter by streaming platform" });
    await waitFor(() => {
      expect(regionSelect).toHaveValue("TR");
      expect(platformSelect).toHaveValue(PLATFORM_BLUTV);
    });
    await screen.findByRole("link", { name: "Restored Turkish Show" });
    await screen.findByRole("link", { name: "Open BluTV website (opens in a new tab)" });
    expect(seenWatchlist).toEqual([{ platformId: PLATFORM_BLUTV, country: "TR" }]);
    expect(seenAvailabilityCountries).toEqual(["TR"]);

    // Invalid country + malformed/empty/unknown platformId are stripped cleanly and never sent to backend.
    for (const badUrl of [
      "/my-shows?country=ZZ&platformId=not-a-guid",
      `/my-shows?country=invalid&platformId=${EMPTY_GUID}`,
      `/my-shows?country=US&platformId=${PLATFORM_UNKNOWN}`,
    ]) {
      cleanup();
      const badWatchlist: Array<{ platformId: string | null; country: string | null }> = [];
      const badAvailCountries: string[] = [];

      renderMyShowsApp({
        initialEntries: [badUrl],
        handlers: [
          http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
            const sp = new URL(request.url).searchParams;
            badWatchlist.push({ platformId: sp.get("platformId"), country: sp.get("country") });
            return HttpResponse.json<Paged<UserShowDto>>({
              items: [makeEntry({ id: SHOW_A, title: "Fallback Show" })],
              page: 1,
              pageSize: 20,
              totalCount: 1,
              totalPages: 1,
            });
          }),
          http.get(`${BASE}/api/platforms/availability`, ({ request }) => {
            badAvailCountries.push(new URL(request.url).searchParams.get("country") ?? "");
            return HttpResponse.json([]);
          }),
        ],
      });

      await screen.findByRole("link", { name: "Fallback Show" });
      await waitFor(() => {
        expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows(\?country=US)?$/);
      });
      expect(badWatchlist.some((r) => r.country === "ZZ" || r.country === "invalid")).toBe(false);
      expect(
        badWatchlist.some(
          (r) =>
            r.platformId === "not-a-guid" || r.platformId === EMPTY_GUID || r.platformId === PLATFORM_UNKNOWN,
        ),
      ).toBe(false);
      expect(badAvailCountries.every((c) => c === "US")).toBe(true);
    }
  });

  it("supports browser back/forward navigation across routes and within in-page history entries", async () => {
    const user = userEvent.setup();

    renderMyShowsApp({
      initialEntries: ["/my-shows", `/my-shows?country=TR&platformId=${PLATFORM_BLUTV}`],
      initialIndex: 1,
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [makeEntry({ id: SHOW_A, title: "Navigable Series" })],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
        http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/shows/${SHOW_A}`, () =>
          HttpResponse.json(makeDetail(SHOW_A, "Navigable Series")),
        ),
        http.get(`${BASE}/api/shows/${SHOW_A}/releases`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/shows/${SHOW_A}/availability`, () =>
          HttpResponse.json({
            showId: SHOW_A,
            countryCode: "US",
            status: "no_data",
            platforms: [],
            attribution: null,
          }),
        ),
      ],
    });

    await waitFor(() => {
      expect(
        screen.getByRole("combobox", {
          name: "Select region for streaming availability and platform filter",
        }),
      ).toHaveValue("TR");
      expect(screen.getByRole("combobox", { name: "Filter by streaming platform" })).toHaveValue(
        PLATFORM_BLUTV,
      );
    });

    // Back within /my-shows history restores unfiltered US state.
    await user.click(screen.getByRole("button", { name: "TestBack" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows$/);
      expect(
        screen.getByRole("combobox", {
          name: "Select region for streaming availability and platform filter",
        }),
      ).toHaveValue("US");
      expect(screen.getByRole("combobox", { name: "Filter by streaming platform" })).toHaveValue("");
    });

    // Forward restores TR + BluTV.
    await user.click(screen.getByRole("button", { name: "TestForward" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(
        `/my-shows?country=TR&platformId=${PLATFORM_BLUTV}`,
      );
      expect(screen.getByRole("combobox", { name: "Filter by streaming platform" })).toHaveValue(
        PLATFORM_BLUTV,
      );
    });

    // Navigate to Show Detail, then Back and Forward.
    await user.click(await screen.findByRole("link", { name: "Navigable Series" }));
    await waitFor(() => expect(screen.getByTestId("location-probe")).toHaveTextContent(`/shows/${SHOW_A}`));
    expect(await screen.findByRole("heading", { level: 1, name: "Navigable Series" })).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "TestBack" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(
        `/my-shows?country=TR&platformId=${PLATFORM_BLUTV}`,
      );
      expect(
        screen.getByRole("combobox", {
          name: "Select region for streaming availability and platform filter",
        }),
      ).toHaveValue("TR");
      expect(screen.getByRole("combobox", { name: "Filter by streaming platform" })).toHaveValue(
        PLATFORM_BLUTV,
      );
    });
  });

  it("maintains EN/TR key parity and preserves existing search, status, type, sort, mute, favorite, and progress interactions", async () => {
    expect(collectKeys(enCommon)).toEqual(collectKeys(trCommon));
    expect(collectKeys(enShows)).toEqual(collectKeys(trShows));

    const trShow = makeEntry({
      id: SHOW_A,
      title: "Gece Yayını",
      showType: "tv",
      trackingStatus: "watching",
      isFavorite: false,
      notificationsMuted: false,
      watchedCount: 4,
      totalEpisodes: 8,
    });
    const lastQueries: Array<Record<string, string | null>> = [];

    renderMyShowsApp({
      lang: "tr",
      primaryCountry: "TR",
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          lastQueries.push({
            q: sp.get("q"),
            type: sp.get("type"),
            status: sp.get("status"),
            favorite: sp.get("favorite"),
            muted: sp.get("muted"),
            sort: sp.get("sort"),
            platformId: sp.get("platformId"),
            country: sp.get("country"),
          });
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [trShow],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          });
        }),
        http.put(`${BASE}/api/users/me/shows/${SHOW_A}`, async ({ request }) => {
          const body = (await request.json()) as {
            isFavorite?: boolean;
            trackingStatus?: TrackingStatus;
            notificationsMuted?: boolean;
          };
          if (body.isFavorite !== undefined) trShow.isFavorite = body.isFavorite;
          if (body.trackingStatus !== undefined) trShow.trackingStatus = body.trackingStatus;
          if (body.notificationsMuted !== undefined) trShow.notificationsMuted = body.notificationsMuted;
          return HttpResponse.json(trShow);
        }),
        http.get(`${BASE}/api/platforms/availability`, () =>
          HttpResponse.json<ShowPlatformsDto[]>([
            { showId: SHOW_A, platforms: [{ platform: BLUTV, availabilityType: "flatrate" }] },
          ]),
        ),
      ],
    });

    const user = userEvent.setup();
    const trRegionSelect = await screen.findByRole("combobox", {
      name: "Yayın platformu erişimi ve filtresi için bölge seçin",
    });
    const trPlatformSelect = screen.getByRole("combobox", {
      name: "Yayın platformuna göre filtrele",
    });

    expect(trRegionSelect).toHaveValue("TR");
    await waitFor(() =>
      expect(within(trPlatformSelect).getByRole("option", { name: "BluTV" })).toBeInTheDocument(),
    );
    await user.selectOptions(trPlatformSelect, PLATFORM_BLUTV);
    expect(
      await screen.findByRole("link", { name: "BluTV web sitesini aç (yeni sekmede açılır)" }),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Platformu temizle" })).toBeInTheDocument();

    // Existing My Shows interactions work alongside active platform filter.
    await user.selectOptions(screen.getByLabelText("Duruma göre filtrele"), "watching");
    await user.selectOptions(screen.getByLabelText("Filter type"), "tv");
    await user.selectOptions(screen.getByLabelText("Sort"), "next_episode");
    await user.click(screen.getByRole("button", { name: /Yalnızca favoriler/i }));
    await user.click(screen.getByRole("button", { name: /Yalnızca sessizdekiler/i }));
    await user.type(screen.getByLabelText("Takip listenizde arayın..."), "Gece");

    await waitFor(() => {
      const q = lastQueries.at(-1);
      expect(q).toEqual({
        q: "Gece",
        type: "tv",
        status: "watching",
        favorite: "true",
        muted: "true",
        sort: "next_episode",
        platformId: PLATFORM_BLUTV,
        country: "TR",
      });
    });

    // Progress bar & inline favorite/mute/status update remain functional.
    expect(screen.getByRole("progressbar", { name: "Gece Yayını izleme ilerlemesi" })).toHaveAttribute(
      "aria-valuenow",
      "4",
    );
    await user.click(screen.getByRole("button", { name: "Favori" }));
    await user.click(screen.getByRole("button", { name: "Bildirimleri sessize al" }));
    await user.selectOptions(screen.getByLabelText("Gece Yayını için takip durumu"), "paused");

    await waitFor(() => {
      expect(trShow.isFavorite).toBe(true);
      expect(trShow.notificationsMuted).toBe(true);
      expect(trShow.trackingStatus).toBe("paused");
    });

    // Unfollow confirm dialog and Escape work under an active platform filter.
    await user.click(screen.getByRole("button", { name: "Kaldır" }));
    expect(await screen.findByRole("alertdialog")).toBeInTheDocument();
    await user.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("alertdialog")).not.toBeInTheDocument());
  });

  it("keeps fallback region consistent across URL, select, platforms, and availability when /api/regions fails", async () => {
    const availabilityCountries: string[] = [];
    const platformCountries: string[] = [];
    const watchlistCountries: Array<string | null> = [];

    renderMyShowsApp({
      initialEntries: [`/my-shows?country=TR&platformId=${PLATFORM_BLUTV}`],
      handlers: [
        http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile("en", "US", ["TR"]))),
        http.get(`${BASE}/api/regions`, () => HttpResponse.json({ status: 500 }, { status: 500 })),
        http.get(`${BASE}/api/platforms`, ({ request }) => {
          const country = (new URL(request.url).searchParams.get("country") ?? "").toUpperCase();
          platformCountries.push(country);
          return HttpResponse.json(PLATFORMS_BY_COUNTRY[country] ?? []);
        }),
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          watchlistCountries.push(sp.get("country"));
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [makeEntry({ id: SHOW_A, title: "Fallback Region Show" })],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          });
        }),
        http.get(`${BASE}/api/platforms/availability`, ({ request }) => {
          const country = (new URL(request.url).searchParams.get("country") ?? "").toUpperCase();
          availabilityCountries.push(country);
          return HttpResponse.json<ShowPlatformsDto[]>([
            { showId: SHOW_A, platforms: [{ platform: BLUTV, availabilityType: "flatrate" }] },
          ]);
        }),
      ],
    });

    expect(
      await screen.findByText("Could not load the full region list. Showing fallback regions."),
    ).toBeInTheDocument();
    const regionSelect = screen.getByRole("combobox", {
      name: "Select region for streaming availability and platform filter",
    });
    const platformSelect = screen.getByRole("combobox", { name: "Filter by streaming platform" });

    await screen.findByRole("link", { name: "Fallback Region Show" });
    await screen.findByRole("link", { name: "Open BluTV website (opens in a new tab)" });
    expect(regionSelect).toHaveValue("TR");
    expect(platformSelect).toHaveValue(PLATFORM_BLUTV);
    expect(platformCountries).toContain("TR");
    expect(platformCountries).not.toContain("US");
    expect(watchlistCountries).toEqual(["TR"]);
    expect(availabilityCountries).toEqual(["TR"]);

    // Switching fallback regions keeps the chosen country instead of snapping back to default US.
    const user = userEvent.setup();
    await user.selectOptions(regionSelect, "US");
    await waitFor(() => {
      expect(regionSelect).toHaveValue("US");
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows$/);
    });
    await user.selectOptions(regionSelect, "TR");
    await waitFor(() => {
      expect(regionSelect).toHaveValue("TR");
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/my-shows\?country=TR$/);
    });
  });
});
