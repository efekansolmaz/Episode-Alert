import { describe, expect, it } from "vitest";
import type { PlatformDto, UserStreamingServiceDto } from "@episodealert/shared-types";
import {
  buildSavedServiceMatcher,
  classifyAvailabilitySubscription,
  getVerifiedEquivalentPlatformKeys,
  isPlatformInSavedServices,
  isSubscriptionIncludedMatch,
  normalizeLocalPlatformId,
  summarizeShowAvailabilityForUser,
  toTmdbPlatformKey,
  VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS,
} from "@/lib/streamingServicesMatching";
import { getPlatformStableKey, groupPlatformsByAvailability } from "@/components/streamingPlatformUtils";

function makeSaved(overrides: Partial<UserStreamingServiceDto> = {}): UserStreamingServiceDto {
  return {
    platformKey: "tmdb:8",
    streamingPlatformId: null,
    tmdbProviderId: 8,
    displayName: "Netflix",
    logoPath: null,
    websiteUrl: null,
    createdAt: "2026-12-26T10:00:00Z",
    ...overrides,
  };
}

function makePlatform(overrides: Partial<PlatformDto> = {}): PlatformDto {
  return {
    id: "11111111-1111-4111-8111-111111111111",
    name: "Netflix",
    logoUrl: null,
    websiteUrl: "https://www.netflix.com",
    tmdbProviderId: 8,
    ...overrides,
  };
}

describe("streamingServicesMatching", () => {
  it("normalizes local IDs and TMDB provider keys safely", () => {
    expect(normalizeLocalPlatformId("  11111111-1111-4111-8111-111111111111  ")).toBe(
      "11111111-1111-4111-8111-111111111111",
    );
    expect(normalizeLocalPlatformId("00000000-0000-0000-0000-000000000000")).toBeNull();
    expect(normalizeLocalPlatformId("   ")).toBeNull();
    expect(normalizeLocalPlatformId(null)).toBeNull();

    expect(toTmdbPlatformKey(8)).toBe("tmdb:8");
    expect(toTmdbPlatformKey(0)).toBeNull();
    expect(toTmdbPlatformKey(-1)).toBeNull();
    expect(toTmdbPlatformKey(1.5)).toBeNull();
    expect(toTmdbPlatformKey(null)).toBeNull();
    expect(toTmdbPlatformKey(undefined)).toBeNull();

    expect(VERIFIED_TMDB_REGIONAL_EQUIVALENCE_GROUPS).toEqual([["tmdb:9", "tmdb:119"]]);
    expect(getVerifiedEquivalentPlatformKeys("tmdb:9")).toEqual(["tmdb:119"]);
    expect(getVerifiedEquivalentPlatformKeys("TMDB:119")).toEqual(["tmdb:9"]);
    expect(getVerifiedEquivalentPlatformKeys("tmdb:8")).toEqual([]);
  });

  it("matches by Tier 1 canonical key, Tier 2 local ID, and Tier 3 verified regional equivalence", () => {
    const localGuid = "22222222-2222-4222-8222-222222222222";
    const matcher = buildSavedServiceMatcher([
      makeSaved({ platformKey: "tmdb:8", streamingPlatformId: null, tmdbProviderId: 8 }),
      makeSaved({
        platformKey: `local:${localGuid}`,
        streamingPlatformId: localGuid.toUpperCase(),
        tmdbProviderId: null,
        displayName: "Local Stream",
      }),
      makeSaved({
        platformKey: "tmdb:9",
        streamingPlatformId: null,
        tmdbProviderId: 9,
        displayName: "Amazon Prime Video",
      }),
    ]);

    // Tier 1: exact tmdbProviderId when streamingPlatformId is null
    expect(isPlatformInSavedServices(makePlatform({ id: "other-guid", tmdbProviderId: 8 }), matcher)).toBe(
      true,
    );
    // Tier 2: exact local ID match (case-insensitive)
    expect(isPlatformInSavedServices(makePlatform({ id: localGuid, tmdbProviderId: null }), matcher)).toBe(
      true,
    );
    // Tier 3: Amazon Prime Video tmdb:9 <-> tmdb:119 equivalence
    expect(
      isPlatformInSavedServices(
        makePlatform({ id: "prime-tr-guid", name: "Prime Video TR", tmdbProviderId: 119 }),
        matcher,
      ),
    ).toBe(true);
    // Non-matching provider
    expect(
      isPlatformInSavedServices(makePlatform({ id: "hulu-guid", name: "Hulu", tmdbProviderId: 15 }), matcher),
    ).toBe(false);
  });

  it("never matches unrelated providers by display name or incomplete IDs", () => {
    const matcher = buildSavedServiceMatcher([
      makeSaved({
        platformKey: "tmdb:500",
        streamingPlatformId: null,
        tmdbProviderId: 500,
        displayName: "Exact Same Name",
      }),
    ]);

    expect(
      isPlatformInSavedServices(
        makePlatform({ id: "different-guid", name: "Exact Same Name", tmdbProviderId: 999 }),
        matcher,
      ),
    ).toBe(false);
    expect(
      isPlatformInSavedServices(
        makePlatform({ id: "", name: "Exact Same Name", tmdbProviderId: null }),
        matcher,
      ),
    ).toBe(false);
    expect(isPlatformInSavedServices(null, matcher)).toBe(false);
    expect(isPlatformInSavedServices(makePlatform(), null)).toBe(false);
  });

  it("classifies ONLY flatrate as subscription-included and separates rent/buy and free/ads", () => {
    const matcher = buildSavedServiceMatcher([makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8 })]);
    const netflix = makePlatform({ id: "p-netflix", tmdbProviderId: 8 });
    const hulu = makePlatform({ id: "p-hulu", name: "Hulu", tmdbProviderId: 15 });

    expect(
      classifyAvailabilitySubscription({ platform: netflix, availabilityType: "flatrate" }, matcher),
    ).toBe("included");
    expect(isSubscriptionIncludedMatch({ platform: netflix, availabilityType: "flatrate" }, matcher)).toBe(
      true,
    );
    expect(classifyAvailabilitySubscription({ platform: hulu, availabilityType: "flatrate" }, matcher)).toBe(
      "none",
    );

    for (const paidType of ["rent", "buy"] as const) {
      expect(
        classifyAvailabilitySubscription({ platform: netflix, availabilityType: paidType }, matcher),
      ).toBe("rent_or_buy_on_saved");
      expect(isSubscriptionIncludedMatch({ platform: netflix, availabilityType: paidType }, matcher)).toBe(
        false,
      );
    }

    for (const adOrFreeType of ["free", "ads"] as const) {
      expect(
        classifyAvailabilitySubscription({ platform: netflix, availabilityType: adOrFreeType }, matcher),
      ).toBe("free_or_ads_on_saved");
      expect(
        isSubscriptionIncludedMatch({ platform: netflix, availabilityType: adOrFreeType }, matcher),
      ).toBe(false);
    }

    expect(
      classifyAvailabilitySubscription({ platform: netflix, availabilityType: "cinema_only" }, matcher),
    ).toBe("none");
  });

  it("summarizes mixed flatrate + buy without duplicating included services into rent/buy or free/ads", () => {
    const matcher = buildSavedServiceMatcher([
      makeSaved({ platformKey: "tmdb:8", tmdbProviderId: 8, displayName: "Netflix" }),
      makeSaved({ platformKey: "tmdb:337", tmdbProviderId: 337, displayName: "Disney+" }),
      makeSaved({ platformKey: "tmdb:386", tmdbProviderId: 386, displayName: "Peacock" }),
    ]);

    const netflix = makePlatform({ id: "p-netflix", name: "Netflix", tmdbProviderId: 8 });
    const disney = makePlatform({ id: "p-disney", name: "Disney+", tmdbProviderId: 337 });
    const peacock = makePlatform({ id: "p-peacock", name: "Peacock", tmdbProviderId: 386 });

    const summary = summarizeShowAvailabilityForUser(
      [
        { platform: netflix, availabilityType: "flatrate" },
        { platform: netflix, availabilityType: "buy" },
        { platform: netflix, availabilityType: "ads" },
        { platform: disney, availabilityType: "rent" },
        { platform: disney, availabilityType: "buy" },
        { platform: peacock, availabilityType: "free" },
      ],
      matcher,
    );

    expect(summary.hasSavedServices).toBe(true);
    expect(summary.includedPlatforms.map((p) => p.name)).toEqual(["Netflix"]);
    expect(summary.rentOrBuyOnSavedPlatforms.map((p) => p.name)).toEqual(["Disney+"]);
    expect(summary.freeOrAdsOnSavedPlatforms.map((p) => p.name)).toEqual(["Peacock"]);
  });

  it("handles missing or malformed platform entries safely in groupPlatformsByAvailability", () => {
    const valid = makePlatform({ id: "p-1", name: "Valid", tmdbProviderId: 8 });
    const missingId = { id: "", name: "Incomplete", logoUrl: null, websiteUrl: null, tmdbProviderId: 99 };

    expect(getPlatformStableKey(missingId)).toBe("tmdb:99");
    expect(getPlatformStableKey(null)).toBe("unknown");

    const grouped = groupPlatformsByAvailability([
      // @ts-expect-error testing runtime resilience for malformed API payloads
      { platform: null, availabilityType: "flatrate" },
      { platform: valid, availabilityType: "flatrate" },
      { platform: missingId, availabilityType: "flatrate" },
      { platform: { ...missingId }, availabilityType: "flatrate" },
    ]);

    expect(grouped).toHaveLength(1);
    expect(grouped[0].items.map((i) => i.platform.name)).toEqual(["Valid", "Incomplete"]);
  });
});
