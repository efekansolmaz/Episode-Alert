import { MAX_USER_STREAMING_SERVICES } from "@episodealert/shared-types";
import type {
  AuthResponse,
  AvailabilityResponse,
  AvailabilityType,
  CalendarFeedRotatedDto,
  CalendarFeedStatusDto,
  CalendarItemDto,
  CalendarQuery,
  CalendarResponse,
  ChangePasswordRequest,
  DeviceDto,
  DiscoverPlatformsResponse,
  EmailConfigDto,
  EmailUnsubscribeResultDto,
  EmailVerificationSendResponseDto,
  EpisodeDto,
  EpisodeProgressDto,
  ForgotPasswordRequest,
  GenreDto,
  ImportShowResponse,
  LoginRequest,
  MissedCalendarQuery,
  NotificationHistoryDto,
  NotificationHistoryQuery,
  NotificationPreferencesDto,
  PageQuery,
  Paged,
  PersonalizedRecommendationsQuery,
  PersonalizedRecommendationsResponse,
  PlatformDto,
  PopularShowsQuery,
  PopularShowsResponse,
  PreferencesDto,
  ProblemDetails,
  PushConfigDto,
  RegionDto,
  RegisterDeviceRequest,
  RegisterRequest,
  ReleaseItem,
  ReminderRuleDto,
  ReminderRuleRequest,
  ResetPasswordRequest,
  ScheduledNotificationDto,
  SearchShowsQuery,
  SeasonDto,
  SeasonProgressDto,
  SessionDto,
  ShowDetailDto,
  ShowPlatformsDto,
  ShowProgressUpToDto,
  ShowRecommendationsResponse,
  ShowSearchResponse,
  ShowType,
  UnreadCountDto,
  UnsubscribeEmailRequest,
  UpdateRegionsRequest,
  UpdateUserShowRequest,
  UpdateUserStreamingServicesRequest,
  UpNextItemDto,
  UserExportDto,
  UserImportRequest,
  UserImportResultDto,
  UserProfileDto,
  UserRegionDto,
  UserShowDto,
  UserStatsDto,
  UserStreamingServicesResponse,
  VerifyEmailRequest,
  WatchlistQuery,
} from "@episodealert/shared-types";
import { ApiError } from "./errors";

export type QueryValue = string | number | boolean | null | undefined | readonly (string | number)[];
export type QueryParams = Record<string, QueryValue>;

export interface RequestOptions {
  method?: "GET" | "POST" | "PUT" | "DELETE" | "PATCH";
  query?: QueryParams;
  body?: unknown;
  signal?: AbortSignal;
  /** Do not attach the bearer token nor attempt a refresh on 401 (used by /api/auth/* endpoints). */
  anonymous?: boolean;
  /** Send cookies (`credentials: 'include'`) and the CSRF client header. */
  cookieAuth?: boolean;
  /** Return raw response text without JSON parsing (e.g. CSV export). */
  rawText?: boolean;
  /** Override Accept header. */
  accept?: string;
}

export interface ApiClientOptions {
  /** Base URL prepended to every path. Defaults to `''` (same-origin relative `/api`). */
  baseUrl?: string;
  /** Custom fetch implementation (defaults to the global `fetch`, resolved at call time). */
  fetch?: typeof fetch;
  /** Value of the `X-EpisodeAlert-Client` header for cookie-authenticated endpoints. */
  clientName?: string;
  /** Called whenever the in-memory session changes (login, refresh, logout, refresh failure). */
  onSessionChange?: (session: AuthResponse | null) => void;
}

export const CLIENT_HEADER = "X-EpisodeAlert-Client";

const AVAILABILITY_ORDER: readonly AvailabilityType[] = ["flatrate", "free", "ads", "rent", "buy"];
const KNOWN_AVAILABILITY_SET = new Set<string>(AVAILABILITY_ORDER);
const MAX_DISCOVER_PLATFORMS = 10;
const VALID_TMDB_PLATFORM_REGEX = /^tmdb:([1-9][0-9]{0,9})$/i;
const VALID_LOCAL_PLATFORM_REGEX = /^local:([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";
const MAX_INT32 = 2_147_483_647;

function normalizeCountryParam(raw?: string): string | undefined {
  if (!raw) return undefined;
  const normalized = raw.trim().toUpperCase();
  return normalized.length > 0 ? normalized : undefined;
}

function canonicalizePlatformKeys(
  platforms?: readonly string[],
  maxCount = MAX_DISCOVER_PLATFORMS,
): string[] | undefined {
  if (!platforms || platforms.length === 0) return undefined;
  const unique = new Set<string>();
  for (const raw of platforms) {
    const trimmed = raw.trim();
    if (!trimmed) continue;
    const tmdbMatch = VALID_TMDB_PLATFORM_REGEX.exec(trimmed);
    if (tmdbMatch) {
      const id = Number(tmdbMatch[1]);
      if (Number.isInteger(id) && id > 0 && id <= MAX_INT32) {
        unique.add(`tmdb:${id}`);
      }
    } else {
      const localMatch = VALID_LOCAL_PLATFORM_REGEX.exec(trimmed);
      if (localMatch) {
        const guid = localMatch[1].toLowerCase();
        if (guid !== EMPTY_GUID) {
          unique.add(`local:${guid}`);
        }
      }
    }
    if (unique.size >= maxCount) break;
  }
  if (unique.size === 0) return undefined;
  return Array.from(unique).sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
}

function canonicalizeStreamingServiceKeys(platforms: readonly string[]): string[] {
  return canonicalizePlatformKeys(platforms, MAX_USER_STREAMING_SERVICES) ?? [];
}

function canonicalizeAvailabilityTypes(
  availability?: readonly AvailabilityType[],
): AvailabilityType[] | undefined {
  if (!availability || availability.length === 0) return undefined;
  const unique = new Set<AvailabilityType>();
  for (const raw of availability) {
    const normalized = String(raw).trim().toLowerCase();
    if (KNOWN_AVAILABILITY_SET.has(normalized)) {
      unique.add(normalized as AvailabilityType);
    }
  }
  if (unique.size === 0) return undefined;
  return AVAILABILITY_ORDER.filter((type) => unique.has(type));
}

export function buildQueryString(query?: QueryParams): string {
  if (!query) return "";
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (value === undefined || value === null || value === "") continue;
    if (Array.isArray(value)) {
      if (value.length) params.set(key, value.join(","));
      continue;
    }
    params.set(key, String(value));
  }
  const qs = params.toString();
  return qs ? `?${qs}` : "";
}

/**
 * Typed EpisodeAlert API client.
 *
 * * The access token is kept in memory only (never persisted).
 * * On a 401 for an authenticated request it performs a single-flight `POST /api/auth/refresh`
 *   (cookie + `X-EpisodeAlert-Client` header) and retries the original request once.
 * * Non-2xx responses are parsed into {@link ApiError}.
 */
export class ApiClient {
  private accessToken: string | null = null;
  private refreshPromise: Promise<AuthResponse | null> | null = null;
  private readonly baseUrl: string;
  private readonly fetchImpl: typeof fetch;
  private readonly clientName: string;
  private readonly onSessionChange?: (session: AuthResponse | null) => void;
  private readonly sessionListeners = new Set<(session: AuthResponse | null) => void>();

  constructor(options: ApiClientOptions = {}) {
    this.baseUrl = (options.baseUrl ?? "").replace(/\/+$/, "");
    this.fetchImpl = options.fetch ?? ((input, init) => globalThis.fetch(input, init));
    this.clientName = options.clientName ?? "web";
    this.onSessionChange = options.onSessionChange;
  }

  /** Subscribes to in-memory session updates (login, refresh, logout, refresh failure). Returns an unsubscribe callback. */
  subscribeSessionChange(listener: (session: AuthResponse | null) => void): () => void {
    this.sessionListeners.add(listener);
    return () => {
      this.sessionListeners.delete(listener);
    };
  }

  // -------------------------------------------------------------------------
  // Token management
  // -------------------------------------------------------------------------

  getAccessToken(): string | null {
    return this.accessToken;
  }

  setAccessToken(token: string | null): void {
    this.accessToken = token;
  }

  /** Clears the in-memory session and notifies listeners (e.g. after revoking the current session). */
  clearSession(): void {
    this.applySession(null);
  }

  private applySession(session: AuthResponse | null): void {
    this.accessToken = session?.accessToken ?? null;
    this.onSessionChange?.(session);
    for (const listener of this.sessionListeners) {
      listener(session);
    }
  }

  /**
   * Refreshes the session using the HttpOnly refresh cookie. Concurrent callers share one request.
   * Resolves to `null` when the refresh token is missing/invalid.
   */
  refreshSession(): Promise<AuthResponse | null> {
    if (!this.refreshPromise) {
      this.refreshPromise = this.send<AuthResponse>("/api/auth/refresh", {
        method: "POST",
        anonymous: true,
        cookieAuth: true,
      })
        .then((session) => {
          this.applySession(session);
          return session;
        })
        .catch((error: unknown) => {
          if (
            error instanceof ApiError &&
            (error.status === 401 || error.status === 403 || error.status === 400)
          ) {
            this.applySession(null);
            return null;
          }
          throw error;
        })
        .finally(() => {
          this.refreshPromise = null;
        });
    }
    return this.refreshPromise;
  }

  // -------------------------------------------------------------------------
  // Core request
  // -------------------------------------------------------------------------

  async request<T>(path: string, options: RequestOptions = {}): Promise<T> {
    const tokenUsed = this.accessToken;
    try {
      return await this.send<T>(path, options);
    } catch (error) {
      if (!(error instanceof ApiError) || error.status !== 401 || options.anonymous) throw error;
      // If another concurrent caller already rotated the access token after our initial send,
      // retry once directly with the fresh token instead of triggering a duplicate /api/auth/refresh.
      if (tokenUsed && this.accessToken && this.accessToken !== tokenUsed) {
        return this.send<T>(path, options);
      }
      // If our in-flight session was cleared while waiting (e.g. concurrent logout or failed refresh),
      // do not issue an extra refresh attempt.
      if (tokenUsed && !this.accessToken && !this.refreshPromise) {
        throw error;
      }
      const session = await this.refreshSession();
      if (!session) throw error;
      return this.send<T>(path, options);
    }
  }

  private async send<T>(path: string, options: RequestOptions): Promise<T> {
    const headers: Record<string, string> = { Accept: options.accept ?? "application/json" };
    let body: BodyInit | undefined;
    if (options.body !== undefined) {
      headers["Content-Type"] = "application/json";
      body = JSON.stringify(options.body);
    }
    if (!options.anonymous && this.accessToken) {
      headers.Authorization = `Bearer ${this.accessToken}`;
    }
    if (options.cookieAuth) {
      headers[CLIENT_HEADER] = this.clientName;
    }

    let response: Response;
    try {
      response = await this.fetchImpl(`${this.baseUrl}${path}${buildQueryString(options.query)}`, {
        method: options.method ?? "GET",
        headers,
        body,
        signal: options.signal,
        credentials: options.cookieAuth ? "include" : "same-origin",
      });
    } catch (error) {
      if (error instanceof DOMException && error.name === "AbortError") throw error;
      throw new ApiError(0, {
        title: "Network error",
        detail: error instanceof Error ? error.message : undefined,
      });
    }

    if (!response.ok) {
      throw await toApiError(response);
    }
    if (response.status === 204) {
      return undefined as T;
    }
    const text = await response.text();
    if (options.rawText) return text as unknown as T;
    if (!text) return undefined as T;
    try {
      return JSON.parse(text) as T;
    } catch {
      return text as unknown as T;
    }
  }

  private get<T>(path: string, query?: QueryParams, signal?: AbortSignal) {
    return this.request<T>(path, { query, signal });
  }
  private post<T>(path: string, body?: unknown) {
    return this.request<T>(path, { method: "POST", body });
  }
  private put<T>(path: string, body?: unknown) {
    return this.request<T>(path, { method: "PUT", body });
  }
  private del<T = void>(path: string) {
    return this.request<T>(path, { method: "DELETE" });
  }

  // -------------------------------------------------------------------------
  // Endpoint groups
  // -------------------------------------------------------------------------

  readonly auth = {
    register: async (body: RegisterRequest): Promise<AuthResponse> => {
      const session = await this.request<AuthResponse>("/api/auth/register", {
        method: "POST",
        body,
        anonymous: true,
        cookieAuth: true,
      });
      this.applySession(session);
      return session;
    },
    login: async (body: LoginRequest): Promise<AuthResponse> => {
      const session = await this.request<AuthResponse>("/api/auth/login", {
        method: "POST",
        body,
        anonymous: true,
        cookieAuth: true,
      });
      this.applySession(session);
      return session;
    },
    refresh: (): Promise<AuthResponse | null> => this.refreshSession(),
    logout: async (): Promise<void> => {
      try {
        await this.request<void>("/api/auth/logout", { method: "POST", anonymous: true, cookieAuth: true });
      } finally {
        this.applySession(null);
      }
    },
    forgotPassword: (body: ForgotPasswordRequest): Promise<void> =>
      this.request("/api/auth/forgot-password", { method: "POST", body, anonymous: true }),
    resetPassword: (body: ResetPasswordRequest): Promise<void> =>
      this.request("/api/auth/reset-password", { method: "POST", body, anonymous: true }),
    verifyEmail: (body: VerifyEmailRequest): Promise<void> =>
      this.request("/api/auth/verify-email", { method: "POST", body, anonymous: true }),
    changePassword: (body: ChangePasswordRequest): Promise<void> =>
      this.request<void>("/api/auth/change-password", { method: "POST", body, cookieAuth: true }),
    sessions: (): Promise<SessionDto[]> =>
      this.request<SessionDto[]>("/api/auth/sessions", { cookieAuth: true }),
    revokeSession: (familyId: string): Promise<void> =>
      this.request<void>(`/api/auth/sessions/${encodeURIComponent(familyId)}`, {
        method: "DELETE",
        cookieAuth: true,
      }),
    logoutAll: async (options?: { deferSessionClear?: boolean }): Promise<void> => {
      await this.request<void>("/api/auth/logout-all", { method: "POST", cookieAuth: true });
      if (!options?.deferSessionClear) {
        this.applySession(null);
      }
    },
  };

  readonly users = {
    me: () => this.get<UserProfileDto>("/api/users/me"),
    updateProfile: (displayName: string) => this.put<UserProfileDto>("/api/users/me", { displayName }),
    deleteAccount: async (
      currentPassword: string,
      options?: { deferSessionClear?: boolean },
    ): Promise<void> => {
      await this.request<void>("/api/users/me", {
        method: "DELETE",
        body: { currentPassword },
        cookieAuth: true,
      });
      if (!options?.deferSessionClear) {
        this.applySession(null);
      }
    },
    updatePreferences: (preferences: PreferencesDto) =>
      this.put<UserProfileDto>("/api/users/me/preferences", preferences),
    regions: () => this.get<UserRegionDto[]>("/api/users/me/regions"),
    updateRegions: (body: UpdateRegionsRequest) => this.put<UserRegionDto[]>("/api/users/me/regions", body),
    streamingServices: (signal?: AbortSignal) =>
      this.get<UserStreamingServicesResponse>("/api/users/me/streaming-services", undefined, signal),
    updateStreamingServices: (body: UpdateUserStreamingServicesRequest) => {
      const countryCode = normalizeCountryParam(body.countryCode ?? undefined);
      return this.put<UserStreamingServicesResponse>("/api/users/me/streaming-services", {
        platformKeys: canonicalizeStreamingServiceKeys(body.platformKeys),
        ...(countryCode ? { countryCode } : {}),
      });
    },
    recommendations: (query: PersonalizedRecommendationsQuery = {}, signal?: AbortSignal) =>
      this.get<PersonalizedRecommendationsResponse>("/api/users/me/recommendations", { ...query }, signal),
    stats: () => this.get<UserStatsDto>("/api/users/me/stats"),
    exportJson: () => this.get<UserExportDto>("/api/users/me/export", { format: "json" }),
    exportCsv: () =>
      this.request<string>("/api/users/me/export", {
        query: { format: "csv" },
        rawText: true,
        accept: "text/csv, text/plain, */*",
      }),
    importJson: (payload: UserImportRequest, options?: { dryRun?: boolean }) =>
      this.request<UserImportResultDto>("/api/users/me/import", {
        method: "POST",
        query: options?.dryRun !== undefined ? { dryRun: options.dryRun } : undefined,
        body: payload,
      }),
  };

  readonly regions = {
    list: () => this.request<RegionDto[]>("/api/regions"),
  };

  readonly shows = {
    search: (query: SearchShowsQuery, signal?: AbortSignal) =>
      this.get<ShowSearchResponse>("/api/shows/search", { q: query.q, type: query.type ?? "all" }, signal),
    popular: (query: PopularShowsQuery, signal?: AbortSignal) => {
      const platforms = canonicalizePlatformKeys(query.platforms);
      const availability = canonicalizeAvailabilityTypes(query.availability);
      const hasStreamingFilters = Boolean(platforms?.length || availability?.length);
      return this.get<PopularShowsResponse>(
        "/api/shows/popular",
        {
          type: query.type,
          sort: query.sort,
          genre: query.genre || undefined,
          country: normalizeCountryParam(query.country),
          page: query.page,
          watchRegion: hasStreamingFilters ? normalizeCountryParam(query.watchRegion) : undefined,
          platforms,
          availability,
        },
        signal,
      );
    },
    genres: (type: ShowType) => this.get<GenreDto[]>("/api/shows/genres", { type }),
    import: (sourceKey: string) => this.post<ImportShowResponse>("/api/shows/import", { sourceKey }),
    get: (id: string) => this.get<ShowDetailDto>(`/api/shows/${encodeURIComponent(id)}`),
    seasons: (id: string) => this.get<SeasonDto[]>(`/api/shows/${encodeURIComponent(id)}/seasons`),
    episodes: (id: string, season?: number) =>
      this.get<EpisodeDto[]>(`/api/shows/${encodeURIComponent(id)}/episodes`, { season }),
    releases: (id: string, query: { country?: string; upcomingOnly?: boolean } = {}) =>
      this.get<ReleaseItem[]>(`/api/shows/${encodeURIComponent(id)}/releases`, { ...query }),
    availability: (id: string, country?: string) =>
      this.get<AvailabilityResponse>(`/api/shows/${encodeURIComponent(id)}/availability`, { country }),
    recommendations: (id: string, signal?: AbortSignal) =>
      this.get<ShowRecommendationsResponse>(
        `/api/shows/${encodeURIComponent(id)}/recommendations`,
        undefined,
        signal,
      ),
    follow: (id: string) => this.post<UserShowDto>(`/api/shows/${encodeURIComponent(id)}/follow`),
    unfollow: (id: string) => this.del(`/api/shows/${encodeURIComponent(id)}/follow`),
  };

  readonly watchlist = {
    list: (query: WatchlistQuery = {}) => this.get<Paged<UserShowDto>>("/api/users/me/shows", { ...query }),
    update: (showId: string, body: UpdateUserShowRequest) =>
      this.put<UserShowDto>(`/api/users/me/shows/${encodeURIComponent(showId)}`, body),
  };

  readonly progress = {
    list: (showId?: string) => this.get<EpisodeProgressDto[]>("/api/users/me/progress", { showId }),
    upNext: () => this.get<UpNextItemDto[]>("/api/users/me/up-next"),
    markWatched: (episodeId: string, watchedAt?: string) =>
      this.put<EpisodeProgressDto>(
        `/api/episodes/${encodeURIComponent(episodeId)}/progress`,
        watchedAt ? { watchedAt } : {},
      ),
    unmarkWatched: (episodeId: string) => this.del(`/api/episodes/${encodeURIComponent(episodeId)}/progress`),
    markSeasonWatched: (showId: string, seasonNumber: number, watchedAt?: string) =>
      this.put<SeasonProgressDto>(
        `/api/shows/${encodeURIComponent(showId)}/seasons/${seasonNumber}/progress`,
        watchedAt ? { watchedAt } : {},
      ),
    unmarkSeasonWatched: (showId: string, seasonNumber: number) =>
      this.del(`/api/shows/${encodeURIComponent(showId)}/seasons/${seasonNumber}/progress`),
    markWatchedUpTo: (showId: string, episodeId: string, watchedAt?: string) =>
      this.put<ShowProgressUpToDto>(
        `/api/shows/${encodeURIComponent(showId)}/progress/up-to`,
        watchedAt ? { episodeId, watchedAt } : { episodeId },
      ),
  };

  readonly calendar = {
    range: (query: CalendarQuery = {}) => this.get<CalendarResponse>("/api/calendar", { ...query }),
    upcoming: (limit = 10) => this.get<CalendarItemDto[]>("/api/calendar/upcoming", { limit }),
    today: () => this.get<CalendarItemDto[]>("/api/calendar/today"),
    missed: (query: MissedCalendarQuery = {}) =>
      this.get<CalendarItemDto[]>("/api/calendar/missed", { ...query }),
    feedStatus: () => this.get<CalendarFeedStatusDto>("/api/calendar/feed"),
    rotateFeed: () => this.post<CalendarFeedRotatedDto>("/api/calendar/feed/rotate"),
    revokeFeed: () => this.del("/api/calendar/feed"),
  };

  readonly platforms = {
    list: (country?: string) => this.get<PlatformDto[]>("/api/platforms", { country }),
    discover: (country?: string, signal?: AbortSignal) =>
      this.get<DiscoverPlatformsResponse>(
        "/api/platforms/discover",
        { country: normalizeCountryParam(country) },
        signal,
      ),
    availability: (query: { country?: string; showIds?: string[] } = {}) =>
      this.get<ShowPlatformsDto[]>("/api/platforms/availability", {
        country: query.country,
        showIds: query.showIds,
      }),
  };

  readonly notifications = {
    preferences: () => this.get<NotificationPreferencesDto>("/api/notifications/preferences"),
    updatePreferences: (body: NotificationPreferencesDto) =>
      this.put<NotificationPreferencesDto>("/api/notifications/preferences", body),
    rules: () => this.get<ReminderRuleDto[]>("/api/notifications/rules"),
    createRule: (body: ReminderRuleRequest) => this.post<ReminderRuleDto>("/api/notifications/rules", body),
    updateRule: (id: string, body: ReminderRuleRequest) =>
      this.put<ReminderRuleDto>(`/api/notifications/rules/${encodeURIComponent(id)}`, body),
    deleteRule: (id: string) => this.del(`/api/notifications/rules/${encodeURIComponent(id)}`),
    devices: () => this.get<DeviceDto[]>("/api/notifications/devices"),
    registerDevice: (body: RegisterDeviceRequest) => this.post<DeviceDto>("/api/notifications/devices", body),
    deleteDevice: (id: string) => this.del(`/api/notifications/devices/${encodeURIComponent(id)}`),
    pushConfig: () => this.get<PushConfigDto>("/api/notifications/push/config"),
    emailConfig: () => this.get<EmailConfigDto>("/api/notifications/email/config"),
    sendTestEmail: () => this.post<void>("/api/notifications/email/test"),
    sendVerificationEmail: () =>
      this.post<EmailVerificationSendResponseDto>("/api/notifications/email/verification/send"),
    unsubscribeEmail: (body: UnsubscribeEmailRequest): Promise<EmailUnsubscribeResultDto> =>
      this.request<EmailUnsubscribeResultDto>("/api/notifications/email/unsubscribe", {
        method: "POST",
        body,
        anonymous: true,
      }),
    resubscribeEmail: () => this.post<EmailConfigDto>("/api/notifications/email/resubscribe"),
    clearEmailSuppression: () => this.post<EmailConfigDto>("/api/notifications/email/suppression/clear"),
    sendTest: () => this.post<void>("/api/notifications/test"),
    upcoming: (query: PageQuery = {}) =>
      this.get<Paged<ScheduledNotificationDto>>("/api/notifications/upcoming", { ...query }),
    history: (query: NotificationHistoryQuery = {}) =>
      this.get<Paged<NotificationHistoryDto>>("/api/notifications/history", { ...query }),
    unreadCount: () => this.get<UnreadCountDto>("/api/notifications/unread-count"),
    markRead: (id: string) => this.post<void>(`/api/notifications/history/${encodeURIComponent(id)}/read`),
    markAllRead: () => this.post<void>("/api/notifications/history/read-all"),
  };
}

async function toApiError(response: Response): Promise<ApiError> {
  let problem: ProblemDetails = {};
  const contentType = response.headers.get("content-type") ?? "";
  if (contentType.includes("json")) {
    try {
      problem = (await response.json()) as ProblemDetails;
    } catch {
      problem = {};
    }
  }
  const retryAfterHeader = response.headers.get("retry-after");
  const retryAfter = retryAfterHeader ? Number(retryAfterHeader) : undefined;
  return new ApiError(response.status, problem, Number.isFinite(retryAfter) ? retryAfter : undefined);
}

export function createApiClient(options?: ApiClientOptions): ApiClient {
  return new ApiClient(options);
}
