import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { toast, Toaster } from "sonner";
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
  NextUnwatchedEpisodeDto,
  Paged,
  ShowDetailDto,
  TrackingStatus,
  UserProfileDto,
  UserShowDto,
} from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

const SHOW_A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const SHOW_B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const SHOW_SPECIAL = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const SHOW_CAUGHT_UP = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
const SHOW_MISSING_EP = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";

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

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "user-prod019-t4",
    email: "prod019t4@example.com",
    displayName: "QuickWatchTester",
    createdAt: "2026-12-26T10:00:00Z",
    preferences: {
      language,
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

function makeNextEp(overrides: Partial<NextUnwatchedEpisodeDto> = {}): NextUnwatchedEpisodeDto {
  return {
    episodeId: "ep-1",
    seasonNumber: 1,
    episodeNumber: 3,
    episodeName: "The Crossing",
    airDate: "2026-12-20",
    scheduledAtUtc: "2026-12-20T20:00:00Z",
    isTimeKnown: true,
    countryCode: "US",
    releaseStatus: "aired_confirmed",
    ...overrides,
  };
}

function makeUserShow(
  id: string,
  title: string,
  overrides: Partial<{
    trackingStatus: TrackingStatus;
    watchedCount: number;
    totalEpisodes: number;
    airedUnwatchedCount: number;
    nextUnwatchedEpisode: NextUnwatchedEpisodeDto | null;
  }> = {},
): UserShowDto {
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
    trackingStatus: overrides.trackingStatus ?? "watching",
    nextRelease: null,
    watchedCount: overrides.watchedCount ?? 2,
    totalEpisodes: overrides.totalEpisodes ?? 10,
    notificationsMuted: false,
    airedUnwatchedCount: overrides.airedUnwatchedCount ?? 0,
    nextUnwatchedEpisode: overrides.nextUnwatchedEpisode ?? null,
  };
}

function makeDetail(
  id: string,
  title: string,
  trackingStatus: TrackingStatus,
  watchedCount: number,
): ShowDetailDto {
  return {
    ...makeUserShow(id, title, { trackingStatus, watchedCount }).show,
    id,
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    seasons: [],
    externalIds: [],
    tracking: {
      isFavorite: false,
      trackingStatus,
      addedAt: "2026-12-01T10:00:00Z",
      watchedCount,
      totalEpisodes: 10,
      notificationsMuted: false,
    },
    nextRelease: null,
    lastSyncedAt: "2026-12-01T10:00:00Z",
    attribution: [],
  };
}

function renderMyShows(options: { lang?: "en" | "tr"; handlers?: Parameters<typeof server.use> }) {
  const lang = options.lang ?? "en";
  setAppLanguage(lang);
  api.setAccessToken("prod019-t4-token");

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: [] })),
    http.get(`${BASE}/api/shows/:id/releases`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/shows/:id/availability`, ({ params }) =>
      HttpResponse.json({
        showId: String(params.id),
        countryCode: "US",
        status: "no_data",
        platforms: [],
        attribution: null,
      }),
    ),
  );
  if (options.handlers && options.handlers.length > 0) {
    server.use(...options.handlers);
  }

  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/my-shows"]}>
            <Toaster />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

function getCard(title: string): HTMLElement {
  return screen.getByRole("link", { name: title }).closest("div.rounded-2xl") as HTMLElement;
}

describe("PROD-019-T4 — MyShowsPage quick-watch actions & smart status transitions", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  it("renders quick-watch only for eligible regular aired-unwatched episodes and excludes Season 0, zero count, and missing episode", async () => {
    renderMyShows({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [
              makeUserShow(SHOW_A, "Regular Show", {
                airedUnwatchedCount: 2,
                nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-reg", seasonNumber: 1, episodeNumber: 3 }),
              }),
              makeUserShow(SHOW_SPECIAL, "Specials Only", {
                airedUnwatchedCount: 1,
                nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-sp", seasonNumber: 0, episodeNumber: 1 }),
              }),
              makeUserShow(SHOW_CAUGHT_UP, "Caught Up Show", {
                airedUnwatchedCount: 0,
                nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-zero", seasonNumber: 1, episodeNumber: 1 }),
              }),
              makeUserShow(SHOW_MISSING_EP, "Missing Next Ep", {
                airedUnwatchedCount: 2,
                nextUnwatchedEpisode: null,
              }),
            ],
            page: 1,
            pageSize: 20,
            totalCount: 4,
            totalPages: 1,
          }),
        ),
      ],
    });

    await screen.findByRole("link", { name: "Regular Show" });

    const regularCard = getCard("Regular Show");
    const btn = within(regularCard).getByTestId("quick-watch-button");
    expect(btn).toHaveTextContent("Mark S01E03 watched");
    expect(btn).toHaveAttribute("aria-label", "Mark Regular Show S01E03 as watched");
    expect(regularCard.querySelectorAll("a button")).toHaveLength(0);

    expect(within(getCard("Specials Only")).queryByTestId("quick-watch-button")).not.toBeInTheDocument();
    expect(within(getCard("Caught Up Show")).queryByTestId("quick-watch-button")).not.toBeInTheDocument();
    expect(within(getCard("Missing Next Ep")).queryByTestId("quick-watch-button")).not.toBeInTheDocument();
  });

  it("prevents rapid double-clicks, disables same-show inline status select, and keeps unrelated cards interactive", async () => {
    const putCalls: string[] = [];
    const gate: { resolve: (() => void) | null } = { resolve: null };

    renderMyShows({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [
              makeUserShow(SHOW_A, "Show Alpha", {
                trackingStatus: "plan_to_watch",
                airedUnwatchedCount: 2,
                nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-a1", seasonNumber: 1, episodeNumber: 1 }),
              }),
              makeUserShow(SHOW_B, "Show Beta", {
                trackingStatus: "watching",
                airedUnwatchedCount: 1,
                nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-b1", seasonNumber: 2, episodeNumber: 4 }),
              }),
            ],
            page: 1,
            pageSize: 20,
            totalCount: 2,
            totalPages: 1,
          }),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, async ({ params }) => {
          const id = String(params.episodeId);
          putCalls.push(id);
          if (id === "ep-a1") {
            await new Promise<void>((resolve) => {
              gate.resolve = resolve;
            });
          }
          return HttpResponse.json({
            episodeId: id,
            showId: id === "ep-a1" ? SHOW_A : SHOW_B,
            watchedAt: "2026-12-26T18:00:00Z",
            previousTrackingStatus: id === "ep-a1" ? "plan_to_watch" : "watching",
            currentTrackingStatus: "watching",
            trackingStatusChanged: id === "ep-a1",
          });
        }),
      ],
    });

    await screen.findByRole("link", { name: "Show Alpha" });
    const cardA = getCard("Show Alpha");
    const cardB = getCard("Show Beta");
    const btnA = within(cardA).getByTestId("quick-watch-button");
    const selectA = within(cardA).getByRole("combobox", { name: "Tracking status for Show Alpha" });
    const btnB = within(cardB).getByTestId("quick-watch-button");

    // Synchronous double-click triggers only ONE request.
    fireEvent.click(btnA);
    fireEvent.click(btnA);

    await waitFor(() => {
      expect(btnA).toBeDisabled();
      expect(btnA).toHaveAttribute("aria-busy", "true");
      expect(selectA).toBeDisabled();
    });
    expect(putCalls).toEqual(["ep-a1"]);

    // Optimistic updates applied immediately for Show Alpha:
    expect(within(cardA).getByRole("progressbar")).toHaveAttribute("aria-valuenow", "3");
    expect(within(cardA).getByTestId("aired-unwatched-badge")).toHaveTextContent("1 unwatched");
    expect(selectA).toHaveValue("watching");

    // Unrelated Show Beta stays interactive!
    expect(btnB).not.toBeDisabled();
    fireEvent.click(btnB);
    await waitFor(() => expect(putCalls).toContain("ep-b1"));

    gate.resolve?.();
    await waitFor(() => expect(selectA).not.toBeDisabled());
  });

  it("handles optimistic PlanToWatch->Watching, Paused->Watching, authoritative Watching->Completed without premature flip, and Dropped preservation", async () => {
    const user = userEvent.setup();
    const toastSuccess = vi.spyOn(toast, "success");
    const toastInfo = vi.spyOn(toast, "info");
    const gates: Record<string, () => void> = {};

    const stateMap = new Map<string, UserShowDto>([
      [
        "plan",
        makeUserShow("show-plan", "Plan Show", {
          trackingStatus: "plan_to_watch",
          watchedCount: 0,
          totalEpisodes: 5,
          airedUnwatchedCount: 2,
          nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-plan", seasonNumber: 1, episodeNumber: 1 }),
        }),
      ],
      [
        "paused",
        makeUserShow("show-paused", "Paused Show", {
          trackingStatus: "paused",
          watchedCount: 1,
          totalEpisodes: 5,
          airedUnwatchedCount: 1,
          nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-paused", seasonNumber: 1, episodeNumber: 2 }),
        }),
      ],
      [
        "complete",
        makeUserShow("show-complete", "Ending Show", {
          trackingStatus: "watching",
          watchedCount: 4,
          totalEpisodes: 5,
          airedUnwatchedCount: 1,
          nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-complete", seasonNumber: 1, episodeNumber: 5 }),
        }),
      ],
      [
        "dropped",
        makeUserShow("show-dropped", "Dropped Show", {
          trackingStatus: "dropped",
          watchedCount: 1,
          totalEpisodes: 5,
          airedUnwatchedCount: 1,
          nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-dropped", seasonNumber: 1, episodeNumber: 2 }),
        }),
      ],
    ]);

    const { qc } = renderMyShows({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: Array.from(stateMap.values()),
            page: 1,
            pageSize: 20,
            totalCount: stateMap.size,
            totalPages: 1,
          }),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, async ({ params }) => {
          const epId = String(params.episodeId);
          await new Promise<void>((resolve) => {
            gates[epId] = resolve;
          });
          if (epId === "ep-plan") {
            stateMap.set("plan", {
              ...stateMap.get("plan")!,
              trackingStatus: "watching",
              watchedCount: 1,
              airedUnwatchedCount: 1,
              nextUnwatchedEpisode: null,
            });
            return HttpResponse.json({
              episodeId: epId,
              showId: "show-plan",
              watchedAt: "2026-12-26T18:00:00Z",
              previousTrackingStatus: "plan_to_watch",
              currentTrackingStatus: "watching",
              trackingStatusChanged: true,
            });
          }
          if (epId === "ep-paused") {
            stateMap.set("paused", {
              ...stateMap.get("paused")!,
              trackingStatus: "watching",
              watchedCount: 2,
              airedUnwatchedCount: 0,
              nextUnwatchedEpisode: null,
            });
            return HttpResponse.json({
              episodeId: epId,
              showId: "show-paused",
              watchedAt: "2026-12-26T18:00:00Z",
              previousTrackingStatus: "paused",
              currentTrackingStatus: "watching",
              trackingStatusChanged: true,
            });
          }
          if (epId === "ep-complete") {
            stateMap.set("complete", {
              ...stateMap.get("complete")!,
              trackingStatus: "completed",
              watchedCount: 5,
              airedUnwatchedCount: 0,
              nextUnwatchedEpisode: null,
            });
            return HttpResponse.json({
              episodeId: epId,
              showId: "show-complete",
              watchedAt: "2026-12-26T18:00:00Z",
              previousTrackingStatus: "watching",
              currentTrackingStatus: "completed",
              trackingStatusChanged: true,
            });
          }
          stateMap.set("dropped", {
            ...stateMap.get("dropped")!,
            trackingStatus: "dropped",
            watchedCount: 2,
            airedUnwatchedCount: 0,
            nextUnwatchedEpisode: null,
          });
          return HttpResponse.json({
            episodeId: epId,
            showId: "show-dropped",
            watchedAt: "2026-12-26T18:00:00Z",
            previousTrackingStatus: "dropped",
            currentTrackingStatus: "dropped",
            trackingStatusChanged: false,
          });
        }),
      ],
    });

    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");
    await screen.findByRole("link", { name: "Plan Show" });

    // 1. PlanToWatch -> Watching (optimistic + confirmed toast + full invalidation)
    await user.click(within(getCard("Plan Show")).getByTestId("quick-watch-button"));
    await waitFor(() =>
      expect(
        within(getCard("Plan Show")).getByRole("combobox", { name: "Tracking status for Plan Show" }),
      ).toHaveValue("watching"),
    );
    gates["ep-plan"]?.();
    await waitFor(() => {
      expect(toastSuccess).toHaveBeenCalledWith("Marked Plan Show S01E01 as watched");
      expect(toastInfo).toHaveBeenCalledWith("Plan Show moved to Watching");
    });

    for (const key of [
      ["watchlist"],
      ["progress", "up-next"],
      ["calendar"],
      ["users", "stats"],
      ["shows", "detail", "show-plan"],
      ["shows", "episodes", "show-plan"],
      ["shows", "releases", "show-plan"],
      ["notifications", "upcoming"],
    ]) {
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: key });
    }

    // 2. Paused -> Watching
    await user.click(within(getCard("Paused Show")).getByTestId("quick-watch-button"));
    await waitFor(() =>
      expect(
        within(getCard("Paused Show")).getByRole("combobox", { name: "Tracking status for Paused Show" }),
      ).toHaveValue("watching"),
    );
    gates["ep-paused"]?.();
    await waitFor(() => {
      expect(toastInfo).toHaveBeenCalledWith("Paused Show resumed — now Watching");
    });

    // 3. Watching -> Completed must NOT flip optimistically while in flight.
    await user.click(within(getCard("Ending Show")).getByTestId("quick-watch-button"));
    await waitFor(() => expect(gates["ep-complete"]).toBeDefined());
    expect(
      within(getCard("Ending Show")).getByRole("combobox", { name: "Tracking status for Ending Show" }),
    ).toHaveValue("watching");
    gates["ep-complete"]?.();
    await waitFor(() => {
      expect(
        within(getCard("Ending Show")).getByRole("combobox", { name: "Tracking status for Ending Show" }),
      ).toHaveValue("completed");
      expect(toastInfo).toHaveBeenCalledWith("Ending Show marked as Completed");
    });

    // 4. Dropped stays Dropped with NO transition toast.
    const infoCallsBeforeDropped = toastInfo.mock.calls.length;
    await user.click(within(getCard("Dropped Show")).getByTestId("quick-watch-button"));
    await waitFor(() => expect(gates["ep-dropped"]).toBeDefined());
    expect(
      within(getCard("Dropped Show")).getByRole("combobox", { name: "Tracking status for Dropped Show" }),
    ).toHaveValue("dropped");
    gates["ep-dropped"]?.();
    await waitFor(() => {
      expect(toastSuccess).toHaveBeenCalledWith("Marked Dropped Show S01E02 as watched");
    });
    expect(toastInfo.mock.calls.length).toBe(infoCallsBeforeDropped);
  });

  it("rolls back only the failed card on error without overwriting a concurrent succeeding card", async () => {
    const toastError = vi.spyOn(toast, "error");
    const resolvers: Record<string, () => void> = {};

    const serverState = new Map<string, UserShowDto>([
      [
        SHOW_A,
        makeUserShow(SHOW_A, "Failing Show", {
          trackingStatus: "plan_to_watch",
          watchedCount: 1,
          totalEpisodes: 5,
          airedUnwatchedCount: 2,
          nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-fail", seasonNumber: 1, episodeNumber: 2 }),
        }),
      ],
      [
        SHOW_B,
        makeUserShow(SHOW_B, "Succeeding Show", {
          trackingStatus: "plan_to_watch",
          watchedCount: 0,
          totalEpisodes: 5,
          airedUnwatchedCount: 1,
          nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-ok", seasonNumber: 1, episodeNumber: 1 }),
        }),
      ],
    ]);

    renderMyShows({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: Array.from(serverState.values()),
            page: 1,
            pageSize: 20,
            totalCount: 2,
            totalPages: 1,
          }),
        ),
        http.put(`${BASE}/api/episodes/:episodeId/progress`, async ({ params }) => {
          const epId = String(params.episodeId);
          await new Promise<void>((resolve) => {
            resolvers[epId] = resolve;
          });
          if (epId === "ep-fail") {
            return HttpResponse.json({ title: "Server Error", status: 500 }, { status: 500 });
          }
          serverState.set(SHOW_B, {
            ...serverState.get(SHOW_B)!,
            trackingStatus: "watching",
            watchedCount: 1,
            airedUnwatchedCount: 0,
            nextUnwatchedEpisode: null,
          });
          return HttpResponse.json({
            episodeId: epId,
            showId: SHOW_B,
            watchedAt: "2026-12-26T18:00:00Z",
            previousTrackingStatus: "plan_to_watch",
            currentTrackingStatus: "watching",
            trackingStatusChanged: true,
          });
        }),
      ],
    });

    await screen.findByRole("link", { name: "Failing Show" });
    fireEvent.click(within(getCard("Failing Show")).getByTestId("quick-watch-button"));
    fireEvent.click(within(getCard("Succeeding Show")).getByTestId("quick-watch-button"));

    await waitFor(() => {
      expect(resolvers["ep-fail"]).toBeDefined();
      expect(resolvers["ep-ok"]).toBeDefined();
    });

    // Succeed Show B first, then fail Show A -> Show B must stay updated while Show A rolls back cleanly.
    await act(async () => {
      resolvers["ep-ok"]?.();
    });
    await waitFor(() =>
      expect(
        within(getCard("Succeeding Show")).getByRole("combobox", {
          name: "Tracking status for Succeeding Show",
        }),
      ).toHaveValue("watching"),
    );

    await act(async () => {
      resolvers["ep-fail"]?.();
    });

    await waitFor(() => {
      expect(toastError).toHaveBeenCalled();
      const cardA = getCard("Failing Show");
      expect(within(cardA).getByRole("progressbar")).toHaveAttribute("aria-valuenow", "1");
      expect(within(cardA).getByTestId("aired-unwatched-badge")).toHaveTextContent("2 unwatched");
      expect(within(cardA).getByRole("combobox", { name: "Tracking status for Failing Show" })).toHaveValue(
        "plan_to_watch",
      );
      expect(within(cardA).getByTestId("quick-watch-button")).not.toBeDisabled();
    });

    // Show B kept its successful update!
    const cardB = getCard("Succeeding Show");
    expect(within(cardB).getByRole("progressbar")).toHaveAttribute("aria-valuenow", "1");
    expect(within(cardB).getByRole("combobox", { name: "Tracking status for Succeeding Show" })).toHaveValue(
      "watching",
    );
  });

  it("synchronizes quick-watch tracking status transition when navigating from My Shows to Show Detail", async () => {
    const user = userEvent.setup();
    let status: TrackingStatus = "plan_to_watch";
    let watched = 0;

    renderMyShows({
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [
              makeUserShow(SHOW_A, "Sync Series", {
                trackingStatus: status,
                watchedCount: watched,
                totalEpisodes: 10,
                airedUnwatchedCount: watched === 0 ? 1 : 0,
                nextUnwatchedEpisode:
                  watched === 0
                    ? makeNextEp({ episodeId: "ep-sync", seasonNumber: 1, episodeNumber: 1 })
                    : null,
              }),
            ],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
        http.get(`${BASE}/api/shows/${SHOW_A}`, () =>
          HttpResponse.json(makeDetail(SHOW_A, "Sync Series", status, watched)),
        ),
        http.put(`${BASE}/api/episodes/ep-sync/progress`, () => {
          status = "watching";
          watched = 1;
          return HttpResponse.json({
            episodeId: "ep-sync",
            showId: SHOW_A,
            watchedAt: "2026-12-26T18:00:00Z",
            previousTrackingStatus: "plan_to_watch",
            currentTrackingStatus: "watching",
            trackingStatusChanged: true,
          });
        }),
      ],
    });

    const card = getCard(await screen.findByRole("link", { name: "Sync Series" }).then(() => "Sync Series"));
    await user.click(within(card).getByTestId("quick-watch-button"));
    await waitFor(() =>
      expect(within(card).getByRole("combobox", { name: "Tracking status for Sync Series" })).toHaveValue(
        "watching",
      ),
    );

    await user.click(screen.getByRole("link", { name: "Sync Series" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Sync Series" })).toBeInTheDocument();
    expect(await screen.findByRole("combobox", { name: /Tracking status/i })).toHaveValue("watching");
  });

  it("supports keyboard activation, Turkish labels (S01B03), Turkish transition toasts, and EN/TR parity", async () => {
    expect(collectKeys(enCommon as Record<string, unknown>)).toEqual(
      collectKeys(trCommon as Record<string, unknown>),
    );
    expect(collectKeys(enShows as Record<string, unknown>)).toEqual(
      collectKeys(trShows as Record<string, unknown>),
    );

    const user = userEvent.setup();
    const toastInfo = vi.spyOn(toast, "info");

    renderMyShows({
      lang: "tr",
      handlers: [
        http.get(`${BASE}/api/users/me/shows`, () =>
          HttpResponse.json<Paged<UserShowDto>>({
            items: [
              makeUserShow(SHOW_A, "Türkçe Dizi", {
                trackingStatus: "plan_to_watch",
                airedUnwatchedCount: 1,
                nextUnwatchedEpisode: makeNextEp({ episodeId: "ep-tr", seasonNumber: 1, episodeNumber: 3 }),
              }),
            ],
            page: 1,
            pageSize: 20,
            totalCount: 1,
            totalPages: 1,
          }),
        ),
        http.put(`${BASE}/api/episodes/ep-tr/progress`, () =>
          HttpResponse.json({
            episodeId: "ep-tr",
            showId: SHOW_A,
            watchedAt: "2026-12-26T18:00:00Z",
            previousTrackingStatus: "plan_to_watch",
            currentTrackingStatus: "watching",
            trackingStatusChanged: true,
          }),
        ),
      ],
    });

    await screen.findByRole("link", { name: "Türkçe Dizi" });
    const btn = within(getCard("Türkçe Dizi")).getByTestId("quick-watch-button");
    expect(btn).toHaveTextContent("S01B03 izlendi işaretle");
    expect(btn).toHaveAttribute("aria-label", "Türkçe Dizi S01B03 bölümünü izlendi olarak işaretle");

    btn.focus();
    await user.keyboard("{Enter}");

    await waitFor(() => {
      expect(toastInfo).toHaveBeenCalledWith("Türkçe Dizi İzleniyor durumuna geçti");
    });
  });
});
