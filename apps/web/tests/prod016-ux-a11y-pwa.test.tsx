import fs from "node:fs";
import path from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import enSettings from "@/locales/en/settings.json";
import trSettings from "@/locales/tr/settings.json";
import "@/lib/i18n";
import { setAppLanguage } from "@/lib/i18n";
import { AuthProvider } from "@/lib/auth";
import { SettingsPage } from "@/features/settings/SettingsPage";
import { resolveSafeNotificationUrl } from "@/lib/swUrl";
import { api, applyTheme, getSupportedTimeZones } from "@/lib/utils";
import { server } from "./setup";
import type { NotificationPreferencesDto, UserProfileDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function flattenKeys(obj: Record<string, unknown>, prefix = ""): string[] {
  return Object.entries(obj).flatMap(([k, v]) => {
    const next = prefix ? `${prefix}.${k}` : k;
    return v && typeof v === "object" && !Array.isArray(v)
      ? flattenKeys(v as Record<string, unknown>, next)
      : [next];
  });
}

function makeProfile(overrides: Partial<UserProfileDto["preferences"]> = {}): UserProfileDto {
  return {
    id: "88888888-8888-8888-8888-888888888888",
    email: "prod016@example.com",
    displayName: "Prod016User",
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language: "en",
      timeZone: "UTC",
      defaultCountryCode: "US",
      theme: "light",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
      ...overrides,
    },
    regions: [{ countryCode: "US", isPrimary: true }],
  };
}

function oklabToLinearSrgb(L: number, a: number, b: number): [number, number, number] {
  const l_ = L + 0.3963377774 * a + 0.2158037573 * b;
  const m_ = L - 0.1055613458 * a - 0.0638541728 * b;
  const s_ = L - 0.0894841775 * a - 1.291485548 * b;
  const l = l_ * l_ * l_;
  const m = m_ * m_ * m_;
  const s = s_ * s_ * s_;
  return [
    Math.min(1, Math.max(0, +4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s)),
    Math.min(1, Math.max(0, -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s)),
    Math.min(1, Math.max(0, -0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s)),
  ];
}

function hexToLinearSrgb(hex: string): [number, number, number] {
  const h = hex.replace("#", "");
  const r = parseInt(h.slice(0, 2), 16) / 255;
  const g = parseInt(h.slice(2, 4), 16) / 255;
  const b = parseInt(h.slice(4, 6), 16) / 255;
  const inv = (c: number) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
  return [inv(r), inv(g), inv(b)];
}

function relativeLuminance([r, g, b]: [number, number, number]): number {
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(fg: [number, number, number], bg: [number, number, number]): number {
  const l1 = relativeLuminance(fg);
  const l2 = relativeLuminance(bg);
  return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
}

function blendAlpha(
  fg: [number, number, number],
  alpha: number,
  bg: [number, number, number],
): [number, number, number] {
  const toSrgb = (x: number) => (x <= 0.0031308 ? 12.92 * x : 1.055 * x ** (1 / 2.4) - 0.055);
  const toLin = (x: number) => (x <= 0.04045 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4);
  return [0, 1, 2].map((i) => {
    const s = alpha * toSrgb(fg[i]) + (1 - alpha) * toSrgb(bg[i]);
    return toLin(s);
  }) as [number, number, number];
}

describe("PROD-016 UX, WCAG 2.2 AA, Region/TZ, Theme & PWA Safety", () => {
  afterEach(() => {
    cleanup();
    api.setAccessToken(null);
    void setAppLanguage("en");
    document.head.querySelectorAll('meta[name="theme-color"]').forEach((el) => el.remove());
    vi.restoreAllMocks();
  });

  it("includes UTC and any current non-standard timezone in getSupportedTimeZones and Settings select", async () => {
    const tzList = getSupportedTimeZones("Custom/TestZone");
    expect(tzList[0]).toBe("UTC");
    expect(tzList).toContain("Custom/TestZone");

    let savedPrefsPayload = null as Record<string, unknown> | null;
    let savedNotifPayload = null as NotificationPreferencesDto | null;
    const profile = makeProfile({ timeZone: "Custom/TestZone" });
    let notifPrefs: NotificationPreferencesDto = {
      enabled: true,
      channels: ["in_app"],
      airedNotificationsEnabled: true,
      releaseChangeNotificationsEnabled: true,
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    };

    api.setAccessToken("tok-prod016");
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
      http.get(`${BASE}/api/regions`, () =>
        HttpResponse.json([
          { code: "US", name: "United States" },
          { code: "TR", name: "Turkey" },
        ]),
      ),
      http.put(`${BASE}/api/users/me/preferences`, async ({ request }) => {
        savedPrefsPayload = (await request.json()) as Record<string, unknown>;
        return HttpResponse.json(makeProfile(savedPrefsPayload));
      }),
      http.put(`${BASE}/api/users/me/regions`, async ({ request }) => {
        const body = (await request.json()) as { primary: string; additional: string[] };
        return HttpResponse.json([
          { countryCode: body.primary, isPrimary: true },
          ...body.additional.map((c) => ({ countryCode: c, isPrimary: false })),
        ]);
      }),
      http.get(`${BASE}/api/notifications/preferences`, () => HttpResponse.json(notifPrefs)),
      http.put(`${BASE}/api/notifications/preferences`, async ({ request }) => {
        savedNotifPayload = (await request.json()) as NotificationPreferencesDto;
        notifPrefs = savedNotifPayload;
        return HttpResponse.json(notifPrefs);
      }),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/push-config`, () =>
        HttpResponse.json({ enabled: false, publicKey: null }),
      ),
      http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/calendar-feed`, () => HttpResponse.json({ exists: false })),
    );

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");

    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter>
          <AuthProvider>
            <SettingsPage />
          </AuthProvider>
        </MemoryRouter>
      </QueryClientProvider>,
    );

    const tzSelect = (await screen.findByLabelText(/IANA Timezone/i)) as HTMLSelectElement;
    await waitFor(() => {
      expect(Array.from(tzSelect.options).some((o) => o.value === "UTC")).toBe(true);
      expect(Array.from(tzSelect.options).some((o) => o.value === "Custom/TestZone")).toBe(true);
    });

    // Explicitly toggle Web Push channel switch and save notification prefs.
    const user = userEvent.setup();
    const webPushSwitch = screen.getByRole("switch", {
      name: /Send alerts via Web Push/i,
    });
    expect(webPushSwitch.getAttribute("aria-checked")).toBe("false");
    await user.click(webPushSwitch);
    expect(webPushSwitch.getAttribute("aria-checked")).toBe("true");

    // Save preferences (which triggers canonical query invalidations across calendar/watchlist/up-next/shows).
    await user.selectOptions(tzSelect, "UTC");
    const saveButtons = screen.getAllByRole("button", { name: /^save changes$/i });
    await user.click(saveButtons[1]); // timezone & preferences save
    await waitFor(() => {
      expect(savedPrefsPayload).not.toBeNull();
    });
    expect(savedPrefsPayload?.["timeZone"]).toBe("UTC");
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["calendar"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["watchlist"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["progress", "up-next"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["shows"] });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["notifications", "upcoming"] });

    await user.click(saveButtons[2]); // notification preferences save
    await waitFor(() => {
      expect(savedNotifPayload).not.toBeNull();
    });
    expect(savedNotifPayload?.channels).toContain("web_push");
    expect(savedNotifPayload?.channels).toContain("in_app");
  });

  it("updates meta theme-color in applyTheme and reacts live to system prefers-color-scheme changes", async () => {
    const meta = document.createElement("meta");
    meta.name = "theme-color";
    meta.content = "#0B0D12";
    document.head.appendChild(meta);

    let matchesDark = false;
    const listeners = new Set<(ev: MediaQueryListEvent) => void>();
    vi.stubGlobal("matchMedia", () => ({
      get matches() {
        return matchesDark;
      },
      media: "(prefers-color-scheme: dark)",
      onchange: null,
      addEventListener: (_: string, cb: (ev: MediaQueryListEvent) => void) => listeners.add(cb),
      removeEventListener: (_: string, cb: (ev: MediaQueryListEvent) => void) => listeners.delete(cb),
      addListener: (cb: (ev: MediaQueryListEvent) => void) => listeners.add(cb),
      removeListener: (cb: (ev: MediaQueryListEvent) => void) => listeners.delete(cb),
      dispatchEvent: () => true,
    }));

    applyTheme("light");
    expect(document.documentElement.classList.contains("light")).toBe(true);
    expect(meta.getAttribute("content")).toBe("#F8FAFC");

    const systemProfile = makeProfile({ theme: "system" });
    api.setAccessToken("tok-sys-theme");
    server.use(http.get(`${BASE}/api/users/me`, () => HttpResponse.json(systemProfile)));

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter>
          <AuthProvider>
            <div>theme-probe</div>
          </AuthProvider>
        </MemoryRouter>
      </QueryClientProvider>,
    );

    await waitFor(() => {
      expect(listeners.size).toBeGreaterThan(0);
    });
    expect(document.documentElement.classList.contains("light")).toBe(true);

    matchesDark = true;
    listeners.forEach((cb) => cb({ matches: true } as MediaQueryListEvent));
    expect(document.documentElement.classList.contains("dark")).toBe(true);
    expect(meta.getAttribute("content")).toBe("#0B0D12");
  });

  it("sanitizes notification URLs in resolveSafeNotificationUrl and keeps en/tr settings parity", () => {
    const origin = "https://episodealert.example";
    expect(resolveSafeNotificationUrl("/shows/123?tab=episodes", origin)).toBe(
      "https://episodealert.example/shows/123?tab=episodes",
    );
    expect(resolveSafeNotificationUrl("https://episodealert.example/notifications", origin)).toBe(
      "https://episodealert.example/notifications",
    );
    expect(resolveSafeNotificationUrl("https://evil.example/steal", origin)).toBe(
      "https://episodealert.example/",
    );
    expect(resolveSafeNotificationUrl("//evil.example/steal", origin)).toBe("https://episodealert.example/");
    expect(resolveSafeNotificationUrl("javascript:alert(1)", origin)).toBe("https://episodealert.example/");
    expect(resolveSafeNotificationUrl("data:text/html,<script>", origin)).toBe(
      "https://episodealert.example/",
    );

    expect(flattenKeys(enSettings).sort()).toEqual(flattenKeys(trSettings).sort());
  });

  it("meets WCAG 2.2 AA contrast (>= 4.5:1 normal text) across refactored Tailwind v4 palette tokens", () => {
    const themeCss = fs.readFileSync(
      path.resolve(process.cwd(), "node_modules/tailwindcss/theme.css"),
      "utf8",
    );
    const palette = new Map<string, [number, number, number]>();
    for (const m of themeCss.matchAll(/--color-([a-z]+-\d+):\s*oklch\(([\d.]+)%\s+([\d.]+)\s+([\d.]+)\)/g)) {
      const L = parseFloat(m[2]) / 100;
      const C = parseFloat(m[3]);
      const H = (parseFloat(m[4]) * Math.PI) / 180;
      palette.set(m[1], oklabToLinearSrgb(L, C * Math.cos(H), C * Math.sin(H)));
    }
    palette.set("white", [1, 1, 1]);

    const lightPrimary = hexToLinearSrgb("#f8fafc");
    const lightSurface = hexToLinearSrgb("#ffffff");
    const lightSecondary = hexToLinearSrgb("#f1f5f9");
    const darkSurface = hexToLinearSrgb("#191f2b");

    // Verify Badge & alert tokens in light mode
    const lightBadgePairs: Array<[string, string, number]> = [
      ["violet-700", "violet-500", 0.15],
      ["cyan-800", "cyan-500", 0.15],
      ["emerald-800", "emerald-500", 0.15],
      ["amber-800", "amber-500", 0.15],
      ["red-700", "red-500", 0.15],
      ["amber-900", "amber-500", 0.15],
      ["red-800", "red-500", 0.1],
    ];
    for (const [fgName, tintName, alpha] of lightBadgePairs) {
      const fg = palette.get(fgName)!;
      const bg = blendAlpha(palette.get(tintName)!, alpha, lightSurface);
      expect(contrastRatio(fg, bg)).toBeGreaterThanOrEqual(4.5);
    }

    // Verify light text tokens on page & card surfaces, including hover states
    for (const name of ["violet-700", "cyan-800", "emerald-800", "amber-800", "red-700"]) {
      const fg = palette.get(name)!;
      expect(contrastRatio(fg, lightPrimary)).toBeGreaterThanOrEqual(4.5);
      expect(contrastRatio(fg, lightSurface)).toBeGreaterThanOrEqual(4.5);
    }
    expect(contrastRatio(hexToLinearSrgb("#475569"), lightSecondary)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(palette.get("white")!, palette.get("violet-600")!)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(palette.get("white")!, palette.get("red-600")!)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(palette.get("white")!, palette.get("violet-700")!)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(palette.get("white")!, palette.get("red-700")!)).toBeGreaterThanOrEqual(4.5);

    // Verify Dashboard greeting header light-mode gradient tint stops vs --text-muted (#475569) and --text-main (#0f172a)
    for (const tintName of ["violet-500", "cyan-500"]) {
      const tintBg = blendAlpha(palette.get(tintName)!, 0.1, lightSurface);
      expect(contrastRatio(hexToLinearSrgb("#475569"), tintBg)).toBeGreaterThanOrEqual(4.5);
      expect(contrastRatio(hexToLinearSrgb("#0f172a"), tintBg)).toBeGreaterThanOrEqual(4.5);
    }

    // Verify dark PosterArtwork fallback remains high-contrast in both light & dark themes
    const posterSlateBg = palette.get("slate-900")!;
    const posterVioletBg = blendAlpha(palette.get("violet-950")!, 0.9, lightPrimary);
    const posterFgViolet = blendAlpha(palette.get("violet-300")!, 0.9, posterSlateBg);
    const posterFgSlate = blendAlpha(palette.get("slate-300")!, 0.8, posterSlateBg);
    expect(contrastRatio(posterFgViolet, posterSlateBg)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(posterFgViolet, posterVioletBg)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(posterFgSlate, posterSlateBg)).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio(posterFgSlate, posterVioletBg)).toBeGreaterThanOrEqual(4.5);

    // Verify dark mode counterparts stay >= 4.5:1
    for (const name of [
      "violet-300",
      "violet-400",
      "cyan-300",
      "cyan-400",
      "emerald-300",
      "amber-300",
      "red-300",
      "red-400",
    ]) {
      const fg = palette.get(name)!;
      expect(contrastRatio(fg, darkSurface)).toBeGreaterThanOrEqual(4.5);
    }
  });
});
