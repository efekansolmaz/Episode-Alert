import type { PlatformDto, UserStreamingServiceDto } from "@episodealert/shared-types";
import { normalizeDiscoverPlatformKey } from "@/features/discover/discoverUrlState";
import {
  normalizeAvailabilityType,
  type PlatformAvailabilityEntry,
} from "@/components/streamingPlatformUtils";

/**
 * Explicitly verified TMDB regional provider equivalence groups.
 * Only add entries backed by verified provider evidence — never match by display name or fuzzy heuristics.
 */
export const VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS: readonly (readonly string[])[] = [
  // Amazon Prime Video uses provider 9 in US/GB/DE/JP and provider 119 in TR/CA/BR/AU/IN.
  ["tmdb:9", "tmdb:119"],
];

const VERIFIED_TMDB_EQUIVALENTS_BY_KEY = (() => {
  const map = new Map<string, readonly string[]>();
  for (const group of VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS) {
    const normalized = group
      .map((key) => normalizeDiscoverPlatformKey(key))
      .filter((key): key is string => key !== null);
    for (const key of normalized) {
      map.set(
        key,
        normalized.filter((other) => other !== key),
      );
    }
  }
  return map;
})();

const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";
const MAX_INT32 = 2_147_483_647;

export function getVerifiedEquivalentPlatformKeys(canonicalKey: string): readonly string[] {
  const normalized = normalizeDiscoverPlatformKey(canonicalKey);
  if (!normalized) return [];
  return VERIFIED_TMDB_EQUIVALENTS_BY_KEY.get(normalized) ?? [];
}

export function normalizeLocalPlatformId(raw: string | null | undefined): string | null {
  if (!raw || typeof raw !== "string") return null;
  const normalized = raw.trim().toLowerCase();
  if (!normalized || normalized === EMPTY_GUID) return null;
  return normalized;
}

export function toTmdbPlatformKey(tmdbProviderId: number | null | undefined): string | null {
  if (typeof tmdbProviderId !== "number" || !Number.isInteger(tmdbProviderId)) return null;
  if (tmdbProviderId <= 0 || tmdbProviderId > MAX_INT32) return null;
  return `tmdb:${tmdbProviderId}`;
}

export interface SavedServiceMatcher {
  readonly savedCount: number;
  readonly savedCanonicalKeys: ReadonlySet<string>;
  readonly savedLocalIds: ReadonlySet<string>;
  readonly expandedTmdbKeys: ReadonlySet<string>;
}

/**
 * Builds a deterministic, read-only matcher from a user's saved streaming services.
 * Matching uses stable identifiers/keys only — never display names or fuzzy heuristics.
 */
export function buildSavedServiceMatcher(
  savedItems: readonly UserStreamingServiceDto[] | null | undefined,
): SavedServiceMatcher {
  const savedCanonicalKeys = new Set<string>();
  const savedLocalIds = new Set<string>();
  const expandedTmdbKeys = new Set<string>();

  if (savedItems) {
    for (const item of savedItems) {
      if (!item) continue;

      const canonicalKey = normalizeDiscoverPlatformKey(item.platformKey);
      if (canonicalKey) {
        savedCanonicalKeys.add(canonicalKey);
        if (canonicalKey.startsWith("local:")) {
          const localId = normalizeLocalPlatformId(canonicalKey.slice("local:".length));
          if (localId) savedLocalIds.add(localId);
        } else if (canonicalKey.startsWith("tmdb:")) {
          expandedTmdbKeys.add(canonicalKey);
          for (const eq of getVerifiedEquivalentPlatformKeys(canonicalKey)) {
            expandedTmdbKeys.add(eq);
          }
        }
      }

      const localId = normalizeLocalPlatformId(item.streamingPlatformId);
      if (localId) {
        savedLocalIds.add(localId);
      }

      const tmdbKey = toTmdbPlatformKey(item.tmdbProviderId);
      if (tmdbKey) {
        savedCanonicalKeys.add(tmdbKey);
        expandedTmdbKeys.add(tmdbKey);
        for (const eq of getVerifiedEquivalentPlatformKeys(tmdbKey)) {
          expandedTmdbKeys.add(eq);
        }
      }
    }
  }

  return {
    savedCount: savedCanonicalKeys.size || savedLocalIds.size,
    savedCanonicalKeys,
    savedLocalIds,
    expandedTmdbKeys,
  };
}

/**
 * Checks whether a platform matches any saved service using deterministic 3-tier matching:
 * 1. Exact canonical `tmdb:<id>` or `local:<id>` key match.
 * 2. Exact normalized local `streaming_platforms.id` match.
 * 3. Explicit verified TMDB regional equivalence match (e.g., Amazon Prime Video `tmdb:9` <-> `tmdb:119`).
 */
export function isPlatformInSavedServices(
  platform: Partial<Pick<PlatformDto, "id" | "tmdbProviderId">> | null | undefined,
  matcher: SavedServiceMatcher | null | undefined,
): boolean {
  if (!platform || !matcher || matcher.savedCount === 0) return false;

  const tmdbKey = toTmdbPlatformKey(platform.tmdbProviderId);
  const localId = normalizeLocalPlatformId(platform.id);

  // Tier 1: exact canonical key match.
  if (tmdbKey && matcher.savedCanonicalKeys.has(tmdbKey)) return true;
  if (localId && matcher.savedCanonicalKeys.has(`local:${localId}`)) return true;

  // Tier 2: exact local streaming_platforms.id match.
  if (localId && matcher.savedLocalIds.has(localId)) return true;

  // Tier 3: explicit verified TMDB regional equivalence match.
  if (tmdbKey && matcher.expandedTmdbKeys.has(tmdbKey)) return true;

  return false;
}

export type AvailabilitySubscriptionMatch =
  "included" | "rent_or_buy_on_saved" | "free_or_ads_on_saved" | "none";

/**
 * Classifies a regional availability entry relative to the user's saved streaming services.
 * Strictly treats ONLY `flatrate` as subscription-included.
 */
export function classifyAvailabilitySubscription(
  entry: PlatformAvailabilityEntry | null | undefined,
  matcher: SavedServiceMatcher | null | undefined,
): AvailabilitySubscriptionMatch {
  if (!entry?.platform || !isPlatformInSavedServices(entry.platform, matcher)) {
    return "none";
  }

  switch (normalizeAvailabilityType(entry.availabilityType)) {
    case "flatrate":
      return "included";
    case "rent":
    case "buy":
      return "rent_or_buy_on_saved";
    case "free":
    case "ads":
      return "free_or_ads_on_saved";
    default:
      return "none";
  }
}

export function isSubscriptionIncludedMatch(
  entry: PlatformAvailabilityEntry | null | undefined,
  matcher: SavedServiceMatcher | null | undefined,
): boolean {
  return classifyAvailabilitySubscription(entry, matcher) === "included";
}

function getPlatformDedupeIdentity(platform: Partial<PlatformDto>): string {
  const localId = normalizeLocalPlatformId(platform.id);
  if (localId) return `id:${localId}`;
  const tmdbKey = toTmdbPlatformKey(platform.tmdbProviderId);
  if (tmdbKey) return tmdbKey;
  return `name:${(platform.name ?? "").trim().toLowerCase()}`;
}

export interface ShowAvailabilitySummaryForUser {
  hasSavedServices: boolean;
  includedPlatforms: PlatformDto[];
  rentOrBuyOnSavedPlatforms: PlatformDto[];
  freeOrAdsOnSavedPlatforms: PlatformDto[];
}

/**
 * Summarizes a show's regional availability against the user's saved streaming services.
 * Platforms available via `flatrate` are never duplicated into rent/buy or free/ads buckets.
 */
export function summarizeShowAvailabilityForUser(
  items: readonly PlatformAvailabilityEntry[] | null | undefined,
  matcher: SavedServiceMatcher | null | undefined,
): ShowAvailabilitySummaryForUser {
  const hasSavedServices = Boolean(matcher && matcher.savedCount > 0);
  if (!hasSavedServices || !items || items.length === 0) {
    return {
      hasSavedServices,
      includedPlatforms: [],
      rentOrBuyOnSavedPlatforms: [],
      freeOrAdsOnSavedPlatforms: [],
    };
  }

  const includedMap = new Map<string, PlatformDto>();
  const rentOrBuyMap = new Map<string, PlatformDto>();
  const freeOrAdsMap = new Map<string, PlatformDto>();

  for (const entry of items) {
    if (!entry?.platform) continue;
    const classification = classifyAvailabilitySubscription(entry, matcher);
    if (classification === "none") continue;

    const key = getPlatformDedupeIdentity(entry.platform);
    if (classification === "included") {
      if (!includedMap.has(key)) includedMap.set(key, entry.platform);
    } else if (classification === "rent_or_buy_on_saved") {
      if (!rentOrBuyMap.has(key)) rentOrBuyMap.set(key, entry.platform);
    } else if (classification === "free_or_ads_on_saved") {
      if (!freeOrAdsMap.has(key)) freeOrAdsMap.set(key, entry.platform);
    }
  }

  for (const includedKey of includedMap.keys()) {
    rentOrBuyMap.delete(includedKey);
    freeOrAdsMap.delete(includedKey);
  }

  return {
    hasSavedServices,
    includedPlatforms: Array.from(includedMap.values()),
    rentOrBuyOnSavedPlatforms: Array.from(rentOrBuyMap.values()),
    freeOrAdsOnSavedPlatforms: Array.from(freeOrAdsMap.values()),
  };
}
