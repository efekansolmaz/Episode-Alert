import { describe, expect, it, vi } from "vitest";
import { ApiClient, ApiError, buildQueryString, CLIENT_HEADER } from "../src/index";
import type { AuthResponse } from "@episodealert/shared-types";

function jsonResponse(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "content-type": "application/json", ...headers },
  });
}

function makeSession(token: string): AuthResponse {
  return {
    accessToken: token,
    expiresAt: "2026-11-22T18:00:00Z",
    user: {
      id: "11111111-1111-1111-1111-111111111111",
      email: "client@example.com",
      displayName: "ClientTester",
      createdAt: "2026-11-18T10:00:00Z",
    },
  };
}

describe("@episodealert/api-client", () => {
  it("coalesces concurrent 401 responses into a single-flight refresh and retries all callers", async () => {
    let refreshCalls = 0;
    const onSessionChange = vi.fn();

    const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input);
      const headers = (init?.headers ?? {}) as Record<string, string>;

      if (url.endsWith("/api/auth/refresh")) {
        refreshCalls++;
        expect(init?.credentials).toBe("include");
        expect(headers[CLIENT_HEADER]).toBe("web");
        // Yield a microtask/timer so all 5 concurrent callers hit the same in-flight promise.
        await new Promise((r) => setTimeout(r, 20));
        return jsonResponse(makeSession("fresh-token"));
      }

      if (headers.Authorization === "Bearer expired-token") {
        return jsonResponse({ title: "Unauthorized", status: 401, code: "unauthorized" }, 401);
      }

      expect(headers.Authorization).toBe("Bearer fresh-token");
      return jsonResponse({ ok: true, url });
    });

    const client = new ApiClient({
      baseUrl: "http://api.local",
      fetch: fetchMock,
      onSessionChange,
    });
    client.setAccessToken("expired-token");

    const results = await Promise.all([
      client.request<{ ok: boolean; url: string }>("/api/users/me"),
      client.request<{ ok: boolean; url: string }>("/api/calendar/today"),
      client.request<{ ok: boolean; url: string }>("/api/notifications/unread-count"),
      client.request<{ ok: boolean; url: string }>("/api/notifications/rules"),
      client.request<{ ok: boolean; url: string }>("/api/platforms"),
    ]);

    expect(refreshCalls).toBe(1);
    expect(client.getAccessToken()).toBe("fresh-token");
    expect(onSessionChange).toHaveBeenCalledTimes(1);
    expect(results).toHaveLength(5);
    expect(results.every((r) => r.ok)).toBe(true);
  });

  it("retries staggered 401 with newly rotated token after refresh settles without triggering another refresh", async () => {
    let refreshCalls = 0;
    const authHeadersSeen: Array<{ path: string; auth: string | undefined }> = [];
    let releaseRequestB401!: () => void;
    const requestB401Gate = new Promise<void>((resolve) => {
      releaseRequestB401 = resolve;
    });

    const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input);
      const headers = (init?.headers ?? {}) as Record<string, string>;

      if (url.endsWith("/api/auth/refresh")) {
        refreshCalls++;
        return jsonResponse(makeSession("rotated-token-2"));
      }

      authHeadersSeen.push({ path: url, auth: headers.Authorization });

      if (url.endsWith("/api/users/me")) {
        if (headers.Authorization === "Bearer stale-token-1") {
          return jsonResponse({ title: "Unauthorized", status: 401, code: "unauthorized" }, 401);
        }
        return jsonResponse({ id: "u1", ok: true });
      }

      if (url.endsWith("/api/calendar/today")) {
        if (headers.Authorization === "Bearer stale-token-1") {
          // Hold Request B's initial 401 until Request A has completed refresh and cleared refreshPromise.
          await requestB401Gate;
          return jsonResponse({ title: "Unauthorized", status: 401, code: "unauthorized" }, 401);
        }
        return jsonResponse({ items: ["today-item"] });
      }

      return jsonResponse({});
    });

    const client = new ApiClient({
      baseUrl: "http://api.local",
      fetch: fetchMock,
    });
    client.setAccessToken("stale-token-1");

    const promiseB = client.request<{ items: string[] }>("/api/calendar/today");
    const promiseA = client.request<{ id: string; ok: boolean }>("/api/users/me");

    // Request A finishes its 401 -> single refresh -> retry with rotated-token-2.
    const resA = await promiseA;
    expect(resA).toEqual({ id: "u1", ok: true });
    expect(client.getAccessToken()).toBe("rotated-token-2");
    expect(refreshCalls).toBe(1);

    // Yield a macrotask so refreshPromise .finally() is guaranteed settled before Request B receives 401.
    await new Promise((r) => setTimeout(r, 0));
    releaseRequestB401();

    const resB = await promiseB;
    expect(resB).toEqual({ items: ["today-item"] });
    expect(refreshCalls).toBe(1);
    expect(authHeadersSeen).toEqual([
      { path: "http://api.local/api/calendar/today", auth: "Bearer stale-token-1" },
      { path: "http://api.local/api/users/me", auth: "Bearer stale-token-1" },
      { path: "http://api.local/api/users/me", auth: "Bearer rotated-token-2" },
      { path: "http://api.local/api/calendar/today", auth: "Bearer rotated-token-2" },
    ]);
  });

  it("throws without looping if retry with an already-rotated token still returns 401", async () => {
    let refreshCalls = 0;
    let releaseB!: () => void;
    const gateB = new Promise<void>((resolve) => {
      releaseB = resolve;
    });

    const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input);
      const headers = (init?.headers ?? {}) as Record<string, string>;
      if (url.endsWith("/api/auth/refresh")) {
        refreshCalls++;
        return jsonResponse(makeSession("rotated-token-2"));
      }
      if (url.endsWith("/api/users/me") && headers.Authorization === "Bearer stale-token-1") {
        return jsonResponse({ title: "Unauthorized", status: 401 }, 401);
      }
      if (url.endsWith("/api/users/me")) {
        return jsonResponse({ ok: true });
      }
      if (url.endsWith("/api/watchlist")) {
        if (headers.Authorization === "Bearer stale-token-1") {
          await gateB;
        }
        return jsonResponse({ title: "Unauthorized", status: 401, code: "unauthorized" }, 401);
      }
      return jsonResponse({});
    });

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("stale-token-1");

    const listener = vi.fn();
    const unsubscribe = client.subscribeSessionChange(listener);

    const promiseB = client.request("/api/watchlist");
    await client.request("/api/users/me");
    await new Promise((r) => setTimeout(r, 0));
    releaseB();

    await expect(promiseB).rejects.toBeInstanceOf(ApiError);
    expect(refreshCalls).toBe(1);
    expect(listener).toHaveBeenCalledTimes(1);
    unsubscribe();
  });

  it("does not trigger an extra refresh on staggered 401 when the session was cleared to null while in flight", async () => {
    let refreshCalls = 0;
    let releaseB!: () => void;
    const gateB = new Promise<void>((resolve) => {
      releaseB = resolve;
    });

    const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input);
      const headers = (init?.headers ?? {}) as Record<string, string>;
      if (url.endsWith("/api/auth/refresh")) {
        refreshCalls++;
        return jsonResponse({ title: "Unauthorized", status: 401, code: "invalid_refresh_token" }, 401);
      }
      if (url.endsWith("/api/calendar/today") && headers.Authorization === "Bearer stale-token-1") {
        await gateB;
      }
      return jsonResponse({ title: "Unauthorized", status: 401, code: "unauthorized" }, 401);
    });

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("stale-token-1");

    const promiseB = client.request("/api/calendar/today");
    await expect(client.request("/api/users/me")).rejects.toBeInstanceOf(ApiError);
    expect(client.getAccessToken()).toBeNull();
    expect(refreshCalls).toBe(1);

    // Yield a macrotask so Request A's failed refreshPromise .finally() settles to null before B's 401 arrives.
    await new Promise((r) => setTimeout(r, 0));
    releaseB();

    await expect(promiseB).rejects.toMatchObject({ status: 401 });
    expect(refreshCalls).toBe(1);
  });

  it("clears in-memory session and rejects callers when refresh returns 401", async () => {
    const onSessionChange = vi.fn();
    let refreshCalls = 0;

    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = String(input);
      if (url.endsWith("/api/auth/refresh")) {
        refreshCalls++;
        return jsonResponse({ title: "Unauthorized", status: 401, code: "invalid_refresh_token" }, 401);
      }
      return jsonResponse({ title: "Unauthorized", status: 401, code: "unauthorized" }, 401);
    });

    const client = new ApiClient({
      baseUrl: "http://api.local",
      fetch: fetchMock,
      onSessionChange,
    });
    client.setAccessToken("stale-token");

    await expect(client.users.me()).rejects.toBeInstanceOf(ApiError);
    expect(refreshCalls).toBe(1);
    expect(client.getAccessToken()).toBeNull();
    expect(onSessionChange).toHaveBeenCalledWith(null);
  });

  it("does not trigger token refresh on 401 from anonymous auth endpoints", async () => {
    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = String(input);
      expect(url).not.toContain("/api/auth/refresh");
      return jsonResponse({ title: "Invalid credentials", status: 401, code: "invalid_credentials" }, 401);
    });

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });

    await expect(client.auth.login({ email: "user@example.com", password: "wrong" })).rejects.toMatchObject({
      status: 401,
      code: "invalid_credentials",
    });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("serializes query strings, parses ProblemDetails + Retry-After, and handles 204 No Content", async () => {
    expect(
      buildQueryString({
        q: "test",
        empty: "",
        nil: null,
        undef: undefined,
        ids: ["a", "b"],
        emptyArr: [],
        page: 2,
      }),
    ).toBe("?q=test&ids=a%2Cb&page=2");

    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(
        jsonResponse(
          {
            title: "Too many requests",
            status: 429,
            detail: "Slow down",
            code: "rate_limited",
          },
          429,
          { "retry-after": "60" },
        ),
      );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });

    await expect(client.progress.unmarkSeasonWatched("show-1", 1)).resolves.toBeUndefined();

    try {
      await client.shows.search({ q: "fixture" });
      expect.unreachable("expected 429 ApiError");
    } catch (err) {
      expect(err).toBeInstanceOf(ApiError);
      const apiErr = err as ApiError;
      expect(apiErr.status).toBe(429);
      expect(apiErr.code).toBe("rate_limited");
      expect(apiErr.retryAfter).toBe(60);
    }
  });

  it("supports M3.3 calendar feed, user stats, JSON export, and raw CSV export", async () => {
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }))
      .mockResolvedValueOnce(
        jsonResponse({ feedPath: "/api/calendar/feed/tok123.ics", createdAt: "2026-11-23T12:00:00Z" }),
      )
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(
        jsonResponse({
          totalShows: 2,
          favoriteShows: 1,
          mutedShows: 0,
          byStatus: { watching: 2, planToWatch: 0, completed: 0, paused: 0, dropped: 0 },
          byType: { tv: 1, anime: 1 },
          totalWatchedEpisodes: 5,
          totalTrackedEpisodes: 10,
          watchedTrackedEpisodes: 5,
          watchedEpisodesWithRuntime: 5,
          watchedEpisodesWithoutRuntime: 0,
          estimatedWatchTimeMinutes: 200,
          upcomingNext7Days: 1,
          upcomingNext30Days: 3,
          recentlyWatched: [],
        }),
      )
      .mockResolvedValueOnce(
        new Response("record_type,show_title\r\nshow,Test Show\r\n", {
          status: 200,
          headers: { "content-type": "text/csv; charset=utf-8" },
        }),
      );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    const status = await client.calendar.feedStatus();
    expect(status.hasActiveFeed).toBe(false);

    const rotated = await client.calendar.rotateFeed();
    expect(rotated.feedPath).toBe("/api/calendar/feed/tok123.ics");

    await expect(client.calendar.revokeFeed()).resolves.toBeUndefined();

    const stats = await client.users.stats();
    expect(stats.totalShows).toBe(2);
    expect(stats.estimatedWatchTimeMinutes).toBe(200);

    const csv = await client.users.exportCsv();
    expect(csv).toContain("record_type,show_title");
    expect(csv).toContain("show,Test Show");
  });

  it("calls PUT /api/shows/{showId}/progress/up-to with episodeId and optional watchedAt", async () => {
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(
        jsonResponse({
          showId: "show-1",
          upToEpisodeId: "ep-5",
          seasonNumber: 2,
          episodeNumber: 1,
          affectedCount: 4,
          watchedCount: 5,
          totalCount: 10,
        }),
      )
      .mockResolvedValueOnce(
        jsonResponse({
          showId: "show-1",
          upToEpisodeId: "ep-6",
          seasonNumber: 2,
          episodeNumber: 2,
          affectedCount: 1,
          watchedCount: 6,
          totalCount: 10,
        }),
      );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    const res1 = await client.progress.markWatchedUpTo("show-1", "ep-5");
    expect(res1.affectedCount).toBe(4);
    expect(res1.watchedCount).toBe(5);
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/shows/show-1/progress/up-to",
      expect.objectContaining({
        method: "PUT",
        body: JSON.stringify({ episodeId: "ep-5" }),
      }),
    );

    const res2 = await client.progress.markWatchedUpTo("show-1", "ep-6", "2026-12-01T10:00:00Z");
    expect(res2.affectedCount).toBe(1);
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/shows/show-1/progress/up-to",
      expect.objectContaining({
        method: "PUT",
        body: JSON.stringify({ episodeId: "ep-6", watchedAt: "2026-12-01T10:00:00Z" }),
      }),
    );
  });

  it("calls POST /api/users/me/import with dryRun query param and JSON payload", async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValueOnce(
      jsonResponse({
        dryRun: true,
        watchlistAdded: 2,
        watchlistUpdated: 0,
        watchlistUnchanged: 1,
        watchlistSkipped: 0,
        episodesImported: 5,
        episodesAlreadyWatched: 1,
        episodesSkipped: 0,
        unmatchedShows: [],
      }),
    );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    const payload = {
      schemaVersion: 1,
      watchlist: [],
      watchedEpisodes: [],
    };
    const result = await client.users.importJson(payload, { dryRun: true });
    expect(result.dryRun).toBe(true);
    expect(result.watchlistAdded).toBe(2);
    expect(fetchMock).toHaveBeenCalledWith(
      "http://api.local/api/users/me/import?dryRun=true",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify(payload),
      }),
    );
  });

  it("serializes muted filter on watchlist.list", async () => {
    const emptyPage = { items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 };
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse(emptyPage))
      .mockResolvedValueOnce(jsonResponse(emptyPage));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    await client.watchlist.list({ muted: true, sort: "title", page: 1, pageSize: 20 });
    await client.watchlist.list({ muted: false });

    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/users/me/shows?muted=true&sort=title&page=1&pageSize=20",
      expect.objectContaining({ method: "GET" }),
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/users/me/shows?muted=false",
      expect.objectContaining({ method: "GET" }),
    );
  });

  it("calls GET /api/calendar/missed with optional days and limit query params", async () => {
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse([]))
      .mockResolvedValueOnce(jsonResponse([]));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    await client.calendar.missed();
    await client.calendar.missed({ days: 7, limit: 5 });

    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/calendar/missed",
      expect.objectContaining({ method: "GET" }),
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/calendar/missed?days=7&limit=5",
      expect.objectContaining({ method: "GET" }),
    );
  });

  it("sends credentials: include, Authorization bearer, and client header on auth.changePassword", async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValueOnce(new Response(null, { status: 204 }));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    await expect(
      client.auth.changePassword({ currentPassword: "OldPassword1", newPassword: "NewPassword2" }),
    ).resolves.toBeUndefined();

    expect(fetchMock).toHaveBeenCalledWith(
      "http://api.local/api/auth/change-password",
      expect.objectContaining({
        method: "POST",
        credentials: "include",
        body: JSON.stringify({ currentPassword: "OldPassword1", newPassword: "NewPassword2" }),
        headers: expect.objectContaining({
          Authorization: "Bearer valid-token",
          [CLIENT_HEADER]: "web",
        }),
      }),
    );
  });

  it("sends cookieAuth and CSRF headers on session endpoints and clears session on logoutAll and deleteAccount", async () => {
    const onSessionChange = vi.fn();
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(
        jsonResponse([
          {
            familyId: "fam-1",
            createdAt: "2026-12-02T10:00:00Z",
            expiresAt: "2027-01-01T10:00:00Z",
            createdByIp: "203.0.113.5",
            userAgent: "Chrome",
            isCurrent: true,
          },
        ]),
      )
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(
        jsonResponse({ title: "Validation failed", status: 400, code: "validation_failed" }, 400),
      )
      .mockResolvedValueOnce(new Response(null, { status: 204 }));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock, onSessionChange });
    client.setAccessToken("tok-1");

    const sessions = await client.auth.sessions();
    expect(sessions).toHaveLength(1);
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/auth/sessions",
      expect.objectContaining({
        method: "GET",
        credentials: "include",
        headers: expect.objectContaining({
          Authorization: "Bearer tok-1",
          [CLIENT_HEADER]: "web",
        }),
      }),
    );

    await client.auth.revokeSession("fam-1");
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/auth/sessions/fam-1",
      expect.objectContaining({
        method: "DELETE",
        credentials: "include",
        headers: expect.objectContaining({
          Authorization: "Bearer tok-1",
          [CLIENT_HEADER]: "web",
        }),
      }),
    );

    await client.auth.logoutAll();
    expect(client.getAccessToken()).toBeNull();
    expect(onSessionChange).toHaveBeenCalledWith(null);

    // Failed deleteAccount must keep active session untouched.
    client.setAccessToken("tok-2");
    await expect(client.users.deleteAccount("wrong")).rejects.toMatchObject({ status: 400 });
    expect(client.getAccessToken()).toBe("tok-2");

    await client.users.deleteAccount("Str0ngPass!23");
    expect(fetchMock).toHaveBeenNthCalledWith(
      5,
      "http://api.local/api/users/me",
      expect.objectContaining({
        method: "DELETE",
        credentials: "include",
        body: JSON.stringify({ currentPassword: "Str0ngPass!23" }),
        headers: expect.objectContaining({
          Authorization: "Bearer tok-2",
          [CLIENT_HEADER]: "web",
        }),
      }),
    );
    expect(client.getAccessToken()).toBeNull();
  });

  it("serializes unreadOnly, type, page, and pageSize on notifications.history", async () => {
    const fetchMock = vi.fn<typeof fetch>(async () =>
      jsonResponse({ items: [], page: 2, pageSize: 20, totalCount: 0, totalPages: 0 }),
    );
    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });

    await client.notifications.history({
      unreadOnly: true,
      type: "test",
      page: 2,
      pageSize: 20,
    });

    expect(fetchMock).toHaveBeenCalledWith(
      "http://api.local/api/notifications/history?unreadOnly=true&type=test&page=2&pageSize=20",
      expect.objectContaining({ method: "GET" }),
    );
  });

  it("serializes platformId and country on watchlist.list and comma-joined showIds on platforms.availability", async () => {
    const fetchMock = vi.fn<typeof fetch>(async (input) => {
      const url = String(input);
      if (url.startsWith("http://api.local/api/users/me/shows")) {
        return jsonResponse({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 });
      }
      return jsonResponse([]);
    });
    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });

    await client.watchlist.list({
      platformId: "11111111-2222-3333-4444-555555555555",
      country: "TR",
      page: 1,
      pageSize: 20,
    });
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/users/me/shows?platformId=11111111-2222-3333-4444-555555555555&country=TR&page=1&pageSize=20",
      expect.objectContaining({ method: "GET" }),
    );

    await client.platforms.availability({
      country: "TR",
      showIds: ["aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"],
    });
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/platforms/availability?country=TR&showIds=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa%2Cbbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
      expect.objectContaining({ method: "GET" }),
    );
  });

  it("calls shows.recommendations with encoded id and AbortSignal", async () => {
    const controller = new AbortController();
    const fetchMock = vi.fn<typeof fetch>(async () =>
      jsonResponse({
        showId: "show/1",
        items: [],
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      }),
    );
    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });

    const res = await client.shows.recommendations("show/1", controller.signal);

    expect(res.showId).toBe("show/1");
    expect(res.items).toEqual([]);
    expect(fetchMock).toHaveBeenCalledWith(
      "http://api.local/api/shows/show%2F1/recommendations",
      expect.objectContaining({ method: "GET", signal: controller.signal }),
    );
  });

  it("calls users.recommendations with Bearer auth, optional limit, and AbortSignal", async () => {
    const controller = new AbortController();
    const samplePayload = {
      mode: "personalized",
      items: [
        {
          id: "rec-1",
          sourceKey: "tmdb:800002",
          title: "Fixture Horizon",
          originalTitle: null,
          overview: "A sci-fi series.",
          posterUrl: null,
          backdropUrl: null,
          showType: "tv",
          status: "running",
          firstAirDate: "2026-10-15",
          year: 2026,
          genres: ["Drama"],
          originCountry: "US",
          isFollowed: false,
          isDemo: false,
          sources: ["tmdb"],
          reason: {
            type: "because_you_follow",
            sourceShowId: "seed-1",
            sourceShowTitle: "Fixture Chronicles",
            relationType: null,
            genre: null,
          },
        },
      ],
      providers: [{ provider: "tmdb", status: "ok", message: null }],
    };

    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse({ mode: "empty_watchlist", items: [], providers: [] }))
      .mockResolvedValueOnce(jsonResponse(samplePayload));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    const defaultRes = await client.users.recommendations();
    expect(defaultRes.mode).toBe("empty_watchlist");
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/users/me/recommendations",
      expect.objectContaining({
        method: "GET",
        headers: expect.objectContaining({ Authorization: "Bearer valid-token" }),
      }),
    );

    const limitedRes = await client.users.recommendations({ limit: 12 }, controller.signal);
    expect(limitedRes).toEqual(samplePayload);
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/users/me/recommendations?limit=12",
      expect.objectContaining({
        method: "GET",
        signal: controller.signal,
        headers: expect.objectContaining({ Authorization: "Bearer valid-token" }),
      }),
    );
  });

  it("calls GET /api/platforms/discover with normalized country, AbortSignal, and error propagation", async () => {
    const controller = new AbortController();
    const discoverPayload = {
      countryCode: "TR",
      source: "tmdb" as const,
      items: [
        {
          key: "tmdb:8",
          id: "plat-1",
          tmdbProviderId: 8,
          name: "Netflix",
          logoUrl: "https://image.tmdb.org/t/p/w92/n.png",
          websiteUrl: "https://www.netflix.com",
          displayPriority: 1,
        },
      ],
      providers: [{ provider: "tmdb" as const, status: "ok" as const, message: null }],
    };

    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse(discoverPayload))
      .mockResolvedValueOnce(jsonResponse(discoverPayload))
      .mockResolvedValueOnce(
        jsonResponse({ title: "Bad Request", status: 400, code: "validation_failed" }, 400),
      )
      .mockRejectedValueOnce(new TypeError("network down"));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    await client.platforms.discover();
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/platforms/discover",
      expect.objectContaining({ method: "GET" }),
    );

    const trRes = await client.platforms.discover(" tr ", controller.signal);
    expect(trRes).toEqual(discoverPayload);
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/platforms/discover?country=TR",
      expect.objectContaining({ method: "GET", signal: controller.signal }),
    );

    await expect(client.platforms.discover("ZZ")).rejects.toMatchObject({
      status: 400,
      code: "validation_failed",
    });
    await expect(client.platforms.discover("TR")).rejects.toMatchObject({ status: 0 });
  });

  it("serializes GET /api/shows/popular streaming filters canonically, keeps country/watchRegion separate, and omits watchRegion when unfiltered", async () => {
    const controller = new AbortController();
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse({ items: [], providers: [], source: "tmdb" }))
      .mockResolvedValueOnce(jsonResponse({ items: [], providers: [], source: "tmdb" }))
      .mockResolvedValueOnce(
        jsonResponse({ title: "Rate limited", status: 429, code: "rate_limited" }, 429, {
          "retry-after": "60",
        }),
      );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    // Empty platforms/availability omits watchRegion to satisfy strict backend validation.
    await client.shows.popular({
      type: "tv",
      sort: "popular",
      country: " us ",
      watchRegion: "tr",
      platforms: [],
      availability: [],
      page: 1,
    });
    const firstUrl = new URL(String(fetchMock.mock.calls[0][0]));
    expect(firstUrl.pathname).toBe("/api/shows/popular");
    expect(firstUrl.searchParams.get("country")).toBe("US");
    expect(firstUrl.searchParams.has("watchRegion")).toBe(false);
    expect(firstUrl.searchParams.has("platforms")).toBe(false);
    expect(firstUrl.searchParams.has("availability")).toBe(false);

    // Multiple platforms and availability values are validated, normalized, deduplicated, capped, and sorted.
    await client.shows.popular(
      {
        type: "tv",
        sort: "trending",
        genre: "18",
        country: "us",
        watchRegion: " tr ",
        platforms: [
          "TMDB:337",
          "tmdb:08",
          "tmdb:0",
          "bad:1",
          "local:00000000-0000-0000-0000-000000000000",
          "tmdb:8",
          "tmdb:8",
          "LOCAL:AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA",
        ],
        availability: ["buy", "flatrate", "free", "flatrate"],
        page: 2,
      },
      controller.signal,
    );
    const secondUrl = new URL(String(fetchMock.mock.calls[1][0]));
    expect(secondUrl.searchParams.get("country")).toBe("US");
    expect(secondUrl.searchParams.get("watchRegion")).toBe("TR");
    expect(secondUrl.searchParams.get("platforms")).toBe(
      "local:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa,tmdb:337,tmdb:8",
    );
    expect(secondUrl.searchParams.get("availability")).toBe("flatrate,free,buy");
    expect(secondUrl.searchParams.get("page")).toBe("2");
    expect(fetchMock.mock.calls[1][1]).toEqual(expect.objectContaining({ signal: controller.signal }));

    await expect(
      client.shows.popular({ type: "tv", watchRegion: "TR", platforms: ["tmdb:8"] }),
    ).rejects.toMatchObject({ status: 429, retryAfter: 60 });
  });

  it("users.streamingServices and users.updateStreamingServices handle canonical keys, 30-item cap, empty clear, and errors", async () => {
    const controller = new AbortController();
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse({ items: [] }))
      .mockResolvedValueOnce(jsonResponse({ items: [] }))
      .mockResolvedValueOnce(jsonResponse({ items: [] }))
      .mockResolvedValueOnce(
        jsonResponse(
          {
            title: "Validation failed",
            status: 400,
            code: "validation_failed",
            errors: { platformKeys: ["Unknown streaming platform key."] },
          },
          400,
        ),
      );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    // GET forwards Bearer auth and AbortSignal.
    const fetched = await client.users.streamingServices(controller.signal);
    expect(fetched).toEqual({ items: [] });
    expect(String(fetchMock.mock.calls[0][0])).toBe("http://api.local/api/users/me/streaming-services");
    expect(fetchMock.mock.calls[0][1]).toEqual(
      expect.objectContaining({
        method: "GET",
        signal: controller.signal,
        headers: expect.objectContaining({ Authorization: "Bearer valid-token" }),
      }),
    );

    // PUT canonicalizes, deduplicates, sorts, enforces max 30, and normalizes countryCode.
    const overCap = Array.from({ length: 35 }, (_, i) => `TMDB:${i + 1}`);
    await client.users.updateStreamingServices({
      platformKeys: ["bad:key", "tmdb:08", "tmdb:8", ...overCap],
      countryCode: " tr ",
    });
    const putInit = fetchMock.mock.calls[1][1] as RequestInit;
    expect(String(fetchMock.mock.calls[1][0])).toBe("http://api.local/api/users/me/streaming-services");
    expect(putInit.method).toBe("PUT");
    const putBody = JSON.parse(String(putInit.body)) as { platformKeys: string[]; countryCode?: string };
    expect(putBody.platformKeys).toHaveLength(30);
    expect(putBody.platformKeys).toContain("tmdb:8");
    expect(new Set(putBody.platformKeys).size).toBe(30);
    expect(putBody.countryCode).toBe("TR");

    // PUT supports empty clear list and omits empty/null countryCode.
    await client.users.updateStreamingServices({ platformKeys: [], countryCode: "  " });
    const clearBody = JSON.parse(String((fetchMock.mock.calls[2][1] as RequestInit).body)) as {
      platformKeys: string[];
      countryCode?: string;
    };
    expect(clearBody).toEqual({ platformKeys: [] });

    // 400 validation_failed surfaces as ApiError.
    await expect(client.users.updateStreamingServices({ platformKeys: ["tmdb:999"] })).rejects.toMatchObject({
      status: 400,
      code: "validation_failed",
    });
  });

  it("serializes myServices filter on watchlist.list and calendar.range", async () => {
    const emptyPage = { items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 };
    const emptyCalendar = { country: "TR", timeZone: "UTC", from: "2026-12-01", to: "2026-12-31", items: [] };
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValueOnce(jsonResponse(emptyPage))
      .mockResolvedValueOnce(jsonResponse(emptyPage))
      .mockResolvedValueOnce(jsonResponse(emptyCalendar))
      .mockResolvedValueOnce(jsonResponse(emptyCalendar));

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    await client.watchlist.list({ myServices: true, country: "TR" });
    await client.watchlist.list({ myServices: undefined });
    await client.calendar.range({ myServices: true, country: "TR", platform: "plat-1" });
    await client.calendar.range({ myServices: undefined });

    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/users/me/shows?myServices=true&country=TR",
      expect.objectContaining({ method: "GET" }),
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/users/me/shows",
      expect.objectContaining({ method: "GET" }),
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      3,
      "http://api.local/api/calendar?myServices=true&country=TR&platform=plat-1",
      expect.objectContaining({ method: "GET" }),
    );
    expect(fetchMock).toHaveBeenNthCalledWith(
      4,
      "http://api.local/api/calendar",
      expect.objectContaining({ method: "GET" }),
    );
  });

  it("supports email notification endpoints, parses 202 JSON bodies, preserves empty 202, and keeps anonymous actions unauthenticated", async () => {
    const emailConfigPayload = {
      enabled: true,
      configured: true,
      configurationStatus: "configured" as const,
      canDeliver: true,
      availabilityReason: null,
      cooldownUntil: null,
      requireVerifiedEmail: true,
      emailConfirmed: false,
      unsubscribedAt: null,
      deliverySuppressedAt: null,
      deliverySuppressionReason: null,
      failureCount: 0,
      lastDeliveredAt: null,
    };

    const fetchMock = vi
      .fn<typeof fetch>()
      // 1. emailConfig
      .mockResolvedValueOnce(jsonResponse(emailConfigPayload))
      // 2. sendVerificationEmail -> 202 WITH JSON body
      .mockResolvedValueOnce(jsonResponse({ status: "sent" }, 202))
      // 3. sendVerificationEmail -> 200 already_verified
      .mockResolvedValueOnce(jsonResponse({ status: "already_verified" }, 200))
      // 4. sendTestEmail -> 202 EMPTY body
      .mockResolvedValueOnce(new Response(null, { status: 202 }))
      // 5. sendTest -> 202 EMPTY body
      .mockResolvedValueOnce(new Response(null, { status: 202 }))
      // 6. auth.verifyEmail -> 204 anonymous
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      // 7. notifications.unsubscribeEmail -> 200 anonymous
      .mockResolvedValueOnce(jsonResponse({ unsubscribed: true, alreadyUnsubscribed: false }))
      // 8. notifications.resubscribeEmail -> 200 EmailConfigDto
      .mockResolvedValueOnce(jsonResponse(emailConfigPayload))
      // 9. notifications.clearEmailSuppression -> 200 EmailConfigDto
      .mockResolvedValueOnce(jsonResponse(emailConfigPayload))
      // 10. 409 email_not_verified
      .mockResolvedValueOnce(
        jsonResponse({ title: "Conflict", status: 409, code: "email_not_verified" }, 409),
      )
      // 11. 400 invalid_token on anonymous unsubscribe (must NOT trigger refresh)
      .mockResolvedValueOnce(jsonResponse({ title: "Bad Request", status: 400, code: "invalid_token" }, 400))
      // 12. 503 email_unavailable
      .mockResolvedValueOnce(
        jsonResponse({ title: "Unavailable", status: 503, code: "email_unavailable" }, 503),
      )
      // 13. 429 rate_limited with Retry-After
      .mockResolvedValueOnce(
        jsonResponse({ title: "Too Many Requests", status: 429, code: "rate_limited" }, 429, {
          "retry-after": "90",
        }),
      );

    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    const cfg = await client.notifications.emailConfig();
    expect(cfg).toEqual(emailConfigPayload);
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      "http://api.local/api/notifications/email/config",
      expect.objectContaining({
        method: "GET",
        headers: expect.objectContaining({ Authorization: "Bearer valid-token" }),
      }),
    );

    const verifySend = await client.notifications.sendVerificationEmail();
    expect(verifySend).toEqual({ status: "sent" });
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      "http://api.local/api/notifications/email/verification/send",
      expect.objectContaining({ method: "POST" }),
    );

    const verifyAlready = await client.notifications.sendVerificationEmail();
    expect(verifyAlready).toEqual({ status: "already_verified" });

    await expect(client.notifications.sendTestEmail()).resolves.toBeUndefined();
    await expect(client.notifications.sendTest()).resolves.toBeUndefined();

    // Anonymous verifyEmail must NOT send Authorization header.
    await expect(
      client.auth.verifyEmail({
        userId: "11111111-1111-1111-1111-111111111111",
        token: "verify-tok",
      }),
    ).resolves.toBeUndefined();
    const verifyHeaders = (fetchMock.mock.calls[5][1] as RequestInit).headers as Record<string, string>;
    expect(verifyHeaders.Authorization).toBeUndefined();

    // Anonymous unsubscribeEmail must NOT send Authorization header.
    const unsubRes = await client.notifications.unsubscribeEmail({ token: "unsub-tok" });
    expect(unsubRes).toEqual({ unsubscribed: true, alreadyUnsubscribed: false });
    const unsubHeaders = (fetchMock.mock.calls[6][1] as RequestInit).headers as Record<string, string>;
    expect(unsubHeaders.Authorization).toBeUndefined();

    await expect(client.notifications.resubscribeEmail()).resolves.toEqual(emailConfigPayload);
    await expect(client.notifications.clearEmailSuppression()).resolves.toEqual(emailConfigPayload);

    await expect(client.notifications.sendTestEmail()).rejects.toMatchObject({
      status: 409,
      code: "email_not_verified",
    });
    await expect(client.notifications.unsubscribeEmail({ token: "bad" })).rejects.toMatchObject({
      status: 400,
      code: "invalid_token",
    });
    await expect(client.notifications.sendTestEmail()).rejects.toMatchObject({
      status: 503,
      code: "email_unavailable",
    });
    await expect(client.notifications.sendVerificationEmail()).rejects.toMatchObject({
      status: 429,
      code: "rate_limited",
      retryAfter: 90,
    });
  });

  it("serializes optional channel filter on notifications.history while omitting undefined channel", async () => {
    const emptyPage = { items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 };
    const fetchMock = vi.fn<typeof fetch>(async () => jsonResponse(emptyPage));
    const client = new ApiClient({ baseUrl: "http://api.local", fetch: fetchMock });
    client.setAccessToken("valid-token");

    await client.notifications.history();
    await client.notifications.history({
      type: "aired",
      channel: undefined,
      unreadOnly: true,
      page: 2,
      pageSize: 10,
    });
    await client.notifications.history({ channel: "in_app" });
    await client.notifications.history({ channel: "web_push" });
    await client.notifications.history({
      channel: "email",
      type: "upcoming_reminder",
      page: 1,
      pageSize: 25,
    });

    const requestedUrls = fetchMock.mock.calls.map(([input]) => new URL(String(input)));
    expect(requestedUrls[0].pathname).toBe("/api/notifications/history");
    expect(requestedUrls[0].searchParams.has("channel")).toBe(false);

    expect(requestedUrls[1].searchParams.has("channel")).toBe(false);
    expect(requestedUrls[1].searchParams.get("type")).toBe("aired");
    expect(requestedUrls[1].searchParams.get("unreadOnly")).toBe("true");
    expect(requestedUrls[1].searchParams.get("page")).toBe("2");
    expect(requestedUrls[1].searchParams.get("pageSize")).toBe("10");

    expect(requestedUrls[2].searchParams.get("channel")).toBe("in_app");
    expect(requestedUrls[3].searchParams.get("channel")).toBe("web_push");

    expect(requestedUrls[4].searchParams.get("channel")).toBe("email");
    expect(requestedUrls[4].searchParams.get("type")).toBe("upcoming_reminder");
    expect(requestedUrls[4].searchParams.get("page")).toBe("1");
    expect(requestedUrls[4].searchParams.get("pageSize")).toBe("25");
  });
});
