import { afterEach, describe, expect, it, vi } from "vitest";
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
import type { Paged, TrackingStatus, UserProfileDto, UserShowDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "55555555-5555-5555-5555-555555555555",
    email: "prod010@example.com",
    displayName: "Prod010Tester",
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

function makeWatchlistEntry(overrides: {
  id: string;
  title: string;
  trackingStatus?: TrackingStatus;
  watchedCount?: number;
  totalEpisodes?: number;
  notificationsMuted?: boolean;
}): UserShowDto {
  return {
    show: {
      id: overrides.id,
      sourceKey: `tvmaze:${overrides.id}`,
      title: overrides.title,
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
    addedAt: "2026-11-20T10:00:00Z",
    isFavorite: false,
    trackingStatus: overrides.trackingStatus ?? "watching",
    nextRelease: null,
    watchedCount: overrides.watchedCount ?? 3,
    totalEpisodes: overrides.totalEpisodes ?? 10,
    notificationsMuted: overrides.notificationsMuted ?? false,
  };
}

function renderMyShows(extraHandlers: Parameters<typeof server.use> = [], lang: "en" | "tr" = "en") {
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

  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });
  const rendered = render(
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={["/my-shows"]}>
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
  return { ...rendered, queryClient };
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

describe("PROD-010 — MyShowsPage inline tracking status selector & progress bar", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("updates trackingStatus inline, disables only the active card while pending, toggles Alerts paused badge, and invalidates canonical query keys", async () => {
    let statusA: TrackingStatus = "watching";
    const statusB: TrackingStatus = "watching";
    const putPayloads: Array<{ showId: string; body: { trackingStatus?: TrackingStatus } }> = [];
    let resolvePut!: () => void;

    const makeResp = (): Paged<UserShowDto> => ({
      items: [
        makeWatchlistEntry({
          id: "show-a",
          title: "Signal Echoes",
          trackingStatus: statusA,
          watchedCount: 4,
          totalEpisodes: 8,
          notificationsMuted: false,
        }),
        makeWatchlistEntry({
          id: "show-b",
          title: "Silent Orbit",
          trackingStatus: statusB,
          watchedCount: 2,
          totalEpisodes: 10,
          notificationsMuted: true,
        }),
      ],
      page: 1,
      pageSize: 20,
      totalCount: 2,
      totalPages: 1,
    });

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(makeResp())),
      http.put(`${BASE}/api/users/me/shows/:id`, async ({ params, request }) => {
        const showId = String(params.id);
        const body = (await request.json()) as { trackingStatus?: TrackingStatus };
        putPayloads.push({ showId, body });

        if (showId === "show-a" && body.trackingStatus === "paused") {
          await new Promise<void>((resolve) => {
            resolvePut = resolve;
          });
        }
        if (showId === "show-a" && body.trackingStatus) {
          statusA = body.trackingStatus;
        }
        return HttpResponse.json(makeResp().items.find((item) => item.show.id === showId));
      }),
    ];

    const user = userEvent.setup();
    const { queryClient } = renderMyShows(handlers, "en");
    const invalidateSpy = vi.spyOn(queryClient, "invalidateQueries");

    const selectA = (await screen.findByLabelText("Tracking status for Signal Echoes")) as HTMLSelectElement;
    const selectB = screen.getByLabelText("Tracking status for Silent Orbit") as HTMLSelectElement;

    expect(selectA.value).toBe("watching");
    expect(screen.queryByText("Alerts paused")).toBeNull();
    // Muted badge is visible on show-b (muted overrides alerts paused).
    expect(screen.getByText("Muted")).toBeInTheDocument();

    // Switch show-a to "paused" — while pending, only selectA is disabled and optimistic update shows Alerts paused.
    await user.selectOptions(selectA, "paused");

    await waitFor(() => {
      expect(selectA).toBeDisabled();
    });
    expect(selectB).not.toBeDisabled();
    expect(selectA.value).toBe("paused");
    expect(screen.getByText("Alerts paused")).toBeInTheDocument();

    resolvePut();

    await waitFor(() => {
      expect(selectA).not.toBeDisabled();
    });
    expect(putPayloads).toEqual([{ showId: "show-a", body: { trackingStatus: "paused" } }]);
    expect(selectA.value).toBe("paused");
    expect(screen.getByText("Alerts paused")).toBeInTheDocument();

    // Verify all canonical query keys were invalidated.
    const invalidatedKeys = invalidateSpy.mock.calls.map((call) => call[0]?.queryKey);
    expect(invalidatedKeys).toContainEqual(["watchlist"]);
    expect(invalidatedKeys).toContainEqual(["shows", "detail", "show-a"]);
    expect(invalidatedKeys).toContainEqual(["progress", "up-next"]);
    expect(invalidatedKeys).toContainEqual(["calendar"]);
    expect(invalidatedKeys).toContainEqual(["users", "stats"]);
    expect(invalidatedKeys).toContainEqual(["notifications", "upcoming"]);

    // Switch show-a back to "watching" — Alerts paused badge disappears.
    await user.selectOptions(selectA, "watching");
    await waitFor(() => {
      expect(selectA.value).toBe("watching");
      expect(screen.queryByText("Alerts paused")).toBeNull();
    });
    expect(putPayloads).toHaveLength(2);
    expect(putPayloads[1]).toEqual({ showId: "show-a", body: { trackingStatus: "watching" } });
  });

  it("rolls back optimistic trackingStatus and re-enables select when PUT fails with HTTP 500", async () => {
    let resolvePut!: () => void;

    const resp: Paged<UserShowDto> = {
      items: [
        makeWatchlistEntry({
          id: "show-err",
          title: "Broken Transmission",
          trackingStatus: "watching",
          watchedCount: 1,
          totalEpisodes: 6,
          notificationsMuted: false,
        }),
      ],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
    };

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(resp)),
      http.put(`${BASE}/api/users/me/shows/show-err`, async () => {
        await new Promise<void>((resolve) => {
          resolvePut = resolve;
        });
        return HttpResponse.json({ title: "Internal Server Error", status: 500 }, { status: 500 });
      }),
    ];

    const user = userEvent.setup();
    renderMyShows(handlers, "en");

    const select = (await screen.findByLabelText(
      "Tracking status for Broken Transmission",
    )) as HTMLSelectElement;
    expect(select.value).toBe("watching");

    await user.selectOptions(select, "dropped");

    await waitFor(() => {
      expect(select).toBeDisabled();
    });
    // Optimistically updated while in flight.
    expect(select.value).toBe("dropped");

    resolvePut();

    await waitFor(() => {
      expect(select).not.toBeDisabled();
    });
    // Rolled back to server-confirmed "watching" with no stale Alerts paused badge.
    expect(select.value).toBe("watching");
    expect(screen.queryByText("Alerts paused")).toBeNull();
  });

  it("preserves a concurrent card update when another card's PUT fails", async () => {
    let statusB: TrackingStatus = "watching";
    let resolveFailA!: () => void;

    const makeResp = (): Paged<UserShowDto> => ({
      items: [
        makeWatchlistEntry({
          id: "show-fail-a",
          title: "Unstable Signal",
          trackingStatus: "watching",
        }),
        makeWatchlistEntry({
          id: "show-ok-b",
          title: "Steady Signal",
          trackingStatus: statusB,
        }),
      ],
      page: 1,
      pageSize: 20,
      totalCount: 2,
      totalPages: 1,
    });

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(makeResp())),
      http.put(`${BASE}/api/users/me/shows/show-fail-a`, async () => {
        await new Promise<void>((resolve) => {
          resolveFailA = resolve;
        });
        return HttpResponse.json({ title: "Internal Server Error", status: 500 }, { status: 500 });
      }),
      http.put(`${BASE}/api/users/me/shows/show-ok-b`, async ({ request }) => {
        const body = (await request.json()) as { trackingStatus?: TrackingStatus };
        if (body.trackingStatus) statusB = body.trackingStatus;
        return HttpResponse.json(makeResp().items[1]);
      }),
    ];

    const user = userEvent.setup();
    renderMyShows(handlers, "en");

    const selectA = (await screen.findByLabelText(
      "Tracking status for Unstable Signal",
    )) as HTMLSelectElement;
    const selectB = screen.getByLabelText("Tracking status for Steady Signal") as HTMLSelectElement;

    // Start A (stays in flight) then update B (succeeds immediately).
    await user.selectOptions(selectA, "dropped");
    await waitFor(() => {
      expect(selectA).toBeDisabled();
    });

    await user.selectOptions(selectB, "completed");
    await waitFor(() => {
      expect(selectB.value).toBe("completed");
      expect(selectB).not.toBeDisabled();
    });

    // Now fail A; A rolls back to "watching" without clobbering B's "completed" status.
    resolveFailA();
    await waitFor(() => {
      expect(selectA).not.toBeDisabled();
    });
    expect(selectA.value).toBe("watching");
    expect(selectB.value).toBe("completed");
  });

  it("renders accessible progressbar with clamping, completion styling, and omits it when totalEpisodes is 0", async () => {
    const resp: Paged<UserShowDto> = {
      items: [
        makeWatchlistEntry({
          id: "show-partial",
          title: "Partial Series",
          watchedCount: 3,
          totalEpisodes: 10,
        }),
        makeWatchlistEntry({
          id: "show-almost",
          title: "Long Running Anime",
          watchedCount: 996,
          totalEpisodes: 1000,
        }),
        makeWatchlistEntry({
          id: "show-clamped",
          title: "Overwatched Series",
          watchedCount: 12,
          totalEpisodes: 10,
        }),
        makeWatchlistEntry({
          id: "show-zero",
          title: "Upcoming Pilot",
          watchedCount: 0,
          totalEpisodes: 0,
        }),
      ],
      page: 1,
      pageSize: 20,
      totalCount: 4,
      totalPages: 1,
    };

    renderMyShows([http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(resp))], "en");

    const partialBar = await screen.findByRole("progressbar", { name: "Watch progress for Partial Series" });
    expect(partialBar).toHaveAttribute("aria-valuemin", "0");
    expect(partialBar).toHaveAttribute("aria-valuemax", "10");
    expect(partialBar).toHaveAttribute("aria-valuenow", "3");
    expect(partialBar).toHaveAttribute("aria-valuetext", "3 / 10 episodes watched");
    const partialFill = partialBar.firstElementChild as HTMLElement;
    expect(partialFill.style.width).toBe("30%");
    expect(partialFill.className).toContain("bg-violet-500");

    // 996 / 1000 rounds to 100% width but must remain violet until all episodes are watched.
    const almostBar = screen.getByRole("progressbar", { name: "Watch progress for Long Running Anime" });
    expect(almostBar).toHaveAttribute("aria-valuenow", "996");
    expect(almostBar).toHaveAttribute("aria-valuemax", "1000");
    const almostFill = almostBar.firstElementChild as HTMLElement;
    expect(almostFill.className).toContain("bg-violet-500");
    expect(almostFill.className).not.toContain("bg-emerald-500");

    const clampedBar = screen.getByRole("progressbar", { name: "Watch progress for Overwatched Series" });
    expect(clampedBar).toHaveAttribute("aria-valuemin", "0");
    expect(clampedBar).toHaveAttribute("aria-valuemax", "10");
    expect(clampedBar).toHaveAttribute("aria-valuenow", "10");
    expect(clampedBar).toHaveAttribute("aria-valuetext", "12 / 10 episodes watched");
    const clampedFill = clampedBar.firstElementChild as HTMLElement;
    expect(clampedFill.style.width).toBe("100%");
    expect(clampedFill.className).toContain("bg-emerald-500");

    // Zero totalEpisodes must omit role="progressbar" while keeping progressLabel text.
    expect(screen.queryByRole("progressbar", { name: "Watch progress for Upcoming Pilot" })).toBeNull();
    expect(screen.getByText("0 / 0 episodes watched")).toBeInTheDocument();
  });

  it("maintains en/tr shows locale key parity and renders Turkish inline status & progressbar", async () => {
    expect(collectKeys(enShows)).toEqual(collectKeys(trShows));

    let currentStatus: TrackingStatus = "watching";
    const makeResp = (): Paged<UserShowDto> => ({
      items: [
        makeWatchlistEntry({
          id: "show-tr",
          title: "Gece Sinyali",
          trackingStatus: currentStatus,
          watchedCount: 5,
          totalEpisodes: 10,
        }),
      ],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
    });

    const handlers = [
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(makeResp())),
      http.put(`${BASE}/api/users/me/shows/show-tr`, async ({ request }) => {
        const body = (await request.json()) as { trackingStatus?: TrackingStatus };
        if (body.trackingStatus) currentStatus = body.trackingStatus;
        return HttpResponse.json(makeResp().items[0]);
      }),
    ];

    const user = userEvent.setup();
    renderMyShows(handlers, "tr");

    const trSelect = (await screen.findByLabelText("Gece Sinyali için takip durumu")) as HTMLSelectElement;
    expect(trSelect.value).toBe("watching");

    const trBar = screen.getByRole("progressbar", { name: "Gece Sinyali izleme ilerlemesi" });
    expect(trBar).toHaveAttribute("aria-valuetext", "5 / 10 bölüm izlendi");

    await user.selectOptions(trSelect, "completed");
    await waitFor(() => {
      expect(trSelect.value).toBe("completed");
      expect(screen.getByText("Uyarılar duraklatıldı")).toBeInTheDocument();
    });
  });
});
