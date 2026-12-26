import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { useUpdateUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { api, getLocalDateKeyInTimeZone } from "@/lib/utils";
import enCalendar from "@/locales/en/calendar.json";
import trCalendar from "@/locales/tr/calendar.json";
import { server } from "./setup";
import type {
  CalendarItemDto,
  PlatformDto,
  RegionDto,
  UserProfileDto,
  UserStreamingServiceDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

const NETFLIX: PlatformDto = {
  id: "plat-netflix",
  name: "Netflix",
  logoUrl: null,
  websiteUrl: "https://www.netflix.com",
  tmdbProviderId: 8,
};

const TRT_NET: PlatformDto = {
  id: "plat-trt",
  name: "TRT",
  logoUrl: null,
  websiteUrl: null,
  tmdbProviderId: null,
};

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
];

function collectKeys(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [k, v] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      keys.push(...collectKeys(v as Record<string, unknown>, full));
    } else {
      keys.push(full);
    }
  }
  return keys.sort();
}

function makeProfile(language: "en" | "tr" = "en", primaryCountry = "US"): UserProfileDto {
  return {
    id: "user-prod018-t3-cal",
    email: "t3cal@example.com",
    displayName: "CalendarTester",
    createdAt: "2026-12-26T10:00:00Z",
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

function makeSaved(overrides: Partial<UserStreamingServiceDto>): UserStreamingServiceDto {
  return {
    platformKey: "tmdb:8",
    streamingPlatformId: null,
    tmdbProviderId: 8,
    displayName: "Netflix",
    logoPath: null,
    websiteUrl: null,
    createdAt: "2026-12-26T10:00:00Z",
    ...overrides,
  };
}

function makeCalendarItem(overrides: Partial<CalendarItemDto> = {}): CalendarItemDto {
  const todayKey = getLocalDateKeyInTimeZone(new Date(), "UTC");
  return {
    releaseId: "rel-prod018-1",
    episodeId: "ep-prod018-1",
    showId: "show-prod018-1",
    showTitle: "Horizon Signal",
    showType: "tv",
    posterUrl: null,
    seasonNumber: 1,
    episodeNumber: 3,
    episodeName: "Echoes",
    scheduledAtUtc: `${todayKey}T20:00:00Z`,
    isTimeKnown: true,
    countryCode: "TR",
    isRegionalMatch: true,
    status: "scheduled",
    confidence: "high",
    source: "tvmaze",
    network: "TRT",
    platform: TRT_NET,
    isFollowed: true,
    isWatched: true,
    lastVerifiedAt: `${todayKey}T12:00:00Z`,
    isDemo: false,
    ...overrides,
  };
}

function LocationProbe() {
  const loc = useLocation();
  return <div data-testid="location-probe">{`${loc.pathname}${loc.search}`}</div>;
}

function ServicesUpdaterButton({ platformKeys }: { platformKeys: string[] }) {
  const mutation = useUpdateUserStreamingServices();
  return (
    <button
      type="button"
      data-testid="save-services-trigger"
      onClick={() => void mutation.mutateAsync({ platformKeys })}
    >
      Trigger Save
    </button>
  );
}

function renderCalendar(
  initialEntry: string,
  handlers: Parameters<typeof server.use> = [],
  options: { lang?: "en" | "tr"; primaryCountry?: string; includeUpdater?: string[] } = {},
) {
  const lang = options.lang ?? "en";
  const primaryCountry = options.primaryCountry ?? "US";
  setAppLanguage(lang);
  api.setAccessToken("prod018-t3-cal-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang, primaryCountry))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([NETFLIX, TRT_NET])),
    ...handlers,
  );

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={[initialEntry]}>
            <LocationProbe />
            {options.includeUpdater && <ServicesUpdaterButton platformKeys={options.includeUpdater} />}
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("PROD-018 T3 — Calendar My Services integration", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("composes myServices and platform independently with AND semantics, persists URL across views/dates, and preserves release-platform metadata", async () => {
    const user = userEvent.setup();
    const seenUrls: string[] = [];

    renderCalendar("/calendar?view=agenda&country=TR", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
            makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
          ],
        }),
      ),
      http.get(`${BASE}/api/calendar`, ({ request }) => {
        const url = new URL(request.url);
        seenUrls.push(url.search);
        return HttpResponse.json({
          country: "TR",
          timeZone: "UTC",
          from: url.searchParams.get("from") ?? "2026-12-01",
          to: url.searchParams.get("to") ?? "2026-12-31",
          items: [makeCalendarItem()],
        });
      }),
    ]);

    const toggle = await screen.findByTestId("calendar-my-services-toggle");
    expect(toggle).toHaveTextContent("My Services (2)");
    expect(toggle).toHaveAttribute("aria-pressed", "false");

    // 1. Select release-level platform (TRT)
    const platformSelect = screen.getByRole("combobox", { name: "Platform" });
    await within(platformSelect).findByRole("option", { name: "TRT" });
    await user.selectOptions(platformSelect, "plat-trt");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent("platform=plat-trt");
    });

    // 2. Enable My Services -> does NOT clear platform! Both sent together to backend.
    await user.click(toggle);
    await waitFor(() => {
      const text = screen.getByTestId("location-probe").textContent ?? "";
      expect(text).toContain("platform=plat-trt");
      expect(text).toContain("myServices=1");
    });
    expect(seenUrls.some((s) => s.includes("platform=plat-trt") && s.includes("myServices=true"))).toBe(true);

    // Release-level platform/network metadata and watched badge are unchanged
    const horizonLink = await screen.findByRole("link", { name: "Horizon Signal" });
    const releaseCard = horizonLink.closest("div.rounded-2xl") as HTMLElement;
    expect(within(releaseCard).getByText(/TRT/)).toBeInTheDocument();
    expect(within(releaseCard).getAllByText("Watched").length).toBeGreaterThanOrEqual(1);

    // 3. Switch view to Month & navigate Next -> both filters persist!
    await user.click(screen.getByRole("button", { name: "Month" }));
    await waitFor(() => {
      const text = screen.getByTestId("location-probe").textContent ?? "";
      expect(text).not.toContain("view=agenda");
      expect(text).toContain("platform=plat-trt");
      expect(text).toContain("myServices=1");
    });
    expect(await screen.findByTestId("calendar-chip-watched-icon")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Next" }));
    await waitFor(() => {
      const text = screen.getByTestId("location-probe").textContent ?? "";
      expect(text).toContain("date=");
      expect(text).toContain("platform=plat-trt");
      expect(text).toContain("myServices=1");
    });

    // 4. Reset filters clears both myServices and platform while preserving date
    await user.click(screen.getByRole("button", { name: "Reset filters" }));
    await waitFor(() => {
      const text = screen.getByTestId("location-probe").textContent ?? "";
      expect(text).not.toContain("platform=");
      expect(text).not.toContain("myServices=");
      expect(text).toContain("date=");
    });
  });

  it("restores myServices=1 from direct URL, preserves it on country change, and renders honest empty states", async () => {
    const user = userEvent.setup();

    renderCalendar("/calendar?view=agenda&country=TR&platform=plat-trt&myServices=1", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
        }),
      ),
      http.get(`${BASE}/api/calendar`, ({ request }) => {
        const url = new URL(request.url);
        return HttpResponse.json({
          country: url.searchParams.get("country") ?? "US",
          timeZone: "UTC",
          from: "2026-12-01",
          to: "2026-12-31",
          items: [],
        });
      }),
    ]);

    expect(await screen.findByTestId("calendar-my-services-toggle")).toHaveAttribute("aria-pressed", "true");
    expect(
      await screen.findByText(
        "No releases match your saved streaming services (show-level subscription availability in Türkiye) for this period.",
      ),
    ).toBeInTheDocument();

    // Switch country TR -> US: stale platform cleared, myServices=1 preserved!
    await user.selectOptions(screen.getByRole("combobox", { name: "Region" }), "US");
    await waitFor(() => {
      const text = screen.getByTestId("location-probe").textContent ?? "";
      expect(text).not.toContain("platform=");
      expect(text).toContain("myServices=1");
    });

    // Month view empty notice renders cleanly above grid
    await user.click(screen.getByRole("button", { name: "Month" }));
    expect(await screen.findByTestId("calendar-grid-my-services-empty")).toBeInTheDocument();
  });

  it("invalidates calendar range queries on saved-services mutation without touching unrelated calendar.today cache", async () => {
    const user = userEvent.setup();
    let calendarRangeFetches = 0;

    const { qc } = renderCalendar(
      "/calendar?myServices=1",
      [
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
          }),
        ),
        http.put(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
        http.get(`${BASE}/api/calendar`, () => {
          calendarRangeFetches += 1;
          return HttpResponse.json({
            country: "US",
            timeZone: "UTC",
            from: "2026-12-01",
            to: "2026-12-31",
            items: [],
          });
        }),
      ],
      { includeUpdater: [] },
    );

    await waitFor(() => expect(calendarRangeFetches).toBeGreaterThanOrEqual(1));
    qc.setQueryData(["calendar", "today"], [makeCalendarItem()]);
    const todayStateBefore = qc.getQueryState(["calendar", "today"]);

    const fetchesBefore = calendarRangeFetches;
    await act(async () => {
      await user.click(screen.getByTestId("save-services-trigger"));
    });

    await waitFor(() => {
      expect(calendarRangeFetches).toBeGreaterThan(fetchesBefore);
    });
    expect(qc.getQueryState(["calendar", "today"])?.isInvalidated).toBe(false);
    expect(qc.getQueryState(["calendar", "today"])?.dataUpdatedAt).toBe(todayStateBefore?.dataUpdatedAt);
  });

  it("handles 0 saved services CTA and error retry cleanly", async () => {
    const user = userEvent.setup();
    let fail = true;

    renderCalendar("/calendar", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        fail ? HttpResponse.json({ title: "Error" }, { status: 500 }) : HttpResponse.json({ items: [] }),
      ),
      http.get(`${BASE}/api/calendar`, () =>
        HttpResponse.json({
          country: "US",
          timeZone: "UTC",
          from: "2026-12-01",
          to: "2026-12-31",
          items: [],
        }),
      ),
    ]);

    const err = await screen.findByTestId("calendar-my-services-error");
    fail = false;
    await user.click(within(err).getByRole("button", { name: "Retry" }));
    const cta = await screen.findByTestId("calendar-my-services-empty-cta");
    expect(cta).toHaveAttribute("href", "/settings#streaming-services");
  });

  it("maintains strict EN/TR calendar.json parity and renders Turkish copy", async () => {
    expect(collectKeys(enCalendar as Record<string, unknown>)).toEqual(
      collectKeys(trCalendar as Record<string, unknown>),
    );

    renderCalendar(
      "/calendar?view=agenda&country=TR&myServices=1",
      [
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
          }),
        ),
        http.get(`${BASE}/api/calendar`, () =>
          HttpResponse.json({
            country: "TR",
            timeZone: "UTC",
            from: "2026-12-01",
            to: "2026-12-31",
            items: [],
          }),
        ),
      ],
      { lang: "tr", primaryCountry: "TR" },
    );

    await waitFor(() => {
      expect(screen.getByTestId("calendar-my-services-toggle")).toHaveTextContent("Hizmetlerim (1)");
    });
    expect(
      await screen.findByText(
        "Bu dönemde Türkiye bölgesindeki kayıtlı yayın hizmetlerinize (yapım düzeyinde abonelik erişimi) uyan bölüm yayını bulunmuyor.",
      ),
    ).toBeInTheDocument();
  });

  it("renders CalendarPage normally without crashing if streaming-services returns a malformed payload", async () => {
    renderCalendar("/calendar", [
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar`, () =>
        HttpResponse.json({
          country: "US",
          timeZone: "UTC",
          from: "2026-12-01",
          to: "2026-12-31",
          items: [makeCalendarItem()],
        }),
      ),
    ]);

    expect(await screen.findByRole("grid")).toBeInTheDocument();
    const cta = await screen.findByTestId("calendar-my-services-empty-cta");
    expect(cta).toHaveAttribute("href", "/settings#streaming-services");
  });
});
