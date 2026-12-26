import * as React from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import type {
  AuthResponse,
  GenreDto,
  Paged,
  PersonalizedRecommendationItemDto,
  PersonalizedRecommendationsResponse,
  PopularShowsResponse,
  ShowDetailDto,
  ShowSummaryDto,
  UserProfileDto,
  UserShowDto,
} from "@episodealert/shared-types";
import i18n, { setAppLanguage } from "@/lib/i18n";
import enDiscover from "@/locales/en/discover.json";
import trDiscover from "@/locales/tr/discover.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { PersonalizedRecommendationsSection } from "@/features/shows/PersonalizedRecommendationsSection";
import { personalizedRecommendationsQueryKey } from "@/features/shows/recommendationCache";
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

function makeProfile(id = "user-a", language: "en" | "tr" = "en", displayName = "UserA"): UserProfileDto {
  return {
    id,
    email: `${id}@example.com`,
    displayName,
    createdAt: "2026-12-01T10:00:00Z",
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

function makeSummary(overrides: Partial<ShowSummaryDto> = {}): ShowSummaryDto {
  return {
    id: null,
    sourceKey: "tmdb:1001",
    title: "Popular TV Alpha",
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
    isFollowed: false,
    isDemo: false,
    sources: ["tmdb"],
    ...overrides,
  };
}

function makeRecItem(
  overrides: Partial<PersonalizedRecommendationItemDto> = {},
): PersonalizedRecommendationItemDto {
  return {
    ...makeSummary({
      id: "rec-show-1",
      sourceKey: "tmdb:800002",
      title: "Fixture Horizon",
      showType: "tv",
    }),
    reason: {
      type: "because_you_follow",
      sourceShowId: "seed-1",
      sourceShowTitle: "Fixture Chronicles",
      relationType: null,
      genre: null,
    },
    ...overrides,
  };
}

function makeDetail(id: string, title: string, isFollowed = false): ShowDetailDto {
  return {
    ...makeSummary({ id, title, isFollowed }),
    id,
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    seasons: [],
    externalIds: [],
    tracking: isFollowed
      ? {
          isFavorite: false,
          trackingStatus: "watching",
          addedAt: "2026-12-01T10:00:00Z",
          watchedCount: 0,
          totalEpisodes: 10,
          notificationsMuted: false,
        }
      : null,
    nextRelease: null,
    lastSyncedAt: "2026-12-10T00:00:00Z",
    attribution: [],
  };
}

function NavProbe() {
  const loc = useLocation();
  const navigate = useNavigate();
  return (
    <div className="sr-only">
      <span data-testid="loc-probe">{`${loc.pathname}${loc.search}`}</span>
      <button type="button" onClick={() => void navigate(-1)}>
        NavBack
      </button>
    </div>
  );
}

function registerBaseHandlers(profile = makeProfile()) {
  const tvGenres: GenreDto[] = [
    { id: "18", name: "Drama" },
    { id: "10765", name: "Sci-Fi & Fantasy" },
  ];
  const animeGenres: GenreDto[] = [{ id: "Fantasy", name: "Fantasy" }];

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "TR", name: "Türkiye" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/shows/genres`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json(type === "anime" ? animeGenres : tvGenres);
    }),
    http.get(`${BASE}/api/shows/popular`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      if (type === "anime") {
        return HttpResponse.json<PopularShowsResponse>({
          items: [
            makeSummary({
              id: "pop-anime-1",
              sourceKey: "anilist:700001",
              title: "Aether Journey",
              showType: "anime",
              sources: ["anilist"],
            }),
          ],
          providers: [{ provider: "anilist", status: "ok", message: null }],
          source: "anilist",
        });
      }
      return HttpResponse.json<PopularShowsResponse>({
        items: [makeSummary({ id: "pop-tv-1", sourceKey: "tmdb:800001", title: "Fixture Chronicles" })],
        providers: [{ provider: "tmdb", status: "ok", message: null }],
        source: "tmdb",
      });
    }),
    http.get(`${BASE}/api/shows/search`, () =>
      HttpResponse.json({ items: [], providers: [{ provider: "tmdb", status: "ok", message: null }] }),
    ),
    http.get(`${BASE}/api/users/me/shows`, () =>
      HttpResponse.json<Paged<UserShowDto>>({
        items: [],
        page: 1,
        pageSize: 20,
        totalCount: 0,
        totalPages: 0,
      }),
    ),
  );
}

function renderDiscover(
  initialEntries: string[] = ["/discover"],
  {
    profile = makeProfile(),
    strictMode = false,
    authenticated = true,
  }: { profile?: UserProfileDto; strictMode?: boolean; authenticated?: boolean } = {},
) {
  if (authenticated) {
    api.setAccessToken("test-token");
  } else {
    api.setAccessToken(null);
  }
  registerBaseHandlers(profile);

  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const content = (
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          <NavProbe />
          <AppRoutes />
        </MemoryRouter>
        <Toaster />
      </AuthProvider>
    </QueryClientProvider>
  );

  const result = render(strictMode ? <React.StrictMode>{content}</React.StrictMode> : content);
  return { ...result, queryClient };
}

describe("M5.2-2 Task 2 — Frontend Discover Personalized Recommendations", () => {
  afterEach(async () => {
    cleanup();
    api.setAccessToken(null);
    if (i18n.language !== "en") {
      await act(async () => {
        await setAppLanguage("en");
      });
    }
    vi.restoreAllMocks();
  });

  it("renders Recommended for You with up to 12 items, truthful reasons only, proper semantics, and no nested links/buttons", async () => {
    const requestedUrls: string[] = [];
    const items: PersonalizedRecommendationItemDto[] = [
      makeRecItem({
        id: "r1",
        sourceKey: "tmdb:1",
        title: "Because Pick",
        reason: {
          type: "because_you_follow",
          sourceShowId: "s1",
          sourceShowTitle: "Severance",
          relationType: null,
          genre: null,
        },
      }),
      makeRecItem({
        id: "r2",
        sourceKey: "anilist:2",
        title: "Sequel Pick",
        showType: "anime",
        reason: {
          type: "related_to_followed",
          sourceShowId: "s2",
          sourceShowTitle: "Aether Journey",
          relationType: "sequel",
          genre: null,
        },
      }),
      makeRecItem({
        id: "r3",
        sourceKey: "tmdb:3",
        title: "Genre Pick",
        reason: {
          type: "genre_match",
          sourceShowId: null,
          sourceShowTitle: null,
          relationType: null,
          genre: "Sci-Fi",
        },
      }),
      makeRecItem({
        id: "r4",
        sourceKey: "tmdb:4",
        title: "Missing Reason Data",
        reason: {
          type: "because_you_follow",
          sourceShowId: "s1",
          sourceShowTitle: null,
          relationType: null,
          genre: null,
        },
      }),
      makeRecItem({
        id: "r5",
        sourceKey: "tmdb:5",
        title: "Catalog Pick",
        reason: {
          type: "catalog_popular",
          sourceShowId: null,
          sourceShowTitle: null,
          relationType: null,
          genre: null,
        },
      }),
      ...Array.from({ length: 10 }, (_, idx) =>
        makeRecItem({ id: `extra-${idx}`, sourceKey: `tmdb:100${idx}`, title: `Extra Show ${idx}` }),
      ),
    ];

    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, ({ request }) => {
        requestedUrls.push(request.url);
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    const { container } = renderDiscover();

    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(region).findByRole("heading", { level: 3, name: "Because Pick" }),
    ).toBeInTheDocument();

    // Capped strictly at 12 cards in semantic list
    const listItems = within(region).getAllByRole("listitem");
    expect(listItems).toHaveLength(12);
    expect(requestedUrls).toEqual([`${BASE}/api/users/me/recommendations?limit=12`]);

    // Section appears strictly ABOVE Popular TV Series
    const popularHeading = screen.getByRole("heading", { level: 2, name: "Popular TV Series" });
    const recHeading = within(region).getByRole("heading", { level: 2, name: "Recommended for You" });
    expect(
      recHeading.compareDocumentPosition(popularHeading) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();

    // Truthful reason badges
    expect(within(region).getByText("Because of Severance")).toBeInTheDocument();
    expect(within(region).getByText("Sequel · Aether Journey")).toBeInTheDocument();
    expect(within(region).getByText("Sci-Fi pick")).toBeInTheDocument();
    expect(within(region).getByText("Popular in catalog")).toBeInTheDocument();
    // Unsupported reason with null sourceShowTitle renders NO fabricated badge
    const missingCard = within(region)
      .getByRole("heading", { level: 3, name: "Missing Reason Data" })
      .closest("li")!;
    expect(within(missingCard).queryByText(/Because of/i)).not.toBeInTheDocument();

    // Heading hierarchy (h1 -> h2 -> h3) and zero nested <a><button>
    expect(within(region).getAllByRole("heading", { level: 3 }).length).toBe(12);
    expect(container.querySelectorAll("a button").length).toBe(0);
  });

  it("makes zero API calls and renders nothing when unauthenticated", async () => {
    let recCalls = 0;
    server.use(
      http.post(`${BASE}/api/auth/refresh`, () =>
        HttpResponse.json({ code: "invalid_refresh_token" }, { status: 401 }),
      ),
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem()],
          providers: [],
        });
      }),
    );

    api.setAccessToken(null);
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/discover"]}>
            <PersonalizedRecommendationsSection />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    await waitFor(() => {
      expect(recCalls).toBe(0);
    });
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
  });

  it("shows compact empty_watchlist prompt while keeping Popular grids visible, and refreshes on first follow", async () => {
    let recCalls = 0;
    let hasFollowed = false;
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        if (!hasFollowed) {
          return HttpResponse.json<PersonalizedRecommendationsResponse>({
            mode: "empty_watchlist",
            items: [],
            providers: [],
          });
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem({ id: "unlocked-1", title: "Unlocked Pick" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/:id/follow`, () => {
        hasFollowed = true;
        return HttpResponse.json({});
      }),
    );

    const user = userEvent.setup();
    renderDiscover();

    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(region).findByText(
        "Follow a few TV series or anime below to unlock personalized recommendations.",
      ),
    ).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 3, name: "Fixture Chronicles" })).toBeInTheDocument();
    expect(recCalls).toBe(1);

    // Follow first show from Popular TV -> actively refetches personalized recommendations
    await user.click(screen.getByRole("button", { name: "Follow Fixture Chronicles" }));

    expect(
      await within(region).findByRole("heading", { level: 3, name: "Unlocked Pick" }),
    ).toBeInTheDocument();
    expect(recCalls).toBe(2);
  });

  it("handles fallback_catalog truthfully without claiming personalization, and shows partial provider notices", async () => {
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "fallback_catalog",
          items: [
            makeRecItem({
              id: "cat-1",
              sourceKey: "tmdb:901",
              title: "Catalog Rescue Show",
              reason: {
                type: "catalog_popular",
                sourceShowId: null,
                sourceShowTitle: null,
                relationType: null,
                genre: null,
              },
            }),
          ],
          providers: [{ provider: "tmdb", status: "unavailable", message: "down" }],
        }),
      ),
    );

    renderDiscover();

    // Must use honest "Popular in Catalog" heading, NOT "Recommended for You"
    const fallbackRegion = await screen.findByRole("region", { name: "Popular in Catalog" });
    expect(screen.queryByRole("heading", { name: "Recommended for You" })).not.toBeInTheDocument();
    expect(
      await within(fallbackRegion).findByText(/External recommendation providers are currently unavailable/i),
    ).toBeInTheDocument();
    expect(
      within(fallbackRegion).getByRole("heading", { level: 3, name: "Catalog Rescue Show" }),
    ).toBeInTheDocument();

    cleanup();

    // Partial provider outage keeps personalized heading and renders amber notice
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem({ id: "surv-1", title: "Surviving Anime", showType: "anime" })],
          providers: [
            { provider: "tmdb", status: "unavailable", message: "timeout" },
            { provider: "anilist", status: "ok", message: null },
          ],
        }),
      ),
    );

    renderDiscover();
    const recRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(recRegion).findByRole("heading", { level: 3, name: "Surviving Anime" }),
    ).toBeInTheDocument();
    expect(within(recRegion).getByText(/TMDB is temporarily unavailable/i)).toBeInTheDocument();
  });

  it("handles 503 error with retry, 429 rate-limit message, and not_configured empty state without breaking Popular sections", async () => {
    let attempts = 0;
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        attempts++;
        if (attempts === 1) {
          return HttpResponse.json({ code: "provider_unavailable" }, { status: 503 });
        }
        if (attempts === 2) {
          return HttpResponse.json({ code: "rate_limited" }, { status: 429 });
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [],
          providers: [{ provider: "tmdb", status: "not_configured", message: null }],
        });
      }),
    );

    const user = userEvent.setup();
    renderDiscover();

    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(await within(region).findByRole("alert")).toHaveTextContent(
      "Could not load personalized recommendations right now.",
    );
    // Popular TV remains intact
    expect(screen.getByRole("heading", { level: 3, name: "Fixture Chronicles" })).toBeInTheDocument();

    await user.click(within(region).getByRole("button", { name: "Retry" }));
    expect(await within(region).findByRole("alert")).toHaveTextContent(/Too many requests/i);

    await user.click(within(region).getByRole("button", { name: "Retry" }));
    expect(
      await within(region).findByText(/external data providers are not configured/i),
    ).toBeInTheDocument();
    expect(attempts).toBe(3);
  });

  it("supports quick-follow import+follow and unfollow in-place, plus manual Refresh", async () => {
    let recCalls = 0;
    const importedKeys: string[] = [];
    const followedIds: string[] = [];
    const unfollowedIds: string[] = [];

    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [
            makeRecItem({
              id: null,
              sourceKey: "tmdb:555",
              title: recCalls === 1 ? "Unimported Pick" : "Refreshed Pick",
              isFollowed: false,
            }),
          ],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/import`, async ({ request }) => {
        const body = (await request.json()) as { sourceKey: string };
        importedKeys.push(body.sourceKey);
        return HttpResponse.json({ id: "imported-555" });
      }),
      http.post(`${BASE}/api/shows/:id/follow`, ({ params }) => {
        followedIds.push(String(params.id));
        return HttpResponse.json({});
      }),
      http.delete(`${BASE}/api/shows/:id/follow`, ({ params }) => {
        unfollowedIds.push(String(params.id));
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const user = userEvent.setup();
    const { queryClient } = renderDiscover();

    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(region).findByRole("heading", { level: 3, name: "Unimported Pick" }),
    ).toBeInTheDocument();

    await user.click(within(region).getByRole("button", { name: "Follow Unimported Pick" }));
    await waitFor(() => {
      expect(importedKeys).toEqual(["tmdb:555"]);
      expect(followedIds).toEqual(["imported-555"]);
    });
    // Button flips to Following in-place without card disappearing, and cache is marked stale
    const unfollowBtn = await within(region).findByRole("button", { name: "Unfollow Unimported Pick" });
    expect(unfollowBtn).toHaveAttribute("aria-pressed", "true");
    expect(queryClient.getQueryState(personalizedRecommendationsQueryKey("user-a"))?.isInvalidated).toBe(
      true,
    );
    expect(recCalls).toBe(1);

    await user.click(unfollowBtn);
    await waitFor(() => {
      expect(unfollowedIds).toEqual(["imported-555"]);
    });
    expect(await within(region).findByRole("button", { name: "Follow Unimported Pick" })).toHaveAttribute(
      "aria-pressed",
      "false",
    );

    // Manual Refresh fetches new recommendations
    const refreshBtn = within(region).getByRole("button", { name: "Refresh recommendations" });
    await user.click(refreshBtn);
    expect(
      await within(region).findByRole("heading", { level: 3, name: "Refreshed Pick" }),
    ).toBeInTheDocument();
    expect(recCalls).toBe(2);
  });

  it("hides recommendations and skips requests during search/filters, and preserves cache across ShowDetail back navigation", async () => {
    let recCalls = 0;
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem({ id: "rec-nav-1", sourceKey: "tmdb:777", title: "Nav Target Show" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.get(`${BASE}/api/shows/:id`, ({ params }) =>
        HttpResponse.json(makeDetail(String(params.id), "Nav Target Show", false)),
      ),
      http.get(`${BASE}/api/shows/:id/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/:id/availability`, () =>
        HttpResponse.json({
          showId: "rec-nav-1",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
    );

    const user = userEvent.setup();

    // Direct filtered entry makes 0 recommendation requests
    renderDiscover(["/discover?type=anime"]);
    expect(await screen.findByRole("heading", { name: "Popular Anime" })).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    expect(recCalls).toBe(0);

    // Reset filters returns to default Discover and loads recommendations once
    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(region).findByRole("heading", { level: 3, name: "Nav Target Show" }),
    ).toBeInTheDocument();
    expect(recCalls).toBe(1);

    // Applying a filter hides the section immediately
    await user.click(screen.getByRole("button", { name: "TV Series" }));
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();

    // Resetting restores from 5-min cache with NO extra request
    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    expect(await screen.findByRole("heading", { level: 3, name: "Nav Target Show" })).toBeInTheDocument();
    expect(recCalls).toBe(1);

    // Open ShowDetail -> Back reuses cache without duplicate request
    await user.click(screen.getByRole("heading", { level: 3, name: "Nav Target Show" }).closest("button")!);
    await waitFor(() => {
      expect(screen.getByTestId("loc-probe")).toHaveTextContent("/shows/rec-nav-1");
    });
    await user.click(screen.getByRole("button", { name: "NavBack" }));
    await waitFor(() => {
      expect(screen.getByTestId("loc-probe")).toHaveTextContent("/discover");
    });
    expect(await screen.findByRole("heading", { level: 3, name: "Nav Target Show" })).toBeInTheDocument();
    expect(recCalls).toBe(1);

    // Following on ShowDetail marks personalized cache stale so next mount/navigation refreshes
    await user.click(screen.getByRole("heading", { level: 3, name: "Nav Target Show" }).closest("button")!);
    expect(await screen.findByRole("button", { name: "Follow" })).toBeInTheDocument();
    server.use(http.post(`${BASE}/api/shows/rec-nav-1/follow`, () => HttpResponse.json({})));
    await user.click(screen.getByRole("button", { name: "Follow" }));
    await waitFor(() => {
      expect(recCalls).toBe(1); // stale marked with refetchType: "none" while on ShowDetail
    });
    await user.click(screen.getByRole("button", { name: "NavBack" }));
    await waitFor(() => {
      expect(recCalls).toBe(2); // refreshes cleanly on returning to Discover
    });
  });

  it("isolates cache across logout and direct account switching (User A -> User B)", async () => {
    let activeUser: "user-a" | "user-b" = "user-a";
    server.use(
      http.get(`${BASE}/api/users/me`, () =>
        HttpResponse.json(makeProfile(activeUser, "en", activeUser === "user-a" ? "Alice" : "Bob")),
      ),
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [
            makeRecItem({
              id: `${activeUser}-rec`,
              sourceKey: `tmdb:${activeUser}`,
              title: activeUser === "user-a" ? "Alice Secret Pick" : "Bob Fresh Pick",
            }),
          ],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
      http.post(`${BASE}/api/auth/logout`, () => new HttpResponse(null, { status: 204 })),
      http.post(`${BASE}/api/auth/login`, () => {
        activeUser = "user-b";
        const auth: AuthResponse = {
          accessToken: "bob-token",
          expiresAt: "2099-01-01T00:00:00Z",
          user: {
            id: "user-b",
            email: "user-b@example.com",
            displayName: "Bob",
            createdAt: "2026-12-01T10:00:00Z",
          },
        };
        return HttpResponse.json(auth);
      }),
    );

    const { queryClient } = renderDiscover();
    expect(await screen.findByRole("heading", { level: 3, name: "Alice Secret Pick" })).toBeInTheDocument();

    // Direct account switch via real api.auth.login (subscribeSessionChange -> AuthProvider.updateUser)
    activeUser = "user-b";
    await act(async () => {
      await api.auth.login({ email: "user-b@example.com", password: "Password123!" });
    });

    await waitFor(() => {
      expect(screen.getByRole("heading", { level: 3, name: "Bob Fresh Pick" })).toBeInTheDocument();
    });
    expect(screen.queryByRole("heading", { level: 3, name: "Alice Secret Pick" })).not.toBeInTheDocument();
    expect(queryClient.getQueryData(personalizedRecommendationsQueryKey("user-a"))).toBeUndefined();

    // Logout clears User B's personalized cache and hides the section
    await act(async () => {
      await api.auth.logout();
    });

    await waitFor(() => {
      expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    });
    expect(queryClient.getQueryData(personalizedRecommendationsQueryKey("user-b"))).toBeUndefined();
  });

  it("forwards AbortSignal and avoids duplicate settled requests under React Strict Mode", async () => {
    const signals: AbortSignal[] = [];
    let completedCount = 0;

    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, ({ request }) => {
        signals.push(request.signal);
        completedCount++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem({ title: "StrictMode Pick" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    renderDiscover(["/discover"], { strictMode: true });

    expect(await screen.findByRole("heading", { level: 3, name: "StrictMode Pick" })).toBeInTheDocument();
    expect(signals.length).toBeGreaterThanOrEqual(1);
    expect(signals[0]).toBeInstanceOf(AbortSignal);
    // Because staleTime is 5 min and TanStack deduplicates/aborts cleanly, there is no duplicate storm
    expect(completedCount).toBeLessThanOrEqual(2);
  });

  it("renders Turkish localized headings and maintains strict 1:1 EN/TR discover.json key and placeholder parity", async () => {
    const enKeys = collectKeyPaths(enDiscover as Record<string, unknown>);
    const trKeys = collectKeyPaths(trDiscover as Record<string, unknown>);
    expect(trKeys).toEqual(enKeys);

    const enPlaceholders = collectPlaceholders(enDiscover as Record<string, unknown>);
    const trPlaceholders = collectPlaceholders(trDiscover as Record<string, unknown>);
    for (const key of enKeys) {
      expect(trPlaceholders.get(key)).toEqual(enPlaceholders.get(key));
    }

    await act(async () => {
      await setAppLanguage("tr");
    });

    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [
            makeRecItem({
              title: "Türkçe Öneri",
              reason: {
                type: "because_you_follow",
                sourceShowId: "s1",
                sourceShowTitle: "Severance",
                relationType: null,
                genre: null,
              },
            }),
          ],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
    );

    renderDiscover(["/discover"], { profile: makeProfile("user-tr", "tr", "Deniz") });

    const region = await screen.findByRole("region", { name: "Sana Özel Öneriler" });
    expect(
      await within(region).findByRole("heading", { level: 3, name: "Türkçe Öneri" }),
    ).toBeInTheDocument();
    expect(within(region).getByText("Severance takip ettiğin için")).toBeInTheDocument();
    expect(within(region).getByRole("button", { name: "Önerileri yenile" })).toBeInTheDocument();
  });

  it("shows accessible inline alert with retry when refreshing empty_watchlist returns 503 and clears on retry success", async () => {
    let calls = 0;
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        calls++;
        if (calls === 1) {
          return HttpResponse.json<PersonalizedRecommendationsResponse>({
            mode: "empty_watchlist",
            items: [],
            providers: [],
          });
        }
        if (calls === 2) {
          return HttpResponse.json({ code: "provider_unavailable" }, { status: 503 });
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem({ id: "retry-1", title: "Recovered Pick" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    const user = userEvent.setup();
    renderDiscover();

    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(region).findByText(
        "Follow a few TV series or anime below to unlock personalized recommendations.",
      ),
    ).toBeInTheDocument();

    await user.click(within(region).getByRole("button", { name: "Refresh recommendations" }));
    const alerts = await within(region).findAllByRole("alert");
    expect(alerts).toHaveLength(1);
    expect(alerts[0]).toHaveTextContent("Could not load personalized recommendations right now.");
    // Empty-watchlist card remains intact while showing the inline error
    expect(
      within(region).getByText(
        "Follow a few TV series or anime below to unlock personalized recommendations.",
      ),
    ).toBeInTheDocument();

    await user.click(within(alerts[0]).getByRole("button", { name: "Retry" }));
    expect(
      await within(region).findByRole("heading", { level: 3, name: "Recovered Pick" }),
    ).toBeInTheDocument();
    expect(within(region).queryByRole("alert")).not.toBeInTheDocument();
    expect(calls).toBe(3);
  });

  it("shows accessible inline alert with retry when refreshing empty personalized results returns 429 and clears on retry success", async () => {
    let calls = 0;
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        calls++;
        if (calls === 2) {
          return HttpResponse.json({ code: "rate_limited" }, { status: 429 });
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    const user = userEvent.setup();
    renderDiscover();

    const region = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(region).findByText(
        "No personalized recommendations available yet. Follow or watch more titles to refine your picks.",
      ),
    ).toBeInTheDocument();

    await user.click(within(region).getByRole("button", { name: "Refresh recommendations" }));
    const alerts = await within(region).findAllByRole("alert");
    expect(alerts).toHaveLength(1);
    expect(alerts[0]).toHaveTextContent(/Too many requests/i);
    // Existing empty block remains visible
    expect(
      within(region).getByText(
        "No personalized recommendations available yet. Follow or watch more titles to refine your picks.",
      ),
    ).toBeInTheDocument();

    await user.click(within(alerts[0]).getByRole("button", { name: "Retry" }));
    await waitFor(() => {
      expect(within(region).queryByRole("alert")).not.toBeInTheDocument();
    });
    expect(
      within(region).getByText(
        "No personalized recommendations available yet. Follow or watch more titles to refine your picks.",
      ),
    ).toBeInTheDocument();
    expect(calls).toBe(3);
  });

  it("patches personalized cache and triggers empty_watchlist refetch even when /api/users/me fails transiently", async () => {
    let recCalls = 0;
    api.setAccessToken(null);
    registerBaseHandlers();

    server.use(
      http.post(`${BASE}/api/auth/refresh`, () =>
        HttpResponse.json<AuthResponse>({
          accessToken: "refresh-token-user-a",
          expiresAt: "2099-01-01T00:00:00Z",
          user: {
            id: "user-a",
            email: "user-a@example.com",
            displayName: "UserA",
            createdAt: "2026-12-01T10:00:00Z",
          },
        }),
      ),
      http.get(`${BASE}/api/users/me`, () =>
        HttpResponse.json({ title: "Temporary failure" }, { status: 500 }),
      ),
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        if (recCalls === 1) {
          return HttpResponse.json<PersonalizedRecommendationsResponse>({
            mode: "empty_watchlist",
            items: [],
            providers: [],
          });
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [
            makeRecItem({
              id: "rec-after-me-fail",
              sourceKey: "tmdb:9001",
              title: "Post Refresh Pick",
              isFollowed: false,
            }),
          ],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/pop-tv-1/follow`, () => HttpResponse.json({})),
      http.post(`${BASE}/api/shows/rec-after-me-fail/follow`, () => HttpResponse.json({})),
    );

    const queryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/discover"]}>
            <NavProbe />
            <AppRoutes />
          </MemoryRouter>
          <Toaster />
        </AuthProvider>
      </QueryClientProvider>,
    );

    const user = userEvent.setup();
    const recRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(recRegion).findByText(
        "Follow a few TV series or anime below to unlock personalized recommendations.",
      ),
    ).toBeInTheDocument();
    expect(queryClient.getQueryData(["me"])).toBeUndefined();

    // First follow from Popular TV must still trigger active refetch for user-a despite absent ["me"] cache
    await user.click(await screen.findByRole("button", { name: "Follow Fixture Chronicles" }));

    expect(
      await within(recRegion).findByRole("heading", { level: 3, name: "Post Refresh Pick" }),
    ).toBeInTheDocument();
    expect(recCalls).toBe(2);
    expect(queryClient.getQueryData(["me"])).toBeUndefined();

    // In-place follow on the recommended card must patch user-a's cached item even with ["me"] still absent
    await user.click(within(recRegion).getByRole("button", { name: "Follow Post Refresh Pick" }));

    await waitFor(() => {
      const cached = queryClient.getQueryData<PersonalizedRecommendationsResponse>(
        personalizedRecommendationsQueryKey("user-a"),
      );
      expect(cached?.items[0]?.isFollowed).toBe(true);
    });
    expect(recCalls).toBe(2);
  });

  it("ignores an in-flight follow completion after logout so no stale cache patch or refetch occurs", async () => {
    let resolveFollow!: () => void;
    const followStarted = new Promise<void>((resolve) => {
      resolveFollow = resolve;
    });
    let releaseFollow!: () => void;
    const followGate = new Promise<void>((resolve) => {
      releaseFollow = resolve;
    });
    let recCalls = 0;
    let watchlistCalls = 0;

    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem({ id: "rec-logout-1", title: "Logout Race Pick", isFollowed: false })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.get(`${BASE}/api/users/me/shows`, () => {
        watchlistCalls++;
        return HttpResponse.json<Paged<UserShowDto>>({
          items: [],
          page: 1,
          pageSize: 20,
          totalCount: 0,
          totalPages: 0,
        });
      }),
      http.post(`${BASE}/api/shows/rec-logout-1/follow`, async () => {
        resolveFollow();
        await followGate;
        return HttpResponse.json({});
      }),
      http.post(`${BASE}/api/auth/logout`, () => new HttpResponse(null, { status: 204 })),
    );

    const user = userEvent.setup();
    const { queryClient } = renderDiscover();

    const recRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(recRegion).findByRole("heading", { level: 3, name: "Logout Race Pick" }),
    ).toBeInTheDocument();

    await user.click(within(recRegion).getByRole("button", { name: "Follow Logout Race Pick" }));
    await followStarted;

    const recCallsBeforeLogout = recCalls;
    const watchlistCallsBeforeLogout = watchlistCalls;

    await act(async () => {
      await api.auth.logout();
    });

    await waitFor(() => {
      expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    });
    expect(queryClient.getQueryData(personalizedRecommendationsQueryKey("user-a"))).toBeUndefined();

    // Now resolve the stale in-flight follow from the logged-out session and wait for full settlement
    await act(async () => {
      releaseFollow();
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(queryClient.isMutating()).toBe(0);
    });
    await act(async () => {
      await new Promise<void>((resolve) => window.setTimeout(resolve, 0));
    });

    expect(queryClient.getQueryData(personalizedRecommendationsQueryKey("user-a"))).toBeUndefined();
    expect(screen.queryByText(/Followed Logout Race Pick/i)).not.toBeInTheDocument();
    expect(recCalls).toBe(recCallsBeforeLogout);
    expect(watchlistCalls).toBe(watchlistCallsBeforeLogout);
  });

  it("isolates direct account switch (User A -> User B) during in-flight follow and import+follow", async () => {
    let activeUser: "user-a" | "user-b" = "user-a";
    let userBRecCalls = 0;
    const followedByUser: Array<{ showId: string; auth: string | null }> = [];

    let markFollowStarted!: () => void;
    const followStarted = new Promise<void>((resolve) => {
      markFollowStarted = resolve;
    });
    let releaseFollow!: () => void;
    const followGate = new Promise<void>((resolve) => {
      releaseFollow = resolve;
    });

    let markImportStarted!: () => void;
    const importStarted = new Promise<void>((resolve) => {
      markImportStarted = resolve;
    });
    let releaseImport!: () => void;
    const importGate = new Promise<void>((resolve) => {
      releaseImport = resolve;
    });

    server.use(
      http.get(`${BASE}/api/users/me`, () =>
        HttpResponse.json(makeProfile(activeUser, "en", activeUser === "user-a" ? "Alice" : "Bob")),
      ),
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        if (activeUser === "user-b") {
          userBRecCalls++;
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [
            makeRecItem({
              id: "shared-show-1",
              sourceKey: "tmdb:shared-1",
              title: "Shared Show",
              isFollowed: false,
            }),
            makeRecItem({
              id: null,
              sourceKey: "tmdb:unimported-1",
              title: "Unimported Race Show",
              isFollowed: false,
            }),
          ],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/shared-show-1/follow`, async ({ request }) => {
        followedByUser.push({ showId: "shared-show-1", auth: request.headers.get("Authorization") });
        markFollowStarted();
        await followGate;
        return HttpResponse.json({});
      }),
      http.post(`${BASE}/api/shows/import`, async () => {
        markImportStarted();
        await importGate;
        return HttpResponse.json({ id: "imported-race-99" });
      }),
      http.post(`${BASE}/api/shows/imported-race-99/follow`, ({ request }) => {
        followedByUser.push({ showId: "imported-race-99", auth: request.headers.get("Authorization") });
        return HttpResponse.json({});
      }),
      http.post(`${BASE}/api/auth/login`, () => {
        activeUser = "user-b";
        return HttpResponse.json<AuthResponse>({
          accessToken: "bob-token",
          expiresAt: "2099-01-01T00:00:00Z",
          user: {
            id: "user-b",
            email: "user-b@example.com",
            displayName: "Bob",
            createdAt: "2026-12-01T10:00:00Z",
          },
        });
      }),
    );

    const user = userEvent.setup();
    const { queryClient } = renderDiscover();

    const recRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(recRegion).findByRole("heading", { level: 3, name: "Shared Show" }),
    ).toBeInTheDocument();
    expect(
      within(recRegion).getByRole("heading", { level: 3, name: "Unimported Race Show" }),
    ).toBeInTheDocument();

    // Trigger both an already-imported follow and an unimported import+follow as User A
    await user.click(within(recRegion).getByRole("button", { name: "Follow Shared Show" }));
    await user.click(within(recRegion).getByRole("button", { name: "Follow Unimported Race Show" }));
    await Promise.all([followStarted, importStarted]);

    // Switch directly to User B while both mutations are in flight
    activeUser = "user-b";
    await act(async () => {
      await api.auth.login({ email: "user-b@example.com", password: "Password123!" });
    });

    await waitFor(() => {
      expect(userBRecCalls).toBe(1);
      const bobData = queryClient.getQueryData<PersonalizedRecommendationsResponse>(
        personalizedRecommendationsQueryKey("user-b"),
      );
      expect(bobData?.items[0]?.isFollowed).toBe(false);
    });
    expect(queryClient.getQueryData(personalizedRecommendationsQueryKey("user-a"))).toBeUndefined();

    // Release User A's deferred follow and import after User B is active and wait for full settlement
    await act(async () => {
      releaseFollow();
      releaseImport();
      await Promise.resolve();
    });
    await waitFor(() => {
      expect(queryClient.isMutating()).toBe(0);
    });
    await act(async () => {
      await new Promise<void>((resolve) => window.setTimeout(resolve, 0));
    });

    const bobData = queryClient.getQueryData<PersonalizedRecommendationsResponse>(
      personalizedRecommendationsQueryKey("user-b"),
    );
    expect(bobData?.items[0]?.isFollowed).toBe(false);
    expect(bobData?.items[1]?.id).toBeNull();
    expect(queryClient.getQueryData(personalizedRecommendationsQueryKey("user-a"))).toBeUndefined();
    expect(screen.queryByText(/Followed Shared Show/i)).not.toBeInTheDocument();
    expect(userBRecCalls).toBe(1);
    // Critical: User A's import completing after switch must NOT follow under User B's session
    expect(followedByUser.some((entry) => entry.showId === "imported-race-99")).toBe(false);
  });

  it("suppresses stale openShow import error toast and banner after switching accounts mid-flight", async () => {
    let activeUser: "user-a" | "user-b" = "user-a";
    let markImportStarted!: () => void;
    const importStarted = new Promise<void>((resolve) => {
      markImportStarted = resolve;
    });
    let releaseImport!: () => void;
    const importGate = new Promise<void>((resolve) => {
      releaseImport = resolve;
    });
    let markImportFinished!: () => void;
    const importFinished = new Promise<void>((resolve) => {
      markImportFinished = resolve;
    });

    server.use(
      http.get(`${BASE}/api/users/me`, () =>
        HttpResponse.json(makeProfile(activeUser, "en", activeUser === "user-a" ? "Alice" : "Bob")),
      ),
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [
            makeRecItem({
              id: null,
              sourceKey: "tmdb:open-race-1",
              title: "Open Import Error Show",
              isFollowed: false,
            }),
          ],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
      http.post(`${BASE}/api/shows/import`, async () => {
        markImportStarted();
        await importGate;
        window.setTimeout(markImportFinished, 0);
        return HttpResponse.json({ detail: "Alice import failed" }, { status: 500 });
      }),
      http.post(`${BASE}/api/auth/login`, () => {
        activeUser = "user-b";
        return HttpResponse.json<AuthResponse>({
          accessToken: "bob-token",
          expiresAt: "2099-01-01T00:00:00Z",
          user: {
            id: "user-b",
            email: "user-b@example.com",
            displayName: "Bob",
            createdAt: "2026-12-01T10:00:00Z",
          },
        });
      }),
    );

    const user = userEvent.setup();
    renderDiscover();

    const recRegion = await screen.findByRole("region", { name: "Recommended for You" });
    const heading = await within(recRegion).findByRole("heading", {
      level: 3,
      name: "Open Import Error Show",
    });

    await user.click(heading.closest("button")!);
    await importStarted;

    activeUser = "user-b";
    await act(async () => {
      await api.auth.login({ email: "user-b@example.com", password: "Password123!" });
    });

    await waitFor(() => {
      expect(screen.getByRole("region", { name: "Recommended for You" })).toBeInTheDocument();
    });

    await act(async () => {
      releaseImport();
      await importFinished;
      await new Promise<void>((resolve) => window.setTimeout(resolve, 0));
    });

    expect(screen.queryByText(/Alice import failed/i)).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });
});
