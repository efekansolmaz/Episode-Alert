import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { PlatformLogo, StreamingPlatformBadge, StreamingPlatformList } from "@/components/StreamingPlatform";
import {
  getPlatformMonogram,
  groupPlatformsByAvailability,
  normalizeAvailabilityType,
  toSafeHttpUrl,
  toSafeLogoUrl,
} from "@/components/streamingPlatformUtils";
import {
  buildRegionSelectOptions,
  normalizeCountryCode,
  parseShowCountryParam,
} from "@/features/shows/showDetailRegionState";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type { PlatformDto, RegionDto, ShowDetailDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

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
    id: "77777777-7777-7777-7777-777777777777",
    email: "platforms@example.com",
    displayName: "PlatformTester",
    createdAt: "2026-11-18T10:00:00Z",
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

function makeShow(id = "show-platforms"): ShowDetailDto {
  return {
    id,
    sourceKey: "tmdb:tv:12345",
    title: "Global Streaming Drama",
    originalTitle: null,
    overview: "Show used for regional platform testing.",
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
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    seasons: [],
    externalIds: [],
    tracking: null,
    nextRelease: null,
    lastSyncedAt: "2026-11-18T10:00:00Z",
    attribution: [],
  };
}

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
  { code: "DE", name: "Germany" },
  { code: "JP", name: "Japan" },
];

const NETFLIX: PlatformDto = {
  id: "p-netflix",
  name: "Netflix",
  logoUrl: "https://image.tmdb.org/t/p/w92/netflix.jpg",
  websiteUrl: "https://www.netflix.com",
};

const TUBI: PlatformDto = {
  id: "p-tubi",
  name: "Tubi",
  logoUrl: null,
  websiteUrl: "https://tubitv.com",
};

const PLUTO: PlatformDto = {
  id: "p-pluto",
  name: "Pluto TV",
  logoUrl: "https://image.tmdb.org/t/p/w92/pluto.jpg",
  websiteUrl: null,
};

const APPLE: PlatformDto = {
  id: "p-apple",
  name: "Apple TV+",
  logoUrl: "https://image.tmdb.org/t/p/w92/apple.jpg",
  websiteUrl: "https://tv.apple.com",
};

const PRIME: PlatformDto = {
  id: "p-prime",
  name: "Prime Video",
  logoUrl: "https://image.tmdb.org/t/p/w92/prime.jpg",
  websiteUrl: "javascript:alert(1)",
};

const CUSTOM: PlatformDto = {
  id: "p-custom",
  name: "Local Cinema",
  logoUrl: "javascript:alert(1)",
  websiteUrl: "https://cinema.example",
};

function LocationProbe() {
  const loc = useLocation();
  return <div data-testid="location-probe">{`${loc.pathname}${loc.search}`}</div>;
}

function renderShowDetail(
  initialEntry: string,
  extraHandlers: Parameters<typeof server.use> = [],
  lang: "en" | "tr" = "en",
  primaryCountry = "US",
) {
  setAppLanguage(lang);
  api.setAccessToken("test-access-token");
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang, primaryCountry))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/shows/show-platforms`, () => HttpResponse.json(makeShow("show-platforms"))),
    http.get(`${BASE}/api/shows/show-platforms/releases`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
  );
  if (extraHandlers.length > 0) {
    server.use(...extraHandlers);
  }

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
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("M5.1-T2 Task 2 — Streaming platform components & helpers", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  it("validates URLs, normalizes availability types, and builds monograms safely", () => {
    expect(toSafeHttpUrl("https://www.netflix.com")).toBe("https://www.netflix.com/");
    expect(toSafeHttpUrl("http://example.com/path")).toBe("http://example.com/path");
    expect(toSafeHttpUrl("javascript:alert(1)")).toBeNull();
    expect(toSafeHttpUrl("data:text/html,<script>")).toBeNull();
    expect(toSafeHttpUrl("   ")).toBeNull();

    expect(toSafeLogoUrl("https://image.tmdb.org/t/p/w92/logo.jpg")).toBe(
      "https://image.tmdb.org/t/p/w92/logo.jpg",
    );
    expect(toSafeLogoUrl("/logos/blutv.png")).toBe("/logos/blutv.png");
    expect(toSafeLogoUrl("//evil.example/logo.png")).toBeNull();
    expect(toSafeLogoUrl("/\\evil.example/logo.png")).toBeNull();
    expect(toSafeLogoUrl("/\t/evil.example/logo.png")).toBeNull();
    expect(toSafeLogoUrl("/\n/evil.example/logo.png")).toBeNull();
    expect(toSafeLogoUrl("/\r/evil.example/logo.png")).toBeNull();
    expect(toSafeLogoUrl("http://example.com/logo.png")).toBeNull();
    expect(toSafeLogoUrl("javascript:alert(1)")).toBeNull();
    expect(toSafeLogoUrl("data:image/svg+xml,<svg/>")).toBeNull();

    expect(normalizeAvailabilityType("flatrate")).toBe("flatrate");
    expect(normalizeAvailabilityType("  RENT  ")).toBe("rent");
    expect(normalizeAvailabilityType("cinema_only")).toBe("other");
    expect(normalizeAvailabilityType("")).toBe("other");
    expect(normalizeAvailabilityType(null)).toBe("other");

    expect(getPlatformMonogram("Netflix")).toBe("N");
    expect(getPlatformMonogram("Apple TV+")).toBe("AT");
    expect(getPlatformMonogram("   ")).toBe("?");
  });

  it("renders logo image with fixed dimensions and resets broken-image fallback when URL changes", () => {
    const { rerender } = render(<PlatformLogo platform={NETFLIX} size="md" />);
    const img = screen.getByRole("img", { name: "Netflix" });
    expect(img).toHaveAttribute("src", NETFLIX.logoUrl);
    expect(img).toHaveAttribute("width", "24");
    expect(img).toHaveAttribute("height", "24");
    expect(img).toHaveAttribute("loading", "lazy");
    expect(img).toHaveAttribute("decoding", "async");
    expect(img).toHaveAttribute("referrerpolicy", "no-referrer");

    fireEvent.error(img);
    expect(screen.queryByRole("img", { name: "Netflix" })).toHaveTextContent("N");

    rerender(
      <PlatformLogo platform={{ name: "Disney+", logoUrl: "https://image.tmdb.org/t/p/w92/d.jpg" }} />,
    );
    expect(screen.getByRole("img", { name: "Disney+" })).toHaveAttribute(
      "src",
      "https://image.tmdb.org/t/p/w92/d.jpg",
    );
  });

  it("falls back to monogram for null or unsafe logo URLs and suppresses unsafe website links", () => {
    render(
      <div>
        <StreamingPlatformBadge platform={CUSTOM} availabilityType="cinema_only" showAvailabilityLabel />
        <StreamingPlatformBadge platform={PRIME} availabilityType="buy" showAvailabilityLabel />
        <StreamingPlatformBadge platform={NETFLIX} linkToWebsite={false} />
      </div>,
    );

    // CUSTOM has valid https website link, unsafe logoUrl (monogram LC), unknown availability type -> "Available"
    const customLink = screen.getByRole("link", { name: "Local Cinema — Available (opens in a new tab)" });
    expect(customLink).toHaveAttribute("href", "https://cinema.example/");
    expect(customLink).toHaveAttribute("target", "_blank");
    expect(customLink).toHaveAttribute("rel", "noopener noreferrer");
    expect(within(customLink).getByText("LC")).toBeInTheDocument();
    expect(screen.queryByText(/cinema_only/i)).not.toBeInTheDocument();

    // PRIME has unsafe javascript: websiteUrl so it must NOT render as a link
    expect(screen.queryByRole("link", { name: /Prime Video/i })).not.toBeInTheDocument();
    expect(screen.getByText("Prime Video")).toBeInTheDocument();
    expect(screen.getByText("Buy")).toBeInTheDocument();

    // NETFLIX with linkToWebsite={false} renders without anchor
    expect(screen.queryByRole("link", { name: /Netflix/i })).not.toBeInTheDocument();
    expect(screen.getByText("Netflix")).toBeInTheDocument();
  });

  it("groups multiple providers in canonical order, deduplicates, and localizes all types in EN and TR", () => {
    const items = [
      { platform: CUSTOM, availabilityType: "cinema_only" },
      { platform: PRIME, availabilityType: "buy" },
      { platform: APPLE, availabilityType: "rent" },
      { platform: PLUTO, availabilityType: "ads" },
      { platform: TUBI, availabilityType: "free" },
      { platform: NETFLIX, availabilityType: "flatrate" },
      { platform: NETFLIX, availabilityType: "flatrate" }, // duplicate should be deduplicated
      { platform: PRIME, availabilityType: "" },
      { platform: TUBI, availabilityType: null },
    ];

    const grouped = groupPlatformsByAvailability(items);
    expect(grouped.map((g) => g.type)).toEqual(["flatrate", "free", "ads", "rent", "buy", "other"]);
    expect(grouped[0].items).toHaveLength(1);
    expect(grouped[5].items).toHaveLength(3);

    const { rerender } = render(<StreamingPlatformList items={items} grouped />);
    const groupsRegion = screen.getByRole("region", { name: "Streaming platforms by availability type" });
    expect(groupsRegion).toBeInTheDocument();
    expect(within(groupsRegion).getByRole("list", { name: "Stream" })).toBeInTheDocument();
    expect(within(groupsRegion).getByRole("list", { name: "Available" })).toBeInTheDocument();
    for (const label of ["Stream", "Free", "With ads", "Rent", "Buy", "Available"]) {
      expect(screen.getByText(label)).toBeInTheDocument();
    }
    expect(screen.queryByText("flatrate")).not.toBeInTheDocument();
    expect(screen.queryByText("cinema_only")).not.toBeInTheDocument();

    setAppLanguage("tr");
    rerender(<StreamingPlatformList items={items} grouped />);
    for (const label of ["Yayında", "Ücretsiz", "Reklamlı", "Kirala", "Satın al", "Mevcut"]) {
      expect(screen.getByText(label)).toBeInTheDocument();
    }
  });

  it("renders flat mode deduplicated with maxVisible overflow badge", () => {
    render(
      <StreamingPlatformList
        items={[
          { platform: NETFLIX, availabilityType: "flatrate" },
          { platform: NETFLIX, availabilityType: "rent" },
          { platform: TUBI, availabilityType: "free" },
          { platform: PLUTO, availabilityType: "ads" },
        ]}
        maxVisible={2}
      />,
    );

    expect(screen.getByText("Netflix")).toBeInTheDocument();
    expect(screen.getByText("Tubi")).toBeInTheDocument();
    expect(screen.queryByText("Pluto TV")).not.toBeInTheDocument();
    const overflowVisual = screen.getByText("+1 more");
    expect(overflowVisual).toHaveAttribute("aria-hidden", "true");
    expect(overflowVisual.parentElement).not.toHaveAttribute("aria-label");
    expect(screen.getByText("1 additional streaming platforms")).toHaveClass("sr-only");
  });

  it("validates region helper normalization, URL parsing, and fallback option building", () => {
    expect(normalizeCountryCode("  tr ")).toBe("TR");
    expect(normalizeCountryCode("invalid")).toBeNull();
    expect(normalizeCountryCode(null)).toBeNull();

    const supported = new Set(["US", "TR", "DE"]);
    expect(parseShowCountryParam(new URLSearchParams("country=tr"), supported)).toBe("TR");
    expect(parseShowCountryParam(new URLSearchParams("country=ZZ"), supported)).toBeNull();
    expect(parseShowCountryParam(new URLSearchParams("country=123"), supported)).toBeNull();

    const fallbackOptions = buildRegionSelectOptions([], ["US"], "DE", "en", "Worldwide");
    expect(fallbackOptions.map((o) => o.code)).toEqual(["US", "DE"]);
    expect(fallbackOptions[0].label).toContain("United States");
    expect(fallbackOptions[1].label).toContain("Germany");
  });
});

describe("M5.1-T2 Task 2 — ShowDetailPage streaming availability & region selector", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  it("loads all supported regions, switches to non-profile region, updates URL, and avoids duplicate /api/regions requests", async () => {
    let regionsCalls = 0;
    const requestedCountries: string[] = [];
    const requestedReleaseCountries: string[] = [];

    renderShowDetail("/shows/show-platforms", [
      http.get(`${BASE}/api/regions`, () => {
        regionsCalls += 1;
        return HttpResponse.json(REGIONS);
      }),
      http.get(`${BASE}/api/shows/show-platforms/releases`, ({ request }) => {
        const c = new URL(request.url).searchParams.get("country") ?? "";
        requestedReleaseCountries.push(c);
        return HttpResponse.json([]);
      }),
      http.get(`${BASE}/api/shows/show-platforms/availability`, ({ request }) => {
        const country = new URL(request.url).searchParams.get("country") ?? "US";
        requestedCountries.push(country);
        if (country === "DE") {
          return HttpResponse.json({
            showId: "show-platforms",
            countryCode: "DE",
            status: "ok",
            platforms: [
              { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: APPLE, availabilityType: "rent", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: CUSTOM, availabilityType: "cinema_only", lastCheckedAt: "2026-11-18T10:00:00Z" },
            ],
            attribution: null,
          });
        }
        return HttpResponse.json({
          showId: "show-platforms",
          countryCode: country,
          status: "ok",
          platforms: [{ platform: TUBI, availabilityType: "free", lastCheckedAt: "2026-11-18T10:00:00Z" }],
          attribution: null,
        });
      }),
    ]);

    const regionSelect = await screen.findByRole("combobox", {
      name: "Select region for streaming availability",
    });
    await waitFor(() => {
      expect(within(regionSelect).getByRole("option", { name: "Germany (DE)" })).toBeInTheDocument();
      expect(within(regionSelect).getByRole("option", { name: "Japan (JP)" })).toBeInTheDocument();
    });
    expect(await screen.findByText("Free")).toBeInTheDocument();
    expect(screen.getByText("Tubi")).toBeInTheDocument();

    const user = userEvent.setup();
    await user.selectOptions(regionSelect, "DE");

    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent("/shows/show-platforms?country=DE");
    });
    expect(await screen.findByRole("heading", { name: "Where to watch in Germany" })).toBeInTheDocument();
    expect(await screen.findByText("Stream")).toBeInTheDocument();
    expect(screen.getByText("Rent")).toBeInTheDocument();
    expect(screen.getByText("Available")).toBeInTheDocument();
    expect(screen.queryByText(/flatrate/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/cinema_only/i)).not.toBeInTheDocument();

    expect(requestedCountries).toContain("US");
    expect(requestedCountries).toContain("DE");
    expect(requestedReleaseCountries).toContain("DE");
    expect(regionsCalls).toBe(1);

    // Selecting back the default region removes the country query parameter.
    await user.selectOptions(regionSelect, "US");
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/shows\/show-platforms$/);
    });
  });

  it("restores valid URL region on load, normalizes lowercase, and ignores invalid or unsupported codes", async () => {
    const requestedCountries: string[] = [];
    renderShowDetail("/shows/show-platforms?country=tr", [
      http.get(`${BASE}/api/shows/show-platforms/availability`, ({ request }) => {
        const country = new URL(request.url).searchParams.get("country") ?? "";
        requestedCountries.push(country);
        return HttpResponse.json({
          showId: "show-platforms",
          countryCode: country,
          status: "no_data",
          platforms: [],
          attribution: null,
        });
      }),
    ]);

    const regionSelect = await screen.findByRole("combobox", {
      name: "Select region for streaming availability",
    });
    await waitFor(() => expect(regionSelect).toHaveValue("TR"));
    expect(requestedCountries).toContain("TR");

    cleanup();
    const unsupportedAvailabilityCountries: string[] = [];
    const unsupportedReleaseCountries: string[] = [];
    renderShowDetail("/shows/show-platforms?country=ZZ", [
      http.get(`${BASE}/api/shows/show-platforms/releases`, ({ request }) => {
        unsupportedReleaseCountries.push(new URL(request.url).searchParams.get("country") ?? "");
        return HttpResponse.json([]);
      }),
      http.get(`${BASE}/api/shows/show-platforms/availability`, ({ request }) => {
        const country = new URL(request.url).searchParams.get("country") ?? "";
        unsupportedAvailabilityCountries.push(country);
        return HttpResponse.json({
          showId: "show-platforms",
          countryCode: country,
          status: "no_data",
          platforms: [],
          attribution: null,
        });
      }),
    ]);
    const fallbackSelect = await screen.findByRole("combobox", {
      name: "Select region for streaming availability",
    });
    await waitFor(() => {
      expect(fallbackSelect).toHaveValue("US");
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/shows\/show-platforms$/);
    });
    expect(unsupportedAvailabilityCountries).toEqual(["US"]);
    expect(unsupportedReleaseCountries).toEqual(["US"]);

    cleanup();
    renderShowDetail("/shows/show-platforms?country=invalid", [
      http.get(`${BASE}/api/shows/show-platforms/availability`, ({ request }) => {
        const country = new URL(request.url).searchParams.get("country") ?? "";
        return HttpResponse.json({
          showId: "show-platforms",
          countryCode: country,
          status: "no_data",
          platforms: [],
          attribution: null,
        });
      }),
    ]);
    const invalidFallbackSelect = await screen.findByRole("combobox", {
      name: "Select region for streaming availability",
    });
    await waitFor(() => {
      expect(invalidFallbackSelect).toHaveValue("US");
      expect(screen.getByTestId("location-probe")).toHaveTextContent(/^\/shows\/show-platforms$/);
    });
  });

  it("handles regions loading, empty list fallback, and API error retry without breaking availability", async () => {
    let failRegions = true;
    let regionsCallCount = 0;
    let releaseFirstRegions!: () => void;
    const firstRegionsGate = new Promise<void>((resolve) => {
      releaseFirstRegions = resolve;
    });

    renderShowDetail("/shows/show-platforms", [
      http.get(`${BASE}/api/regions`, async () => {
        regionsCallCount += 1;
        if (regionsCallCount === 1) {
          await firstRegionsGate;
        }
        if (failRegions) {
          return HttpResponse.json({ title: "Regions down", status: 500 }, { status: 500 });
        }
        return HttpResponse.json(REGIONS);
      }),
      http.get(`${BASE}/api/shows/show-platforms/availability`, () =>
        HttpResponse.json({
          showId: "show-platforms",
          countryCode: "US",
          status: "ok",
          platforms: [
            { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-11-18T10:00:00Z" },
          ],
          attribution: null,
        }),
      ),
    ]);

    expect(await screen.findByText("Loading regions...")).toBeInTheDocument();
    releaseFirstRegions();
    expect(
      await screen.findByText("Could not load the full region list. Showing fallback regions."),
    ).toBeInTheDocument();
    // Availability remains visible even when regions API fails.
    expect(await screen.findByText("Netflix")).toBeInTheDocument();

    failRegions = false;
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Retry loading regions" }));
    const select = await screen.findByRole("combobox", {
      name: "Select region for streaming availability",
    });
    await waitFor(() => {
      expect(within(select).getByRole("option", { name: "Germany (DE)" })).toBeInTheDocument();
    });

    // Empty regions array still keeps selector usable with profile fallback.
    cleanup();
    renderShowDetail("/shows/show-platforms", [
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/show-platforms/availability`, () =>
        HttpResponse.json({
          showId: "show-platforms",
          countryCode: "US",
          status: "not_configured",
          platforms: [],
          attribution: null,
        }),
      ),
    ]);
    expect(
      await screen.findByText("TMDB watch-provider integration is not configured on this server."),
    ).toBeInTheDocument();
    const emptySelect = screen.getByRole("combobox", { name: "Select region for streaming availability" });
    expect(emptySelect).toHaveValue("US");
  });

  it("renders localized Turkish availability labels and maintains EN/TR key parity", async () => {
    expect(collectKeys(enCommon)).toEqual(collectKeys(trCommon));
    expect(collectKeys(enShows)).toEqual(collectKeys(trShows));

    renderShowDetail(
      "/shows/show-platforms",
      [
        http.get(`${BASE}/api/shows/show-platforms/availability`, () =>
          HttpResponse.json({
            showId: "show-platforms",
            countryCode: "TR",
            status: "ok",
            platforms: [
              { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: TUBI, availabilityType: "free", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: PLUTO, availabilityType: "ads", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: APPLE, availabilityType: "rent", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: PRIME, availabilityType: "buy", lastCheckedAt: "2026-11-18T10:00:00Z" },
              { platform: CUSTOM, availabilityType: "other_unknown", lastCheckedAt: "2026-11-18T10:00:00Z" },
            ],
            attribution: null,
          }),
        ),
      ],
      "tr",
      "TR",
    );

    expect(
      await screen.findByRole("combobox", { name: "Yayın platformu erişimi için bölge seçin" }),
    ).toHaveValue("TR");
    for (const label of ["Yayında", "Ücretsiz", "Reklamlı", "Kirala", "Satın al", "Mevcut"]) {
      expect(await screen.findByText(label)).toBeInTheDocument();
    }
    expect(screen.queryByText(/flatrate|other_unknown/i)).not.toBeInTheDocument();
  });
});
