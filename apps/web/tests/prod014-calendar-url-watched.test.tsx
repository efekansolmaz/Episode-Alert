import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { addDays, addMonths, format } from "date-fns";
import type { CalendarItemDto, ShowDetailDto, UserProfileDto } from "@episodealert/shared-types";
import i18n, { setAppLanguage } from "@/lib/i18n";
import enCalendar from "@/locales/en/calendar.json";
import trCalendar from "@/locales/tr/calendar.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api, getLocalDateKeyInTimeZone, parseLocalDateKeyToCalendarDate } from "@/lib/utils";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function collectKeyPaths(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [key, value] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${key}` : key;
    if (value && typeof value === "object" && !Array.isArray(value)) {
      keys.push(...collectKeyPaths(value as Record<string, unknown>, full));
    } else {
      keys.push(full);
    }
  }
  return keys.sort();
}

function makeProfile(primaryCountry = "US", language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "prod014-user-1",
    email: "prod014@example.com",
    displayName: "CalendarTester",
    createdAt: "2026-12-01T10:00:00Z",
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

function makeCalendarItem(overrides: Partial<CalendarItemDto> = {}): CalendarItemDto {
  const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
  return {
    releaseId: "rel-prod014-1",
    episodeId: "ep-prod014-1",
    showId: "show-prod014-1",
    showTitle: "Horizon Signal",
    showType: "tv",
    posterUrl: null,
    seasonNumber: 1,
    episodeNumber: 3,
    episodeName: "Echoes",
    scheduledAtUtc: `${todayKey}T20:00:00Z`,
    isTimeKnown: true,
    countryCode: "US",
    isRegionalMatch: true,
    status: "scheduled",
    confidence: "high",
    source: "tvmaze",
    network: "HBO",
    platform: null,
    isFollowed: true,
    isWatched: false,
    lastVerifiedAt: `${todayKey}T12:00:00Z`,
    isDemo: false,
    ...overrides,
  };
}

function makeShowDetail(id: string, title: string): ShowDetailDto {
  return {
    id,
    sourceKey: "tvmaze:9001",
    title,
    originalTitle: null,
    overview: "Test show",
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
    tracking: null,
    nextRelease: null,
    lastSyncedAt: "2026-12-01T10:00:00Z",
    attribution: [],
  };
}

function LocationProbe({
  onChange,
  onNavigate,
}: {
  onChange?: (loc: { pathname: string; search: string }) => void;
  onNavigate?: (nav: ReturnType<typeof useNavigate>) => void;
}) {
  const location = useLocation();
  const navigate = useNavigate();
  onNavigate?.(navigate);
  onChange?.({ pathname: location.pathname, search: location.search });
  return <div data-testid="location-probe" data-pathname={location.pathname} data-search={location.search} />;
}

function renderCalendarApp(
  initialEntries: string[],
  options: {
    profile?: UserProfileDto;
    handlers?: Parameters<typeof server.use>;
    onLocationChange?: (loc: { pathname: string; search: string }) => void;
  } = {},
) {
  api.setAccessToken("prod014-access-token");
  const profile = options.profile ?? makeProfile();
  let navigateFn: ReturnType<typeof useNavigate> | null = null;

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "TR", name: "Türkiye" },
        { code: "GB", name: "United Kingdom" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, ({ request }) => {
      const country = new URL(request.url).searchParams.get("country");
      if (country === "TR") {
        return HttpResponse.json([{ id: "plat-tr-blutv", name: "BluTV", logoUrl: null, websiteUrl: null }]);
      }
      if (country === "GB") {
        return HttpResponse.json([
          { id: "plat-gb-bbc", name: "BBC iPlayer", logoUrl: null, websiteUrl: null },
        ]);
      }
      return HttpResponse.json([{ id: "plat-us-hulu", name: "Hulu", logoUrl: null, websiteUrl: null }]);
    }),
    http.get(`${BASE}/api/calendar`, ({ request }) => {
      const url = new URL(request.url);
      return HttpResponse.json({
        country: url.searchParams.get("country") ?? "US",
        timeZone: url.searchParams.get("timeZone") ?? "UTC",
        from: url.searchParams.get("from") ?? "2026-12-01",
        to: url.searchParams.get("to") ?? "2026-12-31",
        items: [],
      });
    }),
  );

  if (options.handlers && options.handlers.length > 0) {
    server.use(...options.handlers);
  }

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const view = render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          <LocationProbe
            onChange={options.onLocationChange}
            onNavigate={(nav) => {
              navigateFn = nav;
            }}
          />
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );

  return {
    qc,
    ...view,
    getNavigate: () => navigateFn!,
  };
}

afterEach(async () => {
  cleanup();
  if (i18n.language !== "en") {
    await i18n.changeLanguage("en");
  }
});

describe("PROD-014 Task 2 — Calendar URL Integration", () => {
  it("hydrates view, date, and all filter controls from URL params and sends matching API query params", async () => {
    const calendarRequests: URLSearchParams[] = [];

    renderCalendarApp(
      [
        "/calendar?view=agenda&date=2027-01-15&country=TR&type=anime&platform=plat-tr-blutv&status=delayed&followedOnly=false&includeOriginal=false",
      ],
      {
        handlers: [
          http.get(`${BASE}/api/calendar`, ({ request }) => {
            const url = new URL(request.url);
            calendarRequests.push(url.searchParams);
            return HttpResponse.json({
              country: "TR",
              timeZone: "UTC",
              from: "2027-01-01",
              to: "2027-01-31",
              items: [],
            });
          }),
        ],
      },
    );

    const viewGroup = await screen.findByRole("group", { name: "Calendar view" });
    expect(within(viewGroup).getByRole("button", { name: "Agenda" })).toHaveAttribute("aria-pressed", "true");

    await waitFor(() => {
      expect(screen.getByLabelText("Region")).toHaveValue("TR");
      expect(screen.getByLabelText("Content type")).toHaveValue("anime");
      expect(screen.getByLabelText("Platform")).toHaveValue("plat-tr-blutv");
      expect(screen.getByLabelText("Release status")).toHaveValue("delayed");
      expect(screen.getByRole("switch", { name: "Followed shows only" })).toHaveAttribute(
        "aria-checked",
        "false",
      );
      expect(screen.getByRole("switch", { name: "Include original broadcasts" })).toHaveAttribute(
        "aria-checked",
        "false",
      );
    });

    expect(document.getElementById("calendar-period-heading")?.textContent).toMatch(/January 2027/i);

    await waitFor(() => {
      expect(calendarRequests.length).toBe(1);
    });
    const req = calendarRequests[0];
    expect(req.get("country")).toBe("TR");
    expect(req.get("from")).toBe("2027-01-01");
    expect(req.get("to")).toBe("2027-01-31");
    expect(req.get("showType")).toBe("anime");
    expect(req.get("platform")).toBe("plat-tr-blutv");
    expect(req.get("status")).toBe("delayed");
    expect(req.get("followedOnly")).toBe("false");
    expect(req.get("includeOriginal")).toBe("false");
  });

  it("syncs UI view, period navigation, and filter changes to URL and omits default values", async () => {
    const user = userEvent.setup();
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const todayDate = parseLocalDateKeyToCalendarDate(todayKey);
    const nextMonthKey = format(addMonths(todayDate, 1), "yyyy-MM-dd");

    renderCalendarApp(["/calendar"]);

    await screen.findByRole("grid");
    const probe = screen.getByTestId("location-probe");
    expect(probe.getAttribute("data-search")).toBe("");

    // Switch view to Week
    const viewGroup = screen.getByRole("group", { name: "Calendar view" });
    await user.click(within(viewGroup).getByRole("button", { name: "Week" }));
    expect(new URLSearchParams(probe.getAttribute("data-search") ?? "").get("view")).toBe("week");

    // Navigate back to Month, then Next month
    await user.click(within(viewGroup).getByRole("button", { name: "Month" }));
    expect(probe.getAttribute("data-search")).toBe("");

    await user.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => {
      expect(probe.getAttribute("data-search")).toBe(`?date=${nextMonthKey}`);
    });

    // Return to Today (omits date)
    await user.click(screen.getByRole("button", { name: "Today" }));
    await waitFor(() => {
      expect(probe.getAttribute("data-search")).toBe("");
    });

    // Filter updates
    await waitFor(() => expect(screen.getByRole("option", { name: "Hulu" })).toBeInTheDocument());
    await user.selectOptions(screen.getByLabelText("Platform"), "plat-us-hulu");
    await user.selectOptions(screen.getByLabelText("Content type"), "tv");
    await user.selectOptions(screen.getByLabelText("Release status"), "scheduled");
    await user.click(screen.getByRole("switch", { name: "Followed shows only" }));
    await user.click(screen.getByRole("switch", { name: "Include original broadcasts" }));

    const activeParams = new URLSearchParams(probe.getAttribute("data-search") ?? "");
    expect(Object.fromEntries(activeParams.entries())).toEqual({
      type: "tv",
      platform: "plat-us-hulu",
      status: "scheduled",
      followedOnly: "false",
      includeOriginal: "false",
    });

    // Switching country clears platform atomically in the URL
    await user.selectOptions(screen.getByLabelText("Region"), "TR");
    const afterCountryParams = new URLSearchParams(probe.getAttribute("data-search") ?? "");
    expect(afterCountryParams.get("country")).toBe("TR");
    expect(afterCountryParams.get("platform")).toBeNull();

    // Returning every field to its default omits all query params
    await user.selectOptions(screen.getByLabelText("Region"), "US");
    await user.selectOptions(screen.getByLabelText("Content type"), "");
    await user.selectOptions(screen.getByLabelText("Release status"), "");
    await user.click(screen.getByRole("switch", { name: "Followed shows only" }));
    await user.click(screen.getByRole("switch", { name: "Include original broadcasts" }));
    expect(probe.getAttribute("data-search")).toBe("");
  });

  it("supports Browser Back/Forward navigation between calendar states and from Show Detail", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const user = userEvent.setup();
    const { getNavigate } = renderCalendarApp(
      [
        "/calendar?view=week&date=2027-01-11&type=tv",
        "/calendar?view=agenda&date=2027-02-01&country=TR&status=delayed",
      ],
      {
        handlers: [
          http.get(`${BASE}/api/calendar`, ({ request }) => {
            const url = new URL(request.url);
            return HttpResponse.json({
              country: url.searchParams.get("country") ?? "US",
              timeZone: "UTC",
              from: url.searchParams.get("from") ?? todayKey,
              to: url.searchParams.get("to") ?? todayKey,
              items: [makeCalendarItem({ scheduledAtUtc: "2027-02-01T18:00:00Z" })],
            });
          }),
          http.get(`${BASE}/api/shows/:id`, ({ params }) =>
            HttpResponse.json(makeShowDetail(String(params.id), "Horizon Signal")),
          ),
          http.get(`${BASE}/api/shows/:id/seasons`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/shows/:id/releases`, () => HttpResponse.json([])),
          http.get(`${BASE}/api/shows/:id/availability`, () =>
            HttpResponse.json({
              showId: "show-prod014-1",
              countryCode: "TR",
              status: "no_data",
              platforms: [],
              attribution: null,
            }),
          ),
          http.get(`${BASE}/api/shows/:id/recommendations`, () =>
            HttpResponse.json({ showId: "show-prod014-1", items: [], providers: [] }),
          ),
        ],
      },
    );

    const viewGroup = await screen.findByRole("group", { name: "Calendar view" });
    expect(within(viewGroup).getByRole("button", { name: "Agenda" })).toHaveAttribute("aria-pressed", "true");
    await waitFor(() => expect(screen.getByLabelText("Region")).toHaveValue("TR"));
    expect(screen.getByLabelText("Release status")).toHaveValue("delayed");

    // Back to previous calendar history entry
    act(() => {
      void getNavigate()(-1);
    });

    await waitFor(() => {
      expect(within(viewGroup).getByRole("button", { name: "Week" })).toHaveAttribute("aria-pressed", "true");
      expect(screen.getByLabelText("Region")).toHaveValue("US");
      expect(screen.getByLabelText("Content type")).toHaveValue("tv");
      expect(screen.getByLabelText("Release status")).toHaveValue("");
    });
    expect(document.getElementById("calendar-period-heading")?.textContent).toMatch(/January 2027/i);

    // Forward back to agenda entry
    act(() => {
      void getNavigate()(1);
    });

    await waitFor(() => {
      expect(within(viewGroup).getByRole("button", { name: "Agenda" })).toHaveAttribute(
        "aria-pressed",
        "true",
      );
      expect(screen.getByLabelText("Region")).toHaveValue("TR");
      expect(screen.getByLabelText("Release status")).toHaveValue("delayed");
    });

    // Navigate to Show Detail and back
    const showLink = await screen.findByRole("link", { name: "Horizon Signal" });
    await user.click(showLink);
    expect(await screen.findByRole("heading", { name: "Horizon Signal" })).toBeInTheDocument();

    act(() => {
      void getNavigate()(-1);
    });

    const restoredProbe = await screen.findByTestId("location-probe");
    await waitFor(() => {
      expect(restoredProbe.getAttribute("data-pathname")).toBe("/calendar");
      expect(restoredProbe.getAttribute("data-search")).toBe(
        "?view=agenda&date=2027-02-01&country=TR&status=delayed",
      );
    });
  });

  it("rejects unsupported country and platform URL values safely without sending invalid API requests", async () => {
    const calendarCalls: Array<{ country: string | null; platform: string | null }> = [];

    renderCalendarApp(["/calendar?country=ZZ&platform=plat-bogus"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          const url = new URL(request.url);
          calendarCalls.push({
            country: url.searchParams.get("country"),
            platform: url.searchParams.get("platform"),
          });
          return HttpResponse.json({
            country: url.searchParams.get("country") ?? "US",
            timeZone: "UTC",
            from: "2026-12-01",
            to: "2026-12-31",
            items: [],
          });
        }),
      ],
    });

    await screen.findByRole("grid");
    const probe = screen.getByTestId("location-probe");

    await waitFor(() => {
      expect(probe.getAttribute("data-search")).toBe("");
    });
    expect(calendarCalls.length).toBeGreaterThanOrEqual(1);
    expect(calendarCalls.some((c) => c.country === "ZZ" || c.platform === "plat-bogus")).toBe(false);
    expect(screen.getByLabelText("Region")).toHaveValue("US");
    expect(screen.getByLabelText("Platform")).toHaveValue("");

    cleanup();
    calendarCalls.length = 0;

    renderCalendarApp(["/calendar?country=GB&platform=plat-us-hulu"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          const url = new URL(request.url);
          calendarCalls.push({
            country: url.searchParams.get("country"),
            platform: url.searchParams.get("platform"),
          });
          return HttpResponse.json({
            country: url.searchParams.get("country") ?? "GB",
            timeZone: "UTC",
            from: "2026-12-01",
            to: "2026-12-31",
            items: [],
          });
        }),
      ],
    });

    await screen.findByRole("grid");
    const secondProbe = screen.getByTestId("location-probe");

    await waitFor(() => {
      expect(secondProbe.getAttribute("data-search")).toBe("?country=GB");
    });
    expect(calendarCalls.some((c) => c.platform === "plat-us-hulu")).toBe(false);
    expect(calendarCalls).toContainEqual({ country: "GB", platform: null });
  });

  it("preserves valid URL country and platform params while regions and platforms queries are still loading", async () => {
    let resolveRegions: (() => void) | null = null;
    let resolvePlatforms: (() => void) | null = null;
    const calendarCalls: Array<{ country: string | null; platform: string | null }> = [];
    const seenSearches: string[] = [];

    renderCalendarApp(["/calendar?country=TR&platform=plat-tr-blutv"], {
      onLocationChange: ({ search }) => {
        if (seenSearches[seenSearches.length - 1] !== search) {
          seenSearches.push(search);
        }
      },
      handlers: [
        http.get(`${BASE}/api/regions`, async () => {
          await new Promise<void>((resolve) => {
            resolveRegions = resolve;
          });
          return HttpResponse.json([
            { code: "US", name: "United States" },
            { code: "TR", name: "Türkiye" },
          ]);
        }),
        http.get(`${BASE}/api/platforms`, async ({ request }) => {
          const country = new URL(request.url).searchParams.get("country");
          await new Promise<void>((resolve) => {
            resolvePlatforms = resolve;
          });
          if (country === "TR") {
            return HttpResponse.json([
              { id: "plat-tr-blutv", name: "BluTV", logoUrl: null, websiteUrl: null },
            ]);
          }
          return HttpResponse.json([{ id: "plat-us-hulu", name: "Hulu", logoUrl: null, websiteUrl: null }]);
        }),
        http.get(`${BASE}/api/calendar`, ({ request }) => {
          const url = new URL(request.url);
          calendarCalls.push({
            country: url.searchParams.get("country"),
            platform: url.searchParams.get("platform"),
          });
          return HttpResponse.json({
            country: "TR",
            timeZone: "UTC",
            from: "2026-12-01",
            to: "2026-12-31",
            items: [],
          });
        }),
      ],
    });

    await waitFor(() => expect(resolveRegions).not.toBeNull());
    expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(
      "?country=TR&platform=plat-tr-blutv",
    );
    expect(calendarCalls).toHaveLength(0);

    resolveRegions!();
    await waitFor(() => expect(resolvePlatforms).not.toBeNull());
    expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(
      "?country=TR&platform=plat-tr-blutv",
    );
    expect(calendarCalls).toHaveLength(0);

    resolvePlatforms!();
    await screen.findByRole("grid");
    await waitFor(() => {
      expect(calendarCalls).toContainEqual({ country: "TR", platform: "plat-tr-blutv" });
    });
    expect(seenSearches).toEqual(["?country=TR&platform=plat-tr-blutv"]);
    expect(screen.getByLabelText("Region")).toHaveValue("TR");
    expect(screen.getByLabelText("Platform")).toHaveValue("plat-tr-blutv");
  });

  it("resets only filter fields while preserving view and date, and maintains EN/TR reset labels and key parity", async () => {
    expect(collectKeyPaths(trCalendar)).toEqual(collectKeyPaths(enCalendar));
    expect(enCalendar.resetFilters).toBe("Reset filters");
    expect(trCalendar.resetFilters).toBe("Filtreleri sıfırla");

    const user = userEvent.setup();
    renderCalendarApp([
      "/calendar?view=week&date=2027-02-10&country=TR&type=tv&platform=plat-tr-blutv&status=scheduled&followedOnly=false&includeOriginal=false",
    ]);

    const filtersRegion = await screen.findByRole("region", { name: "Calendar filters" });
    const resetBtn = await within(filtersRegion).findByRole("button", { name: "Reset filters" });
    await user.click(resetBtn);

    const probe = screen.getByTestId("location-probe");
    await waitFor(() => {
      expect(probe.getAttribute("data-search")).toBe("?view=week&date=2027-02-10");
    });
    expect(within(filtersRegion).queryByRole("button", { name: "Reset filters" })).not.toBeInTheDocument();
    expect(
      within(screen.getByRole("group", { name: "Calendar view" })).getByRole("button", { name: "Week" }),
    ).toHaveAttribute("aria-pressed", "true");

    cleanup();

    // Turkish locale label & Agenda empty-state recovery action
    await act(async () => {
      setAppLanguage("tr");
    });
    renderCalendarApp(["/calendar?view=agenda&date=2027-02-10&type=anime"], {
      profile: makeProfile("US", "tr"),
    });

    expect(await screen.findByText(/eşleşen bölüm yayını bulunmuyor/i)).toBeInTheDocument();
    const resetButtons = screen.getAllByRole("button", { name: "Filtreleri sıfırla" });
    expect(resetButtons).toHaveLength(2);
    await user.click(resetButtons[1]);

    await waitFor(() => {
      expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(
        "?view=agenda&date=2027-02-10",
      );
    });
  });

  it("avoids URL churn on in-month arrow navigation and active view clicks, and syncs PageDown date with focus", async () => {
    const baseDateKey = "2025-06-15";
    const baseDate = parseLocalDateKeyToCalendarDate(baseDateKey);
    const plus1Key = format(addDays(baseDate, 1), "yyyy-MM-dd");
    const nextMonthDate = addMonths(addDays(baseDate, 1), 1);
    const nextMonthKey = format(nextMonthDate, "yyyy-MM-dd");
    const initialSearch = `?date=${baseDateKey}`;

    const searchHistory: string[] = [];
    const { container } = renderCalendarApp([`/calendar${initialSearch}`], {
      onLocationChange: ({ search }) => {
        searchHistory.push(search);
      },
    });

    await screen.findByRole("grid");
    const user = userEvent.setup();
    const initialCount = searchHistory.length;

    // Clicking already-active Month button should not rewrite URL
    await user.click(
      within(screen.getByRole("group", { name: "Calendar view" })).getByRole("button", { name: "Month" }),
    );
    expect(searchHistory.length).toBe(initialCount);
    expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(initialSearch);

    // ArrowRight within the same month moves focus without changing URL
    const startCell = container.querySelector(`[data-date="${baseDateKey}"]`) as HTMLElement;
    act(() => {
      startCell.focus();
    });
    await user.keyboard("{ArrowRight}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${plus1Key}"]`)).toHaveFocus();
    });
    expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(initialSearch);
    expect(searchHistory.length).toBe(initialCount);

    // PageDown crosses period, updates URL date, and restores focus to target gridcell
    await user.keyboard("{PageDown}");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(`?date=${nextMonthKey}`);
      expect(container.querySelector(`[data-date="${nextMonthKey}"]`)).toHaveFocus();
    });
  });
});

describe("PROD-014 Task 3 — Watched Episode Indicators", () => {
  it("renders compact watched indicators in Month view without affecting unwatched items or nesting controls", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const watchedItem = makeCalendarItem({
      releaseId: "rel-watched-1",
      episodeId: "ep-watched-1",
      showId: "show-watched-1",
      showTitle: "Watched Show",
      seasonNumber: 1,
      episodeNumber: 3,
      isWatched: true,
      scheduledAtUtc: `${todayKey}T18:00:00Z`,
    });
    const unwatchedItem = makeCalendarItem({
      releaseId: "rel-unwatched-1",
      episodeId: "ep-unwatched-1",
      showId: "show-unwatched-1",
      showTitle: "Unwatched Show",
      seasonNumber: 2,
      episodeNumber: 1,
      isWatched: false,
      scheduledAtUtc: `${todayKey}T21:00:00Z`,
    });

    const { container } = renderCalendarApp(["/calendar"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, () =>
          HttpResponse.json({
            country: "US",
            timeZone: "UTC",
            from: todayKey,
            to: todayKey,
            items: [watchedItem, unwatchedItem],
          }),
        ),
      ],
    });

    const grid = await screen.findByRole("grid");
    const watchedLink = await within(grid).findByRole("link", {
      name: /Watched Show S01E03.*Watched$/i,
    });
    const unwatchedLink = within(grid).getByRole("link", {
      name: /Unwatched Show S02E01/i,
    });

    expect(watchedLink).toHaveAttribute("data-watched", "true");
    expect(within(watchedLink).getByTestId("calendar-chip-watched-icon")).toBeInTheDocument();
    expect(watchedLink.querySelector("button")).toBeNull();

    expect(unwatchedLink).not.toHaveAttribute("data-watched");
    expect(unwatchedLink.getAttribute("aria-label")).not.toMatch(/,\s*watched$/i);
    expect(within(unwatchedLink).queryByTestId("calendar-chip-watched-icon")).not.toBeInTheDocument();

    expect(container.querySelectorAll("a button")).toHaveLength(0);
  });

  it("renders compact watched indicators in Week view and leaves unwatched items unmarked", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const watchedItem = makeCalendarItem({
      releaseId: "rel-week-watched",
      episodeId: "ep-week-watched",
      showId: "show-week-watched",
      showTitle: "Week Watched",
      seasonNumber: 1,
      episodeNumber: 2,
      isWatched: true,
      scheduledAtUtc: `${todayKey}T19:00:00Z`,
    });
    const unwatchedItem = makeCalendarItem({
      releaseId: "rel-week-unwatched",
      episodeId: "ep-week-unwatched",
      showId: "show-week-unwatched",
      showTitle: "Week Unwatched",
      seasonNumber: 1,
      episodeNumber: 4,
      isWatched: false,
      scheduledAtUtc: `${todayKey}T22:00:00Z`,
    });

    renderCalendarApp(["/calendar?view=week"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, () =>
          HttpResponse.json({
            country: "US",
            timeZone: "UTC",
            from: todayKey,
            to: todayKey,
            items: [watchedItem, unwatchedItem],
          }),
        ),
      ],
    });

    const grid = await screen.findByRole("grid");
    const watchedLink = await within(grid).findByRole("link", {
      name: /Week Watched S01E02.*Watched$/i,
    });
    const unwatchedLink = within(grid).getByRole("link", {
      name: /Week Unwatched S01E04/i,
    });

    expect(watchedLink).toHaveAttribute("data-watched", "true");
    expect(within(watchedLink).getByTestId("calendar-chip-watched-icon")).toBeInTheDocument();
    expect(unwatchedLink).not.toHaveAttribute("data-watched");
    expect(unwatchedLink.getAttribute("aria-label")).not.toMatch(/,\s*watched$/i);
    expect(within(unwatchedLink).queryByTestId("calendar-chip-watched-icon")).not.toBeInTheDocument();
  });

  it("localizes watched and unwatched chip accessible labels in EN and TR with calendar.json parity", async () => {
    expect(collectKeyPaths(trCalendar)).toEqual(collectKeyPaths(enCalendar));
    expect(enCalendar.a11y.episodeItem).toContain("{{title}}");
    expect(enCalendar.a11y.episodeItemWatched).toContain("Watched");
    expect(trCalendar.a11y.episodeItem).toContain("{{title}}");
    expect(trCalendar.a11y.episodeItemWatched).toContain("İzlendi");

    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const items = [
      makeCalendarItem({
        releaseId: "rel-loc-watched",
        episodeId: "ep-loc-watched",
        showId: "show-loc-watched",
        showTitle: "Atlas Drift",
        seasonNumber: 1,
        episodeNumber: 3,
        isWatched: true,
        scheduledAtUtc: `${todayKey}T18:00:00Z`,
      }),
      makeCalendarItem({
        releaseId: "rel-loc-unwatched",
        episodeId: "ep-loc-unwatched",
        showId: "show-loc-unwatched",
        showTitle: "Polar Star",
        seasonNumber: 1,
        episodeNumber: 5,
        isWatched: false,
        scheduledAtUtc: `${todayKey}T20:00:00Z`,
      }),
    ];

    await act(async () => {
      setAppLanguage("tr");
    });

    renderCalendarApp(["/calendar"], {
      profile: makeProfile("US", "tr"),
      handlers: [
        http.get(`${BASE}/api/calendar`, () =>
          HttpResponse.json({
            country: "US",
            timeZone: "UTC",
            from: todayKey,
            to: todayKey,
            items,
          }),
        ),
      ],
    });

    const grid = await screen.findByRole("grid");
    const watchedLink = await within(grid).findByRole("link", {
      name: /Atlas Drift S01B03.*İzlendi$/i,
    });
    const unwatchedLink = within(grid).getByRole("link", {
      name: /Polar Star S01B05/i,
    });

    expect(watchedLink).toHaveAttribute("data-watched", "true");
    expect(unwatchedLink).not.toHaveAttribute("data-watched");
    expect(unwatchedLink.getAttribute("aria-label")).not.toMatch(/izlendi/i);
  });

  it("keeps Agenda watched badge/toggle working and updates Month and Week indicators live without reload", async () => {
    const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
    const user = userEvent.setup();
    let isWatched = false;
    let putCalls = 0;
    let deleteCalls = 0;

    renderCalendarApp(["/calendar"], {
      handlers: [
        http.get(`${BASE}/api/calendar`, () =>
          HttpResponse.json({
            country: "US",
            timeZone: "UTC",
            from: todayKey,
            to: todayKey,
            items: [
              makeCalendarItem({
                releaseId: "rel-sync-1",
                episodeId: "ep-sync-1",
                showId: "show-sync-1",
                showTitle: "Live Sync Show",
                seasonNumber: 1,
                episodeNumber: 7,
                isWatched,
                scheduledAtUtc: `${todayKey}T20:00:00Z`,
              }),
            ],
          }),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, ({ params }) => {
          putCalls += 1;
          isWatched = true;
          return HttpResponse.json({
            episodeId: String(params.episodeId),
            showId: "show-sync-1",
            watchedAt: `${todayKey}T21:00:00Z`,
          });
        }),
        http.delete(`${BASE}/api/episodes/:episodeId/progress`, () => {
          deleteCalls += 1;
          isWatched = false;
          return new HttpResponse(null, { status: 204 });
        }),
      ],
    });

    // Initially unwatched in Month view
    let grid = await screen.findByRole("grid");
    const initialLink = await within(grid).findByRole("link", { name: /Live Sync Show S01E07/i });
    expect(initialLink).not.toHaveAttribute("data-watched");

    // Switch to Agenda and mark watched
    const viewGroup = screen.getByRole("group", { name: "Calendar view" });
    await user.click(within(viewGroup).getByRole("button", { name: "Agenda" }));
    const markBtn = await screen.findByRole("button", { name: /Mark watched Live Sync Show S01E07/i });
    expect(markBtn).toHaveAttribute("aria-pressed", "false");
    await user.click(markBtn);

    await waitFor(() => expect(putCalls).toBe(1));
    const unmarkBtn = await screen.findByRole("button", { name: /Unmark watched Live Sync Show S01E07/i });
    expect(unmarkBtn).toHaveAttribute("aria-pressed", "true");
    expect(screen.getAllByText("Watched").length).toBeGreaterThanOrEqual(1);

    // Switch back to Month view -> watched indicator appears without reload
    await user.click(within(viewGroup).getByRole("button", { name: "Month" }));
    grid = await screen.findByRole("grid");
    const monthWatchedLink = await within(grid).findByRole("link", {
      name: /Live Sync Show S01E07.*Watched$/i,
    });
    expect(monthWatchedLink).toHaveAttribute("data-watched", "true");
    expect(within(monthWatchedLink).getByTestId("calendar-chip-watched-icon")).toBeInTheDocument();

    // Switch to Week view -> watched indicator is present
    await user.click(within(viewGroup).getByRole("button", { name: "Week" }));
    grid = await screen.findByRole("grid");
    const weekWatchedLink = await within(grid).findByRole("link", {
      name: /Live Sync Show S01E07.*Watched$/i,
    });
    expect(weekWatchedLink).toHaveAttribute("data-watched", "true");
    expect(within(weekWatchedLink).getByTestId("calendar-chip-watched-icon")).toBeInTheDocument();

    // Switch back to Agenda and unmark -> Month view indicator clears live
    await user.click(within(viewGroup).getByRole("button", { name: "Agenda" }));
    await user.click(await screen.findByRole("button", { name: /Unmark watched Live Sync Show S01E07/i }));
    await waitFor(() => expect(deleteCalls).toBe(1));
    await screen.findByRole("button", { name: /Mark watched Live Sync Show S01E07/i });

    await user.click(within(viewGroup).getByRole("button", { name: "Month" }));
    grid = await screen.findByRole("grid");
    const monthUnwatchedLink = await within(grid).findByRole("link", { name: /Live Sync Show S01E07/i });
    expect(monthUnwatchedLink).not.toHaveAttribute("data-watched");
    expect(monthUnwatchedLink.getAttribute("aria-label")).not.toMatch(/watched/i);
    expect(within(monthUnwatchedLink).queryByTestId("calendar-chip-watched-icon")).not.toBeInTheDocument();
  });

  it("preserves day-cell accessible labels, arrow navigation, and PageDown focus restoration with watched items", async () => {
    const baseDateKey = "2025-06-15";
    const baseDate = parseLocalDateKeyToCalendarDate(baseDateKey);
    const plus1Key = format(addDays(baseDate, 1), "yyyy-MM-dd");
    const nextMonthKey = format(addMonths(addDays(baseDate, 1), 1), "yyyy-MM-dd");
    const initialSearch = `?date=${baseDateKey}`;

    const { container } = renderCalendarApp([`/calendar${initialSearch}`], {
      handlers: [
        http.get(`${BASE}/api/calendar`, () =>
          HttpResponse.json({
            country: "US",
            timeZone: "UTC",
            from: baseDateKey,
            to: baseDateKey,
            items: [
              makeCalendarItem({
                releaseId: "rel-a11y-1",
                episodeId: "ep-a11y-1",
                showId: "show-a11y-1",
                showTitle: "Watched Alpha",
                isWatched: true,
                scheduledAtUtc: `${baseDateKey}T17:00:00Z`,
              }),
              makeCalendarItem({
                releaseId: "rel-a11y-2",
                episodeId: "ep-a11y-2",
                showId: "show-a11y-2",
                showTitle: "Unwatched Beta",
                isWatched: false,
                scheduledAtUtc: `${baseDateKey}T21:00:00Z`,
              }),
            ],
          }),
        ),
      ],
    });

    await screen.findByRole("grid");
    const startCell = container.querySelector(`[data-date="${baseDateKey}"]`) as HTMLElement;
    expect(startCell.getAttribute("aria-label")).toMatch(/2 releases$/);

    const user = userEvent.setup();
    act(() => {
      startCell.focus();
    });
    await user.keyboard("{ArrowRight}");
    await waitFor(() => {
      expect(container.querySelector(`[data-date="${plus1Key}"]`)).toHaveFocus();
    });
    expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(initialSearch);

    await user.keyboard("{PageDown}");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe").getAttribute("data-search")).toBe(`?date=${nextMonthKey}`);
      expect(container.querySelector(`[data-date="${nextMonthKey}"]`)).toHaveFocus();
    });
  });
});
