import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { useUpdateUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { api } from "@/lib/utils";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type {
  Paged,
  PlatformDto,
  RegionDto,
  ShowPlatformsDto,
  UserProfileDto,
  UserShowDto,
  UserStreamingServiceDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

const PLATFORM_NETFLIX = "11111111-1111-4111-8111-111111111111";
const PLATFORM_HULU = "22222222-2222-4222-8222-222222222222";
const PLATFORM_DISNEY = "33333333-3333-4333-8333-333333333333";
const PLATFORM_PRIME_TR = "44444444-4444-4444-8444-444444444444";
const PLATFORM_APPLE = "55555555-5555-4555-8555-555555555555";
const PLATFORM_MAX = "66666666-6666-4666-8666-666666666666";
const PLATFORM_FAKE = "77777777-7777-4777-8777-777777777777";

const NETFLIX: PlatformDto = {
  id: PLATFORM_NETFLIX,
  name: "Netflix",
  logoUrl: null,
  websiteUrl: "https://www.netflix.com",
  tmdbProviderId: 8,
};
const HULU: PlatformDto = {
  id: PLATFORM_HULU,
  name: "Hulu",
  logoUrl: null,
  websiteUrl: "https://www.hulu.com",
  tmdbProviderId: 15,
};
const DISNEY: PlatformDto = {
  id: PLATFORM_DISNEY,
  name: "Disney+",
  logoUrl: null,
  websiteUrl: "https://www.disneyplus.com",
  tmdbProviderId: 337,
};
const PRIME_TR: PlatformDto = {
  id: PLATFORM_PRIME_TR,
  name: "Amazon Prime Video",
  logoUrl: null,
  websiteUrl: "https://www.primevideo.com",
  tmdbProviderId: 119,
};
const APPLE: PlatformDto = {
  id: PLATFORM_APPLE,
  name: "Apple TV+",
  logoUrl: null,
  websiteUrl: "https://tv.apple.com",
  tmdbProviderId: 350,
};
const MAX: PlatformDto = {
  id: PLATFORM_MAX,
  name: "Max",
  logoUrl: null,
  websiteUrl: "https://www.max.com",
  tmdbProviderId: 1899,
};
const FAKE_SAME_NAME: PlatformDto = {
  id: PLATFORM_FAKE,
  name: "Netflix",
  logoUrl: null,
  websiteUrl: null,
  tmdbProviderId: 9999,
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
    id: "user-prod018-t3-shows",
    email: "t3shows@example.com",
    displayName: "MyShowsTester",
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

function makeUserShow(id: string, title: string): UserShowDto {
  return {
    show: {
      id,
      sourceKey: `tmdb:tv:${id}`,
      title,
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
      sources: ["tmdb"],
    },
    addedAt: "2026-12-01T10:00:00Z",
    isFavorite: false,
    trackingStatus: "watching",
    nextRelease: null,
    watchedCount: 2,
    totalEpisodes: 10,
    notificationsMuted: false,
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

function renderMyShows(
  initialEntry: string,
  handlers: Parameters<typeof server.use> = [],
  options: { lang?: "en" | "tr"; primaryCountry?: string; includeUpdater?: string[] } = {},
) {
  const lang = options.lang ?? "en";
  const primaryCountry = options.primaryCountry ?? "US";
  setAppLanguage(lang);
  api.setAccessToken("prod018-t3-shows-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang, primaryCountry))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([NETFLIX, HULU, DISNEY, PRIME_TR, APPLE, MAX])),
    http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json([])),
  );
  if (handlers.length > 0) {
    server.use(...handlers);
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
            <Toaster />
            {options.includeUpdater && <ServicesUpdaterButton platformKeys={options.includeUpdater} />}
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("PROD-018 T3 — My Shows My Services integration", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("shows total saved count N, activates myServices=true with URL persistence, and handles mutual exclusion with platformId", async () => {
    const user = userEvent.setup();
    const calls: string[] = [];

    // 3 saved services globally (including tmdb:341 not in US local platform list)
    renderMyShows("/my-shows", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
            makeSaved({ platformKey: "tmdb:9", tmdbProviderId: 9, displayName: "Amazon Prime Video" }),
            makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
          ],
        }),
      ),
      http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
        const url = new URL(request.url);
        calls.push(url.search);
        const myServices = url.searchParams.get("myServices") === "true";
        const platformId = url.searchParams.get("platformId");
        const items = myServices
          ? [makeUserShow("show-net", "Netflix Show")]
          : platformId === PLATFORM_HULU
            ? [makeUserShow("show-hulu", "Hulu Show")]
            : [makeUserShow("show-net", "Netflix Show"), makeUserShow("show-hulu", "Hulu Show")];
        const body: Paged<UserShowDto> = {
          items,
          page: 1,
          pageSize: 20,
          totalCount: items.length,
          totalPages: 1,
        };
        return HttpResponse.json(body);
      }),
    ]);

    const toggle = await screen.findByTestId("my-shows-my-services-toggle");
    expect(toggle).toHaveTextContent("My Services (3)");
    expect(toggle).toHaveAttribute("aria-pressed", "false");

    // 1. Select a specific platform (Hulu) first
    const platformSelect = screen.getByRole("combobox", { name: "Filter by streaming platform" });
    await user.selectOptions(platformSelect, PLATFORM_HULU);
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(`/my-shows?platformId=${PLATFORM_HULU}`);
    });

    // 2. Enable My Services -> clears platformId and sends myServices=true&country=US
    await user.click(toggle);
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent("/my-shows?myServices=1");
    });
    expect(screen.getByTestId("location-probe").textContent).not.toContain("platformId=");
    expect(toggle).toHaveAttribute("aria-pressed", "true");
    expect(calls.some((s) => s.includes("myServices=true") && s.includes("country=US"))).toBe(true);
    expect(await screen.findByRole("link", { name: "Netflix Show" })).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Hulu Show" })).not.toBeInTheDocument();

    // 3. Selecting a specific platform clears myServices
    await user.selectOptions(platformSelect, PLATFORM_HULU);
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent(`/my-shows?platformId=${PLATFORM_HULU}`);
    });
    expect(screen.getByTestId("location-probe").textContent).not.toContain("myServices=");
    expect(toggle).toHaveAttribute("aria-pressed", "false");
  });

  it("canonicalizes ?myServices=true to myServices=1, strips invalid values, and preserves URL state & pagination reset", async () => {
    const user = userEvent.setup();
    const seenPages: string[] = [];

    renderMyShows("/my-shows?myServices=true&country=TR", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
        }),
      ),
      http.get(`${BASE}/api/users/me/shows`, ({ request }) => {
        const url = new URL(request.url);
        seenPages.push(`${url.searchParams.get("page")}|${url.searchParams.get("myServices")}`);
        const page = Number(url.searchParams.get("page") ?? "1");
        const body: Paged<UserShowDto> = {
          items: [makeUserShow(`show-${page}`, `Page ${page} Show`)],
          page,
          pageSize: 20,
          totalCount: 40,
          totalPages: 2,
        };
        return HttpResponse.json(body);
      }),
    ]);

    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent("/my-shows?myServices=1&country=TR");
    });
    expect(await screen.findByTestId("my-shows-my-services-toggle")).toHaveAttribute("aria-pressed", "true");

    // Navigate to page 2, then deactivate My Services -> resets back to page 1
    await user.click(await screen.findByRole("button", { name: "Next" }));
    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Page 2 Show" })).toBeInTheDocument();
    });

    await user.click(screen.getByTestId("my-shows-my-services-toggle"));
    await waitFor(() => {
      expect(screen.getByTestId("location-probe")).toHaveTextContent("/my-shows?country=TR");
      expect(seenPages.some((entry) => entry === "1|null")).toBe(true);
    });

    // Invalid myServices value is stripped cleanly
    cleanup();
    renderMyShows("/my-shows?myServices=invalid", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
        }),
      ),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
      ),
    ]);

    await waitFor(() => {
      expect(screen.getByTestId("location-probe").textContent).toBe("/my-shows");
    });
  });

  it("highlights subscribed flatrate platforms on cards ahead of maxVisible=4, prefers flatrate over buy, and never highlights rent/buy/name-coincidence", async () => {
    const availability: ShowPlatformsDto[] = [
      {
        showId: "show-1",
        platforms: [
          { platform: HULU, availabilityType: "flatrate" },
          { platform: DISNEY, availabilityType: "flatrate" },
          { platform: APPLE, availabilityType: "flatrate" },
          { platform: MAX, availabilityType: "flatrate" },
          // Out-of-order buy before flatrate for subscribed Netflix, plus subscribed Prime TR (tmdb:119 matched via tmdb:9)
          { platform: NETFLIX, availabilityType: "buy" },
          { platform: NETFLIX, availabilityType: "flatrate" },
          { platform: PRIME_TR, availabilityType: "flatrate" },
        ],
      },
      {
        showId: "show-2",
        platforms: [
          { platform: NETFLIX, availabilityType: "rent" },
          { platform: FAKE_SAME_NAME, availabilityType: "flatrate" },
        ],
      },
    ];

    renderMyShows("/my-shows", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
            makeSaved({ platformKey: "tmdb:9", tmdbProviderId: 9, displayName: "Amazon Prime Video" }),
          ],
        }),
      ),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({
          items: [makeUserShow("show-1", "Included Card"), makeUserShow("show-2", "Rent Only Card")],
          page: 1,
          pageSize: 20,
          totalCount: 2,
          totalPages: 1,
        }),
      ),
      http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json(availability)),
    ]);

    const card1Heading = await screen.findByRole("link", { name: "Included Card" });
    const card1 = card1Heading.closest("div.rounded-2xl") as HTMLElement;
    const card1PlatformList = await within(card1).findByRole("list", { name: "Streaming platforms" });
    await waitFor(() => {
      const matched = within(card1PlatformList).getAllByRole("link");
      expect(matched).toHaveLength(4);
      expect(matched[0]).toHaveAttribute("data-saved-service-match", "true");
      expect(matched[0]).toHaveTextContent("Netflix");
      expect(matched[1]).toHaveAttribute("data-saved-service-match", "true");
      expect(matched[1]).toHaveTextContent("Amazon Prime Video");
    });
    expect(within(card1PlatformList).getByText("+2 more")).toBeInTheDocument();

    const card2Heading = screen.getByRole("link", { name: "Rent Only Card" });
    const card2 = card2Heading.closest("div.rounded-2xl") as HTMLElement;
    await waitFor(() => {
      expect(within(card2).getAllByText("Netflix")).toHaveLength(2);
    });
    expect(within(card2).queryByText("Your service")).not.toBeInTheDocument();
    expect(card2.querySelector('[data-saved-service-match="true"]')).toBeNull();

    // PROD-010 inline tracking status & progress bar preserved
    expect(screen.getByRole("progressbar", { name: "Watch progress for Included Card" })).toBeInTheDocument();
    expect(screen.getByRole("combobox", { name: "Tracking status for Included Card" })).toBeInTheDocument();
  });

  it("handles 0 saved services CTA, deep-linked empty state, error retry, and cache invalidation on save", async () => {
    const user = userEvent.setup();
    let watchlistFetches = 0;
    let currentSaved: UserStreamingServiceDto[] = [];

    renderMyShows(
      "/my-shows",
      [
        http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: currentSaved })),
        http.put(`${BASE}/api/users/me/streaming-services`, () => {
          currentSaved = [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })];
          return HttpResponse.json({ items: currentSaved });
        }),
        http.get(`${BASE}/api/users/me/shows`, () => {
          watchlistFetches += 1;
          return HttpResponse.json({
            items: [makeUserShow("show-net", "Netflix Show")],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          });
        }),
      ],
      { includeUpdater: ["tmdb:8"] },
    );

    const emptyCta = await screen.findByTestId("my-shows-my-services-empty-cta");
    expect(emptyCta).toHaveAttribute("href", "/settings#streaming-services");
    await waitFor(() => expect(watchlistFetches).toBeGreaterThanOrEqual(1));

    const beforeSave = watchlistFetches;
    await act(async () => {
      await user.click(screen.getByTestId("save-services-trigger"));
    });

    await waitFor(() => {
      expect(watchlistFetches).toBeGreaterThan(beforeSave);
      expect(screen.getByTestId("my-shows-my-services-toggle")).toHaveTextContent("My Services (1)");
    });

    // Error state retry
    cleanup();
    let fail = true;
    renderMyShows("/my-shows", [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        fail
          ? HttpResponse.json({ title: "Error" }, { status: 500 })
          : HttpResponse.json({
              items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
            }),
      ),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
      ),
    ]);

    const errorBox = await screen.findByTestId("my-shows-my-services-error");
    fail = false;
    await user.click(within(errorBox).getByRole("button", { name: "Retry" }));
    expect(await screen.findByTestId("my-shows-my-services-toggle")).toHaveTextContent("My Services (1)");
  });

  it("maintains strict EN/TR shows.json parity and renders Turkish My Services copy", async () => {
    expect(collectKeys(enShows as Record<string, unknown>)).toEqual(
      collectKeys(trShows as Record<string, unknown>),
    );

    renderMyShows(
      "/my-shows?myServices=1",
      [
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
          }),
        ),
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
        ),
      ],
      { lang: "tr", primaryCountry: "TR" },
    );

    await waitFor(() => {
      expect(screen.getByTestId("my-shows-my-services-toggle")).toHaveTextContent("Hizmetlerim (1)");
    });
    expect(
      await screen.findByText(
        "Türkiye bölgesinde kayıtlı yayın hizmetlerinize (abonelik dahil) uyan takip edilen yapım bulunamadı.",
      ),
    ).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Hizmetleri yönet" })).toHaveAttribute(
      "href",
      "/settings#streaming-services",
    );
  });
});
