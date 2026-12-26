import {
  SHOW_TYPES,
  TRACKING_STATUSES,
  type ShowType,
  type TrackingStatus,
  type UserShowDto,
  type WatchlistSort,
} from "@episodealert/shared-types";
import {
  buildRegionSelectOptions,
  normalizeCountryCode,
  parseShowCountryParam,
} from "./showDetailRegionState";

export { buildRegionSelectOptions, normalizeCountryCode, parseShowCountryParam };

export const VALID_PLATFORM_ID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

export const MY_SHOWS_SORT_VALUES: readonly WatchlistSort[] = ["title", "next_episode", "added_desc"];

export const MAX_MY_SHOWS_QUERY_LENGTH = 100;
export const MAX_MY_SHOWS_PAGE = 10_000;

const SHOW_TYPE_SET = new Set<string>(SHOW_TYPES);
const TRACKING_STATUS_SET = new Set<string>(TRACKING_STATUSES);
const SORT_SET = new Set<string>(MY_SHOWS_SORT_VALUES);
const POSITIVE_INTEGER_REGEX = /^[1-9]\d*$/;

export interface MyShowsUrlState {
  q: string;
  type: "" | ShowType;
  status: "" | TrackingStatus;
  favorite: boolean;
  muted: boolean;
  unwatched: boolean;
  sort: WatchlistSort;
  page: number;
  country: string;
  platformId: string;
  myServices: boolean;
}

export const DEFAULT_MY_SHOWS_URL_STATE: MyShowsUrlState = {
  q: "",
  type: "",
  status: "",
  favorite: false,
  muted: false,
  unwatched: false,
  sort: "title",
  page: 1,
  country: "",
  platformId: "",
  myServices: false,
};

export function normalizeMyShowsQuery(raw: string | null | undefined): string {
  if (!raw) return "";
  return raw.trim().slice(0, MAX_MY_SHOWS_QUERY_LENGTH);
}

export function normalizeMyShowsType(raw: string | null | undefined): "" | ShowType {
  if (!raw) return "";
  const normalized = raw.trim().toLowerCase();
  return SHOW_TYPE_SET.has(normalized) ? (normalized as ShowType) : "";
}

export function normalizeMyShowsStatus(raw: string | null | undefined): "" | TrackingStatus {
  if (!raw) return "";
  const normalized = raw.trim().toLowerCase();
  return TRACKING_STATUS_SET.has(normalized) ? (normalized as TrackingStatus) : "";
}

export function normalizeMyShowsSort(raw: string | null | undefined): WatchlistSort {
  if (!raw) return DEFAULT_MY_SHOWS_URL_STATE.sort;
  const normalized = raw.trim().toLowerCase();
  return SORT_SET.has(normalized) ? (normalized as WatchlistSort) : DEFAULT_MY_SHOWS_URL_STATE.sort;
}

export function parseMyShowsBooleanParam(raw: string | null | undefined): boolean {
  if (raw === null || raw === undefined) return false;
  const normalized = raw.trim().toLowerCase();
  return normalized === "1" || normalized === "true";
}

export function parseMyShowsPageParam(raw: string | null | undefined): number {
  if (!raw) return 1;
  const trimmed = raw.trim();
  if (!POSITIVE_INTEGER_REGEX.test(trimmed)) return 1;
  const parsed = Number.parseInt(trimmed, 10);
  if (!Number.isSafeInteger(parsed) || parsed < 1 || parsed > MAX_MY_SHOWS_PAGE) return 1;
  return parsed;
}

export function normalizePlatformId(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const normalized = raw.trim().toLowerCase();
  if (!VALID_PLATFORM_ID_REGEX.test(normalized) || normalized === EMPTY_GUID) {
    return null;
  }
  return normalized;
}

export function parsePlatformIdParam(
  searchParams: URLSearchParams,
  availablePlatformIds?: ReadonlySet<string>,
): string | null {
  const normalized = normalizePlatformId(searchParams.get("platformId"));
  if (!normalized) return null;
  if (availablePlatformIds && !availablePlatformIds.has(normalized)) {
    return null;
  }
  return normalized;
}

export function getCanonicalVisibleShowIds(items: readonly UserShowDto[] | undefined): string[] {
  if (!items || items.length === 0) return [];
  const unique = new Set<string>();
  for (const item of items) {
    const id = item.show.id;
    if (id) unique.add(id);
  }
  return Array.from(unique).sort();
}

export function parseMyServicesParam(searchParams: URLSearchParams): boolean {
  return parseMyShowsBooleanParam(searchParams.get("myServices"));
}

export function getMyServicesParamCanonicalAction(searchParams: URLSearchParams): "set-1" | "delete" | null {
  const raw = searchParams.get("myServices");
  if (raw === null) return null;
  if (raw === "1") return null;
  return parseMyShowsBooleanParam(raw) ? "set-1" : "delete";
}

export function parseMyShowsSearchParams(
  searchParams: URLSearchParams,
  options?: {
    supportedRegionCodes?: ReadonlySet<string>;
    availablePlatformIds?: ReadonlySet<string>;
  },
): MyShowsUrlState {
  const q = normalizeMyShowsQuery(searchParams.get("q"));
  const type = normalizeMyShowsType(searchParams.get("type"));
  const status = normalizeMyShowsStatus(searchParams.get("status"));
  const favorite = parseMyShowsBooleanParam(searchParams.get("favorite"));
  const muted = parseMyShowsBooleanParam(searchParams.get("muted"));
  const unwatched = parseMyShowsBooleanParam(searchParams.get("unwatched"));
  const sort = normalizeMyShowsSort(searchParams.get("sort"));
  const page = parseMyShowsPageParam(searchParams.get("page"));
  const country = parseShowCountryParam(searchParams, options?.supportedRegionCodes) ?? "";
  const myServices = parseMyServicesParam(searchParams);
  const platformId = myServices
    ? ""
    : (parsePlatformIdParam(searchParams, options?.availablePlatformIds) ?? "");

  return {
    q,
    type,
    status,
    favorite,
    muted,
    unwatched,
    sort,
    page,
    country,
    platformId,
    myServices,
  };
}

export function canonicalizeMyShowsSearchParams(
  prev: URLSearchParams,
  options: {
    defaultCountry: string;
    supportedRegionCodes?: ReadonlySet<string>;
    availablePlatformIds?: ReadonlySet<string>;
    validateCountry: boolean;
    validatePlatform: boolean;
  },
): URLSearchParams | null {
  const next = new URLSearchParams(prev);

  const canonicalizeBoolean = (key: "favorite" | "muted" | "unwatched" | "myServices") => {
    const raw = next.get(key);
    if (raw === null) return;
    if (parseMyShowsBooleanParam(raw)) {
      if (raw !== "1") next.set(key, "1");
    } else {
      next.delete(key);
    }
  };

  const rawQ = next.get("q");
  if (rawQ !== null) {
    const normQ = normalizeMyShowsQuery(rawQ);
    if (!normQ) next.delete("q");
    else if (rawQ !== normQ) next.set("q", normQ);
  }

  const rawType = next.get("type");
  if (rawType !== null) {
    const normType = normalizeMyShowsType(rawType);
    if (!normType) next.delete("type");
    else if (rawType !== normType) next.set("type", normType);
  }

  const rawStatus = next.get("status");
  if (rawStatus !== null) {
    const normStatus = normalizeMyShowsStatus(rawStatus);
    if (!normStatus) next.delete("status");
    else if (rawStatus !== normStatus) next.set("status", normStatus);
  }

  canonicalizeBoolean("favorite");
  canonicalizeBoolean("muted");
  canonicalizeBoolean("unwatched");

  const rawSort = next.get("sort");
  if (rawSort !== null) {
    const normSort = normalizeMyShowsSort(rawSort);
    if (normSort === DEFAULT_MY_SHOWS_URL_STATE.sort) next.delete("sort");
    else if (rawSort !== normSort) next.set("sort", normSort);
  }

  const rawPage = next.get("page");
  if (rawPage !== null) {
    const normPage = parseMyShowsPageParam(rawPage);
    if (normPage <= 1) next.delete("page");
    else if (rawPage !== String(normPage)) next.set("page", String(normPage));
  }

  canonicalizeBoolean("myServices");
  const hasMyServices = next.get("myServices") === "1";

  const rawCountry = next.get("country");
  if (rawCountry !== null) {
    const normCountry = normalizeCountryCode(rawCountry);
    const normDefault = normalizeCountryCode(options.defaultCountry);
    const isUnsupported =
      options.validateCountry &&
      normCountry !== null &&
      options.supportedRegionCodes !== undefined &&
      !options.supportedRegionCodes.has(normCountry);
    if (!normCountry || isUnsupported) {
      next.delete("country");
    } else if (options.validateCountry && normDefault && normCountry === normDefault) {
      next.delete("country");
    } else if (rawCountry !== normCountry) {
      next.set("country", normCountry);
    }
  }

  const rawPlatformId = next.get("platformId");
  if (rawPlatformId !== null) {
    if (hasMyServices) {
      next.delete("platformId");
    } else {
      const normPlatformId = normalizePlatformId(rawPlatformId);
      const isUnsupported =
        options.validatePlatform &&
        normPlatformId !== null &&
        options.availablePlatformIds !== undefined &&
        !options.availablePlatformIds.has(normPlatformId);
      if (!normPlatformId || isUnsupported) {
        next.delete("platformId");
      } else if (rawPlatformId !== normPlatformId) {
        next.set("platformId", normPlatformId);
      }
    }
  }

  return next.toString() !== prev.toString() ? next : null;
}

export function applyMyShowsUrlPatch(
  prev: URLSearchParams,
  patch: Partial<MyShowsUrlState>,
  options?: { defaultCountry?: string; resetPage?: boolean },
): URLSearchParams {
  const next = new URLSearchParams(prev);

  if ("q" in patch) {
    const normQ = normalizeMyShowsQuery(patch.q);
    if (!normQ) next.delete("q");
    else next.set("q", normQ);
  }

  if ("type" in patch) {
    const normType = normalizeMyShowsType(patch.type);
    if (!normType) next.delete("type");
    else next.set("type", normType);
  }

  if ("status" in patch) {
    const normStatus = normalizeMyShowsStatus(patch.status);
    if (!normStatus) next.delete("status");
    else next.set("status", normStatus);
  }

  if ("favorite" in patch) {
    if (patch.favorite) next.set("favorite", "1");
    else next.delete("favorite");
  }

  if ("muted" in patch) {
    if (patch.muted) next.set("muted", "1");
    else next.delete("muted");
  }

  if ("unwatched" in patch) {
    if (patch.unwatched) next.set("unwatched", "1");
    else next.delete("unwatched");
  }

  if ("sort" in patch) {
    const normSort = normalizeMyShowsSort(patch.sort);
    if (normSort === DEFAULT_MY_SHOWS_URL_STATE.sort) next.delete("sort");
    else next.set("sort", normSort);
  }

  if ("country" in patch) {
    const normCountry = normalizeCountryCode(patch.country);
    const normDefault = normalizeCountryCode(options?.defaultCountry);
    if (!normCountry || (normDefault && normCountry === normDefault)) {
      next.delete("country");
    } else {
      next.set("country", normCountry);
    }
  }

  if ("myServices" in patch) {
    if (patch.myServices) {
      next.set("myServices", "1");
      next.delete("platformId");
    } else {
      next.delete("myServices");
    }
  }

  if ("platformId" in patch && !patch.myServices) {
    const normPlatformId = normalizePlatformId(patch.platformId);
    if (normPlatformId) {
      next.set("platformId", normPlatformId);
      next.delete("myServices");
    } else {
      next.delete("platformId");
    }
  }

  if (options?.resetPage) {
    next.delete("page");
  } else if ("page" in patch) {
    const rawPage = patch.page ?? 1;
    if (!Number.isInteger(rawPage) || rawPage <= 1 || rawPage > MAX_MY_SHOWS_PAGE) {
      next.delete("page");
    } else {
      next.set("page", String(rawPage));
    }
  }

  return next;
}

export function buildResetMyShowsSearchParams(prev: URLSearchParams): URLSearchParams {
  const next = new URLSearchParams(prev);
  next.delete("q");
  next.delete("type");
  next.delete("status");
  next.delete("favorite");
  next.delete("muted");
  next.delete("unwatched");
  next.delete("sort");
  next.delete("platformId");
  next.delete("myServices");
  next.delete("page");
  return next;
}

export function hasActiveMyShowsFilters(state: MyShowsUrlState): boolean {
  return Boolean(
    state.q ||
    state.type ||
    state.status ||
    state.favorite ||
    state.muted ||
    state.unwatched ||
    state.platformId ||
    state.myServices,
  );
}
