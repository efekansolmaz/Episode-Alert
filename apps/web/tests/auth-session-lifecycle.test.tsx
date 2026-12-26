import { afterEach, describe, expect, it } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { server } from "./setup";
import type { Paged, UserProfileDto, UserShowDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "77777777-7777-7777-7777-777777777777",
    email: "session@example.com",
    displayName: "SessionUser",
    createdAt: "2026-11-20T10:00:00Z",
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
  };
}

function makeWatchlistResponse(): Paged<UserShowDto> {
  return {
    items: [
      {
        show: {
          id: "show-session-1",
          sourceKey: "tvmaze:1",
          title: "Signal Guard",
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
        trackingStatus: "watching",
        nextRelease: null,
        watchedCount: 1,
        totalEpisodes: 10,
        notificationsMuted: false,
      },
    ],
    page: 1,
    pageSize: 20,
    totalCount: 1,
    totalPages: 1,
  };
}

function LocationProbe() {
  const location = useLocation();
  return <div data-testid="current-location">{location.pathname}</div>;
}

describe("TD-016 — Session lifecycle & dead-session cleanup", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("clears auth state, purges auth-scoped QueryClient caches, and redirects to /login when refresh fails mid-session", async () => {
    let failSession = false;
    let refreshCalls = 0;

    api.setAccessToken("valid-session-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 2 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/users/me/shows`, () => HttpResponse.json(makeWatchlistResponse())),
      http.put(`${BASE}/api/users/me/shows/:id`, () => {
        if (failSession) {
          return HttpResponse.json(
            { title: "Unauthorized", status: 401, code: "unauthorized" },
            { status: 401 },
          );
        }
        return HttpResponse.json(makeWatchlistResponse().items[0]);
      }),
      http.post(`${BASE}/api/auth/refresh`, () => {
        refreshCalls++;
        return HttpResponse.json(
          { title: "Unauthorized", status: 401, code: "invalid_refresh_token" },
          { status: 401 },
        );
      }),
    );

    const queryClient = new QueryClient({
      defaultOptions: {
        queries: { retry: false, refetchOnWindowFocus: false },
      },
    });
    // Seed additional auth-scoped cache entries so we prove all auth-scoped data is purged.
    queryClient.setQueryData(["users", "stats"], { totalWatchedEpisodes: 42 });
    queryClient.setQueryData(["users", "recommendations", "77777777-7777-7777-7777-777777777777"], {
      mode: "personalized",
      items: [],
      providers: [],
    });
    queryClient.setQueryData(["progress", "up-next"], [{ showId: "show-session-1" }]);

    const user = userEvent.setup();
    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/my-shows"]}>
            <LocationProbe />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    const statusSelect = await screen.findByLabelText("Tracking status for Signal Guard");
    expect(screen.getByTestId("current-location")).toHaveTextContent("/my-shows");
    await waitFor(() => {
      expect(queryClient.getQueryData(["unread-count"])).toEqual({ count: 2 });
    });
    expect(queryClient.getQueryData(["me"])).toBeDefined();
    expect(queryClient.getQueryData(["users", "stats"])).toBeDefined();

    // Expire server session + refresh token, then trigger an authenticated API mutation.
    failSession = true;
    await user.selectOptions(statusSelect, "paused");

    await waitFor(() => {
      expect(screen.getByTestId("current-location")).toHaveTextContent("/login");
    });

    expect(refreshCalls).toBe(1);
    expect(api.getAccessToken()).toBeNull();
    expect(queryClient.getQueryData(["me"])).toBeUndefined();
    expect(queryClient.getQueryData(["unread-count"])).toBeUndefined();
    expect(queryClient.getQueryData(["watchlist"])).toBeUndefined();
    expect(queryClient.getQueryData(["users", "stats"])).toBeUndefined();
    expect(
      queryClient.getQueryData(["users", "recommendations", "77777777-7777-7777-7777-777777777777"]),
    ).toBeUndefined();
    expect(queryClient.getQueryData(["progress", "up-next"])).toBeUndefined();
    expect(await screen.findByRole("heading", { name: /sign in|welcome back/i })).toBeInTheDocument();
  });

  it("renders public routes (/login and /) cleanly without redirect loops when initial refresh fails with 401", async () => {
    let refreshCalls = 0;
    let meCalls = 0;

    server.use(
      http.post(`${BASE}/api/auth/refresh`, () => {
        refreshCalls++;
        return HttpResponse.json(
          { title: "Unauthorized", status: 401, code: "invalid_refresh_token" },
          { status: 401 },
        );
      }),
      http.get(`${BASE}/api/users/me`, () => {
        meCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
    );

    const loginQueryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    render(
      <QueryClientProvider client={loginQueryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/login"]}>
            <LocationProbe />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByRole("button", { name: /sign in/i })).toBeInTheDocument();
    expect(screen.getByTestId("current-location")).toHaveTextContent("/login");
    expect(refreshCalls).toBe(1);
    expect(meCalls).toBe(0);

    cleanup();

    // Verify public landing route "/" also renders cleanly with no redirect loop.
    const landingQueryClient = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    render(
      <QueryClientProvider client={landingQueryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/"]}>
            <LocationProbe />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByRole("heading", { level: 1 })).toBeInTheDocument();
    expect(screen.getByText(/global tv series & anime release tracker/i)).toBeInTheDocument();
    expect(screen.getByTestId("current-location")).toHaveTextContent("/");
    expect(refreshCalls).toBe(2);
    expect(meCalls).toBe(0);
  });
});
