import { clsx, type ClassValue } from "clsx";
import { twMerge } from "tailwind-merge";
import { createApiClient } from "@episodealert/api-client";
import type { Language, ThemePreference } from "@episodealert/shared-types";

export function cn(...inputs: ClassValue[]): string {
  return twMerge(clsx(inputs));
}

const baseUrl =
  typeof import.meta !== "undefined" && typeof import.meta.env?.VITE_API_BASE_URL === "string"
    ? import.meta.env.VITE_API_BASE_URL
    : "";

export const api = createApiClient({ baseUrl });

export function applyTheme(theme: ThemePreference): void {
  try {
    localStorage.setItem("ea_theme", theme);
    const prefersDark =
      typeof window !== "undefined" &&
      typeof window.matchMedia === "function" &&
      window.matchMedia("(prefers-color-scheme: dark)").matches;
    const isDark = theme === "dark" || (theme === "system" && prefersDark);
    document.documentElement.classList.toggle("dark", isDark);
    document.documentElement.classList.toggle("light", !isDark);
    const metaTheme = document.querySelector('meta[name="theme-color"]');
    if (metaTheme) {
      metaTheme.setAttribute("content", isDark ? "#0B0D12" : "#F8FAFC");
    }
  } catch {
    // ignore
  }
}

export function detectBrowserTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
  } catch {
    return "UTC";
  }
}

export function detectBrowserCountry(): string {
  try {
    const lang = navigator.language || "en-US";
    const parts = lang.split("-");
    if (parts.length > 1 && parts[1].length === 2) return parts[1].toUpperCase();
  } catch {
    // ignore
  }
  return "US";
}

export function getSupportedTimeZones(currentTimeZone?: string): string[] {
  let base: string[];
  try {
    if ("supportedValuesOf" in Intl && typeof Intl.supportedValuesOf === "function") {
      base = Intl.supportedValuesOf("timeZone");
    } else {
      base = [
        "UTC",
        "Europe/Istanbul",
        "Europe/London",
        "Europe/Berlin",
        "America/New_York",
        "America/Los_Angeles",
        "Asia/Tokyo",
      ];
    }
  } catch {
    base = [
      "UTC",
      "Europe/Istanbul",
      "Europe/London",
      "Europe/Berlin",
      "America/New_York",
      "America/Los_Angeles",
      "Asia/Tokyo",
    ];
  }

  const zones = new Set<string>(["UTC", ...base]);
  const trimmed = currentTimeZone?.trim();
  if (trimmed) {
    zones.add(trimmed);
  }
  return Array.from(zones);
}

export function formatEpisodeCode(season: number, episode: number, lang: Language = "en"): string {
  const s = String(season).padStart(2, "0");
  const e = String(episode).padStart(2, "0");
  return lang === "tr" ? `S${s}B${e}` : `S${s}E${e}`;
}

export function resolveSafeTimeZone(timeZone: string | undefined): string {
  const candidate = timeZone?.trim() || "UTC";
  try {
    new Intl.DateTimeFormat("en-US", { timeZone: candidate });
    return candidate;
  } catch {
    return "UTC";
  }
}

/**
 * Returns the local calendar date key (`YYYY-MM-DD`) in the user's configured IANA timezone
 * using `Intl.DateTimeFormat.formatToParts()` without relying on locale string formatting conventions.
 */
export function getLocalDateKeyInTimeZone(date: Date, timeZone: string): string {
  const tz = resolveSafeTimeZone(timeZone);
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone: tz,
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
  }).formatToParts(date);
  const year = (parts.find((p) => p.type === "year")?.value ?? "1970").padStart(4, "0");
  const month = (parts.find((p) => p.type === "month")?.value ?? "01").padStart(2, "0");
  const day = (parts.find((p) => p.type === "day")?.value ?? "01").padStart(2, "0");
  return `${year}-${month}-${day}`;
}

/**
 * Returns the local 24-hour clock hour (0..23) in the user's configured IANA timezone.
 */
export function getLocalHourInTimeZone(date: Date, timeZone: string): number {
  const tz = resolveSafeTimeZone(timeZone);
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone: tz,
    hour: "2-digit",
    hourCycle: "h23",
  }).formatToParts(date);
  const raw = Number.parseInt(parts.find((p) => p.type === "hour")?.value ?? "0", 10);
  if (Number.isNaN(raw)) return 0;
  return raw === 24 ? 0 : raw;
}

/**
 * Converts a `YYYY-MM-DD` local date key into a local-noon `Date` suitable for `date-fns` calendar grid math
 * without day-shifting across DST or browser timezone boundaries.
 */
export function parseLocalDateKeyToCalendarDate(dateKey: string): Date {
  const [yStr, mStr, dStr] = dateKey.split("-");
  const y = Number.parseInt(yStr ?? "2026", 10);
  const m = Number.parseInt(mStr ?? "1", 10);
  const d = Number.parseInt(dStr ?? "1", 10);
  return new Date(y, m - 1, d, 12, 0, 0, 0);
}

/**
 * Formats a release date/time in the user's IANA timezone, or from the UTC date when `isTimeKnown` is false.
 */
export function formatReleaseDateTime(
  scheduledAtUtc: string,
  isTimeKnown: boolean,
  timeZone: string,
  lang: Language,
  timeUnknownLabel: string,
): { dateLabel: string; timeLabel: string; localDateKey: string } {
  const locale = lang === "tr" ? "tr-TR" : "en-US";
  const date = new Date(scheduledAtUtc);
  if (!isTimeKnown) {
    const utcKey = scheduledAtUtc.slice(0, 10);
    const dateFmt = new Intl.DateTimeFormat(locale, {
      timeZone: "UTC",
      weekday: "short",
      month: "short",
      day: "numeric",
    });
    return { dateLabel: dateFmt.format(date), timeLabel: timeUnknownLabel, localDateKey: utcKey };
  }

  const tz = resolveSafeTimeZone(timeZone);

  const dateFmt = new Intl.DateTimeFormat(locale, {
    timeZone: tz,
    weekday: "short",
    month: "short",
    day: "numeric",
  });
  const timeFmt = new Intl.DateTimeFormat(locale, {
    timeZone: tz,
    hour: "2-digit",
    minute: "2-digit",
    hour12: false,
  });

  return {
    dateLabel: dateFmt.format(date),
    timeLabel: timeFmt.format(date),
    localDateKey: getLocalDateKeyInTimeZone(date, tz),
  };
}

export function formatInstant(isoUtc: string, timeZone: string, lang: Language): string {
  const locale = lang === "tr" ? "tr-TR" : "en-US";
  let tz = timeZone || "UTC";
  try {
    new Intl.DateTimeFormat(locale, { timeZone: tz });
  } catch {
    tz = "UTC";
  }
  return new Intl.DateTimeFormat(locale, {
    timeZone: tz,
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    hour12: false,
  }).format(new Date(isoUtc));
}

export function formatCountryName(code: string, lang: Language, worldwideLabel: string): string {
  if (!code || code === "WW") return worldwideLabel;
  try {
    const dn = new Intl.DisplayNames([lang === "tr" ? "tr-TR" : "en-US"], { type: "region" });
    return dn.of(code) || code;
  } catch {
    return code;
  }
}

export function formatOffsetMinutes(minutes: number, lang: Language): string {
  const tr = lang === "tr";
  if (minutes % 1440 === 0) {
    const d = minutes / 1440;
    return tr ? `${d} gün` : d === 1 ? "1 day" : `${d} days`;
  }
  if (minutes % 60 === 0) {
    const h = minutes / 60;
    return tr ? `${h} saat` : h === 1 ? "1 hour" : `${h} hours`;
  }
  return tr ? `${minutes} dakika` : minutes === 1 ? "1 minute" : `${minutes} minutes`;
}

export function urlBase64ToUint8Array(base64String: string): Uint8Array<ArrayBuffer> {
  const padding = "=".repeat((4 - (base64String.length % 4)) % 4);
  const base64 = (base64String + padding).replace(/-/g, "+").replace(/_/g, "/");
  const rawData = atob(base64);
  const buffer = new ArrayBuffer(rawData.length);
  const outputArray = new Uint8Array(buffer);
  for (let i = 0; i < rawData.length; ++i) {
    outputArray[i] = rawData.charCodeAt(i);
  }
  return outputArray;
}
