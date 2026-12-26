import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { delay, http, HttpResponse } from "msw";
import { toast } from "sonner";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AppRoutes } from "@/App";
import { AuthProvider } from "@/lib/auth";
import { api } from "@/lib/utils";
import { patchShowFollowInRecommendations } from "@/features/shows/recommendationCache";
import enShows from "@/locales/en/shows.json";
import trShows from "@/locales/tr/shows.json";
import { server } from "./setup";
import type { ShowDetailDto, ShowRecommendationItemDto, UserProfileDto } from "@episodealert/shared-types";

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

function makeProfile(language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id: "88888888-8888-8888-8888-888888888888",
    email: "recs@example.com",
    displayName: "RecsTester",
    createdAt: "2026-11-18T10:00:00Z",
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

function makeShow(id = "show-source", isFollowed = false): ShowDetailDto {
  return {
    id,
    sourceKey: "anilist:700001",
    title: "Aether Journey",
    originalTitle: "エーテルの旅",
    overview: "Main show overview.",
    posterUrl: null,
    backdropUrl: null,
    showType: "anime",
    status: "running",
    firstAirDate: "2026-01-01",
    year: 2026,
    genres: ["Adventure", "Fantasy"],
    originCountry: "JP",
    isFollowed,
    isDemo: false,
    sources: ["anilist"],
    endDate: null,
    originalLanguage: "ja",
    network: "Madhouse",
    seasons: [],
    externalIds: [],
    tracking: isFollowed
      ? {
          isFavorite: false,
          trackingStatus: "watching",
          addedAt: "2026-11-18T10:00:00Z",
          watchedCount: 0,
          totalEpisodes: 0,
          notificationsMuted: false,
        }
      : null,
    nextRelease: null,
    lastSyncedAt: "2026-11-18T10:00:00Z",
    attribution: [],
  };
}

function makeRec(
  overrides: Partial<ShowRecommendationItemDto> & { sourceKey: string; title: string },
): ShowRecommendationItemDto {
  return {
    id: null,
    originalTitle: null,
    overview: null,
    posterUrl: null,
    backdropUrl: null,
    showType: "anime",
    status: "running",
    firstAirDate: "2026-04-01",
    year: 2026,
    genres: ["Fantasy"],
    originCountry: "JP",
    isFollowed: false,
    isDemo: false,
    sources: ["anilist"],
    relationType: "similar",
    ...overrides,
  };
}

function renderShowDetail(
  showId: string,
  extraHandlers: Parameters<typeof server.use> = [],
  lang: "en" | "tr" = "en",
  showFollowed = false,
) {
  setAppLanguage(lang);
  api.setAccessToken("test-access-token");
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile(lang))),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/shows/${showId}`, () => HttpResponse.json(makeShow(showId, showFollowed))),
    http.get(`${BASE}/api/shows/${showId}/releases`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/shows/${showId}/availability`, () =>
      HttpResponse.json({ showId, countryCode: "US", status: "no_data", platforms: [], attribution: null }),
    ),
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
          <MemoryRouter initialEntries={[`/shows/${showId}`]}>
            <Routes>
              <Route path="/*" element={<AppRoutes />} />
            </Routes>
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

describe("M5.2-1 — Show Detail Similar & Related Shows", () => {
  afterEach(() => {
    cleanup();
    setAppLanguage("en");
    vi.restoreAllMocks();
  });

  it("maintains strict EN/TR localization key parity for recommendations", () => {
    expect(collectKeys(trShows.detail.recommendations)).toEqual(collectKeys(enShows.detail.recommendations));
  });

  it("renders loading state without blocking primary Show Detail, then displays related and similar sections with heading hierarchy", async () => {
    const showId = "show-rec-loading";
    let releaseRecs!: () => void;
    const recsGate = new Promise<void>((resolve) => {
      releaseRecs = resolve;
    });

    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, async () => {
        await recsGate;
        return HttpResponse.json({
          showId,
          items: [
            makeRec({
              sourceKey: "anilist:2",
              title: "Aether Sequel",
              relationType: "sequel",
              id: "local-seq",
              isFollowed: true,
            }),
            makeRec({ sourceKey: "anilist:3", title: "Aether Prequel", relationType: "prequel" }),
            makeRec({ sourceKey: "anilist:4", title: "Aether Side", relationType: "side_story" }),
            makeRec({ sourceKey: "anilist:5", title: "Aether Spin", relationType: "spin_off" }),
            makeRec({ sourceKey: "anilist:6", title: "Starlight Similar", relationType: "similar" }),
          ],
          providers: [{ provider: "anilist", status: "ok", message: null }],
        });
      }),
    ]);

    // Primary Show Detail renders immediately while recommendations are pending
    expect(await screen.findByRole("heading", { level: 1, name: "Aether Journey" })).toBeInTheDocument();
    expect(screen.getByText("Loading recommendations...")).toBeInTheDocument();

    releaseRecs();

    const section = await screen.findByRole("region", { name: "Similar & Related Shows" });
    expect(
      within(section).getByRole("heading", { level: 2, name: "Similar & Related Shows" }),
    ).toBeInTheDocument();
    expect(within(section).getByRole("heading", { level: 3, name: "Related Entries" })).toBeInTheDocument();
    expect(within(section).getByRole("heading", { level: 3, name: "Similar Shows" })).toBeInTheDocument();
    expect(within(section).getByRole("heading", { level: 4, name: "Aether Sequel" })).toBeInTheDocument();
    expect(within(section).getByRole("heading", { level: 4, name: "Starlight Similar" })).toBeInTheDocument();

    expect(within(section).getByText("Sequel")).toBeInTheDocument();
    expect(within(section).getByText("Prequel")).toBeInTheDocument();
    expect(within(section).getByText("Side Story")).toBeInTheDocument();
    expect(within(section).getByText("Spin-off")).toBeInTheDocument();
    // Followed state hydrated from API response
    expect(within(section).getByRole("button", { name: "Unfollow Aether Sequel" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(within(section).getByRole("button", { name: "Follow Starlight Similar" })).toHaveAttribute(
      "aria-pressed",
      "false",
    );
  });

  it("renders Turkish localization labels accurately", async () => {
    const showId = "show-rec-tr";
    renderShowDetail(
      showId,
      [
        http.get(`${BASE}/api/shows/${showId}/recommendations`, () =>
          HttpResponse.json({
            showId,
            items: [
              makeRec({ sourceKey: "anilist:2", title: "Devam Serisi", relationType: "sequel" }),
              makeRec({ sourceKey: "anilist:3", title: "Benzer Seri", relationType: "similar" }),
            ],
            providers: [{ provider: "anilist", status: "ok", message: null }],
          }),
        ),
      ],
      "tr",
    );

    const section = await screen.findByRole("region", { name: "Benzer ve İlgili Yapımlar" });
    expect(within(section).getByRole("heading", { level: 3, name: "İlgili Yapımlar" })).toBeInTheDocument();
    expect(within(section).getByRole("heading", { level: 3, name: "Benzer Yapımlar" })).toBeInTheDocument();
    expect(within(section).getByText("Devam")).toBeInTheDocument();
  });

  it("caps displayed recommendations at 12 items defensively", async () => {
    const showId = "show-rec-cap";
    const items = Array.from({ length: 15 }, (_, idx) =>
      makeRec({
        sourceKey: `tmdb:${100 + idx}`,
        title: `Rec ${idx + 1}`,
        showType: "tv",
        relationType: "similar",
      }),
    );
    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, () =>
        HttpResponse.json({
          showId,
          items,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
    ]);

    const section = await screen.findByRole("region", { name: "Similar Shows" });
    const listItems = await within(section).findAllByRole("listitem");
    expect(listItems).toHaveLength(12);
    expect(within(section).queryByText("Rec 13")).not.toBeInTheDocument();
  });

  it("shows empty state and not-configured state distinctly", async () => {
    const showId = "show-rec-empty";
    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, () =>
        HttpResponse.json({
          showId,
          items: [],
          providers: [{ provider: "tmdb", status: "not_configured", message: null }],
        }),
      ),
    ]);

    expect(
      await screen.findByText(
        "Recommendations are unavailable because the external data provider is not configured on this server.",
      ),
    ).toBeInTheDocument();

    cleanup();
    const showId2 = "show-rec-empty-2";
    renderShowDetail(showId2, [
      http.get(`${BASE}/api/shows/${showId2}/recommendations`, () =>
        HttpResponse.json({
          showId: showId2,
          items: [],
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
    ]);

    expect(
      await screen.findByText("No similar or related titles available for this show yet."),
    ).toBeInTheDocument();
  });

  it("handles recoverable error state with retry without breaking main show follow", async () => {
    const user = userEvent.setup();
    const showId = "show-rec-err";
    let attempts = 0;
    let sourceFollowCalls = 0;

    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, () => {
        attempts += 1;
        if (attempts === 1) {
          return HttpResponse.json(
            { title: "Unavailable", status: 503, code: "provider_unavailable" },
            { status: 503 },
          );
        }
        return HttpResponse.json({
          showId,
          items: [makeRec({ sourceKey: "anilist:9", title: "Recovered Show", relationType: "similar" })],
          providers: [{ provider: "anilist", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/${showId}/follow`, () => {
        sourceFollowCalls += 1;
        return HttpResponse.json({
          show: makeShow(showId, true),
          addedAt: "2026-11-18T10:00:00Z",
          isFavorite: false,
          trackingStatus: "watching",
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 0,
        });
      }),
    ]);

    expect(await screen.findByText("Could not load recommendations right now.")).toBeInTheDocument();

    // Primary follow button still works even when recommendations fail
    await user.click(screen.getByRole("button", { name: "Follow" }));
    await waitFor(() => expect(sourceFollowCalls).toBe(1));

    await user.click(screen.getByRole("button", { name: "Retry" }));
    expect(await screen.findByRole("heading", { name: "Recovered Show" })).toBeInTheDocument();
    expect(attempts).toBe(2);
  });

  it("navigates directly for imported recommendations and imports before navigating for unimported ones", async () => {
    const user = userEvent.setup();
    const showId = "show-rec-nav";
    let importCalls = 0;

    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, () =>
        HttpResponse.json({
          showId,
          items: [
            makeRec({
              sourceKey: "anilist:80",
              title: "Imported Target",
              id: "imported-target-id",
              isFollowed: false,
            }),
            makeRec({
              sourceKey: "anilist:81",
              title: "Unimported Target",
              id: null,
              isFollowed: false,
            }),
          ],
          providers: [{ provider: "anilist", status: "ok", message: null }],
        }),
      ),
      http.get(`${BASE}/api/shows/imported-target-id`, () =>
        HttpResponse.json({ ...makeShow("imported-target-id", false), title: "Imported Target" }),
      ),
      http.get(`${BASE}/api/shows/imported-target-id/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/imported-target-id/availability`, () =>
        HttpResponse.json({
          showId: "imported-target-id",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
      http.post(`${BASE}/api/shows/import`, async ({ request }) => {
        const body = (await request.json()) as { sourceKey: string };
        importCalls += 1;
        expect(body.sourceKey).toBe("anilist:81");
        return HttpResponse.json({ id: "newly-imported-81" });
      }),
      http.get(`${BASE}/api/shows/newly-imported-81`, () =>
        HttpResponse.json({ ...makeShow("newly-imported-81", false), title: "Unimported Target" }),
      ),
      http.get(`${BASE}/api/shows/newly-imported-81/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/newly-imported-81/availability`, () =>
        HttpResponse.json({
          showId: "newly-imported-81",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
    ]);

    const importedHeading = await screen.findByRole("heading", { name: "Imported Target" });
    await user.click(importedHeading);
    await waitFor(() => expect(importCalls).toBe(0));
    expect(await screen.findByRole("heading", { level: 1, name: "Imported Target" })).toBeInTheDocument();

    cleanup();
    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, () =>
        HttpResponse.json({
          showId,
          items: [
            makeRec({
              sourceKey: "anilist:81",
              title: "Unimported Target",
              id: null,
              isFollowed: false,
            }),
          ],
          providers: [{ provider: "anilist", status: "ok", message: null }],
        }),
      ),
      http.post(`${BASE}/api/shows/import`, async ({ request }) => {
        const body = (await request.json()) as { sourceKey: string };
        importCalls += 1;
        expect(body.sourceKey).toBe("anilist:81");
        return HttpResponse.json({ id: "newly-imported-81" });
      }),
      http.get(`${BASE}/api/shows/newly-imported-81`, () =>
        HttpResponse.json({ ...makeShow("newly-imported-81", false), title: "Unimported Target" }),
      ),
      http.get(`${BASE}/api/shows/newly-imported-81/releases`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/shows/newly-imported-81/availability`, () =>
        HttpResponse.json({
          showId: "newly-imported-81",
          countryCode: "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      ),
    ]);

    const unimportedHeading = await screen.findByRole("heading", { name: "Unimported Target" });
    await user.click(unimportedHeading);
    expect(await screen.findByRole("heading", { level: 1, name: "Unimported Target" })).toBeInTheDocument();
    expect(importCalls).toBe(1);
  });

  it("imports and follows unimported recommendation, prevents duplicate submits, avoids extra recommendations refetch, and handles failure", async () => {
    const user = userEvent.setup();
    const showId = "show-rec-follow";
    let recsCalls = 0;
    let importCalls = 0;
    let followCalls = 0;
    const toastErrorSpy = vi.spyOn(toast, "error");

    renderShowDetail(showId, [
      http.get(`${BASE}/api/shows/${showId}/recommendations`, () => {
        recsCalls += 1;
        return HttpResponse.json({
          showId,
          items: [
            makeRec({ sourceKey: "anilist:50", title: "New Anime", id: null, isFollowed: false }),
            makeRec({ sourceKey: "anilist:51", title: "Failing Anime", id: "local-fail", isFollowed: false }),
          ],
          providers: [{ provider: "anilist", status: "ok", message: null }],
        });
      }),
      http.post(`${BASE}/api/shows/import`, async () => {
        importCalls += 1;
        await delay(80);
        return HttpResponse.json({ id: "imported-50" });
      }),
      http.post(`${BASE}/api/shows/imported-50/follow`, () => {
        followCalls += 1;
        return HttpResponse.json({
          show: makeShow("imported-50", true),
          addedAt: "2026-11-18T10:00:00Z",
          isFavorite: false,
          trackingStatus: "watching",
          nextRelease: null,
          watchedCount: 0,
          totalEpisodes: 0,
        });
      }),
      http.post(`${BASE}/api/shows/local-fail/follow`, () =>
        HttpResponse.json(
          { title: "Server Error", detail: "Could not follow right now.", status: 500 },
          { status: 500 },
        ),
      ),
    ]);

    const followNewBtn = await screen.findByRole("button", { name: "Follow New Anime" });
    await user.dblClick(followNewBtn);

    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Unfollow New Anime" })).toHaveAttribute(
        "aria-pressed",
        "true",
      );
    });
    expect(importCalls).toBe(1);
    expect(followCalls).toBe(1);
    // Syncing cache must not trigger an unnecessary extra GET /recommendations
    expect(recsCalls).toBe(1);

    // Failed follow leaves UI state uncorrupted
    const failBtn = screen.getByRole("button", { name: "Follow Failing Anime" });
    await user.click(failBtn);
    await waitFor(() => expect(toastErrorSpy).toHaveBeenCalled());
    expect(screen.getByRole("button", { name: "Follow Failing Anime" })).toHaveAttribute(
      "aria-pressed",
      "false",
    );
    expect(recsCalls).toBe(1);
  });

  it("patches cached recommendations follow state across shows via shared helper", () => {
    const qc = new QueryClient();
    qc.setQueryData(["shows", "recommendations", "show-a"], {
      showId: "show-a",
      items: [
        makeRec({ sourceKey: "anilist:10", title: "Target B", id: "show-b", isFollowed: true }),
        makeRec({ sourceKey: "anilist:11", title: "Other C", id: "show-c", isFollowed: true }),
      ],
      providers: [{ provider: "anilist", status: "ok", message: null }],
    });

    patchShowFollowInRecommendations(qc, "show-b", false);

    const updated = qc.getQueryData<{
      showId: string;
      items: ShowRecommendationItemDto[];
    }>(["shows", "recommendations", "show-a"]);
    expect(updated?.items[0].isFollowed).toBe(false);
    expect(updated?.items[1].isFollowed).toBe(true);
  });

  it("updates cached recommendations when unfollowing a show from My Shows", async () => {
    const user = userEvent.setup();
    setAppLanguage("en");
    api.setAccessToken("test-access-token");

    const followedShow = makeRec({
      sourceKey: "anilist:200",
      title: "Cached Rec Show",
      id: "show-200",
      isFollowed: true,
    });

    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile("en"))),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/platforms`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/platforms/availability`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/shows`, () =>
        HttpResponse.json({
          items: [
            {
              show: followedShow,
              addedAt: "2026-11-18T10:00:00Z",
              isFavorite: false,
              trackingStatus: "watching",
              nextRelease: null,
              watchedCount: 0,
              totalEpisodes: 0,
              notificationsMuted: false,
            },
          ],
          page: 1,
          pageSize: 20,
          totalCount: 1,
          totalPages: 1,
        }),
      ),
      http.delete(`${BASE}/api/shows/show-200/follow`, () => new HttpResponse(null, { status: 204 })),
    );

    const qc = new QueryClient({
      defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
    });
    qc.setQueryData(["shows", "recommendations", "show-source"], {
      showId: "show-source",
      items: [followedShow],
      providers: [{ provider: "anilist", status: "ok", message: null }],
    });

    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/my-shows"]}>
            <Routes>
              <Route path="/*" element={<AppRoutes />} />
            </Routes>
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    await screen.findByRole("link", { name: "Cached Rec Show" });
    await user.click(screen.getByRole("button", { name: /^Remove$/i }));
    const dialog = await screen.findByRole("alertdialog");
    await user.click(within(dialog).getByRole("button", { name: /^Remove$/i }));

    await waitFor(() => {
      const updated = qc.getQueryData<{
        showId: string;
        items: ShowRecommendationItemDto[];
      }>(["shows", "recommendations", "show-source"]);
      expect(updated?.items[0].isFollowed).toBe(false);
    });
  });
});
