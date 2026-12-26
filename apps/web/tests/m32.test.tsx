import { afterEach, describe, expect, it } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type { Paged, UserProfileDto, UserShowDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "44444444-4444-4444-4444-444444444444",
    email: "m32@example.com",
    displayName: "M32Tester",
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

function renderApp(
  initialEntries: string[],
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
  return render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("Milestone M3.2 — Per-Show Notification Mute & Status-Aware Reminders", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });
  it("ShowDetailPage toggles per-show mute, shows muted/status hints, and invalidates upcoming notifications", async () => {
    let muted = false;
    let status: "watching" | "paused" = "watching";
    let upcomingCalls = 0;

    const handlers = [
      http.get(`${BASE}/api/shows/show-m32`, () =>
        HttpResponse.json({
          id: "show-m32",
          sourceKey: "tvmaze:320",
          title: "Signal Mute Test",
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
              episodeCount: 1,
              watchedCount: 0,
            },
          ],
          externalIds: [],
          tracking: {
            isFavorite: false,
            trackingStatus: status,
            addedAt: "2026-11-10T00:00:00Z",
            watchedCount: 0,
            totalEpisodes: 1,
            notificationsMuted: muted,
          },
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/show-m32/episodes`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-m32/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-m32/availability`, () =>
        HttpResponse.json({
          showId: "show-m32",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/users/me/shows/show-m32`, async ({ request }) => {
        const body = (await request.json()) as {
          notificationsMuted?: boolean;
          trackingStatus?: "watching" | "paused";
        };
        if (body.notificationsMuted !== undefined) muted = body.notificationsMuted;
        if (body.trackingStatus !== undefined) status = body.trackingStatus;
        return HttpResponse.json({
          show: {
            id: "show-m32",
            sourceKey: "tvmaze:320",
            title: "Signal Mute Test",
            originalTitle: null,
            overview: null,
            posterUrl: null,
            backdropUrl: null,
            showType: "tv",
            status: "running",
            firstAirDate: "2026-01-01",
            year: 2026,
            genres: [],
            originCountry: "US",
            isFollowed: true,
            isDemo: false,
            sources: ["tvmaze"],
          },
          addedAt: "2026-11-10T00:00:00Z",
          isFavorite: false,
          trackingStatus: status,
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 1,
          notificationsMuted: muted,
        });
      }),
      http.get(`${BASE}/api/notifications/upcoming`, () => {
        upcomingCalls++;
        return HttpResponse.json({ items: [], page: 1, pageSize: 50, totalCount: 0, totalPages: 0 });
      }),
    ];

    const user = userEvent.setup();
    renderApp(["/shows/show-m32"], handlers, "en");

    const muteBtn = await screen.findByRole("button", { name: /Mute notifications/i });
    expect(muteBtn).toHaveAttribute("aria-pressed", "false");
    expect(screen.queryByText("Muted")).toBeNull();
    expect(screen.queryByText("Alerts paused")).toBeNull();

    await user.click(muteBtn);
    await screen.findByRole("button", { name: /Unmute notifications/i });
    expect(screen.getByText("Muted")).toBeInTheDocument();
    expect(screen.queryByText("Alerts paused")).toBeNull();
    expect(screen.getByText(/Notifications are muted for this show/i)).toBeInTheDocument();

    // Unmute and switch to Paused -> status-paused badge & hint appear.
    await user.click(screen.getByRole("button", { name: /Unmute notifications/i }));
    await screen.findByRole("button", { name: /Mute notifications/i });
    expect(screen.queryByText("Muted")).toBeNull();
    await user.selectOptions(screen.getByLabelText("Tracking status"), "paused");
    await screen.findByText(/Reminders and alerts are paused while status is Paused/i);
    expect(screen.getByText("Alerts paused")).toBeInTheDocument();

    // Navigate to Notifications -> status-aware hint is visible and upcoming query fires.
    await user.click(screen.getAllByRole("link", { name: /Notifications/i })[0]);
    await screen.findByText(/scheduled for unmuted shows with status Watching/i);
    await waitFor(() => {
      expect(upcomingCalls).toBeGreaterThanOrEqual(1);
    });
  });

  it("MyShowsPage toggles mute with Muted badge and supports Turkish localization", async () => {
    let muted = false;
    const makeResp = (): Paged<UserShowDto> => ({
      items: [
        {
          show: {
            id: "show-wl-32",
            sourceKey: "tvmaze:321",
            title: "Watchlist Mute Show",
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
          },
          addedAt: "2026-11-18T10:00:00Z",
          isFavorite: false,
          trackingStatus: "watching",
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 5,
          notificationsMuted: muted,
        },
      ],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
    });

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(makeResp())),
      http.put(`${BASE}/api/users/me/shows/show-wl-32`, async ({ request }) => {
        const body = (await request.json()) as { notificationsMuted?: boolean };
        if (body.notificationsMuted !== undefined) muted = body.notificationsMuted;
        return HttpResponse.json(makeResp().items[0]);
      }),
    ];

    const user = userEvent.setup();
    renderApp(["/my-shows"], handlers, "tr");

    const muteBtn = await screen.findByRole("button", { name: /Bildirimleri sessize al/i });
    expect(muteBtn).toHaveAttribute("aria-pressed", "false");
    await user.click(muteBtn);

    await waitFor(() => {
      expect(screen.getByRole("button", { name: /Bildirimleri aç/i })).toHaveAttribute(
        "aria-pressed",
        "true",
      );
    });
    expect(screen.getByText("Sessizde")).toBeInTheDocument();
  });

  it("ShowDetailPage disables mute control while pending and preserves server state on HTTP 500", async () => {
    let resolvePut!: () => void;

    const handlers = [
      http.get(`${BASE}/api/shows/show-err-32`, () =>
        HttpResponse.json({
          id: "show-err-32",
          sourceKey: "tvmaze:329",
          title: "Error Mute Show",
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
          seasons: [],
          externalIds: [],
          tracking: {
            isFavorite: false,
            trackingStatus: "watching",
            addedAt: "2026-11-10T00:00:00Z",
            watchedCount: 0,
            totalEpisodes: 1,
            notificationsMuted: false,
          },
          nextRelease: null,
          lastSyncedAt: "2026-11-10T00:00:00Z",
          attribution: [],
        }),
      ),
      http.get(`${BASE}/api/shows/show-err-32/episodes`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-err-32/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-err-32/availability`, () =>
        HttpResponse.json({
          showId: "show-err-32",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.put(`${BASE}/api/users/me/shows/show-err-32`, async () => {
        await new Promise<void>((r) => {
          resolvePut = r;
        });
        return HttpResponse.json({ title: "Server failure", status: 500 }, { status: 500 });
      }),
    ];

    const user = userEvent.setup();
    renderApp(["/shows/show-err-32"], handlers, "en");

    const muteBtn = await screen.findByRole("button", { name: /Mute notifications/i });
    expect(muteBtn).toHaveAttribute("aria-pressed", "false");

    await user.click(muteBtn);
    await waitFor(() => {
      expect(muteBtn).toBeDisabled();
    });

    resolvePut();

    await waitFor(() => {
      expect(muteBtn).not.toBeDisabled();
    });
    // No false state flip on error: still Mute notifications with aria-pressed=false and no muted hint.
    expect(muteBtn).toHaveAttribute("aria-pressed", "false");
    expect(screen.queryByText(/Notifications are muted for this show/i)).toBeNull();
  });

  it("MyShowsPage disables mute icon while pending and preserves muted state when unmute fails with HTTP 500", async () => {
    let resolvePut!: () => void;

    const resp: Paged<UserShowDto> = {
      items: [
        {
          show: {
            id: "show-wl-err",
            sourceKey: "tvmaze:330",
            title: "Watchlist Unmute Failure Show",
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
          },
          addedAt: "2026-11-18T10:00:00Z",
          isFavorite: false,
          trackingStatus: "watching",
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 5,
          notificationsMuted: true,
        },
      ],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
    };

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(resp)),
      http.put(`${BASE}/api/users/me/shows/show-wl-err`, async () => {
        await new Promise<void>((r) => {
          resolvePut = r;
        });
        return HttpResponse.json({ title: "Server failure", status: 500 }, { status: 500 });
      }),
    ];

    const user = userEvent.setup();
    renderApp(["/my-shows"], handlers, "en");

    const unmuteBtn = await screen.findByRole("button", { name: /^Unmute notifications$/i });
    expect(unmuteBtn).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByText("Muted")).toBeInTheDocument();

    await user.click(unmuteBtn);
    await waitFor(() => {
      expect(unmuteBtn).toBeDisabled();
    });

    resolvePut();

    await waitFor(() => {
      expect(unmuteBtn).not.toBeDisabled();
    });
    expect(unmuteBtn).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByText("Muted")).toBeInTheDocument();
  });

  it("MyShowsPage supports Muted only filter, Reset filters, Alerts paused badge, and stats invalidation", async () => {
    const requestedMutedParams: Array<string | null> = [];
    let mutedShowIsMuted = true;

    const makeItems = (): UserShowDto[] => [
      {
        show: {
          id: "show-muted-1",
          sourceKey: "tvmaze:401",
          title: "Silenced Drama",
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
        },
        addedAt: "2026-11-18T10:00:00Z",
        isFavorite: false,
        trackingStatus: "watching",
        nextRelease: null,
        watchedCount: 1,
        totalEpisodes: 8,
        notificationsMuted: mutedShowIsMuted,
      },
      {
        show: {
          id: "show-paused-2",
          sourceKey: "tvmaze:402",
          title: "Paused Anime",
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
        },
        addedAt: "2026-11-19T10:00:00Z",
        isFavorite: false,
        trackingStatus: "paused",
        nextRelease: null,
        watchedCount: 2,
        totalEpisodes: 12,
        notificationsMuted: false,
      },
    ];

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
        const url = new URL(request.url);
        const mutedParam = url.searchParams.get("muted");
        requestedMutedParams.push(mutedParam);
        const all = makeItems();
        const filtered =
          mutedParam === "true"
            ? all.filter((x) => x.notificationsMuted)
            : mutedParam === "false"
              ? all.filter((x) => !x.notificationsMuted)
              : all;
        return HttpResponse.json<Paged<UserShowDto>>({
          items: filtered,
          page: 1,
          pageSize: 20,
          totalCount: filtered.length,
          totalPages: filtered.length > 0 ? 1 : 0,
        });
      }),
      http.put(`${BASE}/api/users/me/shows/show-muted-1`, async ({ request }) => {
        const body = (await request.json()) as { notificationsMuted?: boolean };
        if (body.notificationsMuted !== undefined) mutedShowIsMuted = body.notificationsMuted;
        return HttpResponse.json(makeItems()[0]);
      }),
    ];

    setAppLanguage("en");
    api.setAccessToken("test-access-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile("en"))),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
      ...handlers,
    );

    const qc = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    // Pre-populate stats query cache so we can verify invalidation marks it invalidated.
    qc.setQueryData(["users", "stats"], { totalShows: 2, favoriteShows: 0, mutedShows: 1 });

    const user = userEvent.setup();
    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/my-shows"]}>
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    // Both shows load; Muted badge on silenced show and Alerts paused badge on non-muted paused show.
    await screen.findByRole("link", { name: "Silenced Drama" });
    expect(screen.getByRole("link", { name: "Paused Anime" })).toBeInTheDocument();
    expect(screen.getByText("Muted")).toBeInTheDocument();
    expect(screen.getByText("Alerts paused")).toBeInTheDocument();

    // Toggle "Muted only" filter -> sends ?muted=true and hides unmuted show.
    const mutedFilterBtn = screen.getByRole("button", { name: /Muted only/i });
    expect(mutedFilterBtn).toHaveAttribute("aria-pressed", "false");
    await user.click(mutedFilterBtn);
    expect(mutedFilterBtn).toHaveAttribute("aria-pressed", "true");

    await waitFor(() => {
      expect(screen.queryByRole("link", { name: "Paused Anime" })).toBeNull();
    });
    expect(screen.getByRole("link", { name: "Silenced Drama" })).toBeInTheDocument();
    expect(requestedMutedParams).toContain("true");

    // Unmute the only muted show -> ["users", "stats"] is invalidated and empty filtered state shows Reset filters.
    await user.click(screen.getByRole("button", { name: /^Unmute notifications$/i }));
    await screen.findByText(/No shows match your current filters/i);
    expect(qc.getQueryState(["users", "stats"])?.isInvalidated).toBe(true);

    // Click "Reset filters" -> clears mutedOnly and restores full watchlist.
    await user.click(screen.getByRole("button", { name: /Reset filters/i }));
    await screen.findByRole("link", { name: "Paused Anime" });
    expect(screen.getByRole("link", { name: "Silenced Drama" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Muted only/i })).toHaveAttribute("aria-pressed", "false");
  });

  it("maintains 1:1 en/tr localization key parity for shows.json including PROD-004 keys", () => {
    const flattenKeys = (obj: Record<string, unknown>, prefix = ""): string[] =>
      Object.entries(obj)
        .flatMap(([k, v]) => {
          const key = prefix ? `${prefix}.${k}` : k;
          return v && typeof v === "object" && !Array.isArray(v)
            ? flattenKeys(v as Record<string, unknown>, key)
            : [key];
        })
        .sort();

    const enKeys = flattenKeys(enShows as Record<string, unknown>);
    const trKeys = flattenKeys(trShows as Record<string, unknown>);
    expect(trKeys).toEqual(enKeys);
    expect(enKeys).toContain("filterMuted");
    expect(enKeys).toContain("alertsPausedBadge");
  });
});
