import { expect, test, type Page } from "@playwright/test";
import type {
  CalendarItemDto,
  EpisodeDto,
  EpisodeProgressDto,
  Language,
  NextUnwatchedEpisodeDto,
  Paged,
  RegionDto,
  ShowDetailDto,
  ShowStatus,
  ShowType,
  ThemePreference,
  TrackingStatus,
  UpNextItemDto,
  UserProfileDto,
  UserShowDto,
  UserStatsDto,
} from "@episodealert/shared-types";

interface ContrastMeasurement {
  label: string;
  foreground: string;
  background: string;
  ratio: number;
  required: number;
  pass: boolean;
}

interface ContrastReport {
  theme: "light" | "dark";
  surface: string;
  measurements: ContrastMeasurement[];
  missingSelectors: string[];
}

interface ResponsiveAuditEntry {
  lang: Language;
  vp: string;
  surface: string;
  scrollWidth: number;
  clientWidth: number;
  docOverflow: boolean;
  nestedInteractive: number;
  outOfViewport: string[];
  overlaps: Array<[string, string]>;
  clippedLabels: string[];
}

interface TargetSizeEntry {
  label: string;
  width: number;
  height: number;
  below24: boolean;
  spacingExceptionPass: boolean;
  minCenterDistanceToUndersizedNeighbor: number | null;
  violatesSc258: boolean;
}

interface MockEpisodeRecord {
  id: string;
  seasonNumber: number;
  episodeNumber: number;
  name: string;
  airDate: string;
  scheduledAtUtc: string;
  isWatched: boolean;
  isAired: boolean;
  releaseStatus: "aired_confirmed" | "scheduled";
}

interface MockShowRecord {
  id: string;
  title: string;
  showType: ShowType;
  status: ShowStatus;
  isFollowed: boolean;
  isFavorite: boolean;
  notificationsMuted: boolean;
  trackingStatus: TrackingStatus;
  completeRegularSync: boolean;
  addedAt: string;
  episodes: MockEpisodeRecord[];
}

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Turkey" },
];

const SHOW_PLAN = "11111111-1111-4111-8111-111111111111";
const SHOW_PAUSED = "22222222-2222-4222-8222-222222222222";
const SHOW_FINALE = "33333333-3333-4333-8333-333333333333";
const SHOW_RUNNING = "44444444-4444-4444-8444-444444444444";
const SHOW_SPECIAL_ONLY = "55555555-5555-4555-8555-555555555555";
const SHOW_DROPPED = "66666666-6666-4666-8666-666666666666";
const SHOW_CAUGHT_UP = "77777777-7777-4777-8777-777777777777";
const SHOW_UNFOLLOWED = "88888888-8888-4888-8888-888888888888";

function getTodayUtcKey(): string {
  return new Date().toISOString().slice(0, 10);
}

function addDaysUtcKey(dateKey: string, deltaDays: number): string {
  const [y, m, d] = dateKey.split("-").map(Number);
  const dt = new Date(Date.UTC(y, m - 1, d + deltaDays));
  return dt.toISOString().slice(0, 10);
}

function makeInitialShows(todayKey: string): MockShowRecord[] {
  const past1 = addDaysUtcKey(todayKey, -3);
  const past2 = addDaysUtcKey(todayKey, -1);
  const future1 = addDaysUtcKey(todayKey, 5);

  return [
    {
      id: SHOW_PLAN,
      title: "Alpha Signal",
      showType: "tv",
      status: "running",
      isFollowed: true,
      isFavorite: true,
      notificationsMuted: false,
      trackingStatus: "plan_to_watch",
      completeRegularSync: true,
      addedAt: "2026-12-01T10:00:00Z",
      episodes: [
        {
          id: "ep-plan-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "First Contact",
          airDate: past1,
          scheduledAtUtc: `${past1}T18:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-plan-2",
          seasonNumber: 1,
          episodeNumber: 2,
          name: "Echo Drift",
          airDate: past2,
          scheduledAtUtc: `${past2}T18:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-plan-3",
          seasonNumber: 1,
          episodeNumber: 3,
          name: "Future Pulse",
          airDate: future1,
          scheduledAtUtc: `${future1}T18:00:00Z`,
          isWatched: false,
          isAired: false,
          releaseStatus: "scheduled",
        },
      ],
    },
    {
      id: SHOW_PAUSED,
      title: "Beta Horizon With A Remarkably Long Television Series Title",
      showType: "anime",
      status: "running",
      isFollowed: true,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "paused",
      completeRegularSync: true,
      addedAt: "2026-12-02T10:00:00Z",
      episodes: [
        {
          id: "ep-paused-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Awakening",
          airDate: past1,
          scheduledAtUtc: `${past1}T19:00:00Z`,
          isWatched: true,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-paused-2",
          seasonNumber: 1,
          episodeNumber: 2,
          name: "Return Path",
          airDate: todayKey,
          scheduledAtUtc: `${todayKey}T01:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
    {
      id: SHOW_FINALE,
      title: "Gamma Finale",
      showType: "tv",
      status: "ended",
      isFollowed: true,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "watching",
      completeRegularSync: true,
      addedAt: "2026-12-03T10:00:00Z",
      episodes: [
        {
          id: "ep-fin-0",
          seasonNumber: 0,
          episodeNumber: 1,
          name: "Director Commentary",
          airDate: past1,
          scheduledAtUtc: `${past1}T12:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-fin-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Prelude",
          airDate: past1,
          scheduledAtUtc: `${past1}T20:00:00Z`,
          isWatched: true,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-fin-2",
          seasonNumber: 1,
          episodeNumber: 2,
          name: "Last Broadcast",
          airDate: todayKey,
          scheduledAtUtc: `${todayKey}T02:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
    {
      id: SHOW_RUNNING,
      title: "Delta Ongoing",
      showType: "tv",
      status: "running",
      isFollowed: true,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "watching",
      completeRegularSync: true,
      addedAt: "2026-12-04T10:00:00Z",
      episodes: [
        {
          id: "ep-run-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Pilot",
          airDate: past2,
          scheduledAtUtc: `${past2}T20:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
    {
      id: SHOW_SPECIAL_ONLY,
      title: "Epsilon Specials Only",
      showType: "tv",
      status: "ended",
      isFollowed: true,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "completed",
      completeRegularSync: true,
      addedAt: "2026-12-05T10:00:00Z",
      episodes: [
        {
          id: "ep-spec-0",
          seasonNumber: 0,
          episodeNumber: 1,
          name: "Holiday Special",
          airDate: past2,
          scheduledAtUtc: `${past2}T15:00:00Z`,
          isWatched: true,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-spec-0b",
          seasonNumber: 0,
          episodeNumber: 2,
          name: "Behind the Scenes",
          airDate: past1,
          scheduledAtUtc: `${past1}T15:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
        {
          id: "ep-spec-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Series Wrap",
          airDate: past1,
          scheduledAtUtc: `${past1}T21:00:00Z`,
          isWatched: true,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
    {
      id: SHOW_DROPPED,
      title: "Zeta Dropped",
      showType: "tv",
      status: "running",
      isFollowed: true,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "dropped",
      completeRegularSync: true,
      addedAt: "2026-12-06T10:00:00Z",
      episodes: [
        {
          id: "ep-drop-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Abandoned Lead",
          airDate: past1,
          scheduledAtUtc: `${past1}T16:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
    {
      id: SHOW_CAUGHT_UP,
      title: "Eta Caught Up",
      showType: "tv",
      status: "running",
      isFollowed: true,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "watching",
      completeRegularSync: true,
      addedAt: "2026-12-07T10:00:00Z",
      episodes: [
        {
          id: "ep-cu-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Already Done",
          airDate: past1,
          scheduledAtUtc: `${past1}T17:00:00Z`,
          isWatched: true,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
    {
      id: SHOW_UNFOLLOWED,
      title: "Theta Unfollowed",
      showType: "tv",
      status: "ended",
      isFollowed: false,
      isFavorite: false,
      notificationsMuted: false,
      trackingStatus: "plan_to_watch",
      completeRegularSync: true,
      addedAt: "2026-12-08T10:00:00Z",
      episodes: [
        {
          id: "ep-unf-1",
          seasonNumber: 1,
          episodeNumber: 1,
          name: "Stranger Episode",
          airDate: past1,
          scheduledAtUtc: `${past1}T14:00:00Z`,
          isWatched: false,
          isAired: true,
          releaseStatus: "aired_confirmed",
        },
      ],
    },
  ];
}

function getAiredUnwatchedRegularEpisodes(show: MockShowRecord): MockEpisodeRecord[] {
  return show.episodes
    .filter((ep) => ep.seasonNumber > 0 && ep.isAired && !ep.isWatched)
    .sort((a, b) => a.seasonNumber - b.seasonNumber || a.episodeNumber - b.episodeNumber);
}

function toUserShowDto(show: MockShowRecord): UserShowDto {
  const regularEpisodes = show.episodes.filter((ep) => ep.seasonNumber > 0);
  const watchedCount = regularEpisodes.filter((ep) => ep.isWatched).length;
  const airedUnwatched = getAiredUnwatchedRegularEpisodes(show);
  const nextEp = airedUnwatched[0] ?? null;
  const futureEp =
    show.episodes
      .filter((ep) => !ep.isAired)
      .sort((a, b) => a.scheduledAtUtc.localeCompare(b.scheduledAtUtc))[0] ?? null;

  const nextUnwatchedEpisode: NextUnwatchedEpisodeDto | null = nextEp
    ? {
        episodeId: nextEp.id,
        seasonNumber: nextEp.seasonNumber,
        episodeNumber: nextEp.episodeNumber,
        episodeName: nextEp.name,
        airDate: nextEp.airDate,
        scheduledAtUtc: nextEp.scheduledAtUtc,
        isTimeKnown: true,
        countryCode: "US",
        releaseStatus: nextEp.releaseStatus,
      }
    : null;

  return {
    show: {
      id: show.id,
      sourceKey: `tmdb:tv:${show.id}`,
      title: show.title,
      originalTitle: null,
      overview: `${show.title} overview`,
      posterUrl: null,
      backdropUrl: null,
      showType: show.showType,
      status: show.status,
      firstAirDate: "2026-01-01",
      year: 2026,
      genres: ["Drama"],
      originCountry: "US",
      isFollowed: show.isFollowed,
      isDemo: false,
      sources: ["tmdb"],
    },
    addedAt: show.addedAt,
    isFavorite: show.isFavorite,
    trackingStatus: show.trackingStatus,
    nextRelease: futureEp
      ? {
          releaseId: `rel-${futureEp.id}`,
          episodeId: futureEp.id,
          showId: show.id,
          showTitle: show.title,
          showType: show.showType,
          posterUrl: null,
          seasonNumber: futureEp.seasonNumber,
          episodeNumber: futureEp.episodeNumber,
          episodeName: futureEp.name,
          scheduledAtUtc: futureEp.scheduledAtUtc,
          isTimeKnown: true,
          countryCode: "US",
          isRegionalMatch: true,
          status: "scheduled",
          confidence: "high",
          source: "tmdb",
          network: "HBO",
          platform: null,
          isFollowed: show.isFollowed,
          isWatched: futureEp.isWatched,
          lastVerifiedAt: "2026-12-26T00:00:00Z",
          isDemo: false,
        }
      : null,
    watchedCount,
    totalEpisodes: regularEpisodes.length,
    notificationsMuted: show.notificationsMuted,
    airedUnwatchedCount: airedUnwatched.length,
    nextUnwatchedEpisode,
  };
}

function toShowDetailDto(show: MockShowRecord): ShowDetailDto {
  const regularEpisodes = show.episodes.filter((ep) => ep.seasonNumber > 0);
  const seasonNumbers = Array.from(new Set(show.episodes.map((e) => e.seasonNumber))).sort((a, b) => a - b);

  return {
    id: show.id,
    sourceKey: `tmdb:tv:${show.id}`,
    title: show.title,
    originalTitle: null,
    overview: `${show.title} overview`,
    posterUrl: null,
    backdropUrl: null,
    showType: show.showType,
    status: show.status,
    firstAirDate: "2026-01-01",
    endDate: null,
    originalLanguage: "en",
    network: "HBO",
    year: 2026,
    genres: ["Drama"],
    originCountry: "US",
    isFollowed: show.isFollowed,
    isDemo: false,
    sources: ["tmdb"],
    externalIds: [],
    nextRelease: null,
    lastSyncedAt: "2026-12-26T00:00:00Z",
    attribution: [],
    seasons: seasonNumbers.map((sn) => {
      const eps = show.episodes.filter((e) => e.seasonNumber === sn);
      return {
        id: `season-${show.id}-${sn}`,
        seasonNumber: sn,
        name: sn === 0 ? "Specials" : `Season ${sn}`,
        overview: null,
        airDate: eps[0]?.airDate ?? null,
        episodeCount: eps.length,
        watchedCount: eps.filter((e) => e.isWatched).length,
      };
    }),
    tracking: show.isFollowed
      ? {
          isFavorite: show.isFavorite,
          trackingStatus: show.trackingStatus,
          addedAt: show.addedAt,
          watchedCount: regularEpisodes.filter((e) => e.isWatched).length,
          totalEpisodes: regularEpisodes.length,
          notificationsMuted: show.notificationsMuted,
        }
      : null,
  };
}

function toEpisodeDtos(show: MockShowRecord): EpisodeDto[] {
  return show.episodes.map((ep) => ({
    id: ep.id,
    seasonNumber: ep.seasonNumber,
    episodeNumber: ep.episodeNumber,
    name: ep.name,
    overview: null,
    runtime: 45,
    airDate: ep.airDate,
    isWatched: ep.isWatched,
    releases: [
      {
        id: `rel-${ep.id}`,
        countryCode: "US",
        scheduledAtUtc: ep.scheduledAtUtc,
        isTimeKnown: true,
        status: ep.releaseStatus,
        confidence: "high",
        source: "tmdb",
        network: "HBO",
        platform: null,
        lastVerifiedAt: "2026-12-26T00:00:00Z",
      },
    ],
  }));
}

function applyMarkTransition(show: MockShowRecord, ep: MockEpisodeRecord): EpisodeProgressDto {
  const prev = show.trackingStatus;
  let next = prev;
  if (show.isFollowed && ep.seasonNumber > 0) {
    if (prev === "plan_to_watch" || prev === "paused") {
      next = "watching";
    }
    const regularEpisodes = show.episodes.filter((e) => e.seasonNumber > 0);
    const allRegularWatched = regularEpisodes.length > 0 && regularEpisodes.every((e) => e.isWatched);
    if (
      (next === "watching" || prev === "watching") &&
      (show.status === "ended" || show.status === "canceled") &&
      show.completeRegularSync &&
      allRegularWatched
    ) {
      next = "completed";
    }
    show.trackingStatus = next;
  }
  return {
    episodeId: ep.id,
    showId: show.id,
    watchedAt: "2026-12-26T18:00:00Z",
    previousTrackingStatus: show.isFollowed ? prev : null,
    currentTrackingStatus: show.isFollowed ? show.trackingStatus : null,
    trackingStatusChanged: show.isFollowed && next !== prev,
  };
}

function applyUnmarkTransition(show: MockShowRecord, ep: MockEpisodeRecord) {
  if (show.isFollowed && ep.seasonNumber > 0 && show.trackingStatus === "completed") {
    show.trackingStatus = "watching";
  }
}

async function setupSmartWatchlistApi(
  page: Page,
  options: {
    language?: Language;
    theme?: ThemePreference;
    failPutEpisodeIds?: Set<string>;
    holdPutEpisodeId?: { episodeId: string; gate: Promise<void>; onHit?: () => void };
    holdWatchlist?: { gate: Promise<void> };
  } = {},
) {
  const todayKey = getTodayUtcKey();
  const state = {
    language: options.language ?? ("en" as Language),
    theme: options.theme ?? ("dark" as ThemePreference),
    shows: makeInitialShows(todayKey),
    putProgressCalls: [] as string[],
    deleteProgressCalls: [] as string[],
    watchlistRequests: [] as string[],
    forceEmptyWatchlist: false,
  };

  await page.addInitScript(
    ({ lang, theme }: { lang: string; theme: string }) => {
      localStorage.setItem("ea_lang", lang);
      localStorage.setItem("ea_theme", theme);
    },
    { lang: state.language, theme: state.theme },
  );

  const makeProfile = (): UserProfileDto => ({
    id: "prod019-e2e-user",
    email: "prod019.e2e@example.com",
    displayName: "Watchlist Tester",
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language: state.language,
      timeZone: "UTC",
      defaultCountryCode: "US",
      theme: state.theme,
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: "US", isPrimary: true }],
  });

  await page.route("**/api/**", async (route) => {
    const req = route.request();
    const url = new URL(req.url());
    const path = url.pathname;
    const method = req.method();

    if (path === "/api/auth/refresh" && method === "POST") {
      const profile = makeProfile();
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          accessToken: "prod019-e2e-token",
          expiresAt: "2099-01-01T00:00:00Z",
          user: {
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
            createdAt: profile.createdAt,
          },
        }),
      });
    }

    if (path === "/api/users/me" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(makeProfile()),
      });
    }

    if (path === "/api/users/me/preferences" && method === "PUT") {
      const body = req.postDataJSON() as { theme?: ThemePreference; language?: Language };
      if (body?.theme) state.theme = body.theme;
      if (body?.language) state.language = body.language;
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(makeProfile()),
      });
    }

    if (path === "/api/users/me/streaming-services" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ items: [] }),
      });
    }

    if (path === "/api/regions" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(REGIONS),
      });
    }

    if (path === "/api/platforms" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify([]),
      });
    }

    if (path === "/api/platforms/availability" && method === "GET") {
      const rawShowIds = url.searchParams.get("showIds") ?? "";
      const ids = rawShowIds ? rawShowIds.split(",").filter(Boolean) : [];
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(ids.map((showId) => ({ showId, platforms: [] }))),
      });
    }

    if (path === "/api/users/me/shows" && method === "GET") {
      state.watchlistRequests.push(url.search);
      if (options.holdWatchlist) {
        await options.holdWatchlist.gate;
      }

      if (state.forceEmptyWatchlist) {
        const empty: Paged<UserShowDto> = {
          items: [],
          page: 1,
          pageSize: 20,
          totalCount: 0,
          totalPages: 0,
        };
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify(empty),
        });
      }

      const q = (url.searchParams.get("q") ?? "").trim().toLowerCase();
      const type = url.searchParams.get("type") ?? "";
      const status = url.searchParams.get("status") ?? "";
      const favorite = url.searchParams.get("favorite") === "true";
      const muted = url.searchParams.get("muted") === "true";
      const unwatchedOnly = url.searchParams.get("unwatchedOnly") === "true";
      const sort = url.searchParams.get("sort") ?? "title";
      const pageNum = Math.max(1, Number(url.searchParams.get("page") ?? "1"));
      const pageSize = Math.max(1, Number(url.searchParams.get("pageSize") ?? "20"));

      let items = state.shows.filter((s) => s.isFollowed).map(toUserShowDto);
      if (q) items = items.filter((item) => item.show.title.toLowerCase().includes(q));
      if (type) items = items.filter((item) => item.show.showType === type);
      if (status) items = items.filter((item) => item.trackingStatus === status);
      if (favorite) items = items.filter((item) => item.isFavorite);
      if (muted) items = items.filter((item) => item.notificationsMuted);
      if (unwatchedOnly) {
        if (!status) {
          items = items.filter((item) => item.trackingStatus !== "dropped");
        }
        items = items.filter((item) => (item.airedUnwatchedCount ?? 0) > 0);
      }

      items.sort((a, b) => {
        if (sort === "added_desc") return b.addedAt.localeCompare(a.addedAt);
        return a.show.title.localeCompare(b.show.title);
      });

      const totalCount = items.length;
      const totalPages = totalCount === 0 ? 0 : Math.ceil(totalCount / pageSize);
      const start = (pageNum - 1) * pageSize;
      const paged: Paged<UserShowDto> = {
        items: items.slice(start, start + pageSize),
        page: pageNum,
        pageSize,
        totalCount,
        totalPages,
      };
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(paged),
      });
    }

    const showStatusMatch = path.match(/^\/api\/users\/me\/shows\/([^/]+)$/);
    if (showStatusMatch && method === "PUT") {
      const show = state.shows.find((s) => s.id === showStatusMatch[1]);
      if (!show) return route.fulfill({ status: 404, body: "{}" });
      const body = req.postDataJSON() as {
        trackingStatus?: TrackingStatus;
        isFavorite?: boolean;
        notificationsMuted?: boolean;
      };
      if (body.trackingStatus) show.trackingStatus = body.trackingStatus;
      if (typeof body.isFavorite === "boolean") show.isFavorite = body.isFavorite;
      if (typeof body.notificationsMuted === "boolean") show.notificationsMuted = body.notificationsMuted;
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(toUserShowDto(show)),
      });
    }

    const epProgressMatch = path.match(/^\/api\/episodes\/([^/]+)\/progress$/);
    if (epProgressMatch && (method === "PUT" || method === "DELETE")) {
      const episodeId = epProgressMatch[1];
      let targetShow: MockShowRecord | undefined;
      let targetEp: MockEpisodeRecord | undefined;
      for (const s of state.shows) {
        const found = s.episodes.find((e) => e.id === episodeId);
        if (found) {
          targetShow = s;
          targetEp = found;
          break;
        }
      }
      if (!targetShow || !targetEp) return route.fulfill({ status: 404, body: "{}" });

      if (method === "PUT") {
        state.putProgressCalls.push(episodeId);
        if (options.holdPutEpisodeId && options.holdPutEpisodeId.episodeId === episodeId) {
          options.holdPutEpisodeId.onHit?.();
          await options.holdPutEpisodeId.gate;
        }
        if (options.failPutEpisodeIds?.has(episodeId)) {
          return route.fulfill({
            status: 500,
            contentType: "application/json",
            body: JSON.stringify({ title: "Progress update failed", status: 500 }),
          });
        }
        targetEp.isWatched = true;
        const dto = applyMarkTransition(targetShow, targetEp);
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify(dto),
        });
      }

      state.deleteProgressCalls.push(episodeId);
      targetEp.isWatched = false;
      applyUnmarkTransition(targetShow, targetEp);
      return route.fulfill({ status: 204 });
    }

    const showDetailMatch = path.match(/^\/api\/shows\/([^/]+)$/);
    if (showDetailMatch && method === "GET") {
      const show = state.shows.find((s) => s.id === showDetailMatch[1]);
      if (!show) return route.fulfill({ status: 404, body: "{}" });
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(toShowDetailDto(show)),
      });
    }

    const showEpisodesMatch = path.match(/^\/api\/shows\/([^/]+)\/episodes$/);
    if (showEpisodesMatch && method === "GET") {
      const show = state.shows.find((s) => s.id === showEpisodesMatch[1]);
      if (!show) return route.fulfill({ status: 404, body: "{}" });
      const seasonParam = url.searchParams.get("season");
      let eps = toEpisodeDtos(show);
      if (seasonParam !== null) {
        eps = eps.filter((e) => e.seasonNumber === Number(seasonParam));
      }
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(eps),
      });
    }

    const showReleasesMatch = path.match(/^\/api\/shows\/([^/]+)\/releases$/);
    if (showReleasesMatch && method === "GET") {
      return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify([]) });
    }

    const showAvailMatch = path.match(/^\/api\/shows\/([^/]+)\/availability$/);
    if (showAvailMatch && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          showId: showAvailMatch[1],
          countryCode: url.searchParams.get("country") ?? "US",
          status: "no_data",
          platforms: [],
          attribution: null,
        }),
      });
    }

    if (path === "/api/users/me/up-next" && method === "GET") {
      const items: UpNextItemDto[] = state.shows
        .filter((s) => s.isFollowed && s.trackingStatus !== "dropped")
        .flatMap((s) => {
          const airedUnwatched = getAiredUnwatchedRegularEpisodes(s);
          const next = airedUnwatched[0];
          if (!next) return [];
          return [
            {
              showId: s.id,
              showTitle: s.title,
              showType: s.showType,
              posterUrl: null,
              episodeId: next.id,
              seasonNumber: next.seasonNumber,
              episodeNumber: next.episodeNumber,
              episodeName: next.name,
              airDate: next.airDate,
              scheduledAtUtc: next.scheduledAtUtc,
              isTimeKnown: true,
              countryCode: "US",
              releaseStatus: next.releaseStatus,
              remainingAiredUnwatchedCount: airedUnwatched.length,
              lastWatchedAt: null,
            },
          ];
        });
      return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(items) });
    }

    if (path === "/api/calendar" && method === "GET") {
      const items: CalendarItemDto[] = state.shows
        .filter((s) => s.isFollowed)
        .flatMap((s) =>
          s.episodes
            .filter((ep) => ep.seasonNumber > 0)
            .map((ep) => ({
              releaseId: `rel-${ep.id}`,
              episodeId: ep.id,
              showId: s.id,
              showTitle: s.title,
              showType: s.showType,
              posterUrl: null,
              seasonNumber: ep.seasonNumber,
              episodeNumber: ep.episodeNumber,
              episodeName: ep.name,
              scheduledAtUtc: ep.scheduledAtUtc,
              isTimeKnown: true,
              countryCode: "US",
              isRegionalMatch: true,
              status: ep.releaseStatus,
              confidence: "high",
              source: "tmdb",
              network: "HBO",
              platform: null,
              isFollowed: true,
              isWatched: ep.isWatched,
              lastVerifiedAt: "2026-12-26T00:00:00Z",
              isDemo: false,
            })),
        );
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          country: url.searchParams.get("country") ?? "US",
          timeZone: url.searchParams.get("timeZone") ?? "UTC",
          from: url.searchParams.get("from") ?? addDaysUtcKey(todayKey, -7),
          to: url.searchParams.get("to") ?? addDaysUtcKey(todayKey, 7),
          items,
        }),
      });
    }

    if (path === "/api/calendar/missed" && method === "GET") {
      return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify([]) });
    }

    if (path === "/api/users/me/stats" && method === "GET") {
      const followed = state.shows.filter((s) => s.isFollowed);
      const totalEpisodesWatched = followed.reduce(
        (acc, s) => acc + s.episodes.filter((e) => e.seasonNumber > 0 && e.isWatched).length,
        0,
      );
      const totalTrackedEpisodes = followed.reduce(
        (acc, s) => acc + s.episodes.filter((e) => e.seasonNumber > 0).length,
        0,
      );
      const stats: UserStatsDto = {
        totalShows: followed.length,
        favoriteShows: followed.filter((s) => s.isFavorite).length,
        mutedShows: followed.filter((s) => s.notificationsMuted).length,
        byStatus: {
          watching: followed.filter((s) => s.trackingStatus === "watching").length,
          planToWatch: followed.filter((s) => s.trackingStatus === "plan_to_watch").length,
          completed: followed.filter((s) => s.trackingStatus === "completed").length,
          paused: followed.filter((s) => s.trackingStatus === "paused").length,
          dropped: followed.filter((s) => s.trackingStatus === "dropped").length,
        },
        byType: {
          tv: followed.filter((s) => s.showType === "tv").length,
          anime: followed.filter((s) => s.showType === "anime").length,
        },
        totalWatchedEpisodes: totalEpisodesWatched,
        totalTrackedEpisodes,
        watchedTrackedEpisodes: totalEpisodesWatched,
        watchedEpisodesWithRuntime: totalEpisodesWatched,
        watchedEpisodesWithoutRuntime: 0,
        estimatedWatchTimeMinutes: totalEpisodesWatched * 45,
        upcomingNext7Days: 1,
        upcomingNext30Days: 1,
        recentlyWatched: [],
      };
      return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(stats) });
    }

    if (path === "/api/notifications/upcoming" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 }),
      });
    }

    if (path === "/api/users/me/recommendations" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ items: [], source: "none", seedCount: 0 }),
      });
    }

    return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify([]) });
  });

  return { state, todayKey };
}

async function waitForStylesSettled(page: Page) {
  await page.evaluate(async () => {
    const settle = async () => {
      await Promise.allSettled(document.getAnimations().map((a) => a.finished));
      await new Promise<void>((resolve) =>
        requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
      );
    };
    await settle();
    await settle();
  });
}

async function auditResponsiveSurface(
  page: Page,
  lang: Language,
  vp: string,
  surface: string,
): Promise<ResponsiveAuditEntry> {
  await waitForStylesSettled(page);
  return page.evaluate(
    ({ l, v, s }) => {
      const vw = document.documentElement.clientWidth;
      const scrollWidth = document.documentElement.scrollWidth;
      const nestedInteractive = document.querySelectorAll(
        "a button, button a, a a, button button, a select, button select",
      ).length;

      const controls = Array.from(
        document.querySelectorAll<HTMLElement>(
          "#main-content button, #main-content a[href], #main-content select, #main-content input",
        ),
      ).filter((el) => {
        const rect = el.getBoundingClientRect();
        const st = getComputedStyle(el);
        return rect.width > 0 && rect.height > 0 && st.visibility !== "hidden" && st.display !== "none";
      });

      const outOfViewport: string[] = [];
      for (const el of controls) {
        const rect = el.getBoundingClientRect();
        if (rect.left < -1 || rect.right > vw + 1) {
          outOfViewport.push(
            `${el.tagName}:${(el.getAttribute("aria-label") || el.textContent || "").trim().slice(0, 32)}(${Math.round(rect.left)}..${Math.round(rect.right)}/${vw})`,
          );
        }
      }

      const overlaps: Array<[string, string]> = [];
      for (let i = 0; i < controls.length; i++) {
        const a = controls[i].getBoundingClientRect();
        for (let j = i + 1; j < controls.length; j++) {
          if (controls[i].contains(controls[j]) || controls[j].contains(controls[i])) continue;
          const b = controls[j].getBoundingClientRect();
          const ix = Math.max(0, Math.min(a.right, b.right) - Math.max(a.left, b.left));
          const iy = Math.max(0, Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top));
          if (ix > 2 && iy > 2) {
            overlaps.push([
              (controls[i].getAttribute("aria-label") || controls[i].textContent || "").trim().slice(0, 24),
              (controls[j].getAttribute("aria-label") || controls[j].textContent || "").trim().slice(0, 24),
            ]);
          }
        }
      }

      const clippedLabels: string[] = [];
      const essentialButtons = Array.from(
        document.querySelectorAll<HTMLElement>(
          '[data-testid="quick-watch-button"], [data-testid="aired-unwatched-badge"]',
        ),
      );
      for (const el of essentialButtons) {
        if (el.scrollWidth > el.clientWidth + 2) {
          clippedLabels.push(el.textContent?.trim() ?? "");
        }
      }

      return {
        lang: l,
        vp: v,
        surface: s,
        scrollWidth,
        clientWidth: vw,
        docOverflow: scrollWidth > vw + 1,
        nestedInteractive,
        outOfViewport,
        overlaps,
        clippedLabels,
      };
    },
    { l: lang, v: vp, s: surface },
  );
}

async function auditTargetSizes(page: Page): Promise<TargetSizeEntry[]> {
  return page.evaluate(() => {
    const controls = Array.from(
      document.querySelectorAll<HTMLElement>(
        "#main-content button, #main-content a[href], #main-content select, #main-content input",
      ),
    ).filter((el) => {
      const r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0 && getComputedStyle(el).visibility !== "hidden";
    });
    const rects = controls.map((el) => ({ el, r: el.getBoundingClientRect() }));
    return rects.map(({ el, r }, i) => {
      const below24 = r.width < 23.5 || r.height < 23.5;
      let minDist: number | null = null;
      let spacingExceptionPass = true;
      if (below24) {
        const cx = r.left + r.width / 2;
        const cy = r.top + r.height / 2;
        for (let j = 0; j < rects.length; j++) {
          if (i === j) continue;
          const o = rects[j].r;
          const ocx = o.left + o.width / 2;
          const ocy = o.top + o.height / 2;
          const dist = Math.hypot(cx - ocx, cy - ocy);
          if (minDist === null || dist < minDist) minDist = Number(dist.toFixed(1));
          const overlapX = Math.max(0, Math.min(cx + 12, o.right) - Math.max(cx - 12, o.left));
          const overlapY = Math.max(0, Math.min(cy + 12, o.bottom) - Math.max(cy - 12, o.top));
          if (overlapX > 0 && overlapY > 0) spacingExceptionPass = false;
        }
      }
      return {
        label: (el.getAttribute("aria-label") || el.textContent || el.tagName).trim().slice(0, 40),
        width: Number(r.width.toFixed(1)),
        height: Number(r.height.toFixed(1)),
        below24,
        spacingExceptionPass,
        minCenterDistanceToUndersizedNeighbor: minDist,
        violatesSc258: below24 && !spacingExceptionPass,
      };
    });
  });
}

async function auditContrastInScope(
  page: Page,
  theme: "light" | "dark",
  surface: string,
  items: ReadonlyArray<{
    label: string;
    selector: string;
    mode: "text" | "border" | "focus";
    required: number;
    textContains?: string;
  }>,
): Promise<ContrastReport> {
  await waitForStylesSettled(page);
  if (items.some((i) => i.mode === "focus")) {
    await page.keyboard.press("Tab");
  }
  const { measurements, missingSelectors } = await page.evaluate((auditItems) => {
    const canvas = document.createElement("canvas");
    canvas.width = 1;
    canvas.height = 1;
    const ctx = canvas.getContext("2d", { willReadFrequently: true });

    const parseColor = (raw: string): [number, number, number, number] | null => {
      if (!ctx || !raw || raw === "transparent" || raw === "none") return null;
      ctx.clearRect(0, 0, 1, 1);
      ctx.fillStyle = "rgba(0, 0, 0, 0)";
      ctx.fillStyle = raw;
      ctx.fillRect(0, 0, 1, 1);
      const d = ctx.getImageData(0, 0, 1, 1).data;
      return [d[0], d[1], d[2], d[3] / 255];
    };

    const composite = (
      fg: [number, number, number, number],
      bg: [number, number, number],
    ): [number, number, number] => [
      fg[3] * fg[0] + (1 - fg[3]) * bg[0],
      fg[3] * fg[1] + (1 - fg[3]) * bg[1],
      fg[3] * fg[2] + (1 - fg[3]) * bg[2],
    ];

    const srgbToLinear = (c: number) => {
      const s = c / 255;
      return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
    };

    const luminance = (rgb: [number, number, number]) =>
      0.2126 * srgbToLinear(rgb[0]) + 0.7152 * srgbToLinear(rgb[1]) + 0.0722 * srgbToLinear(rgb[2]);

    const ratio = (fg: [number, number, number], bg: [number, number, number]) => {
      const l1 = luminance(fg);
      const l2 = luminance(bg);
      return Number(((Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05)).toFixed(2));
    };

    const rgbStr = (rgb: [number, number, number]) => `rgb(${rgb.map((v) => Math.round(v)).join(", ")})`;
    const bodyBg = parseColor(getComputedStyle(document.body).backgroundColor) ?? [11, 13, 18, 1];
    const baseBg: [number, number, number] = [bodyBg[0], bodyBg[1], bodyBg[2]];

    const resolveBg = (el: HTMLElement | null, skipSelf = false): [number, number, number] => {
      const layers: [number, number, number, number][] = [];
      let cur = skipSelf ? (el?.parentElement ?? null) : el;
      while (cur) {
        const bg = parseColor(getComputedStyle(cur).backgroundColor);
        if (bg && bg[3] > 0) {
          layers.unshift(bg);
          if (bg[3] >= 0.999) break;
        }
        cur = cur.parentElement;
      }
      let out = baseBg;
      for (const l of layers) out = composite(l, out);
      return out;
    };

    const results: ContrastMeasurement[] = [];
    const missing: string[] = [];

    for (const item of auditItems) {
      const candidates = Array.from(document.querySelectorAll<HTMLElement>(item.selector));
      const el = item.textContains
        ? candidates.find((c) => c.textContent?.toLowerCase().includes(item.textContains!.toLowerCase()))
        : candidates[0];
      if (!el) {
        missing.push(item.label);
        continue;
      }

      const extractVisibleRingColor = (boxShadow: string): string | undefined => {
        if (!boxShadow || boxShadow === "none") return undefined;
        const matches = Array.from(boxShadow.matchAll(/(?:rgba?|oklch|oklab|lab|lch|color)\([^)]+\)/gi)).map(
          (m) => m[0],
        );
        for (let i = matches.length - 1; i >= 0; i--) {
          const parsed = parseColor(matches[i]);
          if (parsed && parsed[3] > 0.1) return matches[i];
        }
        return undefined;
      };

      if (item.mode === "focus") {
        el.focus();
        const st = getComputedStyle(el);
        const isFocusVisible = el.matches(":focus-visible");
        const bg = resolveBg(el, true);
        const hasOutline = st.outlineStyle !== "none" && parseFloat(st.outlineWidth) > 0;
        const rawColor =
          isFocusVisible && hasOutline
            ? st.outlineColor
            : isFocusVisible
              ? extractVisibleRingColor(st.boxShadow)
              : undefined;
        if (!isFocusVisible || !rawColor) {
          results.push({
            label: item.label,
            foreground: "none (focus-visible outline missing)",
            background: rgbStr(bg),
            ratio: 0,
            required: item.required,
            pass: false,
          });
          el.blur();
          continue;
        }
        const fgRgba = parseColor(rawColor) ?? [0, 0, 0, 1];
        const fg = composite(fgRgba, bg);
        const r = ratio(fg, bg);
        results.push({
          label: item.label,
          foreground: rgbStr(fg),
          background: rgbStr(bg),
          ratio: r,
          required: item.required,
          pass: r >= item.required,
        });
        el.blur();
        continue;
      }

      const st = getComputedStyle(el);
      const bg = resolveBg(el, item.mode === "border");
      const rawColor = item.mode === "border" ? st.borderTopColor : st.color;
      const fgRgba = parseColor(rawColor) ?? [0, 0, 0, 1];
      const fg = composite(fgRgba, bg);
      const r = ratio(fg, bg);
      results.push({
        label: item.label,
        foreground: rgbStr(fg),
        background: rgbStr(bg),
        ratio: r,
        required: item.required,
        pass: r >= item.required,
      });
    }

    return { measurements: results, missingSelectors: missing };
  }, items);

  return { theme, surface, measurements, missingSelectors };
}

function showCard(page: Page, title: string) {
  return page.locator("div.rounded-2xl").filter({
    has: page.getByRole("link", { name: title, exact: true }),
  });
}

test.describe("PROD-019 T5 — Smart Watchlist E2E, Responsive & WCAG 2.2 AA Audit", () => {
  test("My Shows URL persistence, back/forward, reset filters with country preserved, unwatched discoverability, Season 0 & Dropped contract", async ({
    page,
  }) => {
    const { state } = await setupSmartWatchlistApi(page);

    await page.goto("/my-shows?country=TR&q=Signal&unwatched=1&sort=added_desc");
    await expect(page.getByRole("link", { name: "Alpha Signal", exact: true })).toBeVisible();
    await expect(page.getByTestId("aired-unwatched-badge")).toHaveText("2 unwatched");
    await expect(page.getByTestId("next-unwatched-episode")).toContainText("S01E01");
    await expect(page.getByTestId("quick-watch-button")).toBeVisible();

    // Reload preserves URL state and filtered results.
    await page.reload();
    await expect(page).toHaveURL(/country=TR.*q=Signal.*unwatched=1.*sort=added_desc/);
    await expect(page.getByRole("searchbox")).toHaveValue("Signal");
    await expect(page.getByRole("button", { name: "Unwatched" })).toHaveAttribute("aria-pressed", "true");
    await expect(page.getByRole("combobox", { name: "Sort" })).toHaveValue("added_desc");

    // Navigation to Show Detail + Browser Back/Forward restores URL filters.
    await page.getByRole("link", { name: "Alpha Signal", exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`/shows/${SHOW_PLAN}`));
    await page.goBack();
    await expect(page).toHaveURL(/\/my-shows\?country=TR&q=Signal&unwatched=1&sort=added_desc/);
    await expect(page.getByRole("searchbox")).toHaveValue("Signal");
    await page.goForward();
    await expect(page).toHaveURL(new RegExp(`/shows/${SHOW_PLAN}`));
    await page.goBack();

    // Out-of-range page with empty result + Reset filters preserves country=TR cleanly.
    await page.goto("/my-shows?country=TR&unwatched=1&sort=added_desc&q=nomatch&page=2");
    await expect(
      page.getByText("No shows with aired unwatched episodes match your current filters."),
    ).toBeVisible();
    await expect(page).toHaveURL("/my-shows?country=TR&unwatched=1&sort=added_desc&q=nomatch");
    await page.getByRole("button", { name: "Reset filters" }).click();
    await expect(page).toHaveURL("/my-shows?country=TR");
    await expect(page.getByRole("searchbox")).toHaveValue("");
    await expect(page.getByRole("combobox", { name: "Sort" })).toHaveValue("title");
    await expect(page.getByRole("button", { name: "Unwatched" })).toHaveAttribute("aria-pressed", "false");

    // Zero count & Season 0 special never expose quick-watch button; Dropped excluded under unwatchedOnly unless explicit.
    await page.goto("/my-shows?unwatched=1");
    await expect(page.getByRole("link", { name: "Alpha Signal", exact: true })).toBeVisible();
    await expect(page.getByRole("link", { name: "Zeta Dropped", exact: true })).toHaveCount(0);
    await expect(page.getByRole("link", { name: "Eta Caught Up", exact: true })).toHaveCount(0);
    await expect(page.getByRole("link", { name: "Epsilon Specials Only", exact: true })).toHaveCount(0);

    await page.goto("/my-shows?unwatched=1&status=dropped");
    await expect(page.getByRole("link", { name: "Zeta Dropped", exact: true })).toBeVisible();

    await page.goto("/my-shows");
    const specialsCard = showCard(page, "Epsilon Specials Only");
    await expect(specialsCard.getByTestId("quick-watch-button")).toHaveCount(0);
    await expect(specialsCard.getByTestId("aired-unwatched-badge")).toHaveCount(0);
    const caughtUpCard = showCard(page, "Eta Caught Up");
    await expect(caughtUpCard.getByTestId("quick-watch-button")).toHaveCount(0);
    expect(state.watchlistRequests.length).toBeGreaterThan(0);
  });

  test("Quick-watch marks eligible regular episode, guards rapid double-click, keeps sibling interactive, and rolls back on error", async ({
    page,
  }) => {
    let releaseHold!: () => void;
    let putHit!: () => void;
    const holdGate = new Promise<void>((resolve) => {
      releaseHold = resolve;
    });
    const hitPromise = new Promise<void>((resolve) => {
      putHit = resolve;
    });

    const { state } = await setupSmartWatchlistApi(page, {
      failPutEpisodeIds: new Set(["ep-run-1"]),
      holdPutEpisodeId: { episodeId: "ep-plan-1", gate: holdGate, onHit: putHit },
    });

    await page.goto("/my-shows");
    const alphaCard = showCard(page, "Alpha Signal");
    const betaCard = showCard(page, "Beta Horizon With A Remarkably Long Television Series Title");
    const deltaCard = showCard(page, "Delta Ongoing");

    const alphaBtn = alphaCard.getByTestId("quick-watch-button");
    await expect(alphaBtn).toBeVisible();
    await alphaBtn.dblclick();
    await hitPromise;
    await expect(alphaBtn).toBeDisabled();
    await expect(alphaBtn).toHaveAttribute("aria-busy", "true");
    await expect(
      alphaCard.getByRole("combobox", { name: /tracking status for alpha signal/i }),
    ).toBeDisabled();
    // Sibling card remains interactive while Alpha is pending.
    await expect(betaCard.getByTestId("quick-watch-button")).toBeEnabled();
    expect(state.putProgressCalls.filter((id) => id === "ep-plan-1")).toHaveLength(1);

    releaseHold();
    await expect(page.getByText("Marked Alpha Signal S01E01 as watched")).toBeVisible();
    await expect(page.getByText("Alpha Signal moved to Watching")).toBeVisible();
    await expect(alphaCard.getByTestId("aired-unwatched-badge")).toHaveText("1 unwatched");
    await expect(alphaCard.getByTestId("next-unwatched-episode")).toContainText("S01E02");
    await expect(alphaCard.getByRole("combobox", { name: /tracking status for alpha signal/i })).toHaveValue(
      "watching",
    );

    // Failed quick-watch rolls back only Delta Ongoing without losing Alpha Signal's update.
    await deltaCard.getByTestId("quick-watch-button").click();
    await expect(page.getByText("Progress update failed")).toBeVisible();
    await expect(deltaCard.getByTestId("aired-unwatched-badge")).toHaveText("1 unwatched");
    await expect(deltaCard.getByTestId("quick-watch-button")).toBeEnabled();
    await expect(alphaCard.getByRole("combobox", { name: /tracking status for alpha signal/i })).toHaveValue(
      "watching",
    );
  });

  test("Smart status transitions & cross-page consistency across My Shows, Show Detail, Dashboard, and Calendar", async ({
    page,
  }) => {
    const { state } = await setupSmartWatchlistApi(page);

    // 1. Paused -> Watching via quick-watch on Beta Horizon
    await page.goto("/my-shows");
    const betaCard = showCard(page, "Beta Horizon With A Remarkably Long Television Series Title");
    await betaCard.getByTestId("quick-watch-button").click();
    await expect(
      page.getByText("Beta Horizon With A Remarkably Long Television Series Title resumed — now Watching"),
    ).toBeVisible();
    await expect(betaCard.getByRole("combobox", { name: /tracking status for beta horizon/i })).toHaveValue(
      "watching",
    );

    // 2. Watching -> Completed on ended show with complete regular sync (Season 0 special unwatched does not block!)
    const finaleCard = showCard(page, "Gamma Finale");
    await finaleCard.getByTestId("quick-watch-button").click();
    await expect(page.getByText("Gamma Finale marked as Completed")).toBeVisible();
    await expect(finaleCard.getByRole("combobox", { name: /tracking status for gamma finale/i })).toHaveValue(
      "completed",
    );

    // 3. Running show stays Watching even when all available episodes are watched.
    const runningCard = showCard(page, "Delta Ongoing");
    await runningCard.getByTestId("quick-watch-button").click();
    await expect(page.getByText("Marked Delta Ongoing S01E01 as watched")).toBeVisible();
    await expect(
      runningCard.getByRole("combobox", { name: /tracking status for delta ongoing/i }),
    ).toHaveValue("watching");

    // 4. Dropped never auto-transitions when quick-watched.
    const droppedCard = showCard(page, "Zeta Dropped");
    await droppedCard.getByTestId("quick-watch-button").click();
    await expect(page.getByText("Marked Zeta Dropped S01E01 as watched")).toBeVisible();
    await expect(
      droppedCard.getByRole("combobox", { name: /tracking status for zeta dropped/i }),
    ).toHaveValue("dropped");

    // 5. Completed -> Watching on Show Detail when unmarking a regular episode.
    await page.goto(`/shows/${SHOW_FINALE}`);
    await expect(page.getByRole("combobox", { name: "Tracking status" })).toHaveValue("completed");
    await page.getByRole("button", { name: /season 1/i }).click();
    await page.getByRole("button", { name: "Watched", exact: true }).last().click();
    await expect.poll(() => state.shows.find((s) => s.id === SHOW_FINALE)?.trackingStatus).toBe("watching");
    await expect(page.getByRole("combobox", { name: "Tracking status" })).toHaveValue("watching");

    // 6. Season 0 unmark keeps Completed unchanged.
    await page.goto(`/shows/${SHOW_SPECIAL_ONLY}`);
    await page.getByRole("button", { name: /specials|season 0/i }).click();
    await page.getByRole("button", { name: "Watched", exact: true }).first().click();
    await expect.poll(() => state.deleteProgressCalls.includes("ep-spec-0")).toBe(true);
    expect(state.shows.find((s) => s.id === SHOW_SPECIAL_ONLY)?.trackingStatus).toBe("completed");

    // 7. Unfollowed show never auto-follows when marking an episode watched.
    await page.goto(`/shows/${SHOW_UNFOLLOWED}`);
    await page.getByRole("button", { name: "Mark watched" }).first().click();
    await expect.poll(() => state.putProgressCalls.includes("ep-unf-1")).toBe(true);
    expect(state.shows.find((s) => s.id === SHOW_UNFOLLOWED)?.isFollowed).toBe(false);

    // 8. Cross-page consistency: Dashboard Up Next & Calendar Agenda reflect updated watched/unwatched state.
    await page.goto("/");
    const upNextRegion = page.getByRole("region", { name: /up next to watch/i });
    await expect(upNextRegion).toBeVisible();
    await expect(upNextRegion.getByRole("link", { name: "Gamma Finale", exact: true })).toBeVisible();
    await expect(upNextRegion.getByRole("link", { name: "Alpha Signal", exact: true })).toBeVisible();

    await page.goto("/calendar");
    await expect(page.getByRole("button", { name: /agenda/i })).toBeVisible();
    await page.getByRole("button", { name: /agenda/i }).click();
    await expect(page.getByRole("link", { name: "Delta Ongoing", exact: true }).first()).toBeVisible();
  });

  test("Responsive audit across 390x844 mobile and 1280x800 desktop in EN and TR (cards, filters, loading, empty, toast, SC 2.5.8)", async ({
    page,
  }) => {
    const reports: ResponsiveAuditEntry[] = [];
    const targetViolations: Array<{ lang: Language; entry: TargetSizeEntry }> = [];

    for (const lang of ["en", "tr"] as const) {
      let releaseLoading!: () => void;
      const loadingGate = new Promise<void>((resolve) => {
        releaseLoading = resolve;
      });
      const { state } = await setupSmartWatchlistApi(page, {
        language: lang,
        theme: "dark",
        holdWatchlist: { gate: loadingGate },
      });

      await page.setViewportSize({ width: 390, height: 844 });
      await page.goto("/my-shows");
      reports.push(await auditResponsiveSurface(page, lang, "390x844", "loading"));
      releaseLoading();

      await expect(page.getByRole("link", { name: "Alpha Signal", exact: true })).toBeVisible();
      reports.push(await auditResponsiveSurface(page, lang, "390x844", "cards"));

      const targets = await auditTargetSizes(page);
      for (const entry of targets) {
        if (entry.violatesSc258) {
          targetViolations.push({ lang, entry });
        }
      }

      // Trigger quick-watch toast and audit overflow/visibility.
      const alphaCard = showCard(page, "Alpha Signal");
      await alphaCard.getByTestId("quick-watch-button").click();
      await expect(page.locator("[data-sonner-toast]").first()).toBeVisible();
      reports.push(await auditResponsiveSurface(page, lang, "390x844", "toast"));

      // Desktop 1280x800
      await page.setViewportSize({ width: 1280, height: 800 });
      reports.push(await auditResponsiveSurface(page, lang, "1280x800", "cards"));

      // Empty state
      state.forceEmptyWatchlist = true;
      await page.setViewportSize({ width: 390, height: 844 });
      await page.goto("/my-shows?unwatched=1");
      await expect(
        page.getByRole("button", { name: lang === "tr" ? "Filtreleri sıfırla" : "Reset filters" }),
      ).toBeVisible();
      reports.push(await auditResponsiveSurface(page, lang, "390x844", "empty"));
    }

    console.log("PROD019_RESPONSIVE_REPORT=" + JSON.stringify(reports));
    console.log("PROD019_TARGET_SIZE_VIOLATIONS=" + JSON.stringify(targetViolations));

    for (const r of reports) {
      expect(
        r.docOverflow,
        `Horizontal overflow in ${r.lang}/${r.vp}/${r.surface}: ${r.scrollWidth}/${r.clientWidth}`,
      ).toBe(false);
      expect(r.nestedInteractive, `Nested interactive in ${r.lang}/${r.vp}/${r.surface}`).toBe(0);
      expect(r.outOfViewport, `Out-of-viewport controls in ${r.lang}/${r.vp}/${r.surface}`).toEqual([]);
      expect(r.overlaps, `Overlapping controls in ${r.lang}/${r.vp}/${r.surface}`).toEqual([]);
      expect(r.clippedLabels, `Clipped labels in ${r.lang}/${r.vp}/${r.surface}`).toEqual([]);
    }
    expect(targetViolations, `SC 2.5.8 target size violations`).toEqual([]);
  });

  test("WCAG 2.2 AA contrast, keyboard navigation, ARIA semantics & reduced-motion audit in Light and Dark themes", async ({
    page,
  }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    const reports: ContrastReport[] = [];

    for (const theme of ["light", "dark"] as const) {
      await setupSmartWatchlistApi(page, { language: "en", theme });
      await page.goto("/my-shows");
      await expect(page.getByRole("link", { name: "Alpha Signal", exact: true })).toBeVisible();
      await expect(page.locator("html")).toHaveClass(new RegExp(theme));

      const unwatchedBtn = page.getByRole("button", { name: "Unwatched" });
      await expect(unwatchedBtn).toHaveAttribute("aria-pressed", "false");
      await expect(page.locator('[role="progressbar"]').first()).toBeVisible();

      reports.push(
        await auditContrastInScope(page, theme, "my-shows", [
          {
            label: "unwatched-toggle.inactive.text",
            selector: "button",
            textContains: "Unwatched",
            mode: "text",
            required: 4.5,
          },
          {
            label: "unwatched-toggle.inactive.border",
            selector: "button",
            textContains: "Unwatched",
            mode: "border",
            required: 3.0,
          },
          {
            label: "unwatched-badge.text",
            selector: '[data-testid="aired-unwatched-badge"]',
            mode: "text",
            required: 4.5,
          },
          {
            label: "next-unwatched.text",
            selector: '[data-testid="next-unwatched-episode"]',
            mode: "text",
            required: 4.5,
          },
          {
            label: "quick-watch.text",
            selector: '[data-testid="quick-watch-button"]',
            mode: "text",
            required: 4.5,
          },
          {
            label: "quick-watch.border",
            selector: '[data-testid="quick-watch-button"]',
            mode: "border",
            required: 3.0,
          },
          {
            label: "quick-watch.focus-outline",
            selector: '[data-testid="quick-watch-button"]',
            mode: "focus",
            required: 3.0,
          },
          {
            label: "inline-status.select.text",
            selector: 'select[aria-label^="Tracking status for"]',
            mode: "text",
            required: 4.5,
          },
          {
            label: "inline-status.select.border",
            selector: 'select[aria-label^="Tracking status for"]',
            mode: "border",
            required: 3.0,
          },
        ]),
      );

      // Keyboard activation of quick-watch button fires mutation and announces toast live region.
      const quickWatchBtn = page.getByTestId("quick-watch-button").first();
      await quickWatchBtn.focus();
      await page.keyboard.press("Enter");
      await expect(page.locator("[data-sonner-toast]").first()).toBeVisible();
    }

    console.log("PROD019_CONTRAST_REPORT=" + JSON.stringify(reports));

    for (const report of reports) {
      expect(report.missingSelectors, `Missing selectors in ${report.theme}`).toEqual([]);
      for (const m of report.measurements) {
        expect(
          m.pass,
          `WCAG contrast fail [${report.theme}] ${m.label}: ${m.ratio}:1 < ${m.required}:1 (${m.foreground} on ${m.background})`,
        ).toBe(true);
      }
    }
  });
});
