import { describe, expect, it } from "vitest";
import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { addDays, addMonths, endOfWeek, format, startOfMonth, startOfWeek, subMonths } from "date-fns";
import "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api, getLocalDateKeyInTimeZone, parseLocalDateKeyToCalendarDate } from "@/lib/utils";
import { server } from "./setup";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import enCalendar from "@/locales/en/calendar.json";
import trCalendar from "@/locales/tr/calendar.json";
import type { CalendarItemDto, UpNextItemDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "55555555-5555-5555-5555-555555555555",
    email: "a11y@example.com",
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

function renderApp(
  initialEntries: string[],
  { unreadCount = 3, handlers = [] }: { unreadCount?: number; handlers?: Parameters<typeof server.use> } = {},
) {
  api.setAccessToken("test-access-token");
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: unreadCount })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "TR", name: "Türkiye" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/watchlist`, () =>
      HttpResponse.json({ items: [], page: 1, pageSize: 6, totalCount: 0, hasMore: false }),
    ),
    http.get(`${BASE}/api/calendar`, ({ request }) => {
      const url = new URL(request.url);
      return HttpResponse.json({
        countryCode: url.searchParams.get("country") ?? "US",
        timeZone: url.searchParams.get("timeZone") ?? "UTC",
        from: url.searchParams.get("from") ?? "2026-11-30",
        to: url.searchParams.get("to") ?? "2027-01-03",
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
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("PROD-005 — Calendar & Dashboard Accessibility", () => {
  it("AppShell provides a skip-to-content link, localized nav landmarks, and screen-reader unread count", async () => {
    renderApp(["/"]);

    const skipLink = await screen.findByRole("link", { name: /Skip to main content/i });
    expect(skipLink.getAttribute("href")).toBe("#main-content");

    const main = screen.getByRole("main");
    expect(main.getAttribute("id")).toBe("main-content");
    expect(main.getAttribute("tabindex")).toBe("-1");

    expect(screen.getByRole("navigation", { name: "Main navigation" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Mobile navigation" })).toBeInTheDocument();

    const unreadBadge = await screen.findByTestId("unread-badge");
    expect(unreadBadge.textContent).toContain("3 unread notifications");
  });

  it("AppShell announces singular unread notification phrasing when unreadCount is 1", async () => {
    renderApp(["/"], { unreadCount: 1 });

    const unreadBadge = await screen.findByTestId("unread-badge");
    expect(unreadBadge.textContent).toContain("1 unread notification");
    expect(unreadBadge.textContent).not.toContain("1 unread notifications");
  });

  it("DashboardPage exposes named section landmarks, avoids nested interactive links/buttons, renders alert on error, and supports keyboard mark-watched", async () => {
    const upNextItems: UpNextItemDto[] = [
      {
        showId: "11111111-1111-1111-1111-111111111111",
        showTitle: "Starlight Protocol",
        posterUrl: null,
        showType: "tv",
        episodeId: "ep-101",
        seasonNumber: 1,
        episodeNumber: 4,
        episodeName: "Signal Lost",
        airDate: "2026-11-28",
        scheduledAtUtc: "2026-11-28T20:00:00Z",
        isTimeKnown: true,
        countryCode: "US",
        releaseStatus: "aired_confirmed",
        remainingAiredUnwatchedCount: 2,
        lastWatchedAt: "2026-11-21T20:00:00Z",
      },
    ];
    let markedEpisodeId: string | null = null;

    const { container } = renderApp(["/"], {
      handlers: [
        http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json(upNextItems)),
        http.get(`${BASE}/api/calendar/today`, () => new HttpResponse(null, { status: 500 })),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, ({ params }) => {
          markedEpisodeId = String(params.episodeId);
          return HttpResponse.json({
            episodeId: markedEpisodeId,
            showId: "11111111-1111-1111-1111-111111111111",
            watchedAt: "2026-12-01T12:00:00Z",
          });
        }),
      ],
    });

    // Wait for dashboard sections to render
    expect(await screen.findByRole("region", { name: /Alex/i })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Upcoming from your watchlist/i })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Releasing today/i })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: /Recently added/i })).toBeInTheDocument();

    // No nested <a href><button> interactive markup
    expect(container.querySelectorAll("a button").length).toBe(0);

    // Error state exposes role="alert"
    const todaySection = screen.getByRole("region", { name: /Releasing today/i });
    expect(await within(todaySection).findByRole("alert")).toBeInTheDocument();

    // Up Next mark-watched control is keyboard-activatable
    const user = userEvent.setup();
    const markBtn = await screen.findByRole("button", { name: /Mark watched Starlight Protocol S01E04/i });
    markBtn.focus();
    expect(markBtn).toHaveFocus();
    await user.keyboard("{Enter}");

    await waitFor(() => {
      expect(markedEpisodeId).toBe("ep-101");
    });
  });

  it("CalendarPage exposes ARIA grid semantics, live period heading, view pressed states, and roving-tabIndex keyboard navigation", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const todayDate = parseLocalDateKeyToCalendarDate(todayKey);
    const sampleItem: CalendarItemDto = {
      releaseId: "rel-1",
      episodeId: "ep-1",
      showId: "show-1",
      showTitle: "Chrono Drift",
      showType: "anime",
      posterUrl: null,
      seasonNumber: 2,
      episodeNumber: 5,
      episodeName: "Horizon",
      countryCode: "US",
      scheduledAtUtc: `${todayKey}T18:00:00Z`,
      isTimeKnown: true,
      status: "scheduled",
      confidence: "high",
      source: "anilist",
      isRegionalMatch: true,
      isFollowed: true,
      isWatched: false,
      isDemo: false,
      network: "Crunchyroll",
      platform: null,
      lastVerifiedAt: `${todayKey}T10:00:00Z`,
    };

    const { container } = renderApp(["/calendar"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          const url = new URL(request.url);
          return HttpResponse.json({
            countryCode: "US",
            timeZone: "UTC",
            from: url.searchParams.get("from") ?? todayKey,
            to: url.searchParams.get("to") ?? todayKey,
            items: [sampleItem],
          });
        }),
      ],
    });

    const grid = await screen.findByRole("grid");
    expect(grid.getAttribute("aria-labelledby")).toBe("calendar-period-heading");

    const periodHeading = document.getElementById("calendar-period-heading");
    expect(periodHeading).not.toBeNull();
    expect(periodHeading?.getAttribute("aria-live")).toBe("polite");

    // No nested <a><button> (e.g. Subscribe .ics link)
    expect(container.querySelectorAll("a button").length).toBe(0);
    const icsLink = screen.getByRole("link", { name: /Subscribe \(\.ics\)/i });
    expect(icsLink.getAttribute("href")).toBe("/settings#calendar-feed");

    // View switcher group & aria-pressed
    const viewGroup = screen.getByRole("group", { name: "Calendar view" });
    const monthBtn = within(viewGroup).getByRole("button", { name: "Month" });
    const weekBtn = within(viewGroup).getByRole("button", { name: "Week" });
    const agendaBtn = within(viewGroup).getByRole("button", { name: "Agenda" });
    expect(monthBtn).toHaveAttribute("aria-pressed", "true");
    expect(weekBtn).toHaveAttribute("aria-pressed", "false");
    expect(agendaBtn).toHaveAttribute("aria-pressed", "false");

    // Filters landmark
    expect(screen.getByRole("region", { name: "Calendar filters" })).toBeInTheDocument();

    // Column headers & rows (WAI-ARIA grid hierarchy: every row's direct parent must be grid or rowgroup)
    expect(within(grid).getAllByRole("columnheader")).toHaveLength(7);
    const rows = within(grid).getAllByRole("row");
    expect(rows.length).toBeGreaterThanOrEqual(5);
    for (const row of rows) {
      const parentRole = row.parentElement?.getAttribute("role");
      expect(["grid", "rowgroup"]).toContain(parentRole);
    }

    // Today cell has aria-current="date", tabIndex=0, and singular release phrasing for 1 item
    const todayCell = container.querySelector(`[data-date="${todayKey}"]`) as HTMLElement;
    expect(todayCell).not.toBeNull();
    expect(todayCell).toHaveAttribute("role", "gridcell");
    expect(todayCell).toHaveAttribute("aria-current", "date");
    expect(todayCell).toHaveAttribute("tabindex", "0");
    expect(todayCell.getAttribute("aria-label")).toMatch(/1 release$/);

    // Keyboard navigation: ArrowRight, ArrowLeft, ArrowDown, ArrowUp, Home, End, PageDown, PageUp
    const user = userEvent.setup();
    todayCell.focus();
    expect(todayCell).toHaveFocus();

    const plus1Key = format(addDays(todayDate, 1), "yyyy-MM-dd");
    await user.keyboard("{ArrowRight}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${plus1Key}"]`)).toHaveFocus();
    });

    await user.keyboard("{ArrowLeft}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${todayKey}"]`)).toHaveFocus();
    });

    const plus7Key = format(addDays(todayDate, 7), "yyyy-MM-dd");
    await user.keyboard("{ArrowDown}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${plus7Key}"]`)).toHaveFocus();
    });

    await user.keyboard("{ArrowUp}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${todayKey}"]`)).toHaveFocus();
    });

    const weekStartKey = format(startOfWeek(todayDate, { weekStartsOn: 1 }), "yyyy-MM-dd");
    await user.keyboard("{Home}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${weekStartKey}"]`)).toHaveFocus();
    });

    const weekEndKey = format(endOfWeek(todayDate, { weekStartsOn: 1 }), "yyyy-MM-dd");
    await user.keyboard("{End}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${weekEndKey}"]`)).toHaveFocus();
    });

    // PageDown moves to next month and updates focus to the corresponding date
    const nextMonthDate = addMonths(endOfWeek(todayDate, { weekStartsOn: 1 }), 1);
    const nextMonthKey = format(nextMonthDate, "yyyy-MM-dd");
    await user.keyboard("{PageDown}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${nextMonthKey}"]`)).toHaveFocus();
    });

    // PageUp moves back a month
    const prevMonthKey = format(subMonths(nextMonthDate, 1), "yyyy-MM-dd");
    await user.keyboard("{PageUp}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${prevMonthKey}"]`)).toHaveFocus();
    });
  });

  it("CalendarPage resets pending cell focus when keyboard period navigation errors", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    let requestCount = 0;

    const { container } = renderApp(["/calendar"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          requestCount += 1;
          if (requestCount === 2) {
            return new HttpResponse(null, { status: 500 });
          }
          const url = new URL(request.url);
          return HttpResponse.json({
            countryCode: "US",
            timeZone: "UTC",
            from: url.searchParams.get("from") ?? todayKey,
            to: url.searchParams.get("to") ?? todayKey,
            items: [],
          });
        }),
      ],
    });

    await screen.findByRole("grid");
    const todayCell = container.querySelector(`[data-date="${todayKey}"]`) as HTMLElement;
    const user = userEvent.setup();
    act(() => {
      todayCell.focus();
    });

    await user.keyboard("{PageDown}");
    const alert = await screen.findByRole("alert");
    const retryBtn = within(alert).getByRole("button", { name: /Retry/i });
    await user.click(retryBtn);

    await screen.findByRole("grid");
    expect(document.activeElement?.getAttribute("role")).not.toBe("gridcell");
  });

  it("CalendarPage does not leave stale pending focus when Home is pressed on an in-month Monday", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const todayDate = parseLocalDateKeyToCalendarDate(todayKey);
    const inMonthMondayKey = format(
      startOfWeek(addDays(startOfMonth(todayDate), 6), { weekStartsOn: 1 }),
      "yyyy-MM-dd",
    );

    const { container } = renderApp(["/calendar"]);
    await screen.findByRole("grid");

    const mondayCell = container.querySelector(`[data-date="${inMonthMondayKey}"]`) as HTMLElement;
    const user = userEvent.setup();
    act(() => {
      mondayCell.focus();
    });

    // Pressing Home when already on an in-month Monday is a no-op and must not arm pending focus.
    await user.keyboard("{Home}");
    expect(mondayCell).toHaveFocus();

    // Clicking Next with pointer should keep focus on the Next button rather than stealing it to a gridcell.
    const nextBtn = screen.getByRole("button", { name: /Next/i });
    await user.click(nextBtn);
    await screen.findByRole("grid");
    expect(document.activeElement?.getAttribute("role")).not.toBe("gridcell");
  });

  it("en and tr locale files maintain matching a11y keys for common and calendar", () => {
    expect(Object.keys(trCommon.a11y).sort()).toEqual(Object.keys(enCommon.a11y).sort());
    expect(Object.keys(trCalendar.a11y).sort()).toEqual(Object.keys(enCalendar.a11y).sort());
    for (const val of Object.values(enCommon.a11y)) {
      expect(val.trim().length).toBeGreaterThan(0);
    }
    for (const val of Object.values(trCommon.a11y)) {
      expect(val.trim().length).toBeGreaterThan(0);
    }
    for (const val of Object.values(enCalendar.a11y)) {
      expect(val.trim().length).toBeGreaterThan(0);
    }
    for (const val of Object.values(trCalendar.a11y)) {
      expect(val.trim().length).toBeGreaterThan(0);
    }
  });
});
