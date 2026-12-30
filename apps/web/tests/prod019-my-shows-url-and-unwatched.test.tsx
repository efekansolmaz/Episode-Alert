import { afterEach, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import {
  applyMyShowsUrlPatch,
  buildResetMyShowsSearchParams,
  canonicalizeMyShowsSearchParams,
  DEFAULT_MY_SHOWS_URL_STATE,
  EMPTY_GUID,
  hasActiveMyShowsFilters,
  MAX_MY_SHOWS_PAGE,
  MAX_MY_SHOWS_QUERY_LENGTH,
  normalizeMyShowsQuery,
  normalizeMyShowsSort,
  normalizeMyShowsStatus,
  normalizeMyShowsType,
  parseMyShowsBooleanParam,
  parseMyShowsPageParam,
  parseMyShowsSearchParams,
} from "@/features/shows/myShowsUrlState";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type {
  NextUnwatchedEpisodeDto,
  Paged,
  PlatformDto,
  RegionDto,
  ShowDetailDto,
  TrackingStatus,
  UserProfileDto,
  UserShowDto,
  UserStreamingServiceDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

const PLATFORM_NETFLIX = "11111111-1111-4111-8111-111111111111";
const PLATFORM_BLUTV = "22222222-2222-4222-8222-222222222222";
const SHOW_A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const SHOW_B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

const NETFLIX: PlatformDto = {
  id: PLATFORM_NETFLIX,
  name: "Netflix",
  logoUrl: null,
  websiteUrl: "https://www.netflix.com",
  tmdbProviderId: 8,
};
const BLUTV: PlatformDto = {
  id: PLATFORM_BLUTV,
  name: "BluTV",
  logoUrl: null,
  websiteUrl: "https://www.blutv.com",
  tmdbProviderId: 341,
};

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
];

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

function makeProfile(language: "en" | "tr" = "en", primaryCountry = "US"): UserProfileDto {
  return {
    id: "user-prod019-t3",
    email: "prod019t3@example.com",
    displayName: "SmartWatchlistUser",
    createdAt: "2026-12-26T10:00:00Z",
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

function makeSaved(overrides: Partial<UserStreamingServiceDto>): UserStreamingServiceDto {
  return {
    platformKey: "tmdb:8",
    streamingPlatformId: PLATFORM_NETFLIX,
    tmdbProviderId: 8,
    displayName: "Netflix",
    logoPath: null,
    websiteUrl: "https://www.netflix.com",
    createdAt: "2026-12-26T10:00:00Z",
    ...overrides,
  };
}

function makeUserShow(
  id: string,
  title: string,
  overrides: Partial<{
    trackingStatus: TrackingStatus;
    airedUnwatchedCount: number;
    nextUnwatchedEpisode: NextUnwatchedEpisodeDto | null;
    nextRelease: UserShowDto["nextRelease"];
    watchedCount: number;
    totalEpisodes: number;
  }> = {},
): UserShowDto {
  return {
    show: {
      id,
      sourceKey: `tmdb:tv:${id}`,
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
      sources: ["tmdb"],
    },
    addedAt: "2026-12-01T10:00:00Z",
    isFavorite: false,
    trackingStatus: overrides.trackingStatus ?? "watching",
    nextRelease: overrides.nextRelease ?? null,
    watchedCount: overrides.watchedCount ?? 2,
    totalEpisodes: overrides.totalEpisodes ?? 10,
    notificationsMuted: false,
    airedUnwatchedCount: overrides.airedUnwatchedCount ?? 0,
    nextUnwatchedEpisode: overrides.nextUnwatchedEpisode ?? null,
  };
}

function makeDetail(id: string, title: string): ShowDetailDto {
  return {
    ...makeUserShow(id, title).show,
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
  const loc = useLocation();
  const navigate = useNavigate();
  return (
    <div className="sr-only">
      <div data-testid="location-probe">{`${loc.pathname}${loc.search}`}</div>
      <button type="button" onClick={() => void navigate(-1)}>
        TestBack
      </button>
      <button type="button" onClick={() => void navigate(1)}>
        TestForward
      </button>
    </div>
  );
}

function renderMyShows(options: {
  initialEntries: string[];
  initialIndex?: number;
  lang?: "en" | "tr";
  primaryCountry?: string;
  handlers?: Parameters<typeof server.use>;
}) {
  const lang = options.lang ?? "en";
  const primaryCountry = options.primaryCountry ?? "US";
  setAppLanguage(lang);
  api.setAccessToken("prod019-t3-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang, primaryCountry))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/platforms`, ({ request }) => {
      const country = (new URL(request.url).searchParams.get("country") ?? primaryCountry).toUpperCase();
      return HttpResponse.json(country === "TR" ? [NETFLIX, BLUTV] : [NETFLIX]);
    }),
    http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [makeSaved({})] })),
  );
  if (options.handlers && options.handlers.length > 0) {
    server.use(...options.handlers);
  }

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={options.initialEntries} initialIndex={options.initialIndex}>
            <RouterProbe />
            <Toaster />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("PROD-019-T3 — myShowsUrlState pure helpers", () => {
  it("normalizes all supported values and rejects invalid/out-of-range inputs", () => {
    expect(normalizeMyShowsQuery("  hello  ")).toBe("hello");
    expect(normalizeMyShowsQuery("a".repeat(150)).length).toBe(MAX_MY_SHOWS_QUERY_LENGTH);

    expect(normalizeMyShowsType("ANIME")).toBe("anime");
    expect(normalizeMyShowsType("movie")).toBe("");

    expect(normalizeMyShowsStatus("PLAN_TO_WATCH")).toBe("plan_to_watch");
    expect(normalizeMyShowsStatus("invalid")).toBe("");

    expect(normalizeMyShowsSort("added_desc")).toBe("added_desc");
    expect(normalizeMyShowsSort("NEXT_EPISODE")).toBe("next_episode");
    expect(normalizeMyShowsSort("unwatched_desc")).toBe("title");

    expect(parseMyShowsBooleanParam("1")).toBe(true);
    expect(parseMyShowsBooleanParam(" true ")).toBe(true);
    expect(parseMyShowsBooleanParam("TRUE")).toBe(true);
    expect(parseMyShowsBooleanParam("0")).toBe(false);
    expect(parseMyShowsBooleanParam("false")).toBe(false);
    expect(parseMyShowsBooleanParam("yes")).toBe(false);

    expect(parseMyShowsPageParam("2")).toBe(2);
    expect(parseMyShowsPageParam(String(MAX_MY_SHOWS_PAGE))).toBe(MAX_MY_SHOWS_PAGE);
    expect(parseMyShowsPageParam("0")).toBe(1);
    expect(parseMyShowsPageParam("-3")).toBe(1);
    expect(parseMyShowsPageParam("02")).toBe(1);
    expect(parseMyShowsPageParam("1.5")).toBe(1);
    expect(parseMyShowsPageParam("abc")).toBe(1);
    expect(parseMyShowsPageParam(String(MAX_MY_SHOWS_PAGE + 1))).toBe(1);
  });

  it("enforces myServices precedence over platformId, preserves valid param ordering, and canonicalizes booleans/defaults", () => {
    const parsedConflict = parseMyShowsSearchParams(
      new URLSearchParams(`myServices=true&platformId=${PLATFORM_NETFLIX}&country=tr`),
      {
        supportedRegionCodes: new Set(["US", "TR"]),
        availablePlatformIds: new Set([PLATFORM_NETFLIX]),
      },
    );
    expect(parsedConflict.myServices).toBe(true);
    expect(parsedConflict.platformId).toBe("");
    expect(parsedConflict.country).toBe("TR");

    const canonical = canonicalizeMyShowsSearchParams(
      new URLSearchParams(
        `myServices=true&country=tr&platformId=${PLATFORM_NETFLIX}&q=%20dune%20&type=ANIME&status=DROPPED&favorite=true&muted=false&unwatched=TRUE&sort=title&page=1`,
      ),
      {
        defaultCountry: "US",
        supportedRegionCodes: new Set(["US", "TR"]),
        availablePlatformIds: new Set([PLATFORM_NETFLIX]),
        validateCountry: true,
        validatePlatform: true,
      },
    );
    expect(canonical?.toString()).toBe(
      "myServices=1&country=TR&q=dune&type=anime&status=dropped&favorite=1&unwatched=1",
    );

    // Existing valid ordering (?country=TR&platformId=...) is untouched (returns null).
    const alreadyCanonical = canonicalizeMyShowsSearchParams(
      new URLSearchParams(`country=TR&platformId=${PLATFORM_BLUTV}`),
      {
        defaultCountry: "US",
        supportedRegionCodes: new Set(["US", "TR"]),
        availablePlatformIds: new Set([PLATFORM_NETFLIX, PLATFORM_BLUTV]),
        validateCountry: true,
        validatePlatform: true,
      },
    );
    expect(alreadyCanonical).toBeNull();

    // Default country and empty GUID are stripped.
    const stripDefault = canonicalizeMyShowsSearchParams(
      new URLSearchParams(`country=US&platformId=${EMPTY_GUID}&sort=unwatched_desc&page=0`),
      {
        defaultCountry: "US",
        supportedRegionCodes: new Set(["US", "TR"]),
        availablePlatformIds: new Set([PLATFORM_NETFLIX]),
        validateCountry: true,
        validatePlatform: true,
      },
    );
    expect(stripDefault?.toString()).toBe("");
  });

  it("buildResetMyShowsSearchParams preserves country while clearing sort, page, and all filters", () => {
    const prev = new URLSearchParams(
      `q=sever&type=tv&status=watching&favorite=1&muted=1&unwatched=1&sort=added_desc&country=TR&myServices=1&platformId=${PLATFORM_BLUTV}&page=3`,
    );
    expect(buildResetMyShowsSearchParams(prev).toString()).toBe("country=TR");
    expect(applyMyShowsUrlPatch(prev, { unwatched: false }, { resetPage: true }).get("page")).toBeNull();
    expect(hasActiveMyShowsFilters(DEFAULT_MY_SHOWS_URL_STATE)).toBe(false);
    expect(hasActiveMyShowsFilters({ ...DEFAULT_MY_SHOWS_URL_STATE, sort: "added_desc" })).toBe(false);
    expect(hasActiveMyShowsFilters({ ...DEFAULT_MY_SHOWS_URL_STATE, unwatched: true })).toBe(true);
  });
});

describe("PROD-019-T3 — MyShowsPage URL filter persistence & unwatched discovery", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("restores full deep-linked URL state and composes unwatchedOnly with status=dropped without sending country unless platform/myServices is active", async () => {
    const requests: URLSearchParams[] = [];

    renderMyShows({
      initialEntries: [
        "/my-shows?q=dark&type=tv&status=dropped&favorite=true&muted=true&unwatched=true&sort=added_desc&page=2",
      ],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          requests.push(sp);
          const page = Number(sp.get("page") ?? "1");
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [
              makeUserShow(SHOW_A, "Dark Show", {
                trackingStatus: "dropped",
                airedUnwatchedCount: 2,
                nextUnwatchedEpisode: {
                  episodeId: "ep-1",
                  seasonNumber: 1,
                  episodeNumber: 3,
                  episodeName: "Past and Present",
                  airDate: "2026-12-01",
                  scheduledAtUtc: "2026-12-01T20:00:00Z",
                  isTimeKnown: true,
                  countryCode: "US",
                  releaseStatus: "aired_confirmed",
                },
              }),
            ],
            page,
            pageSize: 20,
            totalCount: 40,
            totalPages: 2,
          });
        }),
      ],
    });

    await screen.findByRole("link", { name: "Dark Show" });
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(
        "/my-shows?q=dark&type=tv&status=dropped&favorite=1&muted=1&unwatched=1&sort=added_desc&page=2",
      );
    });

    expect(screen.getByRole("searchbox")).toHaveValue("dark");
    expect(screen.getByRole("combobox", { name: "Filter type" })).toHaveValue("tv");
    expect(screen.getByRole("combobox", { name: "Filter by status" })).toHaveValue("dropped");
    expect(screen.getByRole("combobox", { name: "Sort" })).toHaveValue("added_desc");
    expect(screen.getByRole("button", { name: "Favorites only" })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("button", { name: "Muted only" })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("button", { name: "Unwatched" })).toHaveAttribute("aria-pressed", "true");

    const last = requests.at(-1)!;
    expect(last.get("q")).toBe("dark");
    expect(last.get("type")).toBe("tv");
    expect(last.get("status")).toBe("dropped");
    expect(last.get("favorite")).toBe("true");
    expect(last.get("muted")).toBe("true");
    expect(last.get("unwatchedOnly")).toBe("true");
    expect(last.get("sort")).toBe("added_desc");
    expect(last.get("page")).toBe("2");
    expect(last.get("country")).toBeNull();
  });

  it("resets page atomically on filter/sort/search changes with zero intermediate page=2 requests and clamps out-of-range pages", async () => {
    const user = userEvent.setup();
    const seen: Array<{ sort: string | null; unwatchedOnly: string | null; page: string | null }> = [];

    renderMyShows({
      initialEntries: ["/my-shows?page=99"],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          seen.push({
            sort: sp.get("sort"),
            unwatchedOnly: sp.get("unwatchedOnly"),
            page: sp.get("page"),
          });
          const reqPage = Number(sp.get("page") ?? "1");
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [makeUserShow(SHOW_A, `Show Page ${Math.min(reqPage, 2)}`)],
            page: Math.min(reqPage, 2),
            pageSize: 20,
            totalCount: 40,
            totalPages: 2,
          });
        }),
      ],
    });

    // Out-of-range page=99 clamps to page=2 via replace: true.
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?page=2");
      expect(seen).toContainEqual({ sort: "title", unwatchedOnly: null, page: "2" });
    });
    await screen.findByRole("link", { name: "Show Page 2" });

    const beforeToggle = seen.length;
    await user.click(screen.getByRole("button", { name: "Unwatched" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?unwatched=1");
      expect(seen.slice(beforeToggle)).toEqual([{ sort: "title", unwatchedOnly: "true", page: "1" }]);
    });
    await screen.findByRole("link", { name: "Show Page 1" });
    expect(seen.slice(beforeToggle)).toEqual([{ sort: "title", unwatchedOnly: "true", page: "1" }]);

    // Move to page 2, then change sort -> must reset to page=1 with zero page=2 added_desc request.
    await user.click(await screen.findByRole("button", { name: "Next" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?unwatched=1&page=2");
      expect(seen).toContainEqual({ sort: "title", unwatchedOnly: "true", page: "2" });
    });
    await screen.findByRole("link", { name: "Show Page 2" });

    const beforeSort = seen.length;
    await user.selectOptions(screen.getByRole("combobox", { name: "Sort" }), "added_desc");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?unwatched=1&sort=added_desc");
      expect(seen.slice(beforeSort)).toEqual([{ sort: "added_desc", unwatchedOnly: "true", page: "1" }]);
    });
    await screen.findByRole("link", { name: "Show Page 1" });
    expect(seen.slice(beforeSort)).toEqual([{ sort: "added_desc", unwatchedOnly: "true", page: "1" }]);
  });

  it("syncs debounced search into URL, restores search input on Back/Forward, and resets sort/page/filters while preserving country", async () => {
    const user = userEvent.setup();
    renderMyShows({
      initialEntries: ["/my-shows?country=TR"],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [makeUserShow(SHOW_A, "Nav Series")],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
        http.get(`${BASE}/api/shows/${SHOW_A}`, () => HttpResponse.json(makeDetail(SHOW_A, "Nav Series"))),
        http.get(`${BASE}/api/shows/${SHOW_A}/releases`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/shows/${SHOW_A}/availability`, () =>
          HttpResponse.json({
            showId: SHOW_A,
            countryCode: "TR",
            status: "no_data",
            platforms: [],
            attribution: null,
          }),
        ),
      ],
    });

    const searchInput = await screen.findByRole("searchbox");
    fireEvent.change(searchInput, { target: { value: "nav" } });
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?country=TR&q=nav");
    });

    await user.click(screen.getByRole("button", { name: "Unwatched" }));
    await user.selectOptions(screen.getByRole("combobox", { name: "Sort" }), "next_episode");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe(
        "/my-shows?country=TR&q=nav&unwatched=1&sort=next_episode",
      );
    });

    // Navigate to Show Detail then Back -> full state including search input restored.
    await user.click(await screen.findByRole("link", { name: "Nav Series" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe(`/shows/${SHOW_A}`);
    });
    await user.click(screen.getByRole("button", { name: "TestBack" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe(
        "/my-shows?country=TR&q=nav&unwatched=1&sort=next_episode",
      );
      expect(screen.getByRole("searchbox")).toHaveValue("nav");
      expect(screen.getByRole("button", { name: "Unwatched" })).toHaveAttribute("aria-pressed", "true");
      expect(screen.getByRole("combobox", { name: "Sort" })).toHaveValue("next_episode");
    });
  });

  it("resets sort, page, and all filters atomically while preserving country via Reset filters", async () => {
    const user = userEvent.setup();
    renderMyShows({
      initialEntries: ["/my-shows?country=TR&unwatched=1&sort=added_desc&q=none&page=2"],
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
      ],
    });

    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe(
        "/my-shows?country=TR&unwatched=1&sort=added_desc&q=none",
      );
      expect(
        screen.getByText("No shows with aired unwatched episodes match your current filters."),
      ).toBeInTheDocument();
    });

    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?country=TR");
    });
    expect(screen.getByRole("searchbox")).toHaveValue("");
    expect(screen.getByRole("combobox", { name: "Sort" })).toHaveValue("title");
    expect(screen.getByRole("button", { name: "Unwatched" })).toHaveAttribute("aria-pressed", "false");
  });

  it("prevents a stale totalPages=0 clamp effect from overwriting an immediate user filter toggle or reset", async () => {
    const user = userEvent.setup();
    renderMyShows({
      initialEntries: ["/my-shows?country=TR&unwatched=1&sort=added_desc&q=none&page=2"],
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
      ],
    });

    // Wait for the empty-state button to appear on the initial page=2 response and click Unwatched immediately.
    const unwatchedButton = await screen.findByRole("button", { name: "Unwatched" });
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Reset filters" })).toBeInTheDocument();
    });
    await user.click(unwatchedButton);
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe(
        "/my-shows?country=TR&sort=added_desc&q=none",
      );
    });
    expect(screen.getByRole("button", { name: "Unwatched" })).toHaveAttribute("aria-pressed", "false");
    expect(screen.getByRole("combobox", { name: "Sort" })).toHaveValue("added_desc");
    expect(screen.getByRole("searchbox")).toHaveValue("none");
  });

  it("renders unwatched count badge and localized next-unwatched episode separately from future nextRelease in EN and TR", async () => {
    expect(collectKeys(enShows as Record<string, unknown>)).toEqual(
      collectKeys(trShows as Record<string, unknown>),
    );

    const shows: UserShowDto[] = [
      makeUserShow(SHOW_A, "Aired Backlog Show", {
        airedUnwatchedCount: 3,
        nextUnwatchedEpisode: {
          episodeId: "ep-3",
          seasonNumber: 1,
          episodeNumber: 3,
          episodeName: "The Signal",
          airDate: "2026-12-20",
          scheduledAtUtc: "2026-12-20T20:00:00Z",
          isTimeKnown: true,
          countryCode: "US",
          releaseStatus: "aired_confirmed",
        },
        nextRelease: {
          releaseId: "rel-6",
          episodeId: "ep-6",
          showId: SHOW_A,
          showTitle: "Aired Backlog Show",
          showType: "tv",
          posterUrl: null,
          seasonNumber: 1,
          episodeNumber: 6,
          episodeName: "Upcoming Finale",
          scheduledAtUtc: "2027-01-05T20:00:00Z",
          isTimeKnown: true,
          countryCode: "US",
          isRegionalMatch: true,
          status: "scheduled",
          confidence: "high",
          source: "tmdb",
          network: null,
          platform: null,
          isFollowed: true,
          isWatched: false,
          lastVerifiedAt: null,
          isDemo: false,
        },
      }),
      makeUserShow(SHOW_B, "Caught Up Show", {
        airedUnwatchedCount: 0,
        nextUnwatchedEpisode: null,
      }),
    ];

    renderMyShows({
      initialEntries: ["/my-shows"],
      lang: "en",
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: shows,
            page: 1,
            pageSize: 20,
            totalCount: 2,
            totalPages: 1,
          }),
        ),
      ],
    });

    const cardA = (await screen.findByRole("link", { name: "Aired Backlog Show" })).closest(
      "div.rounded-2xl",
    ) as HTMLElement;
    const cardB = screen
      .getByRole("link", { name: "Caught Up Show" })
      .closest("div.rounded-2xl") as HTMLElement;

    expect(within(cardA).getByTestId("aired-unwatched-badge")).toHaveTextContent("3 unwatched");
    expect(within(cardA).getByTestId("next-unwatched-episode")).toHaveTextContent(
      "Next to watch: S01E03 · The Signal",
    );
    expect(within(cardA).getByText(/Next: S01E06/i)).toBeInTheDocument();

    expect(within(cardB).queryByTestId("aired-unwatched-badge")).not.toBeInTheDocument();
    expect(within(cardB).queryByTestId("next-unwatched-episode")).not.toBeInTheDocument();

    // Verify Turkish localization (S01B03).
    cleanup();
    renderMyShows({
      initialEntries: ["/my-shows"],
      lang: "tr",
      primaryCountry: "TR",
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [shows[0]],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
      ],
    });

    const cardTr = (await screen.findByRole("link", { name: "Aired Backlog Show" })).closest(
      "div.rounded-2xl",
    ) as HTMLElement;
    expect(within(cardTr).getByTestId("aired-unwatched-badge")).toHaveTextContent("3 izlenmedi");
    expect(within(cardTr).getByTestId("next-unwatched-episode")).toHaveTextContent(
      "Sıradaki izlenecek: S01B03 · The Signal",
    );
    expect(screen.getByRole("button", { name: "İzlenmemişler" })).toBeInTheDocument();
  });

  it("canonicalizes simultaneous myServices + platformId URL conflict in favor of myServices", async () => {
    const requests: URLSearchParams[] = [];

    renderMyShows({
      initialEntries: [`/my-shows?myServices=true&platformId=${PLATFORM_NETFLIX}&country=TR`],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          requests.push(new URL(request.url).searchParams);
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [],
            page: 1,
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
          });
        }),
      ],
    });

    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?myServices=1&country=TR");
    });
    expect(requests.length).toBeGreaterThanOrEqual(1);
    expect(requests.every((sp) => sp.get("platformId") === null)).toBe(true);
    expect(requests.at(-1)!.get("myServices")).toBe("true");
    expect(requests.at(-1)!.get("country")).toBe("TR");
  });

  it("normalizes page=5 to page 1 when watchlist is empty (totalPages=0) and avoids unnecessary updates on page 1", async () => {
    const emptyRequests: string[] = [];

    renderMyShows({
      initialEntries: ["/my-shows?page=5"],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          emptyRequests.push(sp.get("page") ?? "");
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [],
            page: 1,
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
          });
        }),
      ],
    });

    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows");
    });
    expect(emptyRequests).toEqual(["5", "1"]);

    // When already on page 1 with totalPages=0, no extra URL update or refetch occurs.
    cleanup();
    const page1Requests: string[] = [];
    renderMyShows({
      initialEntries: ["/my-shows"],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          page1Requests.push(sp.get("page") ?? "");
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [],
            page: 1,
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
          });
        }),
      ],
    });

    await screen.findByText("Your watchlist is empty. Head to Discover to follow TV series and anime.");
    expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows");
    expect(page1Requests).toEqual(["1"]);
  });

  it("normalizes page=5 with country and filters preserved when filtered result has totalPages=0", async () => {
    const seen: Array<{ page: string | null; unwatchedOnly: string | null }> = [];

    renderMyShows({
      initialEntries: ["/my-shows?country=TR&unwatched=1&page=5"],
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
          const sp = new URL(request.url).searchParams;
          seen.push({ page: sp.get("page"), unwatchedOnly: sp.get("unwatchedOnly") });
          return HttpResponse.json<Paged<UserShowDto>>({
            items: [],
            page: 1,
            pageSize: 20,
            totalCount: 0,
            totalPages: 0,
          });
        }),
      ],
    });

    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows?country=TR&unwatched=1");
    });
    expect(
      await screen.findByText("No shows with aired unwatched episodes match your current filters."),
    ).toBeInTheDocument();
    expect(seen).toEqual([
      { page: "5", unwatchedOnly: "true" },
      { page: "1", unwatchedOnly: "true" },
    ]);
  });
});
