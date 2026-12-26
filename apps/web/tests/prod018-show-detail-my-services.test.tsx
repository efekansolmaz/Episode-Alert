import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type {
  PlatformDto,
  RegionDto,
  ShowDetailDto,
  UserProfileDto,
  UserStreamingServiceDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";
const SHOW_ID = "show-prod018-detail";

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
];

const NETFLIX: PlatformDto = {
  id: "11111111-1111-4111-8111-111111111111",
  name: "Netflix",
  logoUrl: null,
  websiteUrl: "https://www.netflix.com",
  tmdbProviderId: 8,
};

const HULU: PlatformDto = {
  id: "22222222-2222-4222-8222-222222222222",
  name: "Hulu",
  logoUrl: null,
  websiteUrl: "https://www.hulu.com",
  tmdbProviderId: 15,
};

const DISNEY: PlatformDto = {
  id: "33333333-3333-4333-8333-333333333333",
  name: "Disney+",
  logoUrl: null,
  websiteUrl: "https://www.disneyplus.com",
  tmdbProviderId: 337,
};

const PRIME_TR: PlatformDto = {
  id: "44444444-4444-4444-8444-444444444444",
  name: "Amazon Prime Video",
  logoUrl: null,
  websiteUrl: "https://www.primevideo.com",
  tmdbProviderId: 119,
};

const TUBI: PlatformDto = {
  id: "55555555-5555-4555-8555-555555555555",
  name: "Tubi",
  logoUrl: null,
  websiteUrl: "https://tubitv.com",
  tmdbProviderId: 73,
};

const PLUTO: PlatformDto = {
  id: "66666666-6666-4666-8666-666666666666",
  name: "Pluto TV",
  logoUrl: null,
  websiteUrl: "https://pluto.tv",
  tmdbProviderId: 300,
};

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

function makeProfile(
  id = "user-prod018-1",
  language: "en" | "tr" = "en",
  primaryCountry = "US",
): UserProfileDto {
  return {
    id,
    email: `${id}@example.com`,
    displayName: "DetailTester",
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

function makeShow(id = SHOW_ID): ShowDetailDto {
  return {
    id,
    sourceKey: "tmdb:tv:999",
    title: "Streaming Match Drama",
    originalTitle: null,
    overview: "Show detail test series.",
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
    lastSyncedAt: "2026-12-26T10:00:00Z",
    attribution: [],
  };
}

function collectKeys(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [key, value] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${key}` : key;
    if (value && typeof value === "object" && !Array.isArray(value)) {
      keys.push(...collectKeys(value as Record<string, unknown>, full));
    } else {
      keys.push(full);
    }
  }
  return keys.sort();
}

function renderShowDetail(
  initialEntry: string,
  handlers: Parameters<typeof server.use> = [],
  options: { lang?: "en" | "tr"; primaryCountry?: string; userId?: string } = {},
) {
  const lang = options.lang ?? "en";
  const primaryCountry = options.primaryCountry ?? "US";
  const userId = options.userId ?? "user-prod018-1";
  setAppLanguage(lang);
  api.setAccessToken("prod018-t2-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(userId, lang, primaryCountry))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/shows/${SHOW_ID}`, () => HttpResponse.json(makeShow())),
    http.get(`${BASE}/api/shows/${SHOW_ID}/releases`, () => HttpResponse.json([])),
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
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("PROD-018 T2 — Show Detail saved streaming services", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
  });

  it("highlights saved flatrate platforms, sorts them first, and leaves non-saved flatrate platforms unhighlighted", async () => {
    renderShowDetail(`/shows/${SHOW_ID}`, [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
            makeSaved({ platformKey: "tmdb:337", tmdbProviderId: 337, displayName: "Disney+" }),
          ],
        }),
      ),
      http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
        HttpResponse.json({
          showId: SHOW_ID,
          countryCode: "US",
          status: "ok",
          attribution: null,
          platforms: [
            { platform: HULU, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
            { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
            { platform: DISNEY, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
          ],
        }),
      ),
    ]);

    const summary = await screen.findByTestId("show-availability-saved-summary");
    expect(summary).toHaveAttribute("role", "status");
    expect(summary).toHaveAttribute("data-match-state", "included");
    expect(summary).toHaveTextContent("Included with your saved services in United States: Netflix, Disney+");

    const streamList = screen.getByRole("list", { name: "Stream" });
    const links = within(streamList).getAllByRole("link");
    expect(links).toHaveLength(3);

    // Matched flatrate platforms sorted first (Netflix, Disney+) ahead of non-saved Hulu
    expect(links[0]).toHaveAttribute("data-saved-service-match", "true");
    expect(links[0]).toHaveAttribute(
      "aria-label",
      "Open Netflix website — included in your saved services (opens in a new tab)",
    );
    expect(within(links[0]).getByText("Your service")).toBeInTheDocument();

    expect(links[1]).toHaveAttribute("data-saved-service-match", "true");
    expect(within(links[1]).getByText("Your service")).toBeInTheDocument();

    expect(links[2]).not.toHaveAttribute("data-saved-service-match");
    expect(within(links[2]).queryByText("Your service")).not.toBeInTheDocument();
  });

  it("never highlights rent or buy on a saved service as subscription-included and displays honest additional-payment messaging", async () => {
    renderShowDetail(`/shows/${SHOW_ID}`, [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:337", tmdbProviderId: 337, displayName: "Disney+" }),
            makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
          ],
        }),
      ),
      http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
        HttpResponse.json({
          showId: SHOW_ID,
          countryCode: "US",
          status: "ok",
          attribution: null,
          platforms: [
            { platform: NETFLIX, availabilityType: "rent", lastCheckedAt: "2026-12-26T10:00:00Z" },
            { platform: DISNEY, availabilityType: "buy", lastCheckedAt: "2026-12-26T10:00:00Z" },
          ],
        }),
      ),
    ]);

    const summary = await screen.findByTestId("show-availability-saved-summary");
    expect(summary).toHaveAttribute("data-match-state", "rent-or-buy-only");
    expect(summary).toHaveTextContent(
      "Not included in your saved subscriptions in United States. Available to rent or buy on Netflix, Disney+ (additional payment required).",
    );
    expect(summary).not.toHaveTextContent(/included with your saved/i);

    expect(screen.getAllByText("Additional payment required")).toHaveLength(2);
    expect(screen.queryByText("Your service")).not.toBeInTheDocument();

    const rentList = screen.getByRole("list", { name: "Rent" });
    expect(within(rentList).getByRole("link")).not.toHaveAttribute("data-saved-service-match");

    const buyList = screen.getByRole("list", { name: "Buy" });
    expect(within(buyList).getByRole("link")).not.toHaveAttribute("data-saved-service-match");
  });

  it("highlights only the flatrate entry when the same saved service also offers buy", async () => {
    renderShowDetail(`/shows/${SHOW_ID}`, [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
        }),
      ),
      http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
        HttpResponse.json({
          showId: SHOW_ID,
          countryCode: "US",
          status: "ok",
          attribution: null,
          platforms: [
            { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
            { platform: NETFLIX, availabilityType: "buy", lastCheckedAt: "2026-12-26T10:00:00Z" },
          ],
        }),
      ),
    ]);

    const summary = await screen.findByTestId("show-availability-saved-summary");
    expect(summary).toHaveAttribute("data-match-state", "included");

    const streamList = screen.getByRole("list", { name: "Stream" });
    expect(within(streamList).getByRole("link")).toHaveAttribute("data-saved-service-match", "true");

    const buyList = screen.getByRole("list", { name: "Buy" });
    expect(within(buyList).getByRole("link")).not.toHaveAttribute("data-saved-service-match");
  });

  it("keeps free and ads distinct from paid subscription inclusion", async () => {
    renderShowDetail(`/shows/${SHOW_ID}`, [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({ platformKey: "tmdb:73", tmdbProviderId: 73, displayName: "Tubi" }),
            makeSaved({ platformKey: "tmdb:300", tmdbProviderId: 300, displayName: "Pluto TV" }),
          ],
        }),
      ),
      http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
        HttpResponse.json({
          showId: SHOW_ID,
          countryCode: "US",
          status: "ok",
          attribution: null,
          platforms: [
            { platform: TUBI, availabilityType: "free", lastCheckedAt: "2026-12-26T10:00:00Z" },
            { platform: PLUTO, availabilityType: "ads", lastCheckedAt: "2026-12-26T10:00:00Z" },
          ],
        }),
      ),
    ]);

    const summary = await screen.findByTestId("show-availability-saved-summary");
    expect(summary).toHaveAttribute("data-match-state", "free-or-ads-only");
    expect(summary).toHaveTextContent(
      "Not included as a paid subscription in United States. Available free or with ads on Tubi, Pluto TV.",
    );
    expect(screen.queryByText("Your service")).not.toBeInTheDocument();
  });

  it("matches Amazon Prime tmdb:9 <-> tmdb:119, rejects display-name coincidence, and updates on country switch", async () => {
    const user = userEvent.setup();
    const fakeSameName: PlatformDto = {
      id: "99999999-9999-4999-8999-999999999999",
      name: "Amazon Prime Video",
      logoUrl: null,
      websiteUrl: null,
      tmdbProviderId: 777,
    };

    renderShowDetail(`/shows/${SHOW_ID}`, [
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [
            makeSaved({
              platformKey: "tmdb:9",
              streamingPlatformId: null,
              tmdbProviderId: 9,
              displayName: "Amazon Prime Video",
            }),
          ],
        }),
      ),
      http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, ({ request }) => {
        const country = new URL(request.url).searchParams.get("country") ?? "US";
        if (country === "TR") {
          return HttpResponse.json({
            showId: SHOW_ID,
            countryCode: "TR",
            status: "ok",
            attribution: null,
            platforms: [
              { platform: PRIME_TR, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
            ],
          });
        }
        return HttpResponse.json({
          showId: SHOW_ID,
          countryCode: "US",
          status: "ok",
          attribution: null,
          platforms: [
            { platform: fakeSameName, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
          ],
        });
      }),
    ]);

    // In US, fakeSameName has matching display name but non-matching tmdbProviderId (777) -> NOT matched!
    const usSummary = await screen.findByTestId("show-availability-saved-summary");
    expect(usSummary).toHaveAttribute("data-match-state", "no-match");
    expect(screen.queryByText("Your service")).not.toBeInTheDocument();

    // Switch region to TR where Amazon Prime Video has tmdbProviderId 119 -> matched via verified equivalence!
    const regionSelect = screen.getByRole("combobox", {
      name: "Select region for streaming availability",
    });
    await user.selectOptions(regionSelect, "TR");

    await waitFor(() => {
      expect(screen.getByTestId("show-availability-saved-summary")).toHaveAttribute(
        "data-match-state",
        "included",
      );
    });
    expect(screen.getByText("Your service")).toBeInTheDocument();
  });

  it("handles missing platform IDs, 0 saved services CTA, and streaming-services API failure gracefully", async () => {
    const incompletePlatform = {
      id: "",
      name: "Incomplete Stream",
      logoUrl: null,
      websiteUrl: null,
      tmdbProviderId: null,
    };

    const { qc } = renderShowDetail(`/shows/${SHOW_ID}`, [
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
      http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
        HttpResponse.json({
          showId: SHOW_ID,
          countryCode: "US",
          status: "ok",
          attribution: null,
          platforms: [
            {
              platform: incompletePlatform,
              availabilityType: "flatrate",
              lastCheckedAt: "2026-12-26T10:00:00Z",
            },
          ],
        }),
      ),
    ]);

    const cta = await screen.findByTestId("show-availability-saved-cta");
    expect(within(cta).getByRole("link", { name: "Manage services" })).toHaveAttribute(
      "href",
      "/settings#streaming-services",
    );
    expect(screen.getByText("Incomplete Stream")).toBeInTheDocument();

    // Simulate saved-services endpoint failure: availability still renders cleanly
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({ title: "Server Error" }, { status: 500 }),
      ),
    );
    await act(async () => {
      await qc.invalidateQueries({ queryKey: ["users", "streaming-services"] });
    });

    await waitFor(() => {
      expect(screen.queryByTestId("show-availability-saved-cta")).not.toBeInTheDocument();
      expect(screen.queryByTestId("show-availability-saved-summary")).not.toBeInTheDocument();
    });
    expect(screen.getByText("Incomplete Stream")).toBeInTheDocument();
  });

  it("maintains strict EN/TR localization parity and renders Turkish saved-service labels cleanly", async () => {
    expect(collectKeys(enCommon as Record<string, unknown>)).toEqual(
      collectKeys(trCommon as Record<string, unknown>),
    );
    expect(collectKeys(enShows as Record<string, unknown>)).toEqual(
      collectKeys(trShows as Record<string, unknown>),
    );

    renderShowDetail(
      `/shows/${SHOW_ID}`,
      [
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items: [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
          }),
        ),
        http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
          HttpResponse.json({
            showId: SHOW_ID,
            countryCode: "TR",
            status: "ok",
            attribution: null,
            platforms: [
              { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
              { platform: DISNEY, availabilityType: "buy", lastCheckedAt: "2026-12-26T10:00:00Z" },
            ],
          }),
        ),
      ],
      { lang: "tr", primaryCountry: "TR" },
    );

    const summary = await screen.findByTestId("show-availability-saved-summary");
    expect(summary).toHaveTextContent("Türkiye bölgesinde kayıtlı hizmetlerinize dahil: Netflix");
    expect(screen.getByText("Hizmetiniz")).toBeInTheDocument();
    expect(screen.getByText("Ek ödeme gerekir")).toBeInTheDocument();
    expect(
      screen.getByRole("link", {
        name: "Netflix web sitesini aç — kayıtlı hizmetlerinize dahil (yeni sekmede açılır)",
      }),
    ).toBeInTheDocument();
  });

  it("isolates saved-service highlights when switching directly to another account", async () => {
    let activeUser = "user-a";

    const { qc } = renderShowDetail(
      `/shows/${SHOW_ID}`,
      [
        http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(activeUser, "en", "US"))),
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items:
              activeUser === "user-a"
                ? [makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })]
                : [],
          }),
        ),
        http.get(`${BASE}/api/shows/${SHOW_ID}/availability`, () =>
          HttpResponse.json({
            showId: SHOW_ID,
            countryCode: "US",
            status: "ok",
            attribution: null,
            platforms: [
              { platform: NETFLIX, availabilityType: "flatrate", lastCheckedAt: "2026-12-26T10:00:00Z" },
            ],
          }),
        ),
      ],
      { userId: "user-a" },
    );
    expect(await screen.findByTestId("show-availability-saved-summary")).toHaveAttribute(
      "data-match-state",
      "included",
    );

    activeUser = "user-b";
    await act(async () => {
      await qc.invalidateQueries({ queryKey: ["me"] });
      await qc.invalidateQueries({ queryKey: ["users", "streaming-services"] });
    });

    await waitFor(() => {
      expect(screen.getByTestId("show-availability-saved-cta")).toBeInTheDocument();
    });
    expect(screen.queryByText("Your service")).not.toBeInTheDocument();
  });
});
