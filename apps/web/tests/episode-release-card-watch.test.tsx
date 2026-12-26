import { describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { toast, Toaster } from "sonner";
import "@/lib/i18n";
import { AppRoutes } from "@/App";
import { EpisodeReleaseCard } from "@/components/shared";
import { AuthProvider } from "@/lib/auth";
import { api, getLocalDateKeyInTimeZone } from "@/lib/utils";
import { server } from "./setup";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import type { CalendarItemDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "55555555-5555-5555-5555-555555555555",
    email: "watch@example.com",
    displayName: "Alex",
    createdAt: "2026-11-18T10:00:00Z",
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

function makeCalendarItem(overrides: Partial<CalendarItemDto> = {}): CalendarItemDto {
  const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
  return {
    releaseId: "rel-1",
    episodeId: "ep-1",
    showId: "show-1",
    showTitle: "Nebula Drift",
    showType: "tv",
    posterUrl: null,
    seasonNumber: 2,
    episodeNumber: 4,
    episodeName: "Echoes",
    scheduledAtUtc: `${todayKey}T20:00:00Z`,
    isTimeKnown: true,
    countryCode: "US",
    isRegionalMatch: true,
    status: "aired_confirmed",
    confidence: "high",
    source: "tvmaze",
    network: "HBO",
    platform: null,
    isFollowed: true,
    isWatched: false,
    lastVerifiedAt: `${todayKey}T20:30:00Z`,
    isDemo: false,
    ...overrides,
  };
}

function renderApp(initialEntries: string[], handlers: Parameters<typeof server.use> = []) {
  api.setAccessToken("test-access-token");
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/shows`, () =>
      HttpResponse.json({ items: [], page: 1, pageSize: 6, totalCount: 0, totalPages: 0 }),
    ),
    http.get(`${BASE}/api/calendar`, ({ request }) => {
      const url = new URL(request.url);
      return HttpResponse.json({
        countryCode: url.searchParams.get("country") ?? "US",
        timeZone: url.searchParams.get("timeZone") ?? "UTC",
        from: url.searchParams.get("from") ?? "2026-12-01",
        to: url.searchParams.get("to") ?? "2026-12-31",
        items: [],
      });
    }),
  );
  if (handlers.length > 0) {
    server.use(...handlers);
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
        <Toaster />
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("PROD-009 — EpisodeReleaseCard watched badge & quick-watch toggle", () => {
  it("renders Watched badge when item.isWatched is true and omits it when false", () => {
    const unwatchedItem = makeCalendarItem({ isWatched: false });
    const watchedItem = makeCalendarItem({ isWatched: true });

    const { rerender, container } = render(
      <MemoryRouter>
        <EpisodeReleaseCard item={unwatchedItem} timeZone="UTC" lang="en" />
      </MemoryRouter>,
    );

    expect(screen.queryByText("Watched")).not.toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();

    const onToggle = vi.fn();
    rerender(
      <MemoryRouter>
        <EpisodeReleaseCard item={watchedItem} timeZone="UTC" lang="en" onToggleWatched={onToggle} />
      </MemoryRouter>,
    );

    // Badge + button label both show "Watched" when watched; verify toggle button and no nested <a><button>
    expect(screen.getAllByText("Watched").length).toBeGreaterThanOrEqual(1);
    const toggleBtn = screen.getByRole("button", { name: /Unmark watched Nebula Drift S02E04/i });
    expect(toggleBtn).toHaveAttribute("aria-pressed", "true");
    expect(container.querySelectorAll("a button").length).toBe(0);
  });

  it("marks an unwatched episode as watched from Dashboard Today card and updates on refetch", async () => {
    const user = userEvent.setup();
    let watched = false;
    let putCount = 0;

    renderApp(
      ["/"],
      [
        http.get(`${BASE}/api/calendar/today`, () =>
          HttpResponse.json([makeCalendarItem({ isWatched: watched })]),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, ({ params }) => {
          putCount += 1;
          watched = true;
          return HttpResponse.json({
            episodeId: String(params.episodeId),
            showId: "show-1",
            watchedAt: "2026-12-01T21:00:00Z",
          });
        }),
      ],
    );

    const todaySection = await screen.findByRole("region", { name: /Releasing today/i });
    const toggleBtn = await within(todaySection).findByRole("button", {
      name: /Mark watched Nebula Drift S02E04/i,
    });
    expect(toggleBtn).toHaveAttribute("aria-pressed", "false");

    await user.click(toggleBtn);

    await waitFor(() => expect(putCount).toBe(1));
    expect(await screen.findByText(/Marked Nebula Drift S02E04 as watched/i)).toBeInTheDocument();

    const updatedBtn = await within(todaySection).findByRole("button", {
      name: /Unmark watched Nebula Drift S02E04/i,
    });
    expect(updatedBtn).toHaveAttribute("aria-pressed", "true");
  });

  it("unmarks a watched episode from Calendar Agenda card via DELETE and updates UI", async () => {
    const user = userEvent.setup();
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    let watched = true;
    let deleteCount = 0;

    renderApp(
      ["/calendar"],
      [
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          const url = new URL(request.url);
          return HttpResponse.json({
            countryCode: "US",
            timeZone: "UTC",
            from: url.searchParams.get("from") ?? todayKey,
            to: url.searchParams.get("to") ?? todayKey,
            items: [makeCalendarItem({ isWatched: watched })],
          });
        }),
        http.delete(`${BASE}/api/episodes/:episodeId/progress`, () => {
          deleteCount += 1;
          watched = false;
          return new HttpResponse(null, { status: 204 });
        }),
      ],
    );

    const agendaBtn = await screen.findByRole("button", { name: "Agenda" });
    await user.click(agendaBtn);

    const unmarkBtn = await screen.findByRole("button", {
      name: /Unmark watched Nebula Drift S02E04/i,
    });
    expect(unmarkBtn).toHaveAttribute("aria-pressed", "true");

    await user.click(unmarkBtn);

    await waitFor(() => expect(deleteCount).toBe(1));
    expect(await screen.findByText(/Removed watched mark for Nebula Drift S02E04/i)).toBeInTheDocument();

    const updatedBtn = await screen.findByRole("button", {
      name: /Mark watched Nebula Drift S02E04/i,
    });
    expect(updatedBtn).toHaveAttribute("aria-pressed", "false");
  });

  it("ignores rapid double-clicks on the same episode while a watch request is in flight", async () => {
    let putCount = 0;
    let watched = false;
    const gate: { resolve: (() => void) | null } = { resolve: null };

    renderApp(
      ["/"],
      [
        http.get(`${BASE}/api/calendar/upcoming`, () =>
          HttpResponse.json([makeCalendarItem({ isWatched: watched })]),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, async ({ params }) => {
          putCount += 1;
          await new Promise<void>((resolve) => {
            gate.resolve = resolve;
          });
          watched = true;
          return HttpResponse.json({
            episodeId: String(params.episodeId),
            showId: "show-1",
            watchedAt: "2026-12-01T21:00:00Z",
          });
        }),
      ],
    );

    const upcomingSection = await screen.findByRole("region", { name: /Upcoming from your watchlist/i });
    const toggleBtn = await within(upcomingSection).findByRole("button", {
      name: /Mark watched Nebula Drift S02E04/i,
    });

    // Synchronous rapid double-click before React re-renders disabled state
    fireEvent.click(toggleBtn);
    fireEvent.click(toggleBtn);

    await waitFor(() => expect(toggleBtn).toBeDisabled());
    expect(putCount).toBe(1);

    gate.resolve?.();

    const updatedBtn = await within(upcomingSection).findByRole("button", {
      name: /Unmark watched Nebula Drift S02E04/i,
    });
    expect(updatedBtn).not.toBeDisabled();
    expect(putCount).toBe(1);
  });

  it("surfaces error toast on 500 failure and clears pending state so retry succeeds", async () => {
    const user = userEvent.setup();
    let attempt = 0;
    let watched = false;

    renderApp(
      ["/"],
      [
        http.get(`${BASE}/api/calendar/today`, () =>
          HttpResponse.json([makeCalendarItem({ isWatched: watched })]),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, ({ params }) => {
          attempt += 1;
          if (attempt === 1) {
            return HttpResponse.json({ title: "Server error", status: 500 }, { status: 500 });
          }
          watched = true;
          return HttpResponse.json({
            episodeId: String(params.episodeId),
            showId: "show-1",
            watchedAt: "2026-12-01T21:00:00Z",
          });
        }),
      ],
    );

    const todaySection = await screen.findByRole("region", { name: /Releasing today/i });
    const toggleBtn = await within(todaySection).findByRole("button", {
      name: /Mark watched Nebula Drift S02E04/i,
    });

    await user.click(toggleBtn);
    expect(
      await screen.findByText(/Could not update episode progress\. Please try again\./i),
    ).toBeInTheDocument();
    await waitFor(() => expect(toggleBtn).not.toBeDisabled());

    // Retry succeeds
    await user.click(toggleBtn);
    await waitFor(() => expect(attempt).toBe(2));
    expect(
      await within(todaySection).findByRole("button", {
        name: /Unmark watched Nebula Drift S02E04/i,
      }),
    ).toBeInTheDocument();
  });

  it("maintains full en/tr common.json localization key parity including new watch toggle keys", () => {
    const collectKeys = (obj: Record<string, unknown>, prefix = ""): string[] =>
      Object.entries(obj)
        .flatMap(([k, v]) => {
          const path = prefix ? `${prefix}.${k}` : k;
          return v && typeof v === "object" && !Array.isArray(v)
            ? collectKeys(v as Record<string, unknown>, path)
            : [path];
        })
        .sort();

    expect(collectKeys(enCommon)).toEqual(collectKeys(trCommon));
    expect(enCommon.badges.unmarkWatched.trim().length).toBeGreaterThan(0);
    expect(trCommon.badges.unmarkWatched.trim().length).toBeGreaterThan(0);
    expect(enCommon.progress.markedWatched.trim().length).toBeGreaterThan(0);
    expect(trCommon.progress.markedWatched.trim().length).toBeGreaterThan(0);
    expect(enCommon.progress.unmarkedWatched.trim().length).toBeGreaterThan(0);
    expect(trCommon.progress.unmarkedWatched.trim().length).toBeGreaterThan(0);
    expect(enCommon.progress.updateFailed.trim().length).toBeGreaterThan(0);
    expect(trCommon.progress.updateFailed.trim().length).toBeGreaterThan(0);
  });

  it("emits transition confirmation toast on server-confirmed markWatched and invalidates notifications/upcoming, with no transition toast on DELETE 204", async () => {
    const user = userEvent.setup();
    const toastSuccess = vi.spyOn(toast, "success");
    const toastInfo = vi.spyOn(toast, "info");
    let watched = false;

    api.setAccessToken("test-access-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/today`, () =>
        HttpResponse.json([makeCalendarItem({ isWatched: watched })]),
      ),
      http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 6, totalCount: 0, totalPages: 0 }),
      ),
      http.put(`${BASE}/api/episodes/:episodeId/progress`, ({ params }) => {
        watched = true;
        return HttpResponse.json({
          episodeId: String(params.episodeId),
          showId: "show-1",
          watchedAt: "2026-12-26T18:00:00Z",
          previousTrackingStatus: "plan_to_watch",
          currentTrackingStatus: "watching",
          trackingStatusChanged: true,
        });
      }),
      http.delete(`${BASE}/api/episodes/:episodeId/progress`, () => {
        watched = false;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const qc = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");
    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/"]}>
            <AppRoutes />
          </MemoryRouter>
          <Toaster />
        </AuthProvider>
      </QueryClientProvider>,
    );

    const todaySection = await screen.findByRole("region", { name: /Releasing today/i });
    await user.click(
      await within(todaySection).findByRole("button", { name: /Mark watched Nebula Drift S02E04/i }),
    );

    await waitFor(() => {
      expect(toastSuccess).toHaveBeenCalledWith("Marked Nebula Drift S02E04 as watched");
      expect(toastInfo).toHaveBeenCalledWith("Nebula Drift moved to Watching");
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["notifications", "upcoming"] });
    });

    const infoCountBeforeDelete = toastInfo.mock.calls.length;
    await user.click(
      await within(todaySection).findByRole("button", { name: /Unmark watched Nebula Drift S02E04/i }),
    );
    await waitFor(() => {
      expect(toastSuccess).toHaveBeenCalledWith("Removed watched mark for Nebula Drift S02E04");
    });
    expect(toastInfo.mock.calls.length).toBe(infoCountBeforeDelete);
  });
});
