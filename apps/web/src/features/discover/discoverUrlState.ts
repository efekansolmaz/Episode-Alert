import type { AvailabilityType, ShowType } from "@episodealert/shared-types";
import { AVAILABILITY_TYPE_ORDER } from "@/components/streamingPlatformUtils";

export type DiscoverTypeFilter = "all" | ShowType;
export type DiscoverSortFilter = "popular" | "trending";

export interface DiscoverFilterState {
  q: string;
  type: DiscoverTypeFilter;
  sort: DiscoverSortFilter;
  genre: string;
  country: string;
}

export interface DiscoverStreamingFilterState {
  watchRegion: string;
  platforms: string[];
  availability: AvailabilityType[];
}

export const MAX_DISCOVER_PLATFORMS = 10;

export const DEFAULT_DISCOVER_FILTERS: DiscoverFilterState = {
  q: "",
  type: "all",
  sort: "popular",
  genre: "",
  country: "",
};

export const DEFAULT_DISCOVER_STREAMING_FILTERS: DiscoverStreamingFilterState = {
  watchRegion: "",
  platforms: [],
  availability: [],
};

const VALID_GENRE_REGEX = /^[A-Za-z0-9][A-Za-z0-9 &-]{0,63}$/;
const VALID_COUNTRY_REGEX = /^[A-Z]{2}$/;
const VALID_TMDB_PLATFORM_REGEX = /^tmdb:([1-9][0-9]{0,9})$/i;
const VALID_LOCAL_PLATFORM_REGEX = /^local:([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";
const MAX_INT32 = 2_147_483_647;
const MAX_QUERY_LENGTH = 100;
const AVAILABILITY_SET = new Set<string>(AVAILABILITY_TYPE_ORDER);

function compareOrdinal(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

export function normalizeDiscoverPlatformKey(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const trimmed = raw.trim();
  const tmdbMatch = VALID_TMDB_PLATFORM_REGEX.exec(trimmed);
  if (tmdbMatch) {
    const id = Number(tmdbMatch[1]);
    if (Number.isInteger(id) && id > 0 && id <= MAX_INT32) {
      return `tmdb:${id}`;
    }
    return null;
  }

  const localMatch = VALID_LOCAL_PLATFORM_REGEX.exec(trimmed);
  if (localMatch) {
    const guid = localMatch[1].toLowerCase();
    return guid !== EMPTY_GUID ? `local:${guid}` : null;
  }

  return null;
}

export function canonicalizeDiscoverPlatforms(raw: readonly string[] | undefined): string[] {
  if (!raw || raw.length === 0) return [];
  const unique = new Set<string>();
  for (const token of raw) {
    const normalized = normalizeDiscoverPlatformKey(token);
    if (normalized) {
      unique.add(normalized);
      if (unique.size >= MAX_DISCOVER_PLATFORMS) break;
    }
  }
  return Array.from(unique).sort(compareOrdinal);
}

export function canonicalizeDiscoverAvailability(
  raw: readonly (AvailabilityType | string)[] | undefined,
): AvailabilityType[] {
  if (!raw || raw.length === 0) return [];
  const unique = new Set<AvailabilityType>();
  for (const token of raw) {
    const normalized = String(token).trim().toLowerCase();
    if (AVAILABILITY_SET.has(normalized)) {
      unique.add(normalized as AvailabilityType);
    }
  }
  return AVAILABILITY_TYPE_ORDER.filter((type) => unique.has(type));
}

export function parseDiscoverSearchParams(searchParams: URLSearchParams): DiscoverFilterState {
  const rawQ = (searchParams.get("q") ?? "").trim().slice(0, MAX_QUERY_LENGTH);

  const rawType = (searchParams.get("type") ?? "").trim().toLowerCase();
  const type: DiscoverTypeFilter = rawType === "tv" || rawType === "anime" ? rawType : "all";

  const rawSort = (searchParams.get("sort") ?? "").trim().toLowerCase();
  const sort: DiscoverSortFilter = rawSort === "trending" ? "trending" : "popular";

  const rawGenre = (searchParams.get("genre") ?? "").trim();
  const genre = VALID_GENRE_REGEX.test(rawGenre) ? rawGenre : "";

  const rawCountry = (searchParams.get("country") ?? "").trim().toUpperCase();
  const country = VALID_COUNTRY_REGEX.test(rawCountry) ? rawCountry : "";

  return { q: rawQ, type, sort, genre, country };
}

export function parseDiscoverStreamingParams(searchParams: URLSearchParams): DiscoverStreamingFilterState {
  const rawWatchRegion = (searchParams.get("watchRegion") ?? "").trim().toUpperCase();
  const watchRegion = VALID_COUNTRY_REGEX.test(rawWatchRegion) ? rawWatchRegion : "";

  const rawPlatforms = searchParams.get("platforms") ?? "";
  const platforms = rawPlatforms ? canonicalizeDiscoverPlatforms(rawPlatforms.split(",")) : [];

  const rawAvailability = searchParams.get("availability") ?? "";
  const availability = rawAvailability ? canonicalizeDiscoverAvailability(rawAvailability.split(",")) : [];

  return { watchRegion, platforms, availability };
}

export function buildDiscoverSearchParams(
  state: DiscoverFilterState & Partial<DiscoverStreamingFilterState>,
  options?: { defaultWatchRegion?: string },
): URLSearchParams {
  const params = new URLSearchParams();
  const trimmedQ = state.q.trim().slice(0, MAX_QUERY_LENGTH);
  if (trimmedQ) params.set("q", trimmedQ);
  if (state.type !== DEFAULT_DISCOVER_FILTERS.type) params.set("type", state.type);
  if (state.sort !== DEFAULT_DISCOVER_FILTERS.sort) params.set("sort", state.sort);
  const trimmedGenre = state.genre.trim();
  if (trimmedGenre && VALID_GENRE_REGEX.test(trimmedGenre)) params.set("genre", trimmedGenre);
  const normalizedCountry = state.country.trim().toUpperCase();
  if (normalizedCountry && VALID_COUNTRY_REGEX.test(normalizedCountry)) {
    params.set("country", normalizedCountry);
  }

  const normalizedWatchRegion = (state.watchRegion ?? "").trim().toUpperCase();
  const normalizedDefaultWatchRegion = (options?.defaultWatchRegion ?? "").trim().toUpperCase();
  if (
    normalizedWatchRegion &&
    VALID_COUNTRY_REGEX.test(normalizedWatchRegion) &&
    (!normalizedDefaultWatchRegion || normalizedWatchRegion !== normalizedDefaultWatchRegion)
  ) {
    params.set("watchRegion", normalizedWatchRegion);
  }

  const platforms = canonicalizeDiscoverPlatforms(state.platforms);
  if (platforms.length > 0) {
    params.set("platforms", platforms.join(","));
  }

  const availability = canonicalizeDiscoverAvailability(state.availability);
  if (availability.length > 0) {
    params.set("availability", availability.join(","));
  }

  return params;
}

export function hasActiveStreamingFilters(state: Partial<DiscoverStreamingFilterState>): boolean {
  return (state.platforms?.length ?? 0) > 0 || (state.availability?.length ?? 0) > 0;
}

export function hasActiveDiscoverFilters(
  state: DiscoverFilterState & Partial<DiscoverStreamingFilterState>,
  rawSearchInput?: string,
): boolean {
  const hasSearch = (rawSearchInput !== undefined ? rawSearchInput : state.q).trim().length > 0;
  return (
    hasSearch ||
    state.type !== DEFAULT_DISCOVER_FILTERS.type ||
    state.sort !== DEFAULT_DISCOVER_FILTERS.sort ||
    state.genre !== "" ||
    state.country !== "" ||
    hasActiveStreamingFilters(state)
  );
}
