import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import type {
  GenreDto,
  Paged,
  PopularShowsResponse,
  ShowDetailDto,
  ShowSummaryDto,
  UserProfileDto,
  UserShowDto,
} from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import enDashboard from "@/locales/en/dashboard.json";
import trDashboard from "@/locales/tr/dashboard.json";
import enDiscover from "@/locales/en/discover.json";
import trDiscover from "@/locales/tr/discover.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { resetOnboardingMemoryFallback } from "@/features/dashboard/onboardingStorage";
import { buildDiscoverSearchParams, parseDiscoverSearchParams } from "@/features/discover/discoverUrlState";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function collectKeys(obj: unknown, prefix = ""): string[] {
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return [];
  return Object.entries(obj as Record<string, unknown>).flatMap(([key, value]) => {
    const path = prefix ? `${prefix}.${key}` : key;
    return value && typeof value === "object" && !Array.isArray(value) ? collectKeys(value, path) : [path];
  });
}

function makeProfile(overrides: Partial<UserProfileDto> = {}): UserProfileDto {
  return {
    id: "m51-user-1",
    email: "m51@example.com",
    displayName: "M51User",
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
    regions: [{ countryCode: "US", isPrimary: true }],
    ...overrides,
  };
}

function makeShowSummary(overrides: Partial<ShowSummaryDto> = {}): ShowSummaryDto {
  return {
    id: null,
    sourceKey: "tvmaze:101",
    title: "Starfall",
    originalTitle: null,
    overview: "A crew maps distant signals.",
    posterUrl: null,
    backdropUrl: null,
    showType: "tv",
    status: "running",
    firstAirDate: "2026-10-01",
    year: 2026,
    genres: ["Drama", "Science-Fiction"],
    originCountry: "US",
    isFollowed: false,
    isDemo: false,
    sources: ["tvmaze"],
    ...overrides,
  };
}

function makeShowDetail(id: string, title: string): ShowDetailDto {
  return {
    ...makeShowSummary({ id, title, isFollowed: false }),
    id,
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    seasons: [],
    externalIds: [],
    tracking: null,
    nextRelease: null,
    lastSyncedAt: "2026-12-17T00:00:00Z",
    attribution: [],
  };
}

function LocationObserver({ onLocation }: { onLocation: (search: string, pathname: string) => void }) {
  const loc = useLocation();
  const navigate = useNavigate();
  onLocation(loc.search, loc.pathname);
  return (
    <div className="sr-only">
      <button type="button" onClick={() => void navigate(-1)}>
        TestBack
      </button>
      <button type="button" onClick={() => void navigate(1)}>
        TestForward
      </button>
    </div>
  );
}

function renderAppWithRouter(
  initialEntries: string[],
  setupHandlers?: () => void,
  onLocation?: (search: string, pathname: string) => void,
) {
  api.setAccessToken("m51-token");

  const defaultGenresTv: GenreDto[] = [
    { id: "18", name: "Drama" },
    { id: "10765", name: "Sci-Fi & Fantasy" },
  ];
  const defaultGenresAnime: GenreDto[] = [{ id: "Adventure", name: "Adventure" }];

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "TR", name: "Türkiye" },
        { code: "JP", name: "Japan" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
      const countryCode = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
      return HttpResponse.json({ countryCode, source: "tmdb", items: [], providers: [] });
    }),
    http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/shows`, () =>
      HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
    ),
    http.get(`${BASE}/api/shows/genres`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json(type === "anime" ? defaultGenresAnime : defaultGenresTv);
    }),
    http.get(`${BASE}/api/shows/popular`, () =>
      HttpResponse.json<PopularShowsResponse>({ items: [], providers: [], source: "tvmaze" }),
    ),
  );

  setupHandlers?.();

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const view = render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          {onLocation && <LocationObserver onLocation={onLocation} />}
          <Toaster />
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );

  return { qc, ...view };
}

afterEach(async () => {
  cleanup();
  localStorage.clear();
  resetOnboardingMemoryFallback();
  if (i18n.language !== "en") {
    await i18n.changeLanguage("en");
  }
  vi.restoreAllMocks();
});

describe("M5.1-T1 — First-Run Onboarding, Discover Quick-Follow & URL Filter Persistence", () => {
  it("shows onboarding for zero-followed user, saves region/timezone, follows starter show, shows reminder/push CTAs, and does not reappear", async () => {
    const user = userEvent.setup();
    let profile = makeProfile();
    let followedCount = 0;
    let regionUpdateBody: unknown = null;
    let prefsUpdateBody: unknown = null;

    const starterShow = makeShowSummary({
      id: "cat-1",
      sourceKey: "tvmaze:10",
      title: "Orbit Horizon",
      showType: "tv",
    });
    const starterAnime = makeShowSummary({
      id: null,
      sourceKey: "anilist:20",
      title: "Skyblade",
      showType: "anime",
      originCountry: "JP",
    });

    const userShowEntry: UserShowDto = {
      show: { ...starterShow, isFollowed: true },
      addedAt: "2026-12-17T12:00:00Z",
      isFavorite: false,
      trackingStatus: "watching",
      nextRelease: null,
      watchedCount: 0,
      totalEpisodes: 8,
    };

    const registerHandlers = () => {
      server.use(
        http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
        http.get(`${BASE}/api/users/me/shows`, () => {
          const resp: Paged<UserShowDto> =
            followedCount > 0
              ? { items: [userShowEntry], page: 1, pageSize: 6, totalCount: 1, totalPages: 1 }
              : { items: [], page: 1, pageSize: 6, totalCount: 0, totalPages: 0 };
          return HttpResponse.json(resp);
        }),
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json<PopularShowsResponse>({
            items: type === "anime" ? [starterAnime] : [starterShow],
            providers: [],
            source: type === "anime" ? "anilist" : "tvmaze",
          });
        }),
        http.put(`${BASE}/api/users/me/regions`, async ({ request }) => {
          regionUpdateBody = await request.json();
          profile = {
            ...profile,
            regions: [{ countryCode: "TR", isPrimary: true }],
          };
          return HttpResponse.json(profile.regions);
        }),
        http.put(`${BASE}/api/users/me/preferences`, async ({ request }) => {
          prefsUpdateBody = await request.json();
          profile = {
            ...profile,
            preferences: { ...profile.preferences, defaultCountryCode: "TR", timeZone: "Europe/Istanbul" },
          };
          return HttpResponse.json(profile);
        }),
        http.post(`${BASE}/api/shows/cat-1/follow`, () => {
          followedCount = 1;
          return HttpResponse.json(userShowEntry);
        }),
      );
    };

    const firstRender = renderAppWithRouter(["/"], registerHandlers);

    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Up next to watch/i })).not.toBeInTheDocument();
    expect(firstRender.container.querySelectorAll("a button, button button").length).toBe(0);

    // Step 1: confirm country & timezone inline (wait for regions options to load first)
    await screen.findByRole("option", { name: /Türkiye \(TR\)/i });
    await user.selectOptions(screen.getByLabelText(/Primary country/i), "TR");
    await user.selectOptions(screen.getByLabelText(/Timezone/i), "Europe/Istanbul");
    await user.click(screen.getByRole("button", { name: /Confirm region & timezone/i }));

    await waitFor(() => {
      expect(regionUpdateBody).toEqual({ primary: "TR", additional: [] });
      expect(prefsUpdateBody).toMatchObject({
        defaultCountryCode: "TR",
        timeZone: "Europe/Istanbul",
      });
    });

    // Step 3: follow a starter show directly — onboarding stays open for multi-follow until Finish setup
    const followStarterBtn = await screen.findByRole("button", { name: /Follow Orbit Horizon/i });
    await user.click(followStarterBtn);

    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(screen.getByText(/1 show followed/i)).toBeInTheDocument();

    // Explicit Finish transitions to normal dashboard + shows Reminder/Web Push/Streaming CTAs
    await user.click(screen.getByRole("button", { name: /Finish setup/i }));

    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: /Recently added to your watchlist/i })).toBeInTheDocument();
    const remindersLink = screen.getByRole("link", { name: /Configure reminders/i });
    expect(remindersLink).toHaveAttribute("href", "/notifications?tab=rules");
    expect(screen.getByRole("link", { name: /Enable Browser Push/i })).toHaveAttribute(
      "href",
      "/settings#notification-preferences",
    );
    expect(screen.getByRole("link", { name: /Choose streaming services/i })).toHaveAttribute(
      "href",
      "/settings#streaming-services",
    );
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();

    // Even if subsequent visit returns 0 shows, onboarding must not reappear once completed
    firstRender.unmount();
    followedCount = 0;
    renderAppWithRouter(["/"], registerHandlers);
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
  });

  it("does not show onboarding when user already follows shows, and dismissal persists without breaking navigation", async () => {
    const user = userEvent.setup();
    const followedShow: UserShowDto = {
      show: makeShowSummary({ id: "followed-1", title: "Already Tracked", isFollowed: true }),
      addedAt: "2026-12-10T10:00:00Z",
      isFavorite: false,
      trackingStatus: "watching",
      nextRelease: null,
      watchedCount: 2,
      totalEpisodes: 10,
    };

    const existingView = renderAppWithRouter(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json({
            items: [followedShow],
            page: 1,
            pageSize: 6,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
      );
    });

    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
    existingView.unmount();

    // Clear storage for a fresh 0-show user and test Skip / dismiss persistence
    localStorage.clear();
    const dismissView = renderAppWithRouter(["/"]);
    const skipBtn = await screen.findByRole("button", { name: /Skip for now/i });
    await user.click(skipBtn);

    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.getByText(/You haven't followed any titles yet/i)).toBeInTheDocument();
    expect(localStorage.getItem("ea_onboarding_m51-user-1")).toBe("dismissed");

    // Remounting keeps onboarding dismissed and normal navigation links work
    dismissView.unmount();
    renderAppWithRouter(["/"]);
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    await user.click(screen.getAllByRole("link", { name: /^Discover$/i })[0]);
    expect(await screen.findByRole("heading", { name: /Discover TV series & anime/i })).toBeInTheDocument();
  });

  it("quick-follow handles catalog shows, external import+follow without duplicate requests, per-key pending scope, and HTTP 429 errors", async () => {
    const user = userEvent.setup();
    let importCalls = 0;
    let followExternalCalls = 0;
    let unfollowCatalogCalls = 0;
    let catalogFollowed = true;
    const return429OnAnime = true;
    let resolveDelayedImport!: () => void;

    const catalogShow = makeShowSummary({
      id: "catalog-1",
      sourceKey: "tvmaze:1",
      title: "Catalog Series",
      isFollowed: true,
    });
    const externalShow = makeShowSummary({
      id: null,
      sourceKey: "tmdb:999",
      title: "External Discovery",
      isFollowed: false,
    });
    const rateLimitedAnime = makeShowSummary({
      id: "anime-429",
      sourceKey: "anilist:429",
      title: "Busy Anime",
      showType: "anime",
      isFollowed: false,
    });

    const { container } = renderAppWithRouter(["/discover"], () => {
      server.use(
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          if (type === "anime") {
            return HttpResponse.json<PopularShowsResponse>({
              items: [rateLimitedAnime],
              providers: [],
              source: "anilist",
            });
          }
          return HttpResponse.json<PopularShowsResponse>({
            items: [catalogShow, externalShow],
            providers: [],
            source: "tvmaze",
          });
        }),
        http.post(`${BASE}/api/shows/import`, async () => {
          importCalls++;
          await new Promise<void>((resolve) => {
            resolveDelayedImport = resolve;
          });
          return HttpResponse.json({ id: "imported-999" });
        }),
        http.post(`${BASE}/api/shows/imported-999/follow`, () => {
          followExternalCalls++;
          externalShow.id = "imported-999";
          externalShow.isFollowed = true;
          return HttpResponse.json({
            show: { ...externalShow },
            addedAt: "2026-12-17T12:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 0,
          });
        }),
        http.delete(`${BASE}/api/shows/catalog-1/follow`, () => {
          unfollowCatalogCalls++;
          catalogFollowed = false;
          catalogShow.isFollowed = false;
          return new HttpResponse(null, { status: 204 });
        }),
        http.post(`${BASE}/api/shows/catalog-1/follow`, () => {
          catalogFollowed = true;
          catalogShow.isFollowed = true;
          return HttpResponse.json({
            show: { ...catalogShow },
            addedAt: "2026-12-17T12:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 0,
          });
        }),
        http.post(`${BASE}/api/shows/anime-429/follow`, () => {
          if (return429OnAnime) {
            return HttpResponse.json(
              { code: "rate_limited", title: "Too Many Requests", status: 429 },
              { status: 429 },
            );
          }
          rateLimitedAnime.isFollowed = true;
          return HttpResponse.json({
            show: { ...rateLimitedAnime },
            addedAt: "2026-12-17T12:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 0,
          });
        }),
      );
    });

    const externalBtn = await screen.findByRole("button", { name: /Follow External Discovery/i });
    const catalogBtn = screen.getByRole("button", { name: /Unfollow Catalog Series/i });
    const animeBtn = screen.getByRole("button", { name: /Follow Busy Anime/i });

    expect(container.querySelectorAll("a button, button button").length).toBe(0);

    // Double-click external show while import is in flight: only 1 import call and sibling buttons stay enabled!
    await user.click(externalBtn);
    await waitFor(() => expect(externalBtn).toBeDisabled());
    expect(catalogBtn).not.toBeDisabled();
    await user.click(externalBtn);
    expect(importCalls).toBe(1);

    resolveDelayedImport();
    await waitFor(() => expect(followExternalCalls).toBe(1));
    expect(await screen.findByRole("button", { name: /Unfollow External Discovery/i })).toHaveAttribute(
      "aria-pressed",
      "true",
    );

    // Unfollow catalog show -> re-verify toggle works
    expect(catalogFollowed).toBe(true);
    await user.click(screen.getByRole("button", { name: /Unfollow Catalog Series/i }));
    await waitFor(() => expect(unfollowCatalogCalls).toBe(1));
    expect(await screen.findByRole("button", { name: /Follow Catalog Series/i })).toHaveAttribute(
      "aria-pressed",
      "false",
    );

    // HTTP 429 rate-limit surfaces friendly toast without falsely flipping aria-pressed
    await user.click(animeBtn);
    expect(await screen.findByText(/Too many requests right now/i)).toBeInTheDocument();
    expect(animeBtn).toHaveAttribute("aria-pressed", "false");
    expect(animeBtn).not.toBeDisabled();
  });

  it("initializes Discover filters from URL, sanitizes invalid params, preserves filters across navigation, and resets all filters", async () => {
    const user = userEvent.setup();
    let latestSearch = "";
    let latestPath = "";
    const popularRequests: Array<{
      type: string | null;
      sort: string | null;
      genre: string | null;
      country: string | null;
    }> = [];
    const searchRequests: Array<{ q: string | null; type: string | null }> = [];

    const showItem = makeShowSummary({
      id: "detail-1",
      sourceKey: "tmdb:55",
      title: "Trending Drama",
    });

    renderAppWithRouter(
      ["/discover?type=tv&sort=trending&genre=18&country=ZZ&bad=1"],
      () => {
        server.use(
          http.get(`${BASE}/api/shows/popular`, ({ request }) => {
            const sp = new URL(request.url).searchParams;
            popularRequests.push({
              type: sp.get("type"),
              sort: sp.get("sort"),
              genre: sp.get("genre"),
              country: sp.get("country"),
            });
            return HttpResponse.json<PopularShowsResponse>({
              items: [showItem],
              providers: [],
              source: "tmdb",
            });
          }),
          http.get(`${BASE}/api/shows/search`, ({ request }) => {
            const sp = new URL(request.url).searchParams;
            searchRequests.push({ q: sp.get("q"), type: sp.get("type") });
            return HttpResponse.json({ items: [], providers: [] });
          }),
          http.get(`${BASE}/api/shows/detail-1`, () =>
            HttpResponse.json(makeShowDetail("detail-1", "Trending Drama")),
          ),
          http.get(`${BASE}/api/shows/detail-1/episodes`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/shows/detail-1/releases`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/shows/detail-1/availability`, () =>
            HttpResponse.json({
              showId: "detail-1",
              countryCode: "US",
              status: "no_data",
              platforms: [],
              attribution: null,
            }),
          ),
        );
      },
      (search, pathname) => {
        latestSearch = search;
        latestPath = pathname;
      },
    );

    // Unsupported country ZZ is sanitized out before the initial popular request is sent
    await waitFor(() => {
      expect(
        popularRequests.some(
          (r) => r.type === "tv" && r.sort === "trending" && r.genre === "18" && r.country === null,
        ),
      ).toBe(true);
    });
    expect(popularRequests.some((r) => r.country === "ZZ")).toBe(false);
    expect(screen.getByRole("button", { name: "TV Series" })).toHaveAttribute("aria-pressed", "true");
    expect((screen.getByLabelText("Sort") as HTMLSelectElement).value).toBe("trending");

    // Changing country updates URL cleanly
    await user.selectOptions(screen.getByLabelText("All origin countries"), "TR");
    await waitFor(() => {
      expect(new URLSearchParams(latestSearch).get("country")).toBe("TR");
    });

    // Navigate to Show Detail, then test real Router Back & Forward restoring exact Discover filters
    await user.click(await screen.findByRole("heading", { level: 3, name: "Trending Drama" }));
    await waitFor(() => expect(latestPath).toBe("/shows/detail-1"));
    expect(await screen.findByRole("heading", { level: 1, name: "Trending Drama" })).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "TestBack" }));
    await waitFor(() => expect(latestPath).toBe("/discover"));
    expect(new URLSearchParams(latestSearch).get("country")).toBe("TR");
    expect(new URLSearchParams(latestSearch).get("sort")).toBe("trending");
    expect((screen.getByLabelText("All origin countries") as HTMLSelectElement).value).toBe("TR");
    expect((screen.getByLabelText("Sort") as HTMLSelectElement).value).toBe("trending");

    await user.click(screen.getByRole("button", { name: "TestForward" }));
    await waitFor(() => expect(latestPath).toBe("/shows/detail-1"));

    // Verify helper behavior for invalid URL parameter sanitization
    const parsed = parseDiscoverSearchParams(
      new URLSearchParams("q=%20Severance%20&type=bogus&sort=invalid&genre=%3Cscript%3E&country=usa"),
    );
    expect(parsed).toEqual({
      q: "Severance",
      type: "all",
      sort: "popular",
      genre: "",
      country: "",
    });

    // Search -> empty state offers Reset filters that clears all active URL params
    cleanup();
    renderAppWithRouter(
      ["/discover?q=NoMatchQuery&type=tv&sort=trending&genre=18&country=TR"],
      () => {
        server.use(
          http.get(`${BASE}/api/shows/search`, () => HttpResponse.json({ items: [], providers: [] })),
        );
      },
      (search, pathname) => {
        latestSearch = search;
        latestPath = pathname;
      },
    );

    expect(await screen.findByText(/No titles matched your search/i)).toBeInTheDocument();
    const emptyStateResetButtons = screen.getAllByRole("button", { name: /Reset filters/i });
    expect(emptyStateResetButtons.length).toBeGreaterThanOrEqual(2);
    await user.click(emptyStateResetButtons[emptyStateResetButtons.length - 1]);

    await waitFor(() => {
      expect(latestPath).toBe("/discover");
      expect(
        buildDiscoverSearchParams(parseDiscoverSearchParams(new URLSearchParams(latestSearch))).toString(),
      ).toBe("");
    });
  });

  it("reuses imported show ID after partial follow failure without issuing duplicate import calls", async () => {
    const user = userEvent.setup();
    let importCalls = 0;
    let failFirstFollow = true;
    let followCalls = 0;

    const extShow = makeShowSummary({
      id: null,
      sourceKey: "tmdb:777",
      title: "Partial Retry Show",
      isFollowed: false,
    });

    renderAppWithRouter(["/discover"], () => {
      server.use(
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json<PopularShowsResponse>({
            items: type === "tv" ? [extShow] : [],
            providers: [],
            source: "tmdb",
          });
        }),
        http.post(`${BASE}/api/shows/import`, () => {
          importCalls++;
          return HttpResponse.json({ id: "partial-777" });
        }),
        http.post(`${BASE}/api/shows/partial-777/follow`, () => {
          followCalls++;
          if (failFirstFollow) {
            failFirstFollow = false;
            return HttpResponse.json({ status: 500 }, { status: 500 });
          }
          extShow.id = "partial-777";
          extShow.isFollowed = true;
          return HttpResponse.json({
            show: { ...extShow },
            addedAt: "2026-12-17T12:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 0,
          });
        }),
      );
    });

    const btn = await screen.findByRole("button", { name: /Follow Partial Retry Show/i });
    await user.click(btn);
    expect(await screen.findByText(/Could not follow this show/i)).toBeInTheDocument();
    expect(importCalls).toBe(1);
    expect(followCalls).toBe(1);

    // Second click retries /follow using cached partial-777 and does NOT call /import again
    await user.click(screen.getByRole("button", { name: /Follow Partial Retry Show/i }));
    await waitFor(() => expect(followCalls).toBe(2));
    expect(importCalls).toBe(1);
    expect(await screen.findByRole("button", { name: /Unfollow Partial Retry Show/i })).toBeInTheDocument();
  });

  it("maintains mutual exclusion between card-open import and quick-follow per sourceKey while isolating sibling cards", async () => {
    const user = userEvent.setup();
    const importCounts = new Map<string, number>();
    let resolveShowA!: () => void;

    const showA = makeShowSummary({
      id: null,
      sourceKey: "tmdb:conc-a",
      title: "Concurrent Show A",
    });
    const showB = makeShowSummary({
      id: null,
      sourceKey: "tmdb:conc-b",
      title: "Concurrent Show B",
    });

    renderAppWithRouter(["/discover"], () => {
      server.use(
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json<PopularShowsResponse>({
            items: type === "tv" ? [showA, showB] : [],
            providers: [],
            source: "tmdb",
          });
        }),
        http.post(`${BASE}/api/shows/import`, async ({ request }) => {
          const body = (await request.json()) as { sourceKey: string };
          importCounts.set(body.sourceKey, (importCounts.get(body.sourceKey) ?? 0) + 1);
          if (body.sourceKey === "tmdb:conc-a") {
            await new Promise<void>((resolve) => {
              resolveShowA = resolve;
            });
            return HttpResponse.json({ id: "imported-a" });
          }
          return HttpResponse.json({ id: "imported-b" });
        }),
        http.post(`${BASE}/api/shows/imported-b/follow`, () => {
          showB.id = "imported-b";
          showB.isFollowed = true;
          return HttpResponse.json({
            show: { ...showB },
            addedAt: "2026-12-17T12:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 0,
          });
        }),
        http.get(`${BASE}/api/shows/imported-a`, () =>
          HttpResponse.json(makeShowDetail("imported-a", "Concurrent Show A")),
        ),
        http.get(`${BASE}/api/shows/imported-a/episodes`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/shows/imported-a/releases`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/shows/imported-a/availability`, () =>
          HttpResponse.json({
            showId: "imported-a",
            countryCode: "US",
            status: "no_data",
            platforms: [],
            attribution: null,
          }),
        ),
      );
    });

    const headingA = await screen.findByRole("heading", { level: 3, name: "Concurrent Show A" });
    const cardATrigger = headingA.closest("button");
    expect(cardATrigger).toBeInstanceOf(HTMLButtonElement);
    if (!cardATrigger) throw new Error("Card A button trigger not found");
    const followABtn = screen.getByRole("button", { name: /Follow Concurrent Show A/i });
    const followBBtn = screen.getByRole("button", { name: /Follow Concurrent Show B/i });

    // Click Card A twice and click Follow A while Show A import is in flight: only 1 import for A
    await user.click(cardATrigger);
    await waitFor(() => expect(cardATrigger).toBeDisabled());
    expect(followABtn).toBeDisabled();
    expect(followBBtn).not.toBeDisabled();
    await user.click(cardATrigger);
    await user.click(followABtn);
    expect(importCounts.get("tmdb:conc-a")).toBe(1);

    // Sibling Show B can still import + follow concurrently without interfering with A
    await user.click(followBBtn);
    await waitFor(() => expect(importCounts.get("tmdb:conc-b")).toBe(1));
    expect(await screen.findByRole("button", { name: /Unfollow Concurrent Show B/i })).toBeInTheDocument();

    resolveShowA();
    expect(await screen.findByRole("heading", { level: 1, name: "Concurrent Show A" })).toBeInTheDocument();
    expect(importCounts.get("tmdb:conc-a")).toBe(1);
  });

  it("keeps onboarding hidden when a dashboard query fails for a zero-followed user and persists dismissal when localStorage is unavailable", async () => {
    const user = userEvent.setup();

    // 1. Partial query error on zero-followed user must render normal dashboard + ErrorBlock, NOT onboarding
    const errorView = renderAppWithRouter(["/"], () => {
      server.use(
        http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json({ status: 500 }, { status: 500 })),
      );
    });

    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: /Retry/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
    errorView.unmount();

    // 2. When localStorage throws (private/quota mode), dismissal persists across / -> /discover -> / SPA navigation
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("storage disabled");
    });
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("storage disabled");
    });

    renderAppWithRouter(["/"]);
    const skipBtn = await screen.findByRole("button", { name: /Skip for now/i });
    await user.click(skipBtn);
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();

    await user.click(screen.getAllByRole("link", { name: /^Discover$/i })[0]);
    expect(
      await screen.findByRole("heading", { level: 1, name: /Discover TV series & anime/i }),
    ).toBeInTheDocument();

    await user.click(screen.getAllByRole("link", { name: /^Home$/i })[0]);
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
  });

  it("preserves all parameters when rapid consecutive filter changes occur before re-render", async () => {
    let latestSearch = "";

    renderAppWithRouter(["/discover"], undefined, (search) => {
      latestSearch = search;
    });

    const tvButton = await screen.findByRole("button", { name: "TV Series" });
    const sortSelect = screen.getByLabelText("Sort");
    const countrySelect = screen.getByLabelText("All origin countries");
    await screen.findByRole("option", { name: /Türkiye \(TR\)/i });

    // Fire three filter changes synchronously before React commits intermediate URL renders.
    fireEvent.click(tvButton);
    fireEvent.change(sortSelect, { target: { value: "trending" } });
    fireEvent.change(countrySelect, { target: { value: "TR" } });

    await waitFor(() => {
      const sp = new URLSearchParams(latestSearch);
      expect(sp.get("type")).toBe("tv");
      expect(sp.get("sort")).toBe("trending");
      expect(sp.get("country")).toBe("TR");
    });
  });

  it("maintains strict 1:1 en/tr localization key parity across common, dashboard, and discover locales", () => {
    expect(collectKeys(enCommon).sort()).toEqual(collectKeys(trCommon).sort());
    expect(collectKeys(enDashboard).sort()).toEqual(collectKeys(trDashboard).sort());
    expect(collectKeys(enDiscover).sort()).toEqual(collectKeys(trDiscover).sort());
  });
});
