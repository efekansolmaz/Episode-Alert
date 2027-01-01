import { StrictMode, useEffect } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, useNavigate } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import {
  MAX_USER_STREAMING_SERVICES,
  type CalendarItemDto,
  type DiscoverPlatformDto,
  type DiscoverPlatformsResponse,
  type Paged,
  type PopularShowsResponse,
  type ShowSummaryDto,
  type UserProfileDto,
  type UserShowDto,
  type UserStreamingServiceDto,
} from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enDashboard from "@/locales/en/dashboard.json";
import trDashboard from "@/locales/tr/dashboard.json";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { DEFAULT_HASH_SCROLL_TIMEOUT_MS, scrollToHashTarget } from "@/lib/hashScroll";
import { DashboardOnboarding } from "@/features/dashboard/DashboardOnboarding";
import {
  clearOnboardingStatus,
  getOnboardingStatus,
  resetOnboardingMemoryFallback,
  setOnboardingStatus,
} from "@/features/dashboard/onboardingStorage";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function collectKeys(obj: unknown, prefix = ""): string[] {
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return [];
  return Object.entries(obj as Record<string, unknown>).flatMap(([key, value]) => {
    const path = prefix ? `${prefix}.${key}` : key;
    return value && typeof value === "object" && !Array.isArray(value) ? collectKeys(value, path) : [path];
  });
}

function makeProfile(overrides: Partial<UserProfileDto> = {}): UserProfileDto {
  return {
    id: "prod020-user-1",
    email: "prod020@example.com",
    displayName: "Prod020User",
    createdAt: "2026-12-01T10:00:00Z",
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
    ...overrides,
  };
}

function makeShowSummary(overrides: Partial<ShowSummaryDto> = {}): ShowSummaryDto {
  return {
    id: "show-1",
    sourceKey: "tvmaze:101",
    title: "Orbit Horizon",
    originalTitle: null,
    overview: "Overview",
    posterUrl: null,
    backdropUrl: null,
    showType: "tv",
    status: "running",
    firstAirDate: "2026-10-01",
    year: 2026,
    genres: ["Drama"],
    originCountry: "US",
    isFollowed: false,
    isDemo: false,
    sources: ["tvmaze"],
    ...overrides,
  };
}

function makeCalendarItem(overrides: Partial<CalendarItemDto> = {}): CalendarItemDto {
  return {
    releaseId: "rel-1",
    episodeId: "ep-1",
    showId: "catalog-show-1",
    showTitle: "Catalog Today Show",
    showType: "tv",
    posterUrl: null,
    seasonNumber: 1,
    episodeNumber: 3,
    episodeName: "Signal",
    scheduledAtUtc: "2026-12-29T18:00:00Z",
    isTimeKnown: true,
    countryCode: "US",
    isRegionalMatch: true,
    status: "scheduled",
    confidence: "high",
    source: "tvmaze",
    network: "HBO",
    platform: null,
    isFollowed: false,
    isWatched: false,
    lastVerifiedAt: null,
    isDemo: false,
    ...overrides,
  };
}

function makePlatform(overrides: Partial<DiscoverPlatformDto> = {}): DiscoverPlatformDto {
  return {
    key: "tmdb:8",
    id: null,
    tmdbProviderId: 8,
    name: "Netflix",
    logoUrl: null,
    websiteUrl: "https://www.netflix.com",
    displayPriority: 1,
    ...overrides,
  };
}

function makeSavedService(overrides: Partial<UserStreamingServiceDto> = {}): UserStreamingServiceDto {
  return {
    platformKey: "tmdb:8",
    streamingPlatformId: null,
    tmdbProviderId: 8,
    displayName: "Netflix",
    logoPath: null,
    websiteUrl: "https://www.netflix.com",
    createdAt: "2026-12-20T00:00:00Z",
    ...overrides,
  };
}

const US_PLATFORMS: DiscoverPlatformDto[] = [
  makePlatform({ key: "tmdb:8", tmdbProviderId: 8, name: "Netflix", displayPriority: 1 }),
  makePlatform({ key: "tmdb:15", tmdbProviderId: 15, name: "Hulu", displayPriority: 2 }),
  makePlatform({ key: "tmdb:337", tmdbProviderId: 337, name: "Disney+", displayPriority: 3 }),
];

const TR_PLATFORMS: DiscoverPlatformDto[] = [
  makePlatform({ key: "tmdb:8", tmdbProviderId: 8, name: "Netflix", displayPriority: 1 }),
  makePlatform({ key: "tmdb:341", tmdbProviderId: 341, name: "BluTV", displayPriority: 2 }),
];

function renderApp(initialEntries: string[] = ["/"], setup?: () => void) {
  api.setAccessToken("prod020-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/notifications/preferences`, () =>
      HttpResponse.json({
        enabled: true,
        channels: ["in_app"],
        airedNotificationsEnabled: true,
        releaseChangeNotificationsEnabled: true,
        quietHoursEnabled: false,
        quietHoursStart: "22:00",
        quietHoursEnd: "08:00",
      }),
    ),
    http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/push/config`, () =>
      HttpResponse.json({ enabled: false, publicKey: null }),
    ),
    http.get(`${BASE}/api/notifications/email/config`, () =>
      HttpResponse.json({
        enabled: false,
        configured: false,
        configurationStatus: "not_configured",
        canDeliver: false,
        availabilityReason: "smtp_not_configured",
        cooldownUntil: null,
        requireVerifiedEmail: false,
        emailConfirmed: false,
        unsubscribedAt: null,
        deliverySuppressedAt: null,
        deliverySuppressionReason: null,
        failureCount: 0,
        lastDeliveredAt: null,
      }),
    ),
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
    http.get(`${BASE}/api/regions`, () =>
      HttpResponse.json([
        { code: "US", name: "United States" },
        { code: "TR", name: "Türkiye" },
      ]),
    ),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
      const country = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
      return HttpResponse.json<DiscoverPlatformsResponse>({
        countryCode: country,
        source: "tmdb",
        items: country === "TR" ? TR_PLATFORMS : US_PLATFORMS,
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      });
    }),
    http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
    http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/shows`, () =>
      HttpResponse.json<Paged<UserShowDto>>({
        items: [],
        page: 1,
        pageSize: 6,
        totalCount: 0,
        totalPages: 0,
      }),
    ),
    http.get(`${BASE}/api/shows/popular`, ({ request }) => {
      const type = new URL(request.url).searchParams.get("type");
      return HttpResponse.json<PopularShowsResponse>({
        items:
          type === "anime"
            ? [
                makeShowSummary({
                  id: "anime-1",
                  sourceKey: "anilist:202",
                  title: "Skyblade",
                  showType: "anime",
                  sources: ["anilist"],
                }),
              ]
            : [
                makeShowSummary({
                  id: "tv-1",
                  sourceKey: "tvmaze:101",
                  title: "Orbit Horizon",
                  showType: "tv",
                }),
              ],
        providers: [],
        source: type === "anime" ? "anilist" : "tvmaze",
      });
    }),
    http.get(`${BASE}/api/users/me/recommendations`, () =>
      HttpResponse.json({ mode: "empty_watchlist", items: [], providers: [] }),
    ),
  );

  setup?.();

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const view = render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={initialEntries}>
          <Toaster />
          <AppRoutes />
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );

  return { qc, ...view };
}

afterEach(async () => {
  cleanup();
  localStorage.clear();
  resetOnboardingMemoryFallback();
  api.setAccessToken(null);
  if (i18n.language !== "en") {
    await act(async () => {
      await i18n.changeLanguage("en");
    });
  }
  vi.restoreAllMocks();
});

describe("PROD-020 — First-Run Onboarding Activation & Optional My Streaming Services Setup", () => {
  it("shows onboarding for a zero-followed user even when /api/calendar/today contains non-followed catalog entries", async () => {
    const view = renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/calendar/today`, () =>
          HttpResponse.json([makeCalendarItem({ isFollowed: false })]),
        ),
      );
    });

    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(view.container.querySelectorAll("a button, button a, button button").length).toBe(0);
    view.unmount();

    // Conversely, if /api/calendar/today contains a followed release, onboarding must stay suppressed.
    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/calendar/today`, () =>
          HttpResponse.json([makeCalendarItem({ isFollowed: true })]),
        ),
      );
    });

    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
  });

  it("hides onboarding and resume banner for established users and never reopens completed onboarding", async () => {
    const followed: UserShowDto = {
      show: makeShowSummary({ id: "f-1", isFollowed: true, title: "Tracked Show" }),
      addedAt: "2026-12-10T00:00:00Z",
      isFavorite: false,
      trackingStatus: "watching",
      nextRelease: null,
      watchedCount: 0,
      totalEpisodes: 6,
    };

    const first = renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [followed],
            page: 1,
            pageSize: 6,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
      );
    });

    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Resume quick setup/i })).not.toBeInTheDocument();
    await waitFor(() => expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBe("completed"));
    first.unmount();

    // Even if the user later unfollows all shows, completed onboarding must not reopen.
    renderApp(["/"]);
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Resume quick setup/i })).not.toBeInTheDocument();
  });

  it("supports dismissing and resuming onboarding when zero shows are followed, with zero service PUT calls", async () => {
    const user = userEvent.setup();
    let putCalls = 0;

    renderApp(["/"], () => {
      server.use(
        http.put(`${BASE}/api/users/me/streaming-services`, () => {
          putCalls += 1;
          return HttpResponse.json({ items: [] });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Netflix" }));

    // Skip onboarding entirely: must mark dismissed, make 0 PUT requests, and offer Resume quick setup.
    await user.click(screen.getAllByRole("button", { name: /Skip for now/i })[0]);
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBe("dismissed");
    expect(putCalls).toBe(0);

    const resumeBtn = await screen.findByRole("button", { name: /Resume quick setup/i });
    await user.click(resumeBtn);

    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBeNull();
    expect(putCalls).toBe(0);
  });

  it("keeps onboarding open across multiple starter-show follows and finishes only on explicit Finish setup without silently saving services", async () => {
    const user = userEvent.setup();
    let putCalls = 0;
    const followedSet = new Set<string>();

    renderApp(["/"], () => {
      server.use(
        http.put(`${BASE}/api/users/me/streaming-services`, () => {
          putCalls += 1;
          return HttpResponse.json({ items: [] });
        }),
        http.post(`${BASE}/api/shows/:id/follow`, ({ params }) => {
          const id = String(params.id);
          followedSet.add(id);
          return HttpResponse.json({
            show: makeShowSummary({ id, isFollowed: true }),
            addedAt: "2026-12-29T00:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 6,
          });
        }),
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: Array.from(followedSet).map((id) => ({
              show: makeShowSummary({ id, isFollowed: true }),
              addedAt: "2026-12-29T00:00:00Z",
              isFavorite: false,
              trackingStatus: "watching",
              nextRelease: null,
              watchedCount: 0,
              totalEpisodes: 6,
            })),
            page: 1,
            pageSize: 6,
            totalCount: followedSet.size,
            totalPages: followedSet.size > 0 ? 1 : 0,
          }),
        ),
      );
    });

    // Make an unsaved streaming service selection.
    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Hulu" }));
    expect(screen.getByText(/Unsaved streaming service selections will not be saved/i)).toBeInTheDocument();

    // Follow 1st and 2nd starter shows: onboarding must stay open.
    await user.click(await screen.findByRole("button", { name: /Follow Orbit Horizon/i }));
    expect(await screen.findByText(/1 show followed/i)).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();

    await user.click(await screen.findByRole("button", { name: /Follow Skyblade/i }));
    expect(await screen.findByText(/2 shows followed/i)).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();

    // Explicit Finish completes onboarding WITHOUT silently saving unsaved Hulu selection.
    await user.click(screen.getByRole("button", { name: /Finish setup/i }));
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBe("completed");
    expect(putCalls).toBe(0);
    expect(screen.getByRole("link", { name: /Enable Browser Push/i })).toHaveAttribute(
      "href",
      "/settings#notification-preferences",
    );
    expect(screen.getByRole("link", { name: /Choose streaming services/i })).toHaveAttribute(
      "href",
      "/settings#streaming-services",
    );
  });

  it("skips the optional streaming services step with zero PUT calls and clears unsaved edits", async () => {
    const user = userEvent.setup();
    let putCalls = 0;

    renderApp(["/"], () => {
      server.use(
        http.put(`${BASE}/api/users/me/streaming-services`, () => {
          putCalls += 1;
          return HttpResponse.json({ items: [] });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Netflix" }));
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();

    await user.click(within(streamingCard).getByRole("button", { name: /Skip this step/i }));
    expect(await within(streamingCard).findByText(/Streaming services step skipped/i)).toBeInTheDocument();
    expect(putCalls).toBe(0);

    // Reopening starts clean with zero unsaved draft edits.
    await user.click(within(streamingCard).getByRole("button", { name: /Choose services/i }));
    expect(within(streamingCard).getByText("0 / 30")).toBeInTheDocument();
    expect(putCalls).toBe(0);
  });

  it("explicitly saves selected streaming services once even on rapid double-click", async () => {
    const user = userEvent.setup();
    let resolvePut!: () => void;
    const putBodies: unknown[] = [];
    let currentSaved: UserStreamingServiceDto[] = [];

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: currentSaved })),
        http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
          putBodies.push(await request.json());
          await new Promise<void>((resolve) => {
            resolvePut = resolve;
          });
          currentSaved = [
            makeSavedService({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
            makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
          ];
          return HttpResponse.json({ items: currentSaved });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Netflix" }));
    await user.click(within(streamingCard).getByRole("button", { name: "Hulu" }));

    const saveBtn = within(streamingCard).getByRole("button", { name: /Save services/i });
    await user.dblClick(saveBtn);

    await waitFor(() => expect(putBodies).toHaveLength(1));
    expect(putBodies[0]).toEqual({ platformKeys: ["tmdb:15", "tmdb:8"], countryCode: "US" });

    resolvePut();
    expect(await within(streamingCard).findByText(/Streaming services saved/i)).toBeInTheDocument();
    expect(within(streamingCard).getByRole("button", { name: /Save services/i })).toBeDisabled();
  });

  it("preserves selections on save error (500 and 429) and allows retry with exact payload and synced GET", async () => {
    const user = userEvent.setup();
    let attempt = 0;
    const putBodies: unknown[] = [];
    let currentSaved: UserStreamingServiceDto[] = [];

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: currentSaved })),
        http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
          putBodies.push(await request.json());
          attempt += 1;
          if (attempt === 1) {
            return HttpResponse.json(
              { status: 500, title: "Server error", detail: "Save failed." },
              { status: 500 },
            );
          }
          if (attempt === 2) {
            return HttpResponse.json({ status: 429, title: "Too many requests" }, { status: 429 });
          }
          currentSaved = [
            makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
          ];
          return HttpResponse.json({ items: currentSaved });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Netflix" }));
    await user.click(within(streamingCard).getByRole("button", { name: /Save services/i }));

    // 1st attempt: 500 error, selection preserved.
    const alert = await within(streamingCard).findByRole("alert");
    expect(alert).toBeInTheDocument();
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();

    // 2nd attempt: 429 rate-limited message.
    await user.click(within(alert).getByRole("button", { name: /Retry/i }));
    expect(await within(streamingCard).findByText(/Too many requests right now/i)).toBeInTheDocument();
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();

    // 3rd attempt: succeeds and background GET refetch agrees with saved state.
    await user.click(within(streamingCard).getByRole("button", { name: /Retry/i }));
    expect(await within(streamingCard).findByText(/Streaming services saved/i)).toBeInTheDocument();
    await waitFor(() =>
      expect(within(streamingCard).getByRole("button", { name: /Save services/i })).toBeDisabled(),
    );
    expect(putBodies).toEqual([
      { platformKeys: ["tmdb:8"], countryCode: "US" },
      { platformKeys: ["tmdb:8"], countryCode: "US" },
      { platformKeys: ["tmdb:8"], countryCode: "US" },
    ]);
  });

  it("clears unsaved additions on country change, keeps saved services, reloads regional catalog, and never submits stale region keys", async () => {
    const user = userEvent.setup();
    const putBodies: unknown[] = [];

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items: [makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
          }),
        ),
        http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
          const body = (await request.json()) as { platformKeys: string[]; countryCode?: string };
          putBodies.push(body);
          return HttpResponse.json({
            items: [
              makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
              makeSavedService({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
            ],
          });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    expect(await within(streamingCard).findByText("1 / 30")).toBeInTheDocument();

    // Add Hulu (unsaved US addition), then switch country US -> TR.
    await user.click(await within(streamingCard).findByRole("button", { name: "Hulu" }));
    expect(within(streamingCard).getByText("2 / 30")).toBeInTheDocument();

    await screen.findByRole("option", { name: /Türkiye \(TR\)/i });
    await user.selectOptions(screen.getByLabelText(/Primary country/i), "TR");

    // Unsaved Hulu cleared, saved Netflix kept, notice shown, TR catalog loaded (BluTV visible).
    expect(
      await within(streamingCard).findByText(
        /Cleared unsaved selections from United States after switching to Türkiye/i,
      ),
    ).toBeInTheDocument();
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();
    expect(await within(streamingCard).findByRole("button", { name: "BluTV" })).toBeInTheDocument();

    // Save BluTV in TR — payload must NOT contain stale Hulu (tmdb:15).
    await user.click(within(streamingCard).getByRole("button", { name: "BluTV" }));
    await user.click(within(streamingCard).getByRole("button", { name: /Save services/i }));

    await waitFor(() => expect(putBodies).toHaveLength(1));
    expect(putBodies[0]).toEqual({ platformKeys: ["tmdb:341", "tmdb:8"], countryCode: "TR" });
  });

  it("protects existing saved services from accidental overwrite when loading fails and flags out-of-region saved services", async () => {
    const user = userEvent.setup();
    let shouldFail = true;
    let putCalls = 0;

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/streaming-services`, () => {
          if (shouldFail) {
            return HttpResponse.json({ status: 500 }, { status: 500 });
          }
          return HttpResponse.json({
            items: [makeSavedService({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" })],
          });
        }),
        http.put(`${BASE}/api/users/me/streaming-services`, () => {
          putCalls += 1;
          return HttpResponse.json({ items: [] });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    expect(
      await within(streamingCard).findByText(/Could not load your saved streaming services/i),
    ).toBeInTheDocument();
    expect(within(streamingCard).queryByRole("button", { name: /Save services/i })).not.toBeInTheDocument();

    shouldFail = false;
    await user.click(within(streamingCard).getByRole("button", { name: /Retry/i }));

    expect(await within(streamingCard).findByText("1 / 30")).toBeInTheDocument();
    expect(await within(streamingCard).findByText(/Unavailable in United States/i)).toBeInTheDocument();
    expect(
      within(streamingCard).getByText(/1 saved service is not listed in the United States catalog/i),
    ).toBeInTheDocument();
    expect(within(streamingCard).getByRole("button", { name: /Save services/i })).toBeDisabled();
    expect(putCalls).toBe(0);
  });

  it("handles empty catalog, catalog fallback, catalog 429/error retry, search filtering, and max-30 cap", async () => {
    const user = userEvent.setup();
    let catalogMode: "error429" | "empty" | "fallback" | "many" = "error429";
    const requestedCountries: string[] = [];

    const thirtyOnePlatforms = Array.from({ length: MAX_USER_STREAMING_SERVICES + 1 }, (_, i) =>
      makePlatform({
        key: `tmdb:${i + 1}`,
        tmdbProviderId: i + 1,
        name: `Platform ${String(i + 1).padStart(2, "0")}`,
        displayPriority: i + 1,
      }),
    );

    const { qc } = renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
          const country = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
          requestedCountries.push(country);
          if (catalogMode === "error429") {
            return HttpResponse.json({ status: 429 }, { status: 429 });
          }
          if (catalogMode === "empty") {
            return HttpResponse.json<DiscoverPlatformsResponse>({
              countryCode: country,
              source: "tmdb",
              items: [],
              providers: [{ provider: "tmdb", status: "ok", message: null }],
            });
          }
          if (catalogMode === "fallback") {
            return HttpResponse.json<DiscoverPlatformsResponse>({
              countryCode: country,
              source: "catalog",
              items: [US_PLATFORMS[0]],
              providers: [{ provider: "tmdb", status: "not_configured", message: null }],
            });
          }
          return HttpResponse.json<DiscoverPlatformsResponse>({
            countryCode: country,
            source: "tmdb",
            items: thirtyOnePlatforms,
            providers: [{ provider: "tmdb", status: "ok", message: null }],
          });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });

    // 429 error state
    expect(await within(streamingCard).findByText(/Too many requests right now/i)).toBeInTheDocument();
    expect(requestedCountries[0]).toBe("US");

    // Retry -> empty catalog
    catalogMode = "empty";
    await user.click(within(streamingCard).getByRole("button", { name: /Retry/i }));
    expect(
      await within(streamingCard).findByText(/No streaming platforms available for United States/i),
    ).toBeInTheDocument();
    expect(requestedCountries).toContain("US");

    // Fallback notice when TMDB is not configured
    catalogMode = "fallback";
    await user.selectOptions(screen.getByLabelText(/Primary country/i), "TR");
    expect(
      await within(streamingCard).findByText(/TMDB is not configured on this server/i),
    ).toBeInTheDocument();
    expect(requestedCountries).toContain("TR");

    // 31 platforms -> expand + search + max-30 cap
    catalogMode = "many";
    await act(async () => {
      await qc.invalidateQueries({ queryKey: ["shows", "discover-platforms"] });
    });
    await user.selectOptions(screen.getByLabelText(/Primary country/i), "US");
    expect(requestedCountries[requestedCountries.length - 1]).toBe("US");
    expect(
      await within(streamingCard).findByRole("button", { name: /Show 21 more platforms/i }),
    ).toBeInTheDocument();
    await user.click(within(streamingCard).getByRole("button", { name: /Show 21 more platforms/i }));

    for (let i = 1; i <= MAX_USER_STREAMING_SERVICES; i++) {
      await user.click(
        within(streamingCard).getByRole("button", {
          name: `Platform ${String(i).padStart(2, "0")}`,
        }),
      );
    }
    expect(within(streamingCard).getByText("30 / 30")).toBeInTheDocument();
    expect(within(streamingCard).getByText(/reached the maximum of 30/i)).toBeInTheDocument();
    expect(within(streamingCard).getByRole("button", { name: "Platform 31" })).toBeDisabled();

    // Search with no match
    await user.type(
      within(streamingCard).getByPlaceholderText(/Filter platforms in this region/i),
      "NopeXYZ",
    );
    expect(await within(streamingCard).findByText(/No platforms match "NopeXYZ"/i)).toBeInTheDocument();
  });

  it("handles blocked/throwing localStorage gracefully across skip, resume, and complete", async () => {
    const user = userEvent.setup();
    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("storage blocked");
    });
    vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("storage blocked");
    });
    vi.spyOn(Storage.prototype, "removeItem").mockImplementation(() => {
      throw new Error("storage blocked");
    });

    renderApp(["/"]);
    await user.click((await screen.findAllByRole("button", { name: /Skip for now/i }))[0]);
    const resumeBtn = await screen.findByRole("button", { name: /Resume quick setup/i });
    await user.click(resumeBtn);

    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /Finish setup/i }));
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Resume quick setup/i })).not.toBeInTheDocument();
  });

  it("scrolls to #calendar-feed and #notification-preferences in Settings and handles lazy targets with reduced-motion support", async () => {
    const scrollSpy = vi.fn();
    Element.prototype.scrollIntoView = scrollSpy;

    // 1. Reduced motion -> auto behavior
    const originalMatchMedia = window.matchMedia;
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: query === "(prefers-reduced-motion: reduce)",
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }));

    const calView = renderApp(["/settings#calendar-feed"]);
    expect(await screen.findByRole("heading", { name: /Calendar Subscription/i })).toBeInTheDocument();
    await waitFor(() => expect(scrollSpy).toHaveBeenCalledWith({ behavior: "auto", block: "start" }));
    calView.unmount();

    // 2. Notification preferences hash with default (non-reduced) motion -> smooth behavior
    scrollSpy.mockClear();
    window.matchMedia = vi.fn().mockImplementation((query: string) => ({
      matches: false,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    }));

    const notifView = renderApp(["/settings#notification-preferences"]);
    expect(await screen.findByRole("heading", { name: /Notification Preferences/i })).toBeInTheDocument();
    await waitFor(() => expect(scrollSpy).toHaveBeenCalledWith({ behavior: "smooth", block: "start" }));
    notifView.unmount();

    // 3. Lazy-mounted DOM target via MutationObserver (zero fixed sleeps)
    scrollSpy.mockClear();
    const cleanupObserver = scrollToHashTarget("late-mounted-target");
    expect(scrollSpy).not.toHaveBeenCalled();

    const lateEl = document.createElement("div");
    lateEl.id = "late-mounted-target";
    document.body.appendChild(lateEl);

    await waitFor(() => expect(scrollSpy).toHaveBeenCalledWith({ behavior: "smooth", block: "start" }));
    cleanupObserver();
    lateEl.remove();

    window.matchMedia = originalMatchMedia;
  });

  it("maintains strict EN/TR key parity for dashboard.json", () => {
    expect(collectKeys(enDashboard).sort()).toEqual(collectKeys(trDashboard).sort());
  });

  // =========================================================================
  // Remediation Regression Tests (H1, H2, H3, M1, M2, M3, M4, L1, L2)
  // =========================================================================

  it("H1 Scenario A: does not latch onboarding open from stale zero cache after following on Discover", async () => {
    const user = userEvent.setup();
    let followedCount = 0;
    let holdShowsRefetch = false;
    const showsRefetch: { resolve: (() => void) | null } = { resolve: null };
    let showsRefetchStarted = false;

    const makeFollowedDto = (): UserShowDto => ({
      show: makeShowSummary({ id: "tv-1", isFollowed: true, title: "Orbit Horizon" }),
      addedAt: "2026-12-29T00:00:00Z",
      isFavorite: false,
      trackingStatus: "watching",
      nextRelease: null,
      watchedCount: 0,
      totalEpisodes: 6,
    });

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json<PopularShowsResponse>({
            items:
              type === "anime"
                ? [
                    makeShowSummary({
                      id: "anime-1",
                      sourceKey: "anilist:202",
                      title: "Skyblade",
                      showType: "anime",
                      sources: ["anilist"],
                    }),
                  ]
                : [
                    makeShowSummary({
                      id: "tv-1",
                      sourceKey: "tvmaze:101",
                      title: "Orbit Horizon",
                      showType: "tv",
                      isFollowed: followedCount > 0,
                    }),
                  ],
            providers: [],
            source: type === "anime" ? "anilist" : "tvmaze",
          });
        }),
        http.get(`${BASE}/api/users/me/shows`, async () => {
          if (holdShowsRefetch) {
            showsRefetchStarted = true;
            await new Promise<void>((resolve) => {
              showsRefetch.resolve = resolve;
            });
          }
          return HttpResponse.json<Paged<UserShowDto>>({
            items: followedCount > 0 ? [makeFollowedDto()] : [],
            page: 1,
            pageSize: 6,
            totalCount: followedCount,
            totalPages: followedCount > 0 ? 1 : 0,
          });
        }),
        http.post(`${BASE}/api/shows/:id/follow`, () => {
          followedCount = 1;
          return HttpResponse.json(makeFollowedDto());
        }),
      );
    });

    // 1. New user lands on Dashboard -> zero-followed cache populated, onboarding visible.
    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();

    // 2. Navigate to Discover before completing onboarding.
    await user.click(screen.getByRole("link", { name: /Browse full catalog/i }));
    expect(await screen.findByRole("button", { name: /Follow Orbit Horizon/i })).toBeInTheDocument();

    // 3. Follow a show on Discover; hold the next /api/users/me/shows refetch deferred.
    holdShowsRefetch = true;
    await user.click(screen.getByRole("button", { name: /Follow Orbit Horizon/i }));
    expect(await screen.findByRole("button", { name: /Unfollow Orbit Horizon/i })).toBeInTheDocument();

    // 4. Return to Dashboard while /api/users/me/shows refetch is still pending (cache is stale 0).
    const mainNav = screen.getByRole("navigation", { name: /Main navigation/i });
    await user.click(within(mainNav).getByRole("link", { name: /Home/i }));
    await waitFor(() => expect(showsRefetchStarted).toBe(true));

    // Must NOT latch onboarding open while stale refetch is in flight.
    expect(
      screen.queryByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).not.toBeInTheDocument();

    // 5. Resolve refetch with totalCount: 1 -> normal dashboard renders and onboarding stays closed.
    holdShowsRefetch = false;
    showsRefetch.resolve?.();
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(
      screen.queryByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).not.toBeInTheDocument();
    await waitFor(() => expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBe("completed"));
  });

  it("H1 Scenario B: does not flash Resume banner from stale zero cache after dismissing and following on Discover", async () => {
    const user = userEvent.setup();
    let followedCount = 0;
    let holdShowsRefetch = false;
    const showsRefetch: { resolve: (() => void) | null } = { resolve: null };
    let showsRefetchStarted = false;

    const makeFollowedDto = (): UserShowDto => ({
      show: makeShowSummary({ id: "tv-1", isFollowed: true, title: "Orbit Horizon" }),
      addedAt: "2026-12-29T00:00:00Z",
      isFavorite: false,
      trackingStatus: "watching",
      nextRelease: null,
      watchedCount: 0,
      totalEpisodes: 6,
    });

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json<PopularShowsResponse>({
            items:
              type === "anime"
                ? [
                    makeShowSummary({
                      id: "anime-1",
                      sourceKey: "anilist:202",
                      title: "Skyblade",
                      showType: "anime",
                      sources: ["anilist"],
                    }),
                  ]
                : [
                    makeShowSummary({
                      id: "tv-1",
                      sourceKey: "tvmaze:101",
                      title: "Orbit Horizon",
                      showType: "tv",
                      isFollowed: followedCount > 0,
                    }),
                  ],
            providers: [],
            source: type === "anime" ? "anilist" : "tvmaze",
          });
        }),
        http.get(`${BASE}/api/users/me/shows`, async () => {
          if (holdShowsRefetch) {
            showsRefetchStarted = true;
            await new Promise<void>((resolve) => {
              showsRefetch.resolve = resolve;
            });
          }
          return HttpResponse.json<Paged<UserShowDto>>({
            items: followedCount > 0 ? [makeFollowedDto()] : [],
            page: 1,
            pageSize: 6,
            totalCount: followedCount,
            totalPages: followedCount > 0 ? 1 : 0,
          });
        }),
        http.post(`${BASE}/api/shows/:id/follow`, () => {
          followedCount = 1;
          return HttpResponse.json(makeFollowedDto());
        }),
      );
    });

    // Dismiss onboarding so status is "dismissed".
    await user.click((await screen.findAllByRole("button", { name: /Skip for now/i }))[0]);
    expect(await screen.findByRole("button", { name: /Resume quick setup/i })).toBeInTheDocument();
    expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBe("dismissed");

    // Navigate to Discover and follow a show while holding refetch.
    const mainNav = screen.getByRole("navigation", { name: /Main navigation/i });
    await user.click(within(mainNav).getByRole("link", { name: /Discover/i }));
    expect(await screen.findByRole("button", { name: /Follow Orbit Horizon/i })).toBeInTheDocument();

    holdShowsRefetch = true;
    await user.click(screen.getByRole("button", { name: /Follow Orbit Horizon/i }));
    expect(await screen.findByRole("button", { name: /Unfollow Orbit Horizon/i })).toBeInTheDocument();

    // Return to Dashboard while refetch is stale & fetching -> Resume banner MUST NOT flash.
    const homeNav = screen.getByRole("navigation", { name: /Main navigation/i });
    await user.click(within(homeNav).getByRole("link", { name: /Home/i }));
    await waitFor(() =>
      expect(
        within(screen.getByRole("navigation", { name: /Main navigation/i })).getByRole("link", {
          name: /Home/i,
        }),
      ).toHaveAttribute("aria-current", "page"),
    );
    await waitFor(() => expect(showsRefetchStarted).toBe(true));

    expect(screen.queryByRole("button", { name: /Resume quick setup/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();

    holdShowsRefetch = false;
    showsRefetch.resolve?.();
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Resume quick setup/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: /Welcome! Let's personalize/i })).not.toBeInTheDocument();
    await waitFor(() => expect(localStorage.getItem("ea_onboarding_prod020-user-1")).toBe("completed"));
  });

  it("H2: disables and handler-guards catalog toggles, chip removal, and Skip this step during an in-flight PUT", async () => {
    const user = userEvent.setup();
    let resolvePut!: () => void;
    const putBodies: unknown[] = [];
    let currentSaved: UserStreamingServiceDto[] = [];

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: currentSaved })),
        http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
          putBodies.push(await request.json());
          await new Promise<void>((resolve) => {
            resolvePut = resolve;
          });
          currentSaved = [
            makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
          ];
          return HttpResponse.json({ items: currentSaved });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Netflix" }));
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();

    // Start deferred PUT.
    await user.click(within(streamingCard).getByRole("button", { name: /Save services/i }));
    await waitFor(() => expect(putBodies).toHaveLength(1));

    // UI controls must be disabled while PUT is in flight.
    const huluBtn = within(streamingCard).getByRole("button", { name: "Hulu" });
    const removeNetflixBtn = within(streamingCard).getByRole("button", { name: /Remove Netflix/i });
    const skipStepBtn = within(streamingCard).getByRole("button", { name: /Skip this step/i });

    expect(huluBtn).toBeDisabled();
    expect(removeNetflixBtn).toBeDisabled();
    expect(skipStepBtn).toBeDisabled();

    // Exercise handler-level guards directly (simulating forced DOM click bypassing disabled attribute).
    huluBtn.removeAttribute("disabled");
    removeNetflixBtn.removeAttribute("disabled");
    skipStepBtn.removeAttribute("disabled");
    fireEvent.click(huluBtn);
    fireEvent.click(removeNetflixBtn);
    fireEvent.click(skipStepBtn);

    // Draft remains unchanged and step did not collapse.
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();
    expect(within(streamingCard).queryByText(/Streaming services step skipped/i)).not.toBeInTheDocument();

    // Resolve PUT -> exact payload committed cleanly.
    resolvePut();
    expect(await within(streamingCard).findByText(/Streaming services saved/i)).toBeInTheDocument();
    expect(putBodies).toEqual([{ platformKeys: ["tmdb:8"], countryCode: "US" }]);
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();
    expect(
      within(streamingCard).queryByRole("button", { name: "Hulu", pressed: true }),
    ).not.toBeInTheDocument();
  });

  it("H3: reconciles unsaved streaming selections on async primaryCountry updates without clobbering manual drafts", async () => {
    const user = userEvent.setup();
    let profileCountry = "US";
    const putBodies: unknown[] = [];
    const catalogCountries: string[] = [];

    const { qc } = renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me`, () =>
          HttpResponse.json(
            makeProfile({
              preferences: {
                language: "en",
                timeZone: "UTC",
                defaultCountryCode: profileCountry,
                theme: "dark",
                quietHoursEnabled: false,
                quietHoursStart: "22:00",
                quietHoursEnd: "08:00",
              },
              regions: [{ countryCode: profileCountry, isPrimary: true }],
            }),
          ),
        ),
        http.get(`${BASE}/api/users/me/streaming-services`, () =>
          HttpResponse.json({
            items: [makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" })],
          }),
        ),
        http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
          const country = (new URL(request.url).searchParams.get("country") ?? "US").toUpperCase();
          catalogCountries.push(country);
          return HttpResponse.json<DiscoverPlatformsResponse>({
            countryCode: country,
            source: "tmdb",
            items: country === "TR" ? TR_PLATFORMS : US_PLATFORMS,
            providers: [{ provider: "tmdb", status: "ok", message: null }],
          });
        }),
        http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
          putBodies.push(await request.json());
          return HttpResponse.json({
            items: [
              makeSavedService({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
              makeSavedService({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
            ],
          });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    expect(await within(streamingCard).findByText("1 / 30")).toBeInTheDocument();

    // Add unsaved US Hulu addition.
    await user.click(await within(streamingCard).findByRole("button", { name: "Hulu" }));
    expect(within(streamingCard).getByText("2 / 30")).toBeInTheDocument();

    // Async primaryCountry change (US -> TR) via profile refresh.
    profileCountry = "TR";
    await act(async () => {
      await qc.invalidateQueries({ queryKey: ["me"] });
    });

    // Unsaved Hulu cleared, saved Netflix preserved, notice shown, TR catalog fetched.
    expect(
      await within(streamingCard).findByText(
        /Cleared unsaved selections from United States after switching to Türkiye/i,
      ),
    ).toBeInTheDocument();
    expect(within(streamingCard).getByText("1 / 30")).toBeInTheDocument();
    expect(await within(streamingCard).findByRole("button", { name: "BluTV" })).toBeInTheDocument();
    expect(catalogCountries).toContain("TR");

    // Saving BluTV in TR must NOT contain stale US Hulu (tmdb:15).
    await user.click(within(streamingCard).getByRole("button", { name: "BluTV" }));
    await user.click(within(streamingCard).getByRole("button", { name: /Save services/i }));
    await waitFor(() => expect(putBodies).toHaveLength(1));
    expect(putBodies[0]).toEqual({ platformKeys: ["tmdb:341", "tmdb:8"], countryCode: "TR" });

    // Deliberate manual Step 1 country draft must NOT be overwritten by unrelated async primaryCountry update.
    await user.selectOptions(screen.getByLabelText(/Primary country/i), "US");
    expect(screen.getByLabelText(/Primary country/i)).toHaveValue("US");
    profileCountry = "TR";
    await act(async () => {
      qc.setQueryData(
        ["me"],
        makeProfile({
          preferences: {
            language: "en",
            timeZone: "UTC",
            defaultCountryCode: "TR",
            theme: "dark",
            quietHoursEnabled: false,
            quietHoursStart: "22:00",
            quietHoursEnd: "08:00",
          },
          regions: [{ countryCode: "TR", isPrimary: true }],
        }),
      );
    });
    expect(screen.getByLabelText(/Primary country/i)).toHaveValue("US");
  });

  it("M1: clears followedShowTitle when starter show is unfollowed and when onboarding is resumed", async () => {
    const user = userEvent.setup();
    const followedSet = new Set<string>();

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/shows/popular`, ({ request }) => {
          const type = new URL(request.url).searchParams.get("type");
          return HttpResponse.json<PopularShowsResponse>({
            items:
              type === "anime"
                ? [
                    makeShowSummary({
                      id: "anime-1",
                      sourceKey: "anilist:202",
                      title: "Skyblade",
                      showType: "anime",
                      sources: ["anilist"],
                      isFollowed: followedSet.has("anime-1"),
                    }),
                  ]
                : [
                    makeShowSummary({
                      id: "tv-1",
                      sourceKey: "tvmaze:101",
                      title: "Orbit Horizon",
                      showType: "tv",
                      isFollowed: followedSet.has("tv-1"),
                    }),
                  ],
            providers: [],
            source: type === "anime" ? "anilist" : "tvmaze",
          });
        }),
        http.post(`${BASE}/api/shows/:id/follow`, ({ params }) => {
          const id = String(params.id);
          followedSet.add(id);
          return HttpResponse.json({
            show: makeShowSummary({ id, isFollowed: true }),
            addedAt: "2026-12-29T00:00:00Z",
            isFavorite: false,
            trackingStatus: "watching",
            nextRelease: null,
            watchedCount: 0,
            totalEpisodes: 6,
          });
        }),
        http.delete(`${BASE}/api/shows/:id/follow`, ({ params }) => {
          followedSet.delete(String(params.id));
          return new HttpResponse(null, { status: 204 });
        }),
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: Array.from(followedSet).map((id) => ({
              show: makeShowSummary({ id, isFollowed: true }),
              addedAt: "2026-12-29T00:00:00Z",
              isFavorite: false,
              trackingStatus: "watching",
              nextRelease: null,
              watchedCount: 0,
              totalEpisodes: 6,
            })),
            page: 1,
            pageSize: 6,
            totalCount: followedSet.size,
            totalPages: followedSet.size > 0 ? 1 : 0,
          }),
        ),
      );
    });

    // Follow Orbit Horizon, then unfollow it, dismiss and resume, then finish onboarding.
    await user.click(await screen.findByRole("button", { name: /Follow Orbit Horizon/i }));
    expect(await screen.findByText(/1 show followed/i)).toBeInTheDocument();

    await user.click(await screen.findByRole("button", { name: /Unfollow Orbit Horizon/i }));
    await waitFor(() => expect(screen.queryByText(/1 show followed/i)).not.toBeInTheDocument());

    await user.click((await screen.findAllByRole("button", { name: /Skip for now/i }))[0]);
    const resumeBtn = await screen.findByRole("button", { name: /Resume quick setup/i });
    await user.click(resumeBtn);
    expect(
      await screen.findByRole("heading", { name: /Welcome! Let's personalize your release tracker/i }),
    ).toBeInTheDocument();
    expect(screen.queryByText(/1 show followed/i)).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: /Finish setup/i }));
    expect(await screen.findByRole("region", { name: /Up next to watch/i })).toBeInTheDocument();

    // Banner must use generic title and NOT claim to track Orbit Horizon.
    const nextStepsHeading = await screen.findByRole("heading", { name: /You're off to a great start!/i });
    expect(nextStepsHeading).toBeInTheDocument();
    expect(nextStepsHeading.textContent).not.toMatch(/Orbit Horizon/i);
  });

  it("M2: bounds MutationObserver lifetime, clears timeouts, and disconnects cleanly on match, timeout, cleanup, and StrictMode", () => {
    vi.useFakeTimers();
    const originalMO = globalThis.MutationObserver;
    const observers: Array<{ disconnect: ReturnType<typeof vi.fn>; cb: MutationCallback }> = [];

    class TrackingMutationObserver {
      disconnect = vi.fn();
      observe = vi.fn();
      takeRecords = vi.fn(() => []);
      constructor(cb: MutationCallback) {
        observers.push({ disconnect: this.disconnect, cb });
      }
    }

    globalThis.MutationObserver = TrackingMutationObserver as unknown as typeof MutationObserver;
    const scrollSpy = vi.fn();
    Element.prototype.scrollIntoView = scrollSpy;

    try {
      // 1. Target mounts later -> disconnects & cancels timer.
      const cleanupMount = scrollToHashTarget("m2-later");
      expect(observers).toHaveLength(1);
      const laterEl = document.createElement("div");
      laterEl.id = "m2-later";
      document.body.appendChild(laterEl);
      observers[0].cb([], observers[0] as unknown as MutationObserver);
      expect(scrollSpy).toHaveBeenCalledTimes(1);
      expect(observers[0].disconnect).toHaveBeenCalledTimes(1);
      cleanupMount();
      laterEl.remove();

      // 2. Target never mounts -> disconnects after bounded timeout, ignoring later insertions.
      scrollSpy.mockClear();
      const cleanupTimeout = scrollToHashTarget("m2-never");
      expect(observers).toHaveLength(2);
      vi.advanceTimersByTime(DEFAULT_HASH_SCROLL_TIMEOUT_MS);
      expect(observers[1].disconnect).toHaveBeenCalledTimes(1);
      const tooLate = document.createElement("div");
      tooLate.id = "m2-never";
      document.body.appendChild(tooLate);
      observers[1].cb([], observers[1] as unknown as MutationObserver);
      expect(scrollSpy).not.toHaveBeenCalled();
      cleanupTimeout();
      tooLate.remove();

      // 3. Explicit cleanup (hash change / unmount) disconnects immediately.
      const cleanupAbort = scrollToHashTarget("m2-abort");
      expect(observers).toHaveLength(3);
      cleanupAbort();
      expect(observers[2].disconnect).toHaveBeenCalledTimes(1);

      // 4. React StrictMode double-invoke leaves zero leaked observers.
      function StrictHashProbe() {
        useEffect(() => scrollToHashTarget("m2-strict"), []);
        return null;
      }
      const view = render(
        <StrictMode>
          <StrictHashProbe />
        </StrictMode>,
      );
      expect(observers).toHaveLength(5);
      // First StrictMode invocation cleaned up immediately; second cleaned up on unmount.
      expect(observers[3].disconnect).toHaveBeenCalledTimes(1);
      expect(observers[4].disconnect).toHaveBeenCalledTimes(0);
      view.unmount();
      expect(observers[4].disconnect).toHaveBeenCalledTimes(1);
    } finally {
      globalThis.MutationObserver = originalMO;
      vi.useRealTimers();
    }
  });

  it("M3: isolates in-flight save tokens across direct User A -> User B switch", async () => {
    const user = userEvent.setup();
    let currentUser = makeProfile({ id: "user-a", email: "a@example.com", displayName: "UserA" });
    let resolvePutA!: () => void;
    let resolvePutB!: () => void;
    const putRecords: Array<{ user: string; body: unknown }> = [];

    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(currentUser)),
      http.post(`${BASE}/api/auth/refresh`, () =>
        HttpResponse.json({
          accessToken: `token-${currentUser.id}`,
          user: {
            id: currentUser.id,
            email: currentUser.email,
            displayName: currentUser.displayName,
            createdAt: currentUser.createdAt,
          },
        }),
      ),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/platforms/discover`, () =>
        HttpResponse.json<DiscoverPlatformsResponse>({
          countryCode: "US",
          source: "tmdb",
          items: US_PLATFORMS,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
      http.get(`${BASE}/api/shows/popular`, () =>
        HttpResponse.json<PopularShowsResponse>({ items: [], providers: [], source: "tvmaze" }),
      ),
      http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
        const body = await request.json();
        const authHeader = request.headers.get("authorization") ?? "";
        if (authHeader.includes("token-user-a")) {
          putRecords.push({ user: "user-a", body });
          await new Promise<void>((resolve) => {
            resolvePutA = resolve;
          });
          return HttpResponse.json({
            items: [makeSavedService({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" })],
          });
        }
        putRecords.push({ user: "user-b", body });
        await new Promise<void>((resolve) => {
          resolvePutB = resolve;
        });
        return HttpResponse.json({
          items: [makeSavedService({ platformKey: "tmdb:337", tmdbProviderId: 337, displayName: "Disney+" })],
        });
      }),
    );

    api.setAccessToken("token-user-a");
    const qc = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });

    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter>
            <DashboardOnboarding
              onDismiss={vi.fn()}
              onComplete={vi.fn()}
              onShowFollowed={vi.fn()}
              followedCount={0}
            />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    // User A selects Hulu and starts deferred PUT.
    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    await user.click(await within(streamingCard).findByRole("button", { name: "Hulu" }));
    await user.click(within(streamingCard).getByRole("button", { name: /Save services/i }));
    await waitFor(() => expect(putRecords).toHaveLength(1));

    // Switch directly to User B while User A's PUT is still in flight.
    currentUser = makeProfile({ id: "user-b", email: "b@example.com", displayName: "UserB" });
    await act(async () => {
      await api.auth.refresh();
    });

    // User B selects Disney+ and starts deferred PUT.
    await user.click(await within(streamingCard).findByRole("button", { name: "Disney+" }));
    await user.click(within(streamingCard).getByRole("button", { name: /Save services/i }));
    await waitFor(() => expect(putRecords).toHaveLength(2));

    // Resolve User A's stale PUT -> User B MUST stay in saving state and NOT be overwritten by Hulu.
    await act(async () => {
      resolvePutA();
    });
    expect(within(streamingCard).getByRole("button", { name: /Saving/i })).toBeDisabled();
    expect(within(streamingCard).queryByText(/Streaming services saved/i)).not.toBeInTheDocument();
    expect(within(streamingCard).queryByRole("button", { name: /Remove Hulu/i })).not.toBeInTheDocument();
    expect(within(streamingCard).getByRole("button", { name: /Remove Disney\+/i })).toBeInTheDocument();

    // Resolve User B's PUT -> User B succeeds cleanly with Disney+.
    await act(async () => {
      resolvePutB();
    });
    expect(await within(streamingCard).findByText(/Streaming services saved/i)).toBeInTheDocument();
    expect(within(streamingCard).getByRole("button", { name: /Remove Disney\+/i })).toBeInTheDocument();
    expect(putRecords).toEqual([
      { user: "user-a", body: { platformKeys: ["tmdb:15"], countryCode: "US" } },
      { user: "user-b", body: { platformKeys: ["tmdb:337"], countryCode: "US" } },
    ]);
  });

  it("M4: displays aria-busy loading states for deferred saved-services and catalog requests", async () => {
    let resolveSaved!: () => void;
    let resolveCatalog!: () => void;

    renderApp(["/"], () => {
      server.use(
        http.get(`${BASE}/api/users/me/streaming-services`, async () => {
          await new Promise<void>((resolve) => {
            resolveSaved = resolve;
          });
          return HttpResponse.json({ items: [] });
        }),
        http.get(`${BASE}/api/platforms/discover`, async () => {
          await new Promise<void>((resolve) => {
            resolveCatalog = resolve;
          });
          return HttpResponse.json<DiscoverPlatformsResponse>({
            countryCode: "US",
            source: "tmdb",
            items: US_PLATFORMS,
            providers: [{ provider: "tmdb", status: "ok", message: null }],
          });
        }),
      );
    });

    const streamingCard = await screen.findByRole("region", { name: /Choose your streaming services/i });
    const savedBusy = await within(streamingCard).findByRole("status");
    expect(savedBusy).toHaveAttribute("aria-busy", "true");

    resolveSaved();
    await waitFor(() => {
      const busyRegions = within(streamingCard)
        .queryAllByRole("status")
        .filter((el) => el.getAttribute("aria-busy") === "true");
      expect(busyRegions.length).toBeGreaterThanOrEqual(1);
    });

    resolveCatalog();
    expect(await within(streamingCard).findByRole("button", { name: "Netflix" })).toBeInTheDocument();
  });

  it("L1: re-navigating to the same Settings hash triggers scrollIntoView again", async () => {
    const user = userEvent.setup();
    const scrollSpy = vi.fn();
    Element.prototype.scrollIntoView = scrollSpy;

    function NavHelper() {
      const navigate = useNavigate();
      return (
        <button type="button" onClick={() => void navigate("/settings#calendar-feed")}>
          Jump to Calendar Feed
        </button>
      );
    }

    api.setAccessToken("prod020-token");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/notifications/preferences`, () =>
        HttpResponse.json({
          enabled: true,
          channels: ["in_app"],
          airedNotificationsEnabled: true,
          releaseChangeNotificationsEnabled: true,
          quietHoursEnabled: false,
          quietHoursStart: "22:00",
          quietHoursEnd: "08:00",
        }),
      ),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/push/config`, () =>
        HttpResponse.json({ enabled: false, publicKey: null }),
      ),
      http.get(`${BASE}/api/notifications/email/config`, () =>
        HttpResponse.json({
          enabled: false,
          configured: false,
          configurationStatus: "not_configured",
          canDeliver: false,
          availabilityReason: "smtp_not_configured",
          cooldownUntil: null,
          requireVerifiedEmail: false,
          emailConfirmed: false,
          unsubscribedAt: null,
          deliverySuppressedAt: null,
          deliverySuppressionReason: null,
          failureCount: 0,
          lastDeliveredAt: null,
        }),
      ),
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/feed`, () =>
        HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
      ),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/platforms/discover`, () =>
        HttpResponse.json<DiscoverPlatformsResponse>({
          countryCode: "US",
          source: "tmdb",
          items: US_PLATFORMS,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
    );

    const qc = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });

    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/settings#calendar-feed"]}>
            <NavHelper />
            <Toaster />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByRole("heading", { name: /Calendar Subscription/i })).toBeInTheDocument();
    await waitFor(() => expect(scrollSpy).toHaveBeenCalledTimes(1));

    // Re-navigate to the exact same hash (creates a new location.key).
    await user.click(screen.getByRole("button", { name: /Jump to Calendar Feed/i }));
    await waitFor(() => expect(scrollSpy).toHaveBeenCalledTimes(2));
  });

  it("L2: clears onboarding logically when getItem succeeds but removeItem throws, keeping users isolated", () => {
    const store = new Map<string, string>([
      ["ea_onboarding_u1", "dismissed"],
      ["ea_onboarding_u2", "dismissed"],
    ]);

    vi.spyOn(Storage.prototype, "getItem").mockImplementation((key) => store.get(key) ?? null);
    vi.spyOn(Storage.prototype, "setItem").mockImplementation((key, value) => {
      store.set(key, value);
    });
    vi.spyOn(Storage.prototype, "removeItem").mockImplementation(() => {
      throw new Error("removeItem denied");
    });

    expect(getOnboardingStatus("u1")).toBe("dismissed");
    expect(getOnboardingStatus("u2")).toBe("dismissed");

    clearOnboardingStatus("u1");
    expect(getOnboardingStatus("u1")).toBeNull();
    // Other user remains unaffected.
    expect(getOnboardingStatus("u2")).toBe("dismissed");

    // Subsequent explicit set replaces the cleared sentinel cleanly.
    setOnboardingStatus("u1", "completed");
    expect(getOnboardingStatus("u1")).toBe("completed");
    expect(getOnboardingStatus("u2")).toBe("dismissed");
  });
});
