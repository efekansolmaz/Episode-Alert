import type { Language, RegionDto } from "@episodealert/shared-types";
import { formatCountryName } from "@/lib/utils";

export const VALID_COUNTRY_CODE_REGEX = /^[A-Z]{2}$/;

export function normalizeCountryCode(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const normalized = raw.trim().toUpperCase();
  return VALID_COUNTRY_CODE_REGEX.test(normalized) ? normalized : null;
}

export function parseShowCountryParam(
  searchParams: URLSearchParams,
  supportedCodes?: ReadonlySet<string>,
): string | null {
  const code = normalizeCountryCode(searchParams.get("country"));
  if (!code) return null;
  if (supportedCodes && supportedCodes.size > 0 && !supportedCodes.has(code)) {
    return null;
  }
  return code;
}

export function buildRegionSelectOptions(
  regions: readonly RegionDto[] | undefined,
  fallbackCodes: readonly (string | null | undefined)[],
  activeCode: string,
  lang: Language,
  worldwideLabel: string,
): Array<{ code: string; label: string }> {
  const entries = new Map<string, string>();

  if (regions && regions.length > 0) {
    for (const region of regions) {
      const code = normalizeCountryCode(region.code);
      if (!code || entries.has(code)) continue;
      entries.set(code, region.name);
    }
  } else {
    for (const raw of fallbackCodes) {
      const code = normalizeCountryCode(raw);
      if (!code || entries.has(code)) continue;
      entries.set(code, code);
    }
  }

  const normalizedActive = normalizeCountryCode(activeCode);
  if (normalizedActive && !entries.has(normalizedActive)) {
    entries.set(normalizedActive, normalizedActive);
  }

  return Array.from(entries.entries()).map(([code, fallbackName]) => {
    const fallback = code === "WW" ? worldwideLabel : fallbackName || code;
    const readable = formatCountryName(code, lang, fallback);
    const label = readable === code ? code : `${readable} (${code})`;
    return { code, label };
  });
}
