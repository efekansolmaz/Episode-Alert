import type { DiscoverPlatformDto, UserStreamingServiceDto } from "@episodealert/shared-types";
import {
  canonicalizeDiscoverPlatforms,
  MAX_DISCOVER_PLATFORMS,
  normalizeDiscoverPlatformKey,
} from "@/features/discover/discoverUrlState";
import {
  getVerifiedEquivalentPlatformKeys,
  VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS,
} from "@/lib/streamingServicesMatching";

export { VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS };

export interface MyServicesRegionResolution {
  totalSavedCount: number;
  matchedCount: number;
  appliedKeys: string[];
  appliedItems: DiscoverPlatformDto[];
  unmatchedSavedCount: number;
  truncatedCount: number;
}

function compareOrdinal(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

function compareByCatalogPriority(a: DiscoverPlatformDto, b: DiscoverPlatformDto): number {
  if (a.displayPriority !== b.displayPriority) {
    return a.displayPriority - b.displayPriority;
  }
  const byName = compareOrdinal(a.name.toLocaleLowerCase("en-US"), b.name.toLocaleLowerCase("en-US"));
  if (byName !== 0) return byName;
  const keyA = normalizeDiscoverPlatformKey(a.key) ?? a.key;
  const keyB = normalizeDiscoverPlatformKey(b.key) ?? b.key;
  return compareOrdinal(keyA, keyB);
}

/**
 * Compares two platform-key arrays after canonicalization (deduplicated, capped at MAX_DISCOVER_PLATFORMS, ordinal-sorted).
 */
export function areCanonicalPlatformKeysEqual(a: readonly string[], b: readonly string[]): boolean {
  const canonA = canonicalizeDiscoverPlatforms(a);
  const canonB = canonicalizeDiscoverPlatforms(b);
  if (canonA.length !== canonB.length) return false;
  for (let i = 0; i < canonA.length; i += 1) {
    if (canonA[i] !== canonB[i]) return false;
  }
  return true;
}

/**
 * Intersects a user's global saved streaming services against the active region's platform catalog.
 *
 * Matching tiers (strictly deterministic, zero display-name or fuzzy matching, never mutates inputs):
 * 1. Exact canonical platformKey match.
 * 2. Exact local streamingPlatformId match (for bridging local:<guid> <-> tmdb:<id> catalog records).
 * 3. Explicit verified TMDB regional equivalence groups (e.g. Amazon Prime Video tmdb:9 <-> tmdb:119).
 */
export function resolveMyServicesForRegion(
  savedItems: readonly UserStreamingServiceDto[],
  catalogItems: readonly DiscoverPlatformDto[],
  maxPlatforms: number = MAX_DISCOVER_PLATFORMS,
): MyServicesRegionResolution {
  const uniqueSavedByKey = new Map<string, UserStreamingServiceDto>();
  for (const item of savedItems) {
    const canonicalKey = normalizeDiscoverPlatformKey(item.platformKey);
    if (!canonicalKey || uniqueSavedByKey.has(canonicalKey)) continue;
    uniqueSavedByKey.set(canonicalKey, item);
  }

  const catalogByKey = new Map<string, DiscoverPlatformDto>();
  const catalogByLocalId = new Map<string, DiscoverPlatformDto>();
  for (const entry of catalogItems) {
    const canonicalKey = normalizeDiscoverPlatformKey(entry.key);
    if (!canonicalKey) continue;
    const existing = catalogByKey.get(canonicalKey);
    if (!existing || compareByCatalogPriority(entry, existing) < 0) {
      catalogByKey.set(canonicalKey, entry);
    }
    if (entry.id) {
      const localId = entry.id.trim().toLowerCase();
      const existingLocal = catalogByLocalId.get(localId);
      if (!existingLocal || compareByCatalogPriority(entry, existingLocal) < 0) {
        catalogByLocalId.set(localId, entry);
      }
    }
  }

  const matchedByRegionalKey = new Map<string, DiscoverPlatformDto>();
  let unmatchedSavedCount = 0;

  for (const [canonicalSavedKey, saved] of uniqueSavedByKey.entries()) {
    // Tier 1: exact canonical platformKey match.
    let match = catalogByKey.get(canonicalSavedKey);

    // Tier 2: exact local streaming_platforms.id match.
    if (!match && saved.streamingPlatformId) {
      match = catalogByLocalId.get(saved.streamingPlatformId.trim().toLowerCase());
    }

    // Tier 3: explicit verified TMDB regional equivalence match.
    if (!match) {
      const equivalents = getVerifiedEquivalentPlatformKeys(canonicalSavedKey);
      if (equivalents.length > 0) {
        let bestCandidate: DiscoverPlatformDto | undefined;
        for (const eqKey of equivalents) {
          const candidate = catalogByKey.get(eqKey);
          if (candidate && (!bestCandidate || compareByCatalogPriority(candidate, bestCandidate) < 0)) {
            bestCandidate = candidate;
          }
        }
        match = bestCandidate;
      }
    }

    if (match) {
      const regionalKey = normalizeDiscoverPlatformKey(match.key);
      if (regionalKey && !matchedByRegionalKey.has(regionalKey)) {
        matchedByRegionalKey.set(regionalKey, match);
      }
    } else {
      unmatchedSavedCount += 1;
    }
  }

  const sortedMatched = Array.from(matchedByRegionalKey.values()).sort(compareByCatalogPriority);
  const safeCap = Math.max(0, Math.min(maxPlatforms, MAX_DISCOVER_PLATFORMS));
  const appliedItems = sortedMatched.slice(0, safeCap);
  const appliedKeys = canonicalizeDiscoverPlatforms(appliedItems.map((item) => item.key));
  const matchedCount = sortedMatched.length;

  return {
    totalSavedCount: uniqueSavedByKey.size,
    matchedCount,
    appliedKeys,
    appliedItems,
    unmatchedSavedCount,
    truncatedCount: Math.max(0, matchedCount - appliedItems.length),
  };
}
