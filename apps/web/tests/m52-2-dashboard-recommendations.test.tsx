import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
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
  ShowSummaryDto,
  UserProfileDto,
  UserShowDto,
} from "@episodealert/shared-types";
import i18n, { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { resetOnboardingMemoryFallback } from "@/features/dashboard/onboardingStorage";
import { personalizedRecommendationsQueryKey } from "@/features/shows/recommendationCache";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function makeProfile(id = "dash-user-1", language: "en" | "tr" = "en", displayName = "Alex"): UserProfileDto {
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
  index: number,
  overrides: Partial<PersonalizedRecommendationItemDto> = {},
): PersonalizedRecommendationItemDto {
  return {
    ...makeSummary({
      id: `rec-${index}`,
      sourceKey: `tmdb:900${index}`,
      title: `Recommended Show ${index}`,
      showType: index % 2 === 0 ? "anime" : "tv",
      sources: [index % 2 === 0 ? "anilist" : "tmdb"],
    }),
    reason: {
      type: "because_you_follow",
      sourceShowId: "followed-1",
      sourceShowTitle: "Followed Seed",
      relationType: null,
      genre: null,
    },
    ...overrides,
  };
}

function makeFollowedEntry(id = "followed-1", title = "Followed Seed"): UserShowDto {
  return {
    show: makeSummary({ id, sourceKey: `tmdb:${id}`, title, isFollowed: true }),
    addedAt: "2026-12-10T10:00:00Z",
    isFavorite: false,
    trackingStatus: "watching",
    nextRelease: null,
    watchedCount: 1,
    totalEpisodes: 8,
  };
}

function registerBaseHandlers(profile = makeProfile(), watchlistItems: UserShowDto[] = []) {
  const tvGenres: GenreDto[] = [{ id: "18", name: "Drama" }];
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
      HttpResponse.json<Paged<UserShowDto>>({
        items: watchlistItems,
        page: 1,
        pageSize: 6,
        totalCount: watchlistItems.length,
        totalPages: watchlistItems.length > 0 ? 1 : 0,
      }),
    ),
    http.get(`${BASE}/api/shows/genres`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json(type === "anime" ? animeGenres : tvGenres);
    }),
    http.get(`${BASE}/api/shows/popular`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json<PopularShowsResponse>({
        items: [
          makeSummary({
            id: type === "anime" ? "pop-anime-1" : "pop-tv-1",
            sourceKey: type === "anime" ? "anilist:700001" : "tmdb:800001",
            title: type === "anime" ? "Aether Journey" : "Fixture Chronicles",
            showType: type === "anime" ? "anime" : "tv",
            sources: [type === "anime" ? "anilist" : "tmdb"],
          }),
        ],
        providers: [],
        source: type === "anime" ? "anilist" : "tmdb",
      });
    }),
  );
}

function renderDashboard(
  initialEntries: string[] = ["/"],
  {
    profile = makeProfile(),
    watchlistItems = [],
  }: { profile?: UserProfileDto; watchlistItems?: UserShowDto[] } = {},
) {
  api.setAccessToken("dash-test-token");
  registerBaseHandlers(profile, watchlistItems);

  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const view = render(
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          <AppRoutes />
        </MemoryRouter>
        <Toaster />
      </AuthProvider>
    </QueryClientProvider>,
  );

  return { ...view, queryClient };
}

describe("M5.2-2 Task 3 — Dashboard Personalized Recommendations Integration", () => {
  afterEach(async () => {
    cleanup();
    localStorage.clear();
    resetOnboardingMemoryFallback();
    api.setAccessToken(null);
    if (i18n.language !== "en") {
      await act(async () => {
        await setAppLanguage("en");
      });
    }
    vi.restoreAllMocks();
  });

  it("does not render or request recommendations while Dashboard queries are loading or onboarding is visible", async () => {
    let recCalls = 0;
    let releaseWatchlist!: () => void;
    const watchlistGate = new Promise<void>((resolve) => {
      releaseWatchlist = resolve;
    });

    renderDashboard(["/"], { watchlistItems: [] });
    server.use(
      http.get(`${BASE}/api/users/me/shows`, async () => {
        await watchlistGate;
        return HttpResponse.json<Paged<UserShowDto>>({
          items: [],
          page: 1,
          pageSize: 6,
          totalCount: 0,
          totalPages: 0,
        });
      }),
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem(1)],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    // While Dashboard watchlist query is still pending, greeting renders but recommendations stay gated off
    expect(await screen.findByRole("region", { name: /Alex/i })).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    expect(recCalls).toBe(0);

    // Once Dashboard queries resolve with 0 items, onboarding appears and recommendations remain disabled
    await act(async () => {
      releaseWatchlist();
    });
    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    expect(recCalls).toBe(0);
  });

  it("keeps recommendations disabled when skipping onboarding with zero followed shows", async () => {
    let recCalls = 0;
    const user = userEvent.setup();

    renderDashboard(["/"], { watchlistItems: [] });
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem(1)],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    const skipBtn = await screen.findByRole("button", { name: /Skip for now/i });
    await user.click(skipBtn);

    expect(await screen.findByRole("region", { name: /Recently added/i })).toBeInTheDocument();
    expect(screen.getByText(/You haven't followed any titles yet/i)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    expect(recCalls).toBe(0);
  });

  it("unlocks recommendations after starter follow during onboarding and hides them when the last show is unfollowed", async () => {
    let followedItems: UserShowDto[] = [];
    let recCalls = 0;
    const user = userEvent.setup();

    const { queryClient } = renderDashboard(["/"], { watchlistItems: [] });
    server.use(
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json<Paged<UserShowDto>>({
          items: followedItems,
          page: 1,
          pageSize: 6,
          totalCount: followedItems.length,
          totalPages: followedItems.length > 0 ? 1 : 0,
        }),
      ),
      http.post(`${BASE}/api/shows/pop-tv-1/follow`, () => {
        followedItems = [makeFollowedEntry("pop-tv-1", "Fixture Chronicles")];
        return HttpResponse.json(followedItems[0]);
      }),
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        recCalls++;
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem(1, { title: "Unlocked Pick" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );

    const followStarter = await screen.findByRole("button", { name: "Follow Fixture Chronicles" });
    expect(recCalls).toBe(0);

    await user.click(followStarter);
    // Onboarding remains open for multi-follow and recommendations stay disabled until Finish setup
    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(recCalls).toBe(0);

    await user.click(screen.getByRole("button", { name: /Finish setup/i }));

    const recRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(recRegion).findByRole("heading", { level: 3, name: "Unlocked Pick" }),
    ).toBeInTheDocument();
    expect(recCalls).toBe(1);

    // Simulate unfollowing the last show from another page: both watchlist and recommendations are marked stale
    await user.click(within(recRegion).getByRole("link", { name: /Discover/i }));
    expect(await screen.findByRole("heading", { name: /Discover TV series & anime/i })).toBeInTheDocument();

    // Wait for DashboardPage's passive unmount cleanup and DiscoverPage's passive
    // PersonalizedRecommendationsSection observer subscription before invalidating.
    await waitFor(() => {
      expect(
        queryClient
          .getQueryCache()
          .find({ queryKey: ["watchlist", "recent"] })
          ?.getObserversCount(),
      ).toBe(0);
      expect(
        queryClient
          .getQueryCache()
          .find({ queryKey: personalizedRecommendationsQueryKey("dash-user-1") })
          ?.getObserversCount(),
      ).toBe(1);
    });

    followedItems = [];
    await act(async () => {
      await queryClient.invalidateQueries({ queryKey: ["watchlist"], refetchType: "none" });
      await queryClient.invalidateQueries({
        queryKey: personalizedRecommendationsQueryKey("dash-user-1"),
        refetchType: "none",
      });
    });

    await user.click(screen.getAllByRole("link", { name: /^Home$/i })[0]);

    expect(await screen.findByRole("region", { name: /Recently added/i })).toBeInTheDocument();
    await waitFor(() => {
      expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    });
    // Stale watchlist must finish refetching (totalCount: 0) before recommendations enable — zero wasted rec request
    expect(recCalls).toBe(1);
  });

  it("does not trigger a premature recommendation request for User B on direct account switch while on Dashboard", async () => {
    let activeUser: "user-a" | "user-b" = "user-a";
    let userBRecCalls = 0;

    renderDashboard(["/"], {
      profile: makeProfile("user-a", "en", "Alice"),
      watchlistItems: [makeFollowedEntry("alice-show-1", "Alice Show")],
    });
    server.use(
      http.get(`${BASE}/api/users/me`, () =>
        HttpResponse.json(
          activeUser === "user-a" ? makeProfile("user-a", "en", "Alice") : makeProfile("user-b", "en", "Bob"),
        ),
      ),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json<Paged<UserShowDto>>(
          activeUser === "user-a"
            ? {
                items: [makeFollowedEntry("alice-show-1", "Alice Show")],
                page: 1,
                pageSize: 6,
                totalCount: 1,
                totalPages: 1,
              }
            : { items: [], page: 1, pageSize: 6, totalCount: 0, totalPages: 0 },
        ),
      ),
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        if (activeUser === "user-b") {
          userBRecCalls++;
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem(1, { title: "Alice Pick" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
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

    const aliceRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(aliceRegion).findByRole("heading", { level: 3, name: "Alice Pick" }),
    ).toBeInTheDocument();

    // Direct switch to User B (0 followed shows) while mounted on Dashboard
    activeUser = "user-b";
    await act(async () => {
      await api.auth.login({ email: "user-b@example.com", password: "Password123!" });
    });

    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Recommended for You" })).not.toBeInTheDocument();
    expect(userBRecCalls).toBe(0);
  });

  it("caps Dashboard at 6 items, shares cache with Discover without duplicate requests, and syncs quick-follow", async () => {
    const twelveItems = Array.from({ length: 12 }, (_, idx) => makeRecItem(idx + 1));
    let recCalls = 0;
    const requestedLimits: Array<string | null> = [];
    const followedIds: string[] = [];
    const user = userEvent.setup();

    const { queryClient, container } = renderDashboard(["/"], {
      watchlistItems: [makeFollowedEntry()],
    });
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, ({ request }) => {
        recCalls++;
        requestedLimits.push(new URL(request.url).searchParams.get("limit"));
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: twelveItems,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/:id/follow`, ({ params }) => {
        followedIds.push(String(params.id));
        return HttpResponse.json({});
      }),
    );

    const dashRecRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(dashRecRegion).findByRole("heading", { level: 3, name: "Recommended Show 1" }),
    ).toBeInTheDocument();
    expect(within(dashRecRegion).getAllByRole("listitem")).toHaveLength(6);
    expect(within(dashRecRegion).queryByRole("heading", { level: 3, name: "Recommended Show 7" })).toBeNull();
    expect(requestedLimits).toEqual(["12"]);
    expect(recCalls).toBe(1);

    // Accessibility: no nested interactive controls, semantic heading hierarchy, Discover link present
    expect(container.querySelectorAll("a button, button button").length).toBe(0);
    expect(
      within(dashRecRegion).getByRole("heading", { level: 2, name: "Recommended for You" }),
    ).toHaveAttribute("id", "dashboard-recommended-heading");
    const discoverAction = within(dashRecRegion).getByRole("link", { name: /Discover/i });
    expect(discoverAction).toHaveAttribute("href", "/discover");

    // SPA navigation Dashboard -> Discover reuses warm cache with 0 extra requests and renders all 12
    await user.click(discoverAction);
    const discoverRecRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(await within(discoverRecRegion).findAllByRole("listitem")).toHaveLength(12);
    expect(recCalls).toBe(1);

    // SPA navigation Discover -> Dashboard reuses warm cache with 0 extra requests and caps back to 6
    await user.click(screen.getAllByRole("link", { name: /^Home$/i })[0]);
    const backDashRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(await within(backDashRegion).findAllByRole("listitem")).toHaveLength(6);
    expect(recCalls).toBe(1);

    // Quick-follow on Dashboard updates shared cache in-place and marks stale without eager refetch
    await user.click(within(backDashRegion).getByRole("button", { name: "Follow Recommended Show 1" }));
    await waitFor(() => {
      expect(followedIds).toEqual(["rec-1"]);
      const cached = queryClient.getQueryData<PersonalizedRecommendationsResponse>(
        personalizedRecommendationsQueryKey("dash-user-1"),
      );
      expect(cached?.items[0]?.isFollowed).toBe(true);
    });
    expect(
      within(backDashRegion).getByRole("button", { name: "Unfollow Recommended Show 1" }),
    ).toHaveAttribute("aria-pressed", "true");
    expect(queryClient.getQueryState(personalizedRecommendationsQueryKey("dash-user-1"))?.isInvalidated).toBe(
      true,
    );
    expect(recCalls).toBe(1);
  });

  it("renders empty_watchlist, fallback_catalog, error retry, and Turkish localized Dashboard labels truthfully", async () => {
    const user = userEvent.setup();

    // 1. empty_watchlist mode when followed watchlist query succeeded
    const emptyView = renderDashboard(["/"], { watchlistItems: [makeFollowedEntry()] });
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "empty_watchlist",
          items: [],
          providers: [],
        }),
      ),
    );
    const emptyRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(
      await within(emptyRegion).findByText(
        "Follow a few TV series or anime below to unlock personalized recommendations.",
      ),
    ).toBeInTheDocument();
    emptyView.unmount();

    // 2. fallback_catalog mode renders honest heading and notice
    const fallbackView = renderDashboard(["/"], { watchlistItems: [makeFollowedEntry()] });
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "fallback_catalog",
          items: [
            makeRecItem(1, {
              title: "Catalog Popular Show",
              reason: {
                type: "catalog_popular",
                sourceShowId: null,
                sourceShowTitle: null,
                relationType: null,
                genre: null,
              },
            }),
          ],
          providers: [{ provider: "tmdb", status: "unavailable", message: "timeout" }],
        }),
      ),
    );
    const fallbackRegion = await screen.findByRole("region", { name: "Popular in Catalog" });
    expect(await within(fallbackRegion).findByRole("note")).toHaveTextContent(
      /External recommendation providers are currently unavailable or not configured/i,
    );
    expect(
      within(fallbackRegion).getByRole("heading", { level: 3, name: "Catalog Popular Show" }),
    ).toBeInTheDocument();
    fallbackView.unmount();

    // 3. 503 error + Retry recovery without breaking other Dashboard sections
    let errorAttempts = 0;
    const errorView = renderDashboard(["/"], { watchlistItems: [makeFollowedEntry()] });
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () => {
        errorAttempts++;
        if (errorAttempts === 1) {
          return HttpResponse.json({ code: "provider_unavailable" }, { status: 503 });
        }
        return HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem(1, { title: "Recovered Dashboard Pick" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        });
      }),
    );
    const errRegion = await screen.findByRole("region", { name: "Recommended for You" });
    expect(await within(errRegion).findByRole("alert")).toHaveTextContent(
      "Could not load personalized recommendations right now.",
    );
    // Sibling Dashboard sections remain intact
    expect(screen.getByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    await user.click(within(errRegion).getByRole("button", { name: "Retry" }));
    expect(
      await within(errRegion).findByRole("heading", { level: 3, name: "Recovered Dashboard Pick" }),
    ).toBeInTheDocument();
    expect(within(errRegion).queryByRole("alert")).not.toBeInTheDocument();
    errorView.unmount();

    // 4. Turkish localization
    await act(async () => {
      await setAppLanguage("tr");
    });
    renderDashboard(["/"], {
      profile: makeProfile("dash-tr-1", "tr", "Deniz"),
      watchlistItems: [makeFollowedEntry()],
    });
    server.use(
      http.get(`${BASE}/api/users/me/recommendations`, () =>
        HttpResponse.json<PersonalizedRecommendationsResponse>({
          mode: "personalized",
          items: [makeRecItem(1, { title: "Türkçe Pano Önerisi" })],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
    );
    const trRegion = await screen.findByRole("region", { name: "Sana Özel Öneriler" });
    expect(
      await within(trRegion).findByRole("heading", { level: 3, name: "Türkçe Pano Önerisi" }),
    ).toBeInTheDocument();
    expect(within(trRegion).getByRole("link", { name: /Keşfet/i })).toHaveAttribute("href", "/discover");
  });
});
