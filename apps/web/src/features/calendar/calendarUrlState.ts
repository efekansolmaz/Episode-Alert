import { RELEASE_STATUSES, SHOW_TYPES, type ReleaseStatus, type ShowType } from "@episodealert/shared-types";
import { normalizeCountryCode } from "@/features/shows/showDetailRegionState";

export type CalendarView = "month" | "week" | "agenda";

export const CALENDAR_VIEWS: readonly CalendarView[] = ["month", "week", "agenda"];

export interface CalendarUrlState {
  view: CalendarView;
  date: string;
  country: string;
  type: "" | ShowType;
  platform: string;
  status: "" | ReleaseStatus;
  followedOnly: boolean;
  includeOriginal: boolean;
  myServices: boolean;
}

export const DEFAULT_CALENDAR_URL_STATE: CalendarUrlState = {
  view: "month",
  date: "",
  country: "",
  type: "",
  platform: "",
  status: "",
  followedOnly: true,
  includeOriginal: true,
  myServices: false,
};

const DATE_KEY_REGEX = /^(\d{4})-(\d{2})-(\d{2})$/;
const VALID_PLATFORM_TOKEN_REGEX = /^[A-Za-z0-9_-]{1,64}$/;
const MIN_YEAR = 1970;
const MAX_YEAR = 2100;

const VIEW_SET = new Set<string>(CALENDAR_VIEWS);
const SHOW_TYPE_SET = new Set<string>(SHOW_TYPES);
const RELEASE_STATUS_SET = new Set<string>(RELEASE_STATUSES);

function normalizeView(raw: string | null | undefined): CalendarView {
  if (!raw) return DEFAULT_CALENDAR_URL_STATE.view;
  const normalized = raw.trim().toLowerCase();
  return VIEW_SET.has(normalized) ? (normalized as CalendarView) : DEFAULT_CALENDAR_URL_STATE.view;
}

function normalizeShowType(raw: string | null | undefined): "" | ShowType {
  if (!raw) return "";
  const normalized = raw.trim().toLowerCase();
  return SHOW_TYPE_SET.has(normalized) ? (normalized as ShowType) : "";
}

function normalizeReleaseStatus(raw: string | null | undefined): "" | ReleaseStatus {
  if (!raw) return "";
  const normalized = raw.trim().toLowerCase();
  return RELEASE_STATUS_SET.has(normalized) ? (normalized as ReleaseStatus) : "";
}

function normalizePlatformToken(raw: string | null | undefined): string {
  if (!raw) return "";
  const trimmed = raw.trim();
  return VALID_PLATFORM_TOKEN_REGEX.test(trimmed) ? trimmed : "";
}

function parseBooleanDefaultTrue(raw: string | null): boolean {
  if (raw === null) return true;
  return raw.trim().toLowerCase() !== "false";
}

export function isValidCalendarDateKey(raw: string | null | undefined): boolean {
  if (!raw) return false;
  const match = DATE_KEY_REGEX.exec(raw);
  if (!match) return false;

  const year = Number.parseInt(match[1], 10);
  const month = Number.parseInt(match[2], 10);
  const day = Number.parseInt(match[3], 10);

  if (year < MIN_YEAR || year > MAX_YEAR || month < 1 || month > 12 || day < 1 || day > 31) {
    return false;
  }

  const candidate = new Date(Date.UTC(year, month - 1, day));
  return (
    candidate.getUTCFullYear() === year &&
    candidate.getUTCMonth() === month - 1 &&
    candidate.getUTCDate() === day
  );
}

export function parseCalendarSearchParams(searchParams: URLSearchParams): CalendarUrlState {
  const view = normalizeView(searchParams.get("view"));
  const rawDate = (searchParams.get("date") ?? "").trim();
  const date = isValidCalendarDateKey(rawDate) ? rawDate : "";
  const country = normalizeCountryCode(searchParams.get("country")) ?? "";
  const type = normalizeShowType(searchParams.get("type"));
  const platform = normalizePlatformToken(searchParams.get("platform"));
  const status = normalizeReleaseStatus(searchParams.get("status"));
  const followedOnly = parseBooleanDefaultTrue(searchParams.get("followedOnly"));
  const includeOriginal = parseBooleanDefaultTrue(searchParams.get("includeOriginal"));
  const rawMyServices = (searchParams.get("myServices") ?? "").trim().toLowerCase();
  const myServices = rawMyServices === "1" || rawMyServices === "true";

  return {
    view,
    date,
    country,
    type,
    platform,
    status,
    followedOnly,
    includeOriginal,
    myServices,
  };
}

export function buildCalendarSearchParams(
  state: CalendarUrlState,
  options?: { todayKey?: string; defaultCountry?: string },
): URLSearchParams {
  const params = new URLSearchParams();

  const view = normalizeView(state.view);
  if (view !== DEFAULT_CALENDAR_URL_STATE.view) {
    params.set("view", view);
  }

  const date = state.date.trim();
  const todayKey = (options?.todayKey ?? "").trim();
  if (date && isValidCalendarDateKey(date) && (!todayKey || date !== todayKey)) {
    params.set("date", date);
  }

  const country = normalizeCountryCode(state.country);
  const defaultCountry = normalizeCountryCode(options?.defaultCountry);
  if (country && (!defaultCountry || country !== defaultCountry)) {
    params.set("country", country);
  }

  const type = normalizeShowType(state.type);
  if (type) {
    params.set("type", type);
  }

  const platform = normalizePlatformToken(state.platform);
  if (platform) {
    params.set("platform", platform);
  }

  const status = normalizeReleaseStatus(state.status);
  if (status) {
    params.set("status", status);
  }

  if (state.followedOnly === false) {
    params.set("followedOnly", "false");
  }

  if (state.includeOriginal === false) {
    params.set("includeOriginal", "false");
  }

  if (state.myServices === true) {
    params.set("myServices", "1");
  }

  return params;
}

export function hasActiveCalendarFilters(state: CalendarUrlState, defaultCountry?: string): boolean {
  const country = normalizeCountryCode(state.country);
  const normalizedDefault = normalizeCountryCode(defaultCountry);
  const hasCountryFilter = Boolean(country && (!normalizedDefault || country !== normalizedDefault));

  return (
    hasCountryFilter ||
    state.type !== "" ||
    state.platform.trim() !== "" ||
    state.status !== "" ||
    !state.followedOnly ||
    !state.includeOriginal ||
    state.myServices
  );
}

export function resetCalendarFilters(state: CalendarUrlState): CalendarUrlState {
  return {
    ...DEFAULT_CALENDAR_URL_STATE,
    view: state.view,
    date: state.date,
  };
}
