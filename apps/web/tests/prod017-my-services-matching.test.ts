import { describe, expect, it } from "vitest";
import type { DiscoverPlatformDto, UserStreamingServiceDto } from "@episodealert/shared-types";
import {
  areCanonicalPlatformKeysEqual,
  resolveMyServicesForRegion,
  VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS,
} from "@/features/discover/myServicesMatching";

function makeSaved(overrides: Partial<UserStreamingServiceDto> = {}): UserStreamingServiceDto {
  return {
    platformKey: "tmdb:8",
    streamingPlatformId: null,
    tmdbProviderId: 8,
    displayName: "Netflix",
    logoPath: null,
    websiteUrl: null,
    createdAt: "2026-12-25T18:00:00Z",
    ...overrides,
  };
}

function makeCatalog(overrides: Partial<DiscoverPlatformDto> = {}): DiscoverPlatformDto {
  return {
    key: "tmdb:8",
    id: null,
    tmdbProviderId: 8,
    name: "Netflix",
    logoUrl: null,
    websiteUrl: null,
    displayPriority: 1,
    ...overrides,
  };
}

const US_CATALOG: DiscoverPlatformDto[] = [
  makeCatalog({ key: "tmdb:8", id: "guid-netflix", tmdbProviderId: 8, name: "Netflix", displayPriority: 1 }),
  makeCatalog({ key: "tmdb:9", id: null, tmdbProviderId: 9, name: "Amazon Prime Video", displayPriority: 2 }),
  makeCatalog({ key: "tmdb:15", id: "guid-hulu", tmdbProviderId: 15, name: "Hulu", displayPriority: 3 }),
  makeCatalog({
    key: "tmdb:337",
    id: "guid-disney",
    tmdbProviderId: 337,
    name: "Disney+",
    displayPriority: 4,
  }),
];

const TR_CATALOG: DiscoverPlatformDto[] = [
  makeCatalog({ key: "tmdb:8", id: "guid-netflix", tmdbProviderId: 8, name: "Netflix", displayPriority: 1 }),
  makeCatalog({
    key: "tmdb:119",
    id: "guid-prime",
    tmdbProviderId: 119,
    name: "Amazon Prime Video",
    displayPriority: 2,
  }),
  makeCatalog({ key: "tmdb:341", id: "guid-blutv", tmdbProviderId: 341, name: "BluTV", displayPriority: 3 }),
];

describe("resolveMyServicesForRegion", () => {
  it("intersects saved services accurately with US and TR catalogs via exact canonical key", () => {
    const saved = [
      makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
      makeSaved({ platformKey: "tmdb:15", tmdbProviderId: 15, displayName: "Hulu" }),
      makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" }),
    ];

    const us = resolveMyServicesForRegion(saved, US_CATALOG);
    expect(us.totalSavedCount).toBe(3);
    expect(us.matchedCount).toBe(2);
    expect(us.unmatchedSavedCount).toBe(1);
    expect(us.truncatedCount).toBe(0);
    expect(us.appliedKeys).toEqual(["tmdb:15", "tmdb:8"]);

    const tr = resolveMyServicesForRegion(saved, TR_CATALOG);
    expect(tr.totalSavedCount).toBe(3);
    expect(tr.matchedCount).toBe(2);
    expect(tr.unmatchedSavedCount).toBe(1);
    expect(tr.truncatedCount).toBe(0);
    expect(tr.appliedKeys).toEqual(["tmdb:341", "tmdb:8"]);
  });

  it("bridges local:<guid> to tmdb:<id> via exact streamingPlatformId match (Tier 2)", () => {
    const localGuid = "11111111-1111-4111-8111-111111111111";
    const saved = [
      makeSaved({
        platformKey: `local:${localGuid}`,
        streamingPlatformId: localGuid.toUpperCase(),
        tmdbProviderId: null,
        displayName: "Local Netflix",
      }),
    ];
    const catalog = [
      makeCatalog({
        key: "tmdb:8",
        id: localGuid,
        tmdbProviderId: 8,
        name: "Netflix",
        displayPriority: 1,
      }),
    ];

    const result = resolveMyServicesForRegion(saved, catalog);
    expect(result.matchedCount).toBe(1);
    expect(result.unmatchedSavedCount).toBe(0);
    expect(result.appliedKeys).toEqual(["tmdb:8"]);
  });

  it("matches Amazon Prime Video across regions via explicit verified group (tmdb:9 <-> tmdb:119)", () => {
    expect(VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS).toEqual([["tmdb:9", "tmdb:119"]]);

    const savedUsPrime = [
      makeSaved({ platformKey: "tmdb:9", tmdbProviderId: 9, displayName: "Amazon Prime Video" }),
    ];
    const inTr = resolveMyServicesForRegion(savedUsPrime, TR_CATALOG);
    expect(inTr.matchedCount).toBe(1);
    expect(inTr.unmatchedSavedCount).toBe(0);
    expect(inTr.appliedKeys).toEqual(["tmdb:119"]);

    const savedTrPrime = [
      makeSaved({
        platformKey: "tmdb:119",
        streamingPlatformId: "guid-prime",
        tmdbProviderId: 119,
        displayName: "Amazon Prime Video",
      }),
    ];
    const inUs = resolveMyServicesForRegion(savedTrPrime, US_CATALOG);
    expect(inUs.matchedCount).toBe(1);
    expect(inUs.unmatchedSavedCount).toBe(0);
    expect(inUs.appliedKeys).toEqual(["tmdb:9"]);
  });

  it("deduplicates when a user saved both tmdb:9 and tmdb:119", () => {
    const savedBoth = [
      makeSaved({ platformKey: "tmdb:9", tmdbProviderId: 9, displayName: "Amazon Prime Video" }),
      makeSaved({ platformKey: "tmdb:119", tmdbProviderId: 119, displayName: "Amazon Prime Video" }),
    ];

    const inTr = resolveMyServicesForRegion(savedBoth, TR_CATALOG);
    expect(inTr.totalSavedCount).toBe(2);
    expect(inTr.matchedCount).toBe(1);
    expect(inTr.unmatchedSavedCount).toBe(0);
    expect(inTr.appliedKeys).toEqual(["tmdb:119"]);

    const inUs = resolveMyServicesForRegion(savedBoth, US_CATALOG);
    expect(inUs.matchedCount).toBe(1);
    expect(inUs.unmatchedSavedCount).toBe(0);
    expect(inUs.appliedKeys).toEqual(["tmdb:9"]);
  });

  it("never matches unrelated providers by display-name equality or fuzzy matching", () => {
    const saved = [
      makeSaved({ platformKey: "tmdb:500", tmdbProviderId: 500, displayName: "Example Stream" }),
      makeSaved({ platformKey: "tmdb:501", tmdbProviderId: 501, displayName: "Paramount+" }),
    ];
    const catalog = [
      makeCatalog({ key: "tmdb:900", tmdbProviderId: 900, name: "Example Stream", displayPriority: 1 }),
      makeCatalog({
        key: "tmdb:901",
        tmdbProviderId: 901,
        name: "Paramount+ Amazon Channel",
        displayPriority: 2,
      }),
    ];

    const result = resolveMyServicesForRegion(saved, catalog);
    expect(result.matchedCount).toBe(0);
    expect(result.unmatchedSavedCount).toBe(2);
    expect(result.appliedKeys).toEqual([]);
  });

  it("caps >10 regional matches deterministically by displayPriority, name, then key without mutating inputs", () => {
    const catalog: DiscoverPlatformDto[] = Array.from({ length: 12 }, (_, idx) => {
      const id = idx + 100;
      // Intentionally reverse priorities so index 11..2 are highest priority
      const displayPriority = id === 111 ? 1 : id === 110 ? 1 : 20 - idx;
      const name = id === 111 ? "Alpha" : id === 110 ? "Beta" : `Platform ${id}`;
      return makeCatalog({
        key: `tmdb:${id}`,
        tmdbProviderId: id,
        name,
        displayPriority,
      });
    });

    const saved = catalog.map((c) =>
      makeSaved({ platformKey: c.key, tmdbProviderId: c.tmdbProviderId, displayName: c.name }),
    );
    const savedSnapshot = saved.map((s) => s.platformKey);
    const catalogSnapshot = catalog.map((c) => c.key);

    const result = resolveMyServicesForRegion(saved, catalog);
    expect(result.totalSavedCount).toBe(12);
    expect(result.matchedCount).toBe(12);
    expect(result.appliedItems).toHaveLength(10);
    expect(result.appliedKeys).toHaveLength(10);
    expect(result.truncatedCount).toBe(2);
    expect(result.unmatchedSavedCount).toBe(0);

    // Lowest priorities excluded: tmdb:100 (priority 20) and tmdb:101 (priority 19)
    expect(result.appliedItems[0].key).toBe("tmdb:111"); // priority 1, "Alpha"
    expect(result.appliedItems[1].key).toBe("tmdb:110"); // priority 1, "Beta"
    expect(result.appliedKeys).not.toContain("tmdb:100");
    expect(result.appliedKeys).not.toContain("tmdb:101");

    // Inputs untouched
    expect(saved.map((s) => s.platformKey)).toEqual(savedSnapshot);
    expect(catalog.map((c) => c.key)).toEqual(catalogSnapshot);
  });

  it("handles zero saved services and zero regional matches", () => {
    const empty = resolveMyServicesForRegion([], US_CATALOG);
    expect(empty).toEqual({
      totalSavedCount: 0,
      matchedCount: 0,
      appliedKeys: [],
      appliedItems: [],
      unmatchedSavedCount: 0,
      truncatedCount: 0,
    });

    const noMatch = resolveMyServicesForRegion(
      [makeSaved({ platformKey: "tmdb:341", tmdbProviderId: 341, displayName: "BluTV" })],
      US_CATALOG,
    );
    expect(noMatch.totalSavedCount).toBe(1);
    expect(noMatch.matchedCount).toBe(0);
    expect(noMatch.unmatchedSavedCount).toBe(1);
    expect(noMatch.appliedKeys).toEqual([]);
  });

  it("compares platform keys canonically regardless of order or casing", () => {
    expect(areCanonicalPlatformKeysEqual(["tmdb:8", "TMDB:15"], ["tmdb:15", "tmdb:8"])).toBe(true);
    expect(areCanonicalPlatformKeysEqual(["tmdb:8", "tmdb:8"], ["tmdb:8"])).toBe(true);
    expect(areCanonicalPlatformKeysEqual(["tmdb:8"], ["tmdb:15"])).toBe(false);
  });
});
