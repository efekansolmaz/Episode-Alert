import { describe, expect, it } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { server } from "./setup";
import enDashboard from "@/locales/en/dashboard.json";
import trDashboard from "@/locales/tr/dashboard.json";
import type { CalendarItemDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "55555555-5555-5555-5555-555555555555",
    email: "missed@example.com",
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

function makeMissedItem(overrides: Partial<CalendarItemDto> = {}): CalendarItemDto {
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
    scheduledAtUtc: "2026-12-13T20:00:00Z",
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
    lastVerifiedAt: "2026-12-13T20:30:00Z",
    isDemo: false,
    ...overrides,
  };
}

function renderDashboard(handlers: Parameters<typeof server.use> = []) {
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
        <MemoryRouter initialEntries={["/"]}>
          <AppRoutes />
        </MemoryRouter>
        <Toaster />
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("PROD-007 — Dashboard Missed / Unwatched Recently Aired section", () => {
  it("renders missed episodes, toggles 7d/14d window, and supports inline Mark watched with pending guard", async () => {
    const user = userEvent.setup();
    const recentItem = makeMissedItem();
    const olderItem = makeMissedItem({
      releaseId: "rel-2",
      episodeId: "ep-2",
      showId: "show-2",
      showTitle: "Solaris Zero",
      seasonNumber: 1,
      episodeNumber: 9,
      episodeName: "Horizon",
      scheduledAtUtc: "2026-12-05T19:00:00Z",
    });

    const requestedDays: string[] = [];
    let watchedIds = new Set<string>();
    const markGate: { resolve: (() => void) | null } = { resolve: null };

    renderDashboard([
      http.get(`${BASE}/api/calendar/missed`, ({ request }) => {
        const url = new URL(request.url);
        const days = url.searchParams.get("days") ?? "14";
        requestedDays.push(days);
        const pool = days === "7" ? [recentItem] : [recentItem, olderItem];
        return HttpResponse.json(pool.filter((i) => !watchedIds.has(i.episodeId)));
      }),
      http.put(`${BASE}/api/episodes/:episodeId/progress`, async ({ params }) => {
        await new Promise<void>((resolve) => {
          markGate.resolve = resolve;
        });
        const epId = String(params.episodeId);
        watchedIds = new Set(watchedIds).add(epId);
        return HttpResponse.json({
          episodeId: epId,
          showId: recentItem.showId,
          watchedAt: "2026-12-15T18:00:00Z",
        });
      }),
    ]);

    const heading = await screen.findByRole("heading", { name: /Recently aired & unwatched/i });
    const section = heading.closest("section")!;
    expect(await within(section).findByRole("link", { name: "Nebula Drift" })).toBeInTheDocument();
    expect(within(section).getByRole("link", { name: "Solaris Zero" })).toBeInTheDocument();
    expect(requestedDays).toContain("14");

    // Toggle to Last 7d
    const btn7d = within(section).getByRole("button", { name: "Last 7d" });
    const btn14d = within(section).getByRole("button", { name: "Last 14d" });
    expect(btn14d).toHaveAttribute("aria-pressed", "true");
    expect(btn7d).toHaveAttribute("aria-pressed", "false");

    await user.click(btn7d);
    await waitFor(() =>
      expect(within(section).queryByRole("link", { name: "Solaris Zero" })).not.toBeInTheDocument(),
    );
    expect(within(section).getByRole("link", { name: "Nebula Drift" })).toBeInTheDocument();
    expect(btn7d).toHaveAttribute("aria-pressed", "true");
    expect(requestedDays).toContain("7");

    // Inline Mark watched disables button during flight, then removes item & shows toast
    const markBtn = within(section).getByRole("button", {
      name: /Mark watched Nebula Drift S02E04/i,
    });
    await user.click(markBtn);
    await waitFor(() => expect(markBtn).toBeDisabled());

    markGate.resolve?.();

    await waitFor(() =>
      expect(within(section).queryByRole("link", { name: "Nebula Drift" })).not.toBeInTheDocument(),
    );
    expect(
      await within(section).findByText(/No unwatched episodes aired in the last 7 days/i),
    ).toBeInTheDocument();
    expect(await screen.findByText(/Marked Nebula Drift S02E04 as watched/i)).toBeInTheDocument();
  });

  it("renders error state with retry and recovers cleanly", async () => {
    const user = userEvent.setup();
    let shouldFail = true;

    renderDashboard([
      http.get(`${BASE}/api/calendar/missed`, () => {
        if (shouldFail) {
          return HttpResponse.json({ title: "Server error", status: 500 }, { status: 500 });
        }
        return HttpResponse.json([makeMissedItem()]);
      }),
    ]);

    const heading = await screen.findByRole("heading", { name: /Recently aired & unwatched/i });
    const section = heading.closest("section")!;
    expect(await within(section).findByRole("alert")).toBeInTheDocument();

    shouldFail = false;
    await user.click(within(section).getByRole("button", { name: /Retry/i }));
    expect(await within(section).findByRole("link", { name: "Nebula Drift" })).toBeInTheDocument();
  });

  it("maintains full en/tr dashboard.json localization key parity", () => {
    const collectKeys = (obj: Record<string, unknown>, prefix = ""): string[] =>
      Object.entries(obj)
        .flatMap(([k, v]) => {
          const path = prefix ? `${prefix}.${k}` : k;
          return v && typeof v === "object" && !Array.isArray(v)
            ? collectKeys(v as Record<string, unknown>, path)
            : [path];
        })
        .sort();

    expect(collectKeys(enDashboard)).toEqual(collectKeys(trDashboard));
  });
});
