import type { AvailabilityType, PlatformDto } from "@episodealert/shared-types";

export const AVAILABILITY_TYPE_ORDER = ["flatrate", "free", "ads", "rent", "buy"] as const;
export type KnownAvailabilityType = (typeof AVAILABILITY_TYPE_ORDER)[number];
export type AvailabilityGroupKey = KnownAvailabilityType | "other";

export interface PlatformAvailabilityEntry {
  platform: PlatformDto;
  availabilityType?: AvailabilityType | string | null;
}

const KNOWN_AVAILABILITY_TYPES = new Set<string>(AVAILABILITY_TYPE_ORDER);
const GROUP_DISPLAY_ORDER: readonly AvailabilityGroupKey[] = [...AVAILABILITY_TYPE_ORDER, "other"];

function hasAsciiControlChar(value: string): boolean {
  for (let i = 0; i < value.length; i += 1) {
    const code = value.charCodeAt(i);
    if (code <= 0x1f || code === 0x7f) return true;
  }
  return false;
}

export function normalizeAvailabilityType(value: string | null | undefined): AvailabilityGroupKey {
  if (!value) return "other";
  const normalized = value.trim().toLowerCase();
  return KNOWN_AVAILABILITY_TYPES.has(normalized) ? (normalized as KnownAvailabilityType) : "other";
}

export function toSafeHttpUrl(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const trimmed = raw.trim();
  if (!trimmed || hasAsciiControlChar(trimmed)) return null;
  try {
    const parsed = new URL(trimmed);
    return parsed.protocol === "https:" || parsed.protocol === "http:" ? parsed.toString() : null;
  } catch {
    return null;
  }
}

export function toSafeLogoUrl(raw: string | null | undefined): string | null {
  if (!raw) return null;
  const trimmed = raw.trim();
  if (!trimmed || hasAsciiControlChar(trimmed)) return null;

  if (trimmed.startsWith("/")) {
    if (trimmed.startsWith("//") || trimmed.startsWith("/\\")) return null;
    try {
      const resolved = new URL(trimmed, "https://local.invalid");
      if (resolved.origin !== "https://local.invalid") return null;
      if (!resolved.pathname.startsWith("/") || resolved.pathname.startsWith("//")) return null;
      return trimmed;
    } catch {
      return null;
    }
  }

  try {
    const parsed = new URL(trimmed);
    // Align with nginx CSP `img-src 'self' data: https:` to avoid mixed-content/CSP blocks.
    return parsed.protocol === "https:" ? parsed.toString() : null;
  } catch {
    return null;
  }
}

export function getPlatformMonogram(name: string): string {
  const words = name
    .trim()
    .split(/\s+/)
    .map((word) => Array.from(word).find((ch) => /[\p{L}\p{N}]/u.test(ch)))
    .filter((ch): ch is string => Boolean(ch));
  if (words.length === 0) return "?";
  return words.slice(0, 2).join("").toUpperCase();
}

export function getPlatformStableKey(
  platform: Partial<Pick<PlatformDto, "id" | "tmdbProviderId" | "name">> | null | undefined,
): string {
  if (!platform) return "unknown";
  const id = typeof platform.id === "string" ? platform.id.trim().toLowerCase() : "";
  if (id) return `id:${id}`;
  if (typeof platform.tmdbProviderId === "number" && Number.isInteger(platform.tmdbProviderId)) {
    return `tmdb:${platform.tmdbProviderId}`;
  }
  const name = typeof platform.name === "string" ? platform.name.trim().toLowerCase() : "";
  return name ? `name:${name}` : "unknown";
}

export function groupPlatformsByAvailability(
  items: readonly PlatformAvailabilityEntry[],
): Array<{ type: AvailabilityGroupKey; items: PlatformAvailabilityEntry[] }> {
  const buckets = new Map<AvailabilityGroupKey, PlatformAvailabilityEntry[]>();
  const seen = new Map<AvailabilityGroupKey, Set<string>>();

  for (const item of items) {
    if (!item?.platform) continue;
    const groupKey = normalizeAvailabilityType(item.availabilityType);
    let groupSeen = seen.get(groupKey);
    if (!groupSeen) {
      groupSeen = new Set<string>();
      seen.set(groupKey, groupSeen);
    }
    const dedupeKey = getPlatformStableKey(item.platform);
    if (groupSeen.has(dedupeKey)) continue;
    groupSeen.add(dedupeKey);

    const list = buckets.get(groupKey) ?? [];
    list.push({ ...item, availabilityType: groupKey });
    buckets.set(groupKey, list);
  }

  return GROUP_DISPLAY_ORDER.flatMap((type) => {
    const groupItems = buckets.get(type);
    return groupItems && groupItems.length > 0 ? [{ type, items: groupItems }] : [];
  });
}
