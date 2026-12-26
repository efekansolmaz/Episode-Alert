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
  UserStreamingServiceDto,
} from "@episodealert/shared-types";
import i18n, { setAppLanguage } from "@/lib/i18n";
import enDiscover from "@/locales/en/discover.json";
import trDiscover from "@/locales/tr/discover.json";
import { AppRoutes } from "@/App";
import { AuthProvider, useAuth } from "@/lib/auth";
import { api } from "@/lib/utils";
import { userStreamingServicesQueryKey } from "@/hooks/useUserStreamingServices";
import { server } from "./setup";

const BASE = "http://localhost:3000";

const REGIONS = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
];

const TV_GENRES: GenreDto[] = [
  { id: "18", name: "Drama" },
  { id: "35", name: "Comedy" },
];

const ANIME_GENRES: GenreDto[] = [{ id: "Adventure", name: "Adventure" }];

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

function makeProfile(id = "t3-user-1", primaryCountry = "US", language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id,
    email: `${id}@example.com`,
    displayName: `User ${id}`,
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

function makeSaved(overrides: Partial<UserStreamingServiceDto> = {}): UserStreamingServiceDto {
  return {
    platformKey: "tmdb:8",
    streamingPlatformId: null,
    tmdbProviderId: 8,
    displayName: "Netflix",
    logoPath: null,
    websiteUrl: null,
    createdAt: "2026-12-25T18:00:00Z",
    ...overrides,
  };
}

function makePlatform(overrides: Partial<DiscoverPlatformDto> = {}): DiscoverPlatformDto {
  return {
    key: "tmdb:8",
    id: null,
    tmdbProviderId: 8,
    name: "Netflix",
    logoUrl: null,
    websiteUrl: null,
    displayPriority: 1,
    ...overrides,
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
    lastSyncedAt: "2026-12-25T00:00:00Z",
    attribution: [],
  };
}

const DEFAULT_US_CATALOG: DiscoverPlatformDto[] = [
  makePlatform({ key: "tmdb:8", id: "plat-netflix", tmdbProviderId: 8, name: "Netflix", displayPriority: 1 }),
  makePlatform({
    key: "tmdb:9",
    id: null,
    tmdbProviderId: 9,
    name: "Amazon Prime Video",
    displayPriority: 2,
  }),
  makePlatform({ key: "tmdb:15", id: "plat-hulu", tmdbProviderId: 15, name: "Hulu", displayPriority: 3 }),
  makePlatform({
    key: "tmdb:337",
    id: "plat-disney",
    tmdbProviderId: 337,
    name: "Disney+",
    displayPriority: 4,
  }),
];

const DEFAULT_TR_CATALOG: DiscoverPlatformDto[] = [
  makePlatform({ key: "tmdb:8", id: "plat-netflix", tmdbProviderId: 8, name: "Netflix", displayPriority: 1 }),
  makePlatform({
    key: "tmdb:119",
    id: "plat-prime",
    tmdbProviderId: 119,
    name: "Amazon Prime Video",
    displayPriority: 2,
  }),
  makePlatform({ key: "tmdb:341", id: "plat-blutv", tmdbProviderId: 341, name: "BluTV", displayPriority: 3 }),
];

function LocationAndAuthControls({
  onLocation,
}: {
  onLocation?: (search: string, pathname: string) => void;
}) {
  const loc = useLocation();
  const navigate = useNavigate();
  const { logout, login } = useAuth();
  onLocation?.(loc.search, loc.pathname);
  return (
    <div className="sr-only">
      <button type="button" onClick={() => void navigate(-1)}>
        TestNavBack
      </button>
      <button type="button" onClick={() => void navigate(1)}>
        TestNavForward
      </button>
      <button type="button" onClick={() => void logout()}>
        TestLogout
      </button>
      <button type="button" onClick={() => void login({ email: "user-b@example.com", password: "pw" })}>
        TestSwitchToB
      </button>
    </div>
  );
}

interface RenderOptions {
  initialEntries?: string[];
  profile?: UserProfileDto;
  savedServices?: UserStreamingServiceDto[];
  usCatalog?: DiscoverPlatformDto[];
  trCatalog?: DiscoverPlatformDto[];
  popularRequests?: URL[];
  onLocation?: (search: string, pathname: string) => void;
}

function renderDiscover(options: RenderOptions = {}) {
  const profile = options.profile ?? makeProfile("t3-user-1", "US", "en");
  const savedServices = options.savedServices ?? [];
  const usCatalog = options.usCatalog ?? DEFAULT_US_CATALOG;
  const trCatalog = options.trCatalog ?? DEFAULT_TR_CATALOG;
  const popularRequests = options.popularRequests ?? [];
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });

  api.setAccessToken("t3-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/shows/genres`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json(type === "anime" ? ANIME_GENRES : TV_GENRES);
    }),
    http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: savedServices })),
    http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
      const countryCode = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
      const payload: DiscoverPlatformsResponse = {
        countryCode,
        source: "tmdb",
        items: countryCode === "TR" ? trCatalog : usCatalog,
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      };
      return HttpResponse.json(payload);
    }),
    http.get(`${BASE}/api/shows/popular`, ({ request }) => {
      const url = new URL(request.url);
      popularRequests.push(url);
      const payload: PopularShowsResponse = {
        items: [makeShow()],
        providers: [{ provider: "tmdb", status: "ok", message: null }],
        source: "tmdb",
      };
      return HttpResponse.json(payload);
    }),
    http.get(`${BASE}/api/shows/:id`, ({ params }) =>
      HttpResponse.json(makeDetail(String(params.id), "Fixture Chronicles")),
    ),
    http.get(`${BASE}/api/shows/:id/availability`, ({ params, request }) =>
      HttpResponse.json({
        showId: String(params.id),
        countryCode: new URL(request.url).searchParams.get("country") ?? "US",
        status: "ok",
        platforms: [],
        attribution: null,
      }),
    ),
    http.get(`${BASE}/api/shows/:id/releases`, () => HttpResponse.json([])),
  );

  const result = render(
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={options.initialEntries ?? ["/discover"]}>
          <LocationAndAuthControls onLocation={options.onLocation} />
          <AppRoutes />
        </MemoryRouter>
        <Toaster />
      </AuthProvider>
    </QueryClientProvider>,
  );

  return { ...result, queryClient, popularRequests };
}

describe("PROD-017-T3 Discover My Services integration", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("maintains strict 1:1 EN/TR key and placeholder parity in discover.json", () => {
    const enKeys = collectKeyPaths(enDiscover as unknown as Record<string, unknown>);
    const trKeys = collectKeyPaths(trDiscover as unknown as Record<string, unknown>);
    expect(trKeys).toEqual(enKeys);

    const enPh = collectPlaceholders(enDiscover as unknown as Record<string, unknown>);
    const trPh = collectPlaceholders(trDiscover as unknown as Record<string, unknown>);
    for (const key of enKeys) {
      expect(trPh.get(key), `placeholder mismatch for ${key}`).toEqual(enPh.get(key));
    }
  });

  it("shows empty saved CTA linking to /settings#streaming-services when user has 0 saved services", async () => {
    renderDiscover({ savedServices: [] });

    const cta = await screen.findByRole("link", { name: /Manage streaming services/i });
    expect(cta).toHaveAttribute("href", "/settings#streaming-services");
    expect(screen.queryByRole("button", { name: /My Services \(/i })).not.toBeInTheDocument();
  });

  it("never auto-activates My Services; toggling ON applies regional intersection + default flatrate; toggling OFF restores prior manual selection", async () => {
    const user = userEvent.setup();
    let lastSearch = "";
    const popularRequests: URL[] = [];
    renderDiscover({
      initialEntries: ["/discover?sort=trending"],
      savedServices: [
        makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
        makeSaved({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
        makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
      ],
      popularRequests,
      onLocation: (search) => {
        lastSearch = search;
      },
    });

    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(2 available in/i });
    expect(toggle).toHaveAttribute("aria-pressed", "false");
    expect(toggle).toHaveTextContent("My Services (2)");

    // Select manual platform first (Disney+)
    const platformsGroup = screen.getByRole("group", { name: /Filter by streaming platform/i });
    await user.click(within(platformsGroup).getByRole("button", { name: "Disney+" }));
    await waitFor(() => expect(new URLSearchParams(lastSearch).get("platforms")).toBe("tmdb:337"));

    // Activate My Services -> applies US intersection (tmdb:15,tmdb:8) + default flatrate, keeps sort=trending
    await user.click(toggle);
    expect(toggle).toHaveAttribute("aria-pressed", "true");
    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("platforms")).toBe("tmdb:15,tmdb:8");
      expect(params.get("availability")).toBe("flatrate");
      expect(params.get("sort")).toBe("trending");
    });

    // Partial regional match notice visible (2 of 3 saved, 1 unavailable)
    expect(screen.getByText(/Using 2 of 3 saved services available in/i)).toBeInTheDocument();

    // Verify popular request received intersected platforms & flatrate
    await waitFor(() => {
      const matchingReq = popularRequests.find(
        (u) =>
          u.searchParams.get("platforms") === "tmdb:15,tmdb:8" &&
          u.searchParams.get("availability") === "flatrate",
      );
      expect(matchingReq).toBeDefined();
    });

    // Toggle OFF -> restores prior manual Disney+ and restores All (availability omitted)
    await user.click(toggle);
    expect(toggle).toHaveAttribute("aria-pressed", "false");
    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("platforms")).toBe("tmdb:337");
      expect(params.get("availability")).toBeNull();
      expect(params.get("sort")).toBe("trending");
    });
  });

  it("intersects saved services with TR catalog and bridges Amazon Prime Video (tmdb:9 -> tmdb:119)", async () => {
    const user = userEvent.setup();
    let lastSearch = "";
    const popularRequests: URL[] = [];
    renderDiscover({
      profile: makeProfile("t3-prime", "TR", "en"),
      savedServices: [
        makeSaved({ platformKey: "tmdb:9", tmdbProviderId: 9, displayName: "Amazon Prime Video" }),
      ],
      popularRequests,
      onLocation: (search) => {
        lastSearch = search;
      },
    });

    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(1 available in/i });
    await user.click(toggle);

    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("platforms")).toBe("tmdb:119");
      expect(params.get("availability")).toBe("flatrate");
    });
    await waitFor(() => {
      const matching = popularRequests.find(
        (u) => u.searchParams.get("watchRegion") === "TR" && u.searchParams.get("platforms") === "tmdb:119",
      );
      expect(matching).toBeDefined();
    });
  });

  it("shows zero-regional-match notice with Change region focus action and Manage link", async () => {
    const user = userEvent.setup();
    renderDiscover({
      profile: makeProfile("t3-nomatch", "US", "en"),
      savedServices: [makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" })],
    });

    expect(await screen.findByText(/None of your saved streaming services are available in/i)).toBeVisible();
    expect(screen.queryByRole("button", { name: /My Services \(/i })).not.toBeInTheDocument();

    const changeRegionBtn = screen.getByRole("button", { name: /Change region/i });
    await user.click(changeRegionBtn);
    expect(screen.getByLabelText(/Streaming in/i)).toHaveFocus();
    expect(screen.getByRole("link", { name: /Manage streaming services/i })).toHaveAttribute(
      "href",
      "/settings#streaming-services",
    );
  });

  it("shows My Services (12), applies top 10 by displayPriority, and displays truncation notice", async () => {
    const user = userEvent.setup();
    let lastSearch = "";
    const bigCatalog: DiscoverPlatformDto[] = Array.from({ length: 12 }, (_, idx) => {
      const id = 100 + idx;
      return makePlatform({
        key: `tmdb:${id}`,
        tmdbProviderId: id,
        name: `Service ${id}`,
        displayPriority: 12 - idx, // 111 is priority 1, 100 is priority 12
      });
    });
    const bigSaved = bigCatalog.map((c) =>
      makeSaved({ platformKey: c.key, tmdbProviderId: c.tmdbProviderId, displayName: c.name }),
    );

    renderDiscover({
      usCatalog: bigCatalog,
      savedServices: bigSaved,
      onLocation: (search) => {
        lastSearch = search;
      },
    });

    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(12 available in/i });
    expect(toggle).toHaveTextContent("My Services (12)");
    await user.click(toggle);

    await waitFor(() => {
      const platforms = (new URLSearchParams(lastSearch).get("platforms") ?? "").split(",");
      expect(platforms).toHaveLength(10);
      expect(platforms).not.toContain("tmdb:100");
      expect(platforms).not.toContain("tmdb:101");
      expect(platforms).toContain("tmdb:111");
    });

    expect(screen.getByText(/Applying top 10 of 12 matching services in/i)).toBeInTheDocument();
  });

  it("preserves explicit availability changes before and after My Services activation", async () => {
    const user = userEvent.setup();
    let lastSearch = "";
    renderDiscover({
      savedServices: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
      onLocation: (search) => {
        lastSearch = search;
      },
    });

    const availGroup = await screen.findByRole("group", { name: /Filter by availability type/i });
    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(1 available in/i });

    // Case A: User explicitly selects Buy before activating My Services
    await user.click(within(availGroup).getByRole("button", { name: /^Buy$/i }));
    await user.click(toggle);
    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("platforms")).toBe("tmdb:8");
      expect(params.get("availability")).toBe("buy");
    });

    // Toggling OFF preserves Buy
    await user.click(toggle);
    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("platforms")).toBeNull();
      expect(params.get("availability")).toBe("buy");
    });

    // Case B: While active, switching availability keeps My Services active
    await user.click(toggle);
    expect(toggle).toHaveAttribute("aria-pressed", "true");
    await user.click(within(availGroup).getByRole("button", { name: /^Free$/i }));
    expect(toggle).toHaveAttribute("aria-pressed", "true");
    await user.click(toggle);
    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("platforms")).toBeNull();
      expect(params.get("availability")).toBe("free,buy");
    });
  });

  it("immediately deactivates My Services when user manually edits platform chips", async () => {
    const user = userEvent.setup();
    renderDiscover({
      savedServices: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
    });

    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(1 available in/i });
    await user.click(toggle);
    expect(toggle).toHaveAttribute("aria-pressed", "true");

    const platformsGroup = screen.getByRole("group", { name: /Filter by streaming platform/i });
    await user.click(within(platformsGroup).getByRole("button", { name: "Hulu" }));
    await waitFor(() => expect(toggle).toHaveAttribute("aria-pressed", "false"));
  });

  it("re-intersects saved services on watchRegion switch while active without sending stale old-region keys", async () => {
    const user = userEvent.setup();
    const popularRequests: URL[] = [];
    let lastSearch = "";
    renderDiscover({
      profile: makeProfile("t3-switch", "US", "en"),
      savedServices: [
        makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
        makeSaved({ platformKey: "tmdb:9", tmdbProviderId: 9, displayName: "Amazon Prime Video" }),
        makeSaved({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
        makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
      ],
      popularRequests,
      onLocation: (search) => {
        lastSearch = search;
      },
    });

    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(3 available in/i });
    await user.click(toggle);
    await waitFor(() => {
      expect(new URLSearchParams(lastSearch).get("platforms")).toBe("tmdb:15,tmdb:8,tmdb:9");
    });

    popularRequests.length = 0;

    // Switch US -> TR while My Services is active -> re-intersects to tmdb:119,tmdb:341,tmdb:8
    await user.selectOptions(screen.getByLabelText(/Streaming in/i), "TR");
    await waitFor(() => {
      const params = new URLSearchParams(lastSearch);
      expect(params.get("watchRegion")).toBe("TR");
      expect(params.get("platforms")).toBe("tmdb:119,tmdb:341,tmdb:8");
    });
    expect(toggle).toHaveAttribute("aria-pressed", "true");

    // Ensure zero stale Hulu (tmdb:15) or US Prime (tmdb:9) requests were sent for TR
    const staleTrRequests = popularRequests.filter((u) => {
      if (u.searchParams.get("watchRegion") !== "TR") return false;
      const keys = (u.searchParams.get("platforms") ?? "").split(",");
      return keys.includes("tmdb:15") || keys.includes("tmdb:9");
    });
    expect(staleTrRequests).toEqual([]);
  });

  it("derives active state from deep-linked URL and preserves across Show Detail Back navigation", async () => {
    const user = userEvent.setup();
    renderDiscover({
      initialEntries: ["/discover?platforms=tmdb:15,tmdb:8&availability=flatrate"],
      savedServices: [
        makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
        makeSaved({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
      ],
    });

    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(2 available in/i });
    expect(toggle).toHaveAttribute("aria-pressed", "true");

    await user.click(screen.getAllByText("Fixture Chronicles")[0]);
    await waitFor(() =>
      expect(screen.getByRole("heading", { name: "Fixture Chronicles" })).toBeInTheDocument(),
    );

    await user.click(screen.getByRole("button", { name: "TestNavBack" }));
    const restoredToggle = await screen.findByRole("button", {
      name: /Filter by My Services \(2 available in/i,
    });
    expect(restoredToggle).toHaveAttribute("aria-pressed", "true");
  });

  it("handles saved-services loading and error states with Retry while keeping manual chips usable", async () => {
    const user = userEvent.setup();
    let shouldFail = true;
    renderDiscover();
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        shouldFail
          ? HttpResponse.json({ message: "boom" }, { status: 500 })
          : HttpResponse.json({
              items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
            }),
      ),
    );
    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/Could not load your saved streaming services/i);

    // Manual chips stay usable during saved-services error
    const platformsGroup = screen.getByRole("group", { name: /Filter by streaming platform/i });
    expect(within(platformsGroup).getByRole("button", { name: "Netflix" })).toBeEnabled();

    shouldFail = false;
    await user.click(within(alert).getByRole("button", { name: /Retry/i }));
    const toggle = await screen.findByRole("button", { name: /Filter by My Services \(1 available in/i });
    expect(toggle).toBeInTheDocument();
  });

  it("isolates cached saved services on direct account switch and logout", async () => {
    const user = userEvent.setup();
    const userA = makeProfile("user-a", "US", "en");
    const userB = makeProfile("user-b", "US", "en");
    let current = userA;

    const { queryClient } = renderDiscover({ profile: userA });
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(current)),
      http.post(`${BASE}/api/auth/login`, () => {
        current = userB;
        return HttpResponse.json({
          accessToken: "token-b",
          expiresAt: "2026-12-26T00:00:00Z",
          user: {
            id: userB.id,
            email: userB.email,
            displayName: userB.displayName,
            createdAt: userB.createdAt,
          },
        });
      }),
      http.post(`${BASE}/api/auth/logout`, () => HttpResponse.json({}, { status: 204 })),
      http.get(`${BASE}/api/users/me/streaming-services`, ({ request }) => {
        const auth = request.headers.get("authorization") ?? "";
        if (auth.includes("token-b")) {
          return HttpResponse.json({
            items: [makeSaved({ platformKey: "tmdb:337", tmdbProviderId: 337, displayName: "Disney+" })],
          });
        }
        return HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
            makeSaved({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
          ],
        });
      }),
    );

    expect(
      await screen.findByRole("button", { name: /Filter by My Services \(2 available in/i }),
    ).toBeInTheDocument();
    expect(queryClient.getQueryData(userStreamingServicesQueryKey("user-a"))).toBeDefined();

    await user.click(screen.getByRole("button", { name: "TestSwitchToB" }));
    await waitFor(() => {
      expect(
        screen.getByRole("button", { name: /Filter by My Services \(1 available in/i }),
      ).toBeInTheDocument();
    });
    expect(queryClient.getQueryData(userStreamingServicesQueryKey("user-a"))).toBeUndefined();
    expect(queryClient.getQueryData(userStreamingServicesQueryKey("user-b"))).toBeDefined();

    await user.click(screen.getByRole("button", { name: "TestLogout" }));
    await waitFor(() => {
      expect(queryClient.getQueryData(userStreamingServicesQueryKey("user-b"))).toBeUndefined();
    });
  });

  it("renders Turkish translations cleanly with zero raw keys and supports keyboard toggle", async () => {
    const user = userEvent.setup();
    await act(async () => {
      await i18n.changeLanguage("tr");
    });

    renderDiscover({
      profile: makeProfile("t3-tr", "TR", "tr"),
      savedServices: [
        makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
        makeSaved({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
      ],
    });

    const toggle = await screen.findByRole("button", { name: /Servislerime göre filtrele/i });
    expect(toggle).toHaveTextContent("Servislerim (1)");
    expect(toggle.className).toContain("focus-visible:ring-2");

    toggle.focus();
    await user.keyboard("{Enter}");
    expect(toggle).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByText(/2 kayıtlı servisten 1 tanesi kullanılıyor/i)).toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Yayın platformları/i }).textContent).not.toMatch(
      /myServices\./,
    );

    await user.keyboard(" ");
    expect(toggle).toHaveAttribute("aria-pressed", "false");
  });
});
