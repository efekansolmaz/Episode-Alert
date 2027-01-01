import { expect, test, type Page } from "@playwright/test";

interface ContrastMeasurement {
  label: string;
  foreground: string;
  background: string;
  ratio: number;
  required: number;
  pass: boolean;
}

interface ContrastReport {
  theme: "light" | "dark";
  surface: string;
  measurements: ContrastMeasurement[];
  missingSelectors: string[];
}

interface TargetSizeEntry {
  label: string;
  width: number;
  height: number;
  below24: boolean;
  spacingExceptionPass: boolean;
  minCenterDistanceToUndersizedNeighbor: number | null;
  violatesSc258: boolean;
}

interface ResponsiveAuditEntry {
  lang: "en" | "tr";
  vp: string;
  surface: string;
  scrollWidth: number;
  clientWidth: number;
  docOverflow: boolean;
  nestedInteractive: number;
  outOfViewport: string[];
  overlaps: Array<[string, string]>;
}

async function registerFreshUser(
  page: Page,
  displayName: string,
): Promise<{ email: string; password: string; accessToken: string }> {
  const email = `e2e_prod018_${Date.now()}_${Math.random().toString(36).slice(2, 7)}@example.com`;
  const password = "SecurePassword123";

  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill(displayName);
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);

  const [regResponse] = await Promise.all([
    page.waitForResponse(
      (r) => r.url().includes("/api/auth/register") && r.request().method() === "POST" && r.status() === 201,
    ),
    page.getByRole("button", { name: /create account|hesap oluştur/i }).click(),
  ]);
  const regBody = (await regResponse.json()) as { accessToken: string };
  await expect(page).toHaveURL("/");
  return { email, password, accessToken: regBody.accessToken };
}

async function importAndFollowShow(page: Page, token: string, sourceKey: string): Promise<string> {
  const headers = { Authorization: `Bearer ${token}` };
  const importRes = await page.request.post("/api/shows/import", {
    headers,
    data: { sourceKey },
  });
  expect(importRes.status(), `Import failed for ${sourceKey}`).toBe(200);
  const { id } = (await importRes.json()) as { id: string };
  const followRes = await page.request.post(`/api/shows/${id}/follow`, { headers });
  expect(followRes.status(), `Follow failed for ${sourceKey}`).toBe(200);
  return id;
}

async function waitForShowAvailability(page: Page, token: string, showId: string, country: string) {
  await expect
    .poll(
      async () => {
        const res = await page.request.get(`/api/shows/${showId}/availability?country=${country}`, {
          headers: { Authorization: `Bearer ${token}` },
        });
        if (res.status() !== 200) return 0;
        const body = (await res.json()) as { platforms?: unknown[] };
        return body.platforms?.length ?? 0;
      },
      { timeout: 25_000, intervals: [250, 500, 1000] },
    )
    .toBeGreaterThan(0);
}

async function waitForStylesSettled(page: Page) {
  await page.evaluate(async () => {
    const settle = async () => {
      await Promise.allSettled(document.getAnimations().map((a) => a.finished));
      await new Promise<void>((resolve) =>
        requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
      );
    };
    await settle();
    await settle();
  });
}

async function setThemeViaSettings(page: Page, theme: "light" | "dark") {
  await page.goto("/settings");
  const btnPattern = theme === "light" ? /^light$|^açık$/i : /^dark$|^koyu$/i;
  await Promise.all([
    page.waitForResponse(
      (r) =>
        r.url().includes("/api/users/me/preferences") && r.request().method() === "PUT" && r.status() === 200,
    ),
    page.getByRole("button", { name: btnPattern }).click(),
  ]);
  await expect(page.locator("html")).toHaveClass(new RegExp(theme));
  await waitForStylesSettled(page);
}

async function setLanguageViaSettings(page: Page, lang: "en" | "tr") {
  await page.goto("/settings");
  const btnPattern = lang === "tr" ? /^türkçe$/i : /^english$/i;
  await Promise.all([
    page.waitForResponse(
      (r) =>
        r.url().includes("/api/users/me/preferences") && r.request().method() === "PUT" && r.status() === 200,
    ),
    page.getByRole("button", { name: btnPattern }).click(),
  ]);
  await waitForStylesSettled(page);
}

async function clickNavLink(page: Page, labelPattern: RegExp) {
  const nav = page.getByRole("navigation", { name: /main navigation|ana gezinme/i });
  await nav.getByRole("link", { name: labelPattern }).click();
}

async function saveServicesInSettings(page: Page, addNames: string[], removeNames: string[]) {
  const settingsCard = page.locator("#streaming-services");
  await expect(settingsCard).toBeVisible();
  const group = settingsCard.getByRole("group", {
    name: /select streaming services available in|yayın servislerini seç/i,
  });
  for (const name of removeNames) {
    await settingsCard
      .getByRole("button", {
        name: new RegExp(`remove ${escapeRegex(name)}|${escapeRegex(name)} servisini kaldır`, "i"),
      })
      .click();
  }
  for (const name of addNames) {
    await group.getByRole("button", { name, exact: true }).click();
  }
  const [putRes] = await Promise.all([
    page.waitForResponse(
      (r) => r.url().includes("/api/users/me/streaming-services") && r.request().method() === "PUT",
    ),
    settingsCard.getByRole("button", { name: /save services|servisleri kaydet/i }).click(),
  ]);
  expect(putRes.status()).toBe(200);
  await expect(
    settingsCard.getByText(/^streaming services saved\.?$|^yayın servisleri kaydedildi\.?$/i),
  ).toBeVisible();
}

function escapeRegex(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

async function auditContrastInScope(
  page: Page,
  theme: "light" | "dark",
  surface: string,
  items: ReadonlyArray<{
    label: string;
    selector: string;
    mode: "text" | "border" | "focus";
    required: number;
    textContains?: string;
  }>,
): Promise<ContrastReport> {
  await waitForStylesSettled(page);
  if (items.some((i) => i.mode === "focus")) {
    await page.keyboard.press("Tab");
  }
  const { measurements, missingSelectors } = await page.evaluate((auditItems) => {
    const canvas = document.createElement("canvas");
    canvas.width = 1;
    canvas.height = 1;
    const ctx = canvas.getContext("2d", { willReadFrequently: true });

    const parseColor = (raw: string): [number, number, number, number] | null => {
      if (!ctx || !raw || raw === "transparent" || raw === "none") return null;
      ctx.clearRect(0, 0, 1, 1);
      ctx.fillStyle = "rgba(0, 0, 0, 0)";
      ctx.fillStyle = raw;
      ctx.fillRect(0, 0, 1, 1);
      const d = ctx.getImageData(0, 0, 1, 1).data;
      return [d[0], d[1], d[2], d[3] / 255];
    };

    const composite = (
      fg: [number, number, number, number],
      bg: [number, number, number],
    ): [number, number, number] => [
      fg[3] * fg[0] + (1 - fg[3]) * bg[0],
      fg[3] * fg[1] + (1 - fg[3]) * bg[1],
      fg[3] * fg[2] + (1 - fg[3]) * bg[2],
    ];

    const srgbToLinear = (c: number) => {
      const s = c / 255;
      return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
    };

    const luminance = (rgb: [number, number, number]) =>
      0.2126 * srgbToLinear(rgb[0]) + 0.7152 * srgbToLinear(rgb[1]) + 0.0722 * srgbToLinear(rgb[2]);

    const ratio = (fg: [number, number, number], bg: [number, number, number]) => {
      const l1 = luminance(fg);
      const l2 = luminance(bg);
      return Number(((Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05)).toFixed(2));
    };

    const rgbStr = (rgb: [number, number, number]) => `rgb(${rgb.map((v) => Math.round(v)).join(", ")})`;
    const bodyBg = parseColor(getComputedStyle(document.body).backgroundColor) ?? [11, 13, 18, 1];
    const baseBg: [number, number, number] = [bodyBg[0], bodyBg[1], bodyBg[2]];

    const resolveBg = (el: HTMLElement | null, skipSelf = false): [number, number, number] => {
      const layers: [number, number, number, number][] = [];
      let cur = skipSelf ? (el?.parentElement ?? null) : el;
      while (cur) {
        const bg = parseColor(getComputedStyle(cur).backgroundColor);
        if (bg && bg[3] > 0) {
          layers.unshift(bg);
          if (bg[3] >= 0.999) break;
        }
        cur = cur.parentElement;
      }
      let out = baseBg;
      for (const l of layers) out = composite(l, out);
      return out;
    };

    const extractVisibleRingColor = (boxShadow: string): string | undefined => {
      if (!boxShadow || boxShadow === "none") return undefined;
      const matches = Array.from(boxShadow.matchAll(/(?:rgba?|oklch|oklab|lab|lch|color)\([^)]+\)/gi)).map(
        (m) => m[0],
      );
      for (let i = matches.length - 1; i >= 0; i--) {
        const parsed = parseColor(matches[i]);
        if (parsed && parsed[3] > 0.1) {
          return matches[i];
        }
      }
      return undefined;
    };

    const results: ContrastMeasurement[] = [];
    const missing: string[] = [];

    for (const item of auditItems) {
      const candidates = Array.from(document.querySelectorAll<HTMLElement>(item.selector));
      const el = item.textContains
        ? candidates.find((c) => c.textContent?.toLowerCase().includes(item.textContains!.toLowerCase()))
        : candidates[0];
      if (!el) {
        missing.push(item.label);
        continue;
      }

      if (item.mode === "focus") {
        el.focus();
        const st = getComputedStyle(el);
        const isFocusVisible = el.matches(":focus-visible");
        const bg = resolveBg(el, true);
        const hasOutline = st.outlineStyle !== "none" && parseFloat(st.outlineWidth) > 0;
        const rawColor =
          isFocusVisible && hasOutline
            ? st.outlineColor
            : isFocusVisible
              ? extractVisibleRingColor(st.boxShadow)
              : undefined;
        if (!isFocusVisible || !rawColor) {
          results.push({
            label: item.label,
            foreground: "none (focus-visible inactive)",
            background: rgbStr(bg),
            ratio: 0,
            required: item.required,
            pass: false,
          });
          el.blur();
          continue;
        }
        const fgRgba = parseColor(rawColor) ?? [0, 0, 0, 1];
        const fg = composite(fgRgba, bg);
        const r = ratio(fg, bg);
        results.push({
          label: item.label,
          foreground: rgbStr(fg),
          background: rgbStr(bg),
          ratio: r,
          required: item.required,
          pass: r >= item.required,
        });
        el.blur();
        continue;
      }

      const st = getComputedStyle(el);
      const bg = resolveBg(el, item.mode === "border");
      const rawColor = item.mode === "border" ? st.borderTopColor : st.color;
      const fgRgba = parseColor(rawColor) ?? [0, 0, 0, 1];
      const fg = composite(fgRgba, bg);
      const r = ratio(fg, bg);
      results.push({
        label: item.label,
        foreground: rgbStr(fg),
        background: rgbStr(bg),
        ratio: r,
        required: item.required,
        pass: r >= item.required,
      });
    }

    return { measurements: results, missingSelectors: missing };
  }, items);

  return { theme, surface, measurements, missingSelectors };
}

test.describe("PROD-018 T4 — My Streaming Services Everywhere E2E, Responsive & WCAG 2.2 AA Audit", () => {
  test("Real full-stack cross-screen journey: Settings -> Show Detail -> My Shows -> Calendar -> Settings removal & SPA refresh", async ({
    page,
  }) => {
    test.slow();

    const { accessToken } = await registerFreshUser(page, "E2E PROD018 Journey");

    const chroniclesId = await importAndFollowShow(page, accessToken, "tvmaze:900001");
    const horizonId = await importAndFollowShow(page, accessToken, "tmdb:800002");
    const outpostId = await importAndFollowShow(page, accessToken, "tmdb:800003");

    await waitForShowAvailability(page, accessToken, chroniclesId, "US");
    await waitForShowAvailability(page, accessToken, chroniclesId, "TR");
    await waitForShowAvailability(page, accessToken, horizonId, "US");
    await waitForShowAvailability(page, accessToken, outpostId, "US");

    // 1. Empty saved-services state across Show Detail, My Shows, and Calendar
    await page.goto(`/shows/${chroniclesId}?country=US`);
    await expect(page.getByTestId("show-availability-saved-cta")).toBeVisible();
    await expect(page.locator('[data-saved-service-match="true"]')).toHaveCount(0);
    await expect(page.getByText(/additional payment required/i)).toHaveCount(2);

    await page.goto("/my-shows");
    await expect(page.getByTestId("my-shows-my-services-empty-cta")).toBeVisible();

    await page.goto("/calendar");
    await expect(page.getByTestId("calendar-my-services-empty-cta")).toBeVisible();

    // 2. Save Netflix (tmdb:8), Hulu (tmdb:15), and Amazon Prime Video (tmdb:9) in Settings & verify reload persistence
    await page.goto("/settings#streaming-services");
    const settingsCard = page.locator("#streaming-services");
    await saveServicesInSettings(page, ["Netflix", "Hulu", "Amazon Prime Video"], []);
    await expect(settingsCard.getByText("3 / 30")).toBeVisible();
    await page.reload();
    await expect(settingsCard.getByText("3 / 30")).toBeVisible();

    // 3. Show Detail — US (Flatrate vs Rent/Buy/Free/Ads)
    await page.goto(`/shows/${chroniclesId}?country=US`);
    const usSummary = page.getByTestId("show-availability-saved-summary");
    await expect(usSummary).toHaveAttribute("data-match-state", "included");
    await expect(usSummary).toContainText("Netflix");
    await expect(usSummary).not.toContainText("Hulu");
    await expect(usSummary).not.toContainText("Amazon Prime Video");
    await expect(page.locator('[data-saved-service-match="true"]')).toHaveCount(1);
    await expect(page.locator('[data-saved-service-match="true"]').first()).toContainText("Netflix");
    await expect(page.getByText(/additional payment required/i)).toHaveCount(2);

    // 3b. Show Detail — TR (verified [9, 119] Prime Video equivalence highlights both Netflix & Prime Video; BluTV Rent excluded)
    await page.goto(`/shows/${chroniclesId}?country=TR`);
    const trSummary = page.getByTestId("show-availability-saved-summary");
    await expect(trSummary).toHaveAttribute("data-match-state", "included");
    await expect(trSummary).toContainText("Netflix");
    await expect(trSummary).toContainText("Amazon Prime Video");
    await expect(trSummary).not.toContainText("BluTV");
    await expect(page.locator('[data-saved-service-match="true"]')).toHaveCount(2);

    // 3c. Show Detail — Outpost US (Disney+ Buy only -> no match)
    await page.goto(`/shows/${outpostId}?country=US`);
    await expect(page.getByTestId("show-availability-saved-summary")).toHaveAttribute(
      "data-match-state",
      "no-match",
    );
    await expect(page.locator('[data-saved-service-match="true"]')).toHaveCount(0);

    // 4. My Shows — total count (3), Flatrate filter, URL persistence, mutual exclusion with platformId
    await page.goto("/my-shows");
    const myShowsToggle = page.getByTestId("my-shows-my-services-toggle");
    await expect(myShowsToggle).toHaveText(/my services \(3\)/i);
    await myShowsToggle.click();
    await expect(page).toHaveURL(/myServices=1/);
    await expect(myShowsToggle).toHaveAttribute("aria-pressed", "true");
    await expect(page.getByRole("link", { name: "Fixture Chronicles", exact: true })).toBeVisible();
    await expect(page.getByRole("link", { name: "Fixture Horizon", exact: true })).toBeVisible();
    await expect(page.getByRole("link", { name: "Fixture Outpost", exact: true })).toHaveCount(0);
    await expect(page.locator('[data-saved-service-match="true"]').first()).toBeVisible();

    await page.reload();
    await expect(myShowsToggle).toHaveAttribute("aria-pressed", "true");
    await expect(page.getByRole("link", { name: "Fixture Chronicles", exact: true })).toBeVisible();

    const myShowsPlatformSelect = page.getByLabel(/filter by streaming platform/i);
    const netflixOptionVal = await myShowsPlatformSelect
      .locator("option", { hasText: "Netflix" })
      .getAttribute("value");
    expect(netflixOptionVal).toBeTruthy();
    await myShowsPlatformSelect.selectOption(netflixOptionVal!);
    await expect(page).toHaveURL(/platformId=/);
    await expect(page).not.toHaveURL(/myServices=/);
    await expect(myShowsToggle).toHaveAttribute("aria-pressed", "false");

    await myShowsToggle.click();
    await expect(page).toHaveURL(/myServices=1/);
    await expect(page).not.toHaveURL(/platformId=/);

    // 5. Calendar — independent AND composition with release-level platform, reload, view/date navigation & live watch sync
    await page.goto("/calendar?country=TR");
    const calToggle = page.getByTestId("calendar-my-services-toggle");
    await expect(calToggle).toHaveText(/my services \(3\)/i);
    const calPlatformSelect = page.getByLabel(/^platform$/i);
    const calNetflixVal = await calPlatformSelect
      .locator("option", { hasText: "Netflix" })
      .getAttribute("value");
    expect(calNetflixVal).toBeTruthy();
    await calPlatformSelect.selectOption(calNetflixVal!);
    await calToggle.click();

    await expect(page).toHaveURL(/platform=/);
    await expect(page).toHaveURL(/myServices=1/);
    await expect(page.getByRole("grid")).toBeVisible();
    await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();

    await page.reload();
    await expect(page).toHaveURL(/platform=/);
    await expect(page).toHaveURL(/myServices=1/);
    await expect(calToggle).toHaveAttribute("aria-pressed", "true");

    await page.getByRole("button", { name: "Week" }).click();
    await expect(page).toHaveURL(/view=week/);
    await expect(page).toHaveURL(/platform=/);
    await expect(page).toHaveURL(/myServices=1/);

    await page.getByRole("button", { name: "Agenda" }).click();
    await expect(page).toHaveURL(/view=agenda/);
    await expect(page).toHaveURL(/platform=/);
    await expect(page).toHaveURL(/myServices=1/);

    const markBtn = page.getByRole("button", { name: /mark watched .*fixture chronicles/i }).first();
    await expect(markBtn).toBeVisible();
    await markBtn.click();
    await expect(
      page.getByRole("button", { name: /unmark watched .*fixture chronicles/i }).first(),
    ).toBeVisible();

    await page.getByRole("button", { name: "Month" }).click();
    await expect(page.locator('[data-watched="true"]').first()).toBeVisible();
    await expect(page.getByTestId("calendar-chip-watched-icon").first()).toBeVisible();

    await page.getByRole("button", { name: "Next" }).click();
    await expect(page).toHaveURL(/date=/);
    await expect(page).toHaveURL(/platform=/);
    await expect(page).toHaveURL(/myServices=1/);
    await page.getByRole("button", { name: "Previous" }).click();
    await expect(page).toHaveURL(/myServices=1/);

    // 6. Cross-screen removal via SPA navigation (NO logout/login) — keep only Hulu (1 / 30)
    await clickNavLink(page, /^settings$/i);
    await saveServicesInSettings(page, [], ["Netflix", "Amazon Prime Video"]);
    await expect(settingsCard.getByText("1 / 30")).toBeVisible();

    await clickNavLink(page, /^my shows$/i);
    await expect(myShowsToggle).toHaveText(/my services \(1\)/i);
    await myShowsToggle.click();
    await expect(page.getByRole("link", { name: "Fixture Horizon", exact: true })).toBeVisible();
    await expect(page.getByRole("link", { name: "Fixture Chronicles", exact: true })).toHaveCount(0);

    await clickNavLink(page, /^calendar$/i);
    await expect(calToggle).toHaveText(/my services \(1\)/i);
    await calToggle.click();
    await expect(page.getByTestId("calendar-grid-my-services-empty")).toBeVisible();

    // Open Fixture Chronicles via SPA from My Shows (unfiltered) -> rent-or-buy-only warning
    await clickNavLink(page, /^my shows$/i);
    if ((await myShowsToggle.getAttribute("aria-pressed")) === "true") {
      await myShowsToggle.click();
    }
    await page.getByRole("link", { name: "Fixture Chronicles", exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`/shows/${chroniclesId}`));
    await expect(page.getByTestId("show-availability-saved-summary")).toHaveAttribute(
      "data-match-state",
      "rent-or-buy-only",
    );
    await expect(page.locator('[data-saved-service-match="true"]')).toHaveCount(0);

    // 7. Remove final service (Hulu -> 0 / 30) and confirm empty CTAs return via SPA
    await clickNavLink(page, /^settings$/i);
    await saveServicesInSettings(page, [], ["Hulu"]);
    await expect(settingsCard.getByText("0 / 30")).toBeVisible();

    await clickNavLink(page, /^my shows$/i);
    await expect(page.getByTestId("my-shows-my-services-empty-cta")).toBeVisible();

    await clickNavLink(page, /^calendar$/i);
    await expect(page.getByTestId("calendar-my-services-empty-cta")).toBeVisible();

    await clickNavLink(page, /^my shows$/i);
    await page.getByRole("link", { name: "Fixture Chronicles", exact: true }).click();
    await expect(page.getByTestId("show-availability-saved-cta")).toBeVisible();
  });

  test("Route-augmented Show Detail edge cases: Free/Ads saved service, same-name providers without IDs, and incomplete metadata", async ({
    page,
  }) => {
    const { accessToken } = await registerFreshUser(page, "E2E PROD018 Edge");
    const showId = await importAndFollowShow(page, accessToken, "tvmaze:900001");

    await page.goto("/settings#streaming-services");
    await saveServicesInSettings(page, ["Netflix"], []);

    await page.route(`**/api/shows/${showId}/availability*`, async (route) => {
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          showId,
          countryCode: "US",
          status: "ok",
          attribution: "Streaming availability data provided by JustWatch via TMDB.",
          platforms: [
            {
              platform: {
                id: "11111111-1111-1111-1111-111111111111",
                name: "Netflix",
                logoUrl: null,
                websiteUrl: "https://www.netflix.com",
                tmdbProviderId: 8,
              },
              availabilityType: "free",
              lastCheckedAt: "2026-12-26T12:00:00Z",
            },
            {
              platform: {
                id: "22222222-2222-2222-2222-222222222222",
                name: "Netflix",
                logoUrl: null,
                websiteUrl: null,
                tmdbProviderId: null,
              },
              availabilityType: "flatrate",
              lastCheckedAt: "2026-12-26T12:00:00Z",
            },
            {
              platform: {
                id: "",
                name: "Mystery Free Stream",
                logoUrl: null,
                websiteUrl: null,
                tmdbProviderId: null,
              },
              availabilityType: "ads",
              lastCheckedAt: "2026-12-26T12:00:00Z",
            },
            {
              platform: {
                id: "",
                name: "Mystery Free Stream",
                logoUrl: null,
                websiteUrl: null,
                tmdbProviderId: null,
              },
              availabilityType: "flatrate",
              lastCheckedAt: "2026-12-26T12:00:00Z",
            },
          ],
        }),
      });
    });

    await page.goto(`/shows/${showId}?country=US`);
    const summary = page.getByTestId("show-availability-saved-summary");
    await expect(summary).toHaveAttribute("data-match-state", "free-or-ads-only");
    await expect(page.locator('[data-saved-service-match="true"]')).toHaveCount(0);
    await expect(page.getByText("Mystery Free Stream").first()).toBeVisible();
  });

  test("Responsive layout (390px, 768px, 1280px) in EN & TR + WCAG 2.2 SC 2.5.8 target-size audit", async ({
    page,
  }) => {
    test.slow();

    const { accessToken } = await registerFreshUser(page, "E2E PROD018 Responsive");
    const chroniclesId = await importAndFollowShow(page, accessToken, "tvmaze:900001");
    await importAndFollowShow(page, accessToken, "tmdb:800002");
    await waitForShowAvailability(page, accessToken, chroniclesId, "US");

    await page.goto("/settings#streaming-services");
    await saveServicesInSettings(page, ["Netflix", "Hulu"], []);

    const viewports = [
      { width: 390, height: 844, label: "390x844" },
      { width: 768, height: 1024, label: "768x1024" },
      { width: 1280, height: 800, label: "1280x800" },
    ];
    const responsiveReport: ResponsiveAuditEntry[] = [];
    const targetSizeReport: Array<{ surface: string; lang: string; entries: TargetSizeEntry[] }> = [];

    const auditSurface = async (lang: "en" | "tr", vpLabel: string, surface: string, scopeSel: string) => {
      await waitForStylesSettled(page);
      const result = await page.evaluate((sel) => {
        const root = document.querySelector<HTMLElement>(sel) ?? document.querySelector<HTMLElement>("main");
        if (!root) return null;
        const scrollWidth = document.documentElement.scrollWidth;
        const clientWidth = document.documentElement.clientWidth;
        const nestedInteractive = root.querySelectorAll("a button, button a").length;
        const controls = Array.from(
          root.querySelectorAll<HTMLElement>("button, select, input, a[href]"),
        ).filter((el) => {
          const r = el.getBoundingClientRect();
          return r.width > 0 && r.height > 0;
        });
        const outOfViewport: string[] = [];
        const overlaps: Array<[string, string]> = [];
        for (let i = 0; i < controls.length; i++) {
          const r1 = controls[i].getBoundingClientRect();
          const l1 =
            controls[i].getAttribute("aria-label") ?? controls[i].textContent?.trim() ?? controls[i].tagName;
          if (r1.right > clientWidth + 1 || r1.left < -1) {
            outOfViewport.push(`${l1} (right=${r1.right.toFixed(1)})`);
          }
          for (let j = i + 1; j < controls.length; j++) {
            const r2 = controls[j].getBoundingClientRect();
            const ox = Math.min(r1.right, r2.right) - Math.max(r1.left, r2.left);
            const oy = Math.min(r1.bottom, r2.bottom) - Math.max(r1.top, r2.top);
            if (ox > 2 && oy > 2) {
              const l2 =
                controls[j].getAttribute("aria-label") ??
                controls[j].textContent?.trim() ??
                controls[j].tagName;
              overlaps.push([l1, l2]);
            }
          }
        }
        return {
          scrollWidth,
          clientWidth,
          docOverflow: scrollWidth > clientWidth,
          nestedInteractive,
          outOfViewport,
          overlaps,
        };
      }, scopeSel);
      expect(result, `Missing surface ${surface}`).not.toBeNull();
      responsiveReport.push({ lang, vp: vpLabel, surface, ...result! });
      expect(
        result!.docOverflow,
        `${surface} overflow at ${lang} ${vpLabel} (scrollWidth=${result!.scrollWidth}, clientWidth=${result!.clientWidth}, outOfViewport=${JSON.stringify(result!.outOfViewport)})`,
      ).toBe(false);
      expect(result!.nestedInteractive, `${surface} nested interactive at ${lang} ${vpLabel}`).toBe(0);
      expect(result!.outOfViewport, `${surface} out of viewport at ${lang} ${vpLabel}`).toEqual([]);
      expect(result!.overlaps, `${surface} overlaps at ${lang} ${vpLabel}`).toEqual([]);
    };

    const auditTargetSizes = async (
      lang: "en" | "tr",
      surface: string,
      scope:
        | { kind: "selector"; selector: string }
        | { kind: "closest"; selector: string; closestSelector: string },
    ) => {
      const entries = await page.evaluate((targetScope) => {
        const root =
          targetScope.kind === "closest"
            ? (document
                .querySelector<HTMLElement>(targetScope.selector)
                ?.closest<HTMLElement>(targetScope.closestSelector) ?? null)
            : document.querySelector<HTMLElement>(targetScope.selector);
        if (!root) {
          throw new Error(`Target-size audit root not found for ${JSON.stringify(targetScope)}`);
        }
        const targets = Array.from(root.querySelectorAll<HTMLElement>("button, select, input, a[href]"))
          .map((el) => ({ el, r: el.getBoundingClientRect() }))
          .filter(({ r }) => r.width > 0 && r.height > 0);
        const distToRect = (cx: number, cy: number, rect: DOMRect) => {
          const dx = Math.max(rect.left - cx, 0, cx - rect.right);
          const dy = Math.max(rect.top - cy, 0, cy - rect.bottom);
          return Math.hypot(dx, dy);
        };
        return targets.map(({ el, r }) => {
          const label = el.getAttribute("aria-label") ?? el.textContent?.trim() ?? el.tagName;
          const width = Number(r.width.toFixed(1));
          const height = Number(r.height.toFixed(1));
          const below24 = width < 24 || height < 24;
          const cx = r.left + r.width / 2;
          const cy = r.top + r.height / 2;
          let spacingExceptionPass = true;
          let minCenterDist: number | null = null;
          if (below24) {
            for (const other of targets) {
              if (other.el === el) continue;
              const dRect = distToRect(cx, cy, other.r);
              const ocx = other.r.left + other.r.width / 2;
              const ocy = other.r.top + other.r.height / 2;
              const dCenter = Math.hypot(cx - ocx, cy - ocy);
              if (minCenterDist === null || dCenter < minCenterDist) {
                minCenterDist = Number(dCenter.toFixed(1));
              }
              const otherBelow24 = other.r.width < 24 || other.r.height < 24;
              if (dRect < 12 || (otherBelow24 && dCenter < 24)) {
                spacingExceptionPass = false;
              }
            }
          }
          return {
            label: label.slice(0, 50),
            width,
            height,
            below24,
            spacingExceptionPass,
            minCenterDistanceToUndersizedNeighbor: minCenterDist,
            violatesSc258: below24 && !spacingExceptionPass,
          };
        });
      }, scope);
      targetSizeReport.push({ surface, lang, entries });
    };

    for (const lang of ["en", "tr"] as const) {
      await setLanguageViaSettings(page, lang);
      for (const vp of viewports) {
        await page.setViewportSize({ width: vp.width, height: vp.height });

        await page.goto("/settings#streaming-services");
        await expect(page.locator("#streaming-services")).toBeVisible();
        await auditSurface(lang, vp.label, "settings", "#streaming-services");
        if (vp.width === 390) {
          await auditTargetSizes(lang, "settings", { kind: "selector", selector: "#streaming-services" });
        }

        await page.goto(`/shows/${chroniclesId}?country=US`);
        await expect(page.getByTestId("show-availability-saved-summary")).toBeVisible();
        await auditSurface(lang, vp.label, "show-detail", "main");
        if (vp.width === 390) {
          await auditTargetSizes(lang, "show-detail-availability", {
            kind: "closest",
            selector: '[data-testid="show-availability-saved-summary"]',
            closestSelector: ".rounded-2xl",
          });
        }

        await page.goto("/my-shows?myServices=1");
        await expect(page.getByTestId("my-shows-my-services-toggle")).toBeVisible();
        await auditSurface(lang, vp.label, "my-shows", "main");
        if (vp.width === 390) {
          await auditTargetSizes(lang, "my-shows", { kind: "selector", selector: "main" });
        }

        await page.goto("/calendar?myServices=1");
        await expect(page.getByTestId("calendar-my-services-toggle")).toBeVisible();
        await auditSurface(lang, vp.label, "calendar", "main");
        if (vp.width === 390) {
          await auditTargetSizes(lang, "calendar-filters", {
            kind: "selector",
            selector: "main section[aria-label]",
          });
        }
      }
    }

    console.log(`PROD018_RESPONSIVE_REPORT ${JSON.stringify(responsiveReport)}`);
    console.log(`PROD018_TARGET_SIZE_REPORT ${JSON.stringify(targetSizeReport)}`);

    const targetViolations = targetSizeReport.flatMap((r) =>
      r.entries.filter((e) => e.violatesSc258).map((e) => ({ surface: r.surface, lang: r.lang, ...e })),
    );
    expect(
      targetViolations,
      `WCAG 2.2 SC 2.5.8 target-size violations: ${JSON.stringify(targetViolations, null, 2)}`,
    ).toEqual([]);
  });

  test("Computed-style WCAG 2.2 AA contrast & keyboard audit in light and dark themes", async ({ page }) => {
    test.slow();

    const { accessToken } = await registerFreshUser(page, "E2E PROD018 Contrast");
    const chroniclesId = await importAndFollowShow(page, accessToken, "tvmaze:900001");
    const outpostId = await importAndFollowShow(page, accessToken, "tmdb:800003");
    await waitForShowAvailability(page, accessToken, chroniclesId, "US");
    await waitForShowAvailability(page, accessToken, outpostId, "US");

    await page.goto("/settings#streaming-services");
    await saveServicesInSettings(page, ["Netflix"], []);

    for (const theme of ["light", "dark"] as const) {
      await setThemeViaSettings(page, theme);

      // 1. Show Detail — included banner, highlighted badge, paid hint
      await page.goto(`/shows/${chroniclesId}?country=US`);
      await expect(page.getByTestId("show-availability-saved-summary")).toHaveAttribute(
        "data-match-state",
        "included",
      );
      const sdIncluded = await auditContrastInScope(page, theme, "show-detail-included", [
        {
          label: "sd.included-text",
          selector: '[data-testid="show-availability-saved-summary"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "sd.included-border",
          selector: '[data-testid="show-availability-saved-summary"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "sd.match-badge-text",
          selector: '[data-saved-service-match="true"] span.font-medium',
          mode: "text",
          required: 4.5,
        },
        {
          label: "sd.match-badge-border",
          selector: '[data-saved-service-match="true"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "sd.your-service-pill",
          selector: '[data-saved-service-match="true"] span',
          textContains: "Your service",
          mode: "text",
          required: 4.5,
        },
        {
          label: "sd.additional-payment-hint",
          selector: "main span",
          textContains: "Additional payment required",
          mode: "text",
          required: 4.5,
        },
      ]);
      console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(sdIncluded)}`);
      expect(sdIncluded.missingSelectors).toEqual([]);
      expect(sdIncluded.measurements.filter((m) => !m.pass)).toEqual([]);

      // 2. Show Detail — no-match banner & manage link
      await page.goto(`/shows/${outpostId}?country=US`);
      await expect(page.getByTestId("show-availability-saved-summary")).toHaveAttribute(
        "data-match-state",
        "no-match",
      );
      const sdNoMatch = await auditContrastInScope(page, theme, "show-detail-no-match", [
        {
          label: "sd.no-match-text",
          selector: '[data-testid="show-availability-saved-summary"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "sd.no-match-manage-link",
          selector: '[data-testid="show-availability-saved-summary"] a[href="/settings#streaming-services"]',
          mode: "text",
          required: 4.5,
        },
      ]);
      console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(sdNoMatch)}`);
      expect(sdNoMatch.missingSelectors).toEqual([]);
      expect(sdNoMatch.measurements.filter((m) => !m.pass)).toEqual([]);

      // 3. Show Detail — rent-or-buy-only & free-or-ads-only banners via scoped route override
      for (const variant of [
        { type: "rent", state: "rent-or-buy-only", prefix: "sd.rent-buy" },
        { type: "free", state: "free-or-ads-only", prefix: "sd.free-ads" },
      ] as const) {
        const pattern = `**/api/shows/${chroniclesId}/availability*`;
        await page.route(pattern, async (route) => {
          await route.fulfill({
            status: 200,
            contentType: "application/json",
            body: JSON.stringify({
              showId: chroniclesId,
              countryCode: "US",
              status: "ok",
              attribution: "Streaming availability data provided by JustWatch via TMDB.",
              platforms: [
                {
                  platform: {
                    id: "11111111-1111-1111-1111-111111111111",
                    name: "Netflix",
                    logoUrl: null,
                    websiteUrl: null,
                    tmdbProviderId: 8,
                  },
                  availabilityType: variant.type,
                  lastCheckedAt: "2026-12-26T12:00:00Z",
                },
              ],
            }),
          });
        });
        await page.goto(`/shows/${chroniclesId}?country=US`);
        await expect(page.getByTestId("show-availability-saved-summary")).toHaveAttribute(
          "data-match-state",
          variant.state,
        );
        const report = await auditContrastInScope(page, theme, `show-detail-${variant.state}`, [
          {
            label: `${variant.prefix}-text`,
            selector: '[data-testid="show-availability-saved-summary"]',
            mode: "text",
            required: 4.5,
          },
          {
            label: `${variant.prefix}-border`,
            selector: '[data-testid="show-availability-saved-summary"]',
            mode: "border",
            required: 3.0,
          },
        ]);
        await page.unroute(pattern);
        console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(report)}`);
        expect(report.missingSelectors).toEqual([]);
        expect(report.measurements.filter((m) => !m.pass)).toEqual([]);
      }

      // 4. My Shows — inactive/active toggle, focus ring, keyboard Enter/Space, highlighted card badge
      await page.goto("/my-shows");
      const msToggle = page.getByTestId("my-shows-my-services-toggle");
      await expect(msToggle).toBeVisible();
      const msInactive = await auditContrastInScope(page, theme, "my-shows-inactive", [
        {
          label: "ms.toggle-inactive-text",
          selector: '[data-testid="my-shows-my-services-toggle"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "ms.toggle-inactive-border",
          selector: '[data-testid="my-shows-my-services-toggle"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "ms.toggle-focus-ring",
          selector: '[data-testid="my-shows-my-services-toggle"]',
          mode: "focus",
          required: 3.0,
        },
      ]);
      console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(msInactive)}`);
      expect(msInactive.missingSelectors).toEqual([]);
      expect(msInactive.measurements.filter((m) => !m.pass)).toEqual([]);

      await msToggle.focus();
      await page.keyboard.press("Enter");
      await expect(msToggle).toHaveAttribute("aria-pressed", "true");
      await expect(page.locator('[data-saved-service-match="true"]').first()).toBeVisible();

      const msActive = await auditContrastInScope(page, theme, "my-shows-active", [
        {
          label: "ms.toggle-active-text",
          selector: '[data-testid="my-shows-my-services-toggle"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "ms.toggle-active-border",
          selector: '[data-testid="my-shows-my-services-toggle"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "ms.card-match-text",
          selector: '[data-saved-service-match="true"] span.font-medium',
          mode: "text",
          required: 4.5,
        },
        {
          label: "ms.card-match-border",
          selector: '[data-saved-service-match="true"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "ms.card-your-service-pill",
          selector: '[data-saved-service-match="true"] span',
          textContains: "Your service",
          mode: "text",
          required: 4.5,
        },
      ]);
      console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(msActive)}`);
      expect(msActive.missingSelectors).toEqual([]);
      expect(msActive.measurements.filter((m) => !m.pass)).toEqual([]);

      await msToggle.focus();
      await page.keyboard.press("Space");
      await expect(msToggle).toHaveAttribute("aria-pressed", "false");

      // 5. Calendar — inactive/active toggle, focus ring, keyboard Enter/Space
      await page.goto("/calendar");
      const calToggle = page.getByTestId("calendar-my-services-toggle");
      await expect(calToggle).toBeVisible();
      const calInactive = await auditContrastInScope(page, theme, "calendar-inactive", [
        {
          label: "cal.toggle-inactive-text",
          selector: '[data-testid="calendar-my-services-toggle"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "cal.toggle-inactive-border",
          selector: '[data-testid="calendar-my-services-toggle"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "cal.toggle-focus-ring",
          selector: '[data-testid="calendar-my-services-toggle"]',
          mode: "focus",
          required: 3.0,
        },
      ]);
      console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(calInactive)}`);
      expect(calInactive.missingSelectors).toEqual([]);
      expect(calInactive.measurements.filter((m) => !m.pass)).toEqual([]);

      await calToggle.focus();
      await page.keyboard.press("Enter");
      await expect(calToggle).toHaveAttribute("aria-pressed", "true");

      const calActive = await auditContrastInScope(page, theme, "calendar-active", [
        {
          label: "cal.toggle-active-text",
          selector: '[data-testid="calendar-my-services-toggle"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "cal.toggle-active-border",
          selector: '[data-testid="calendar-my-services-toggle"]',
          mode: "border",
          required: 3.0,
        },
      ]);
      console.log(`PROD018_CONTRAST_REPORT ${JSON.stringify(calActive)}`);
      expect(calActive.missingSelectors).toEqual([]);
      expect(calActive.measurements.filter((m) => !m.pass)).toEqual([]);

      await calToggle.focus();
      await page.keyboard.press("Space");
      await expect(calToggle).toHaveAttribute("aria-pressed", "false");
    }
  });

  test("Deterministic Sunday column responsive audit (390px, 768px, 1280px) in EN & TR with Scheduled and long status badges", async ({
    page,
  }) => {
    const state: { language: "en" | "tr" } = { language: "en" };
    const profile = () => ({
      id: "prod018-sunday-user",
      email: "prod018.sunday@example.com",
      displayName: "Sunday Responsive Auditor",
      createdAt: "2026-12-01T10:00:00Z",
      preferences: {
        language: state.language,
        timeZone: "UTC",
        defaultCountryCode: "US",
        theme: "dark",
        quietHoursEnabled: false,
        quietHoursStart: "22:00",
        quietHoursEnd: "08:00",
      },
      regions: [{ countryCode: "US", isPrimary: true }],
    });

    await page.addInitScript(() => {
      if (!localStorage.getItem("ea_lang")) {
        localStorage.setItem("ea_lang", "en");
      }
      if (!localStorage.getItem("ea_theme")) {
        localStorage.setItem("ea_theme", "dark");
      }
    });

    await page.route("**/api/**", async (route) => {
      const req = route.request();
      const url = new URL(req.url());
      const path = url.pathname;
      const method = req.method();

      if (path === "/api/auth/refresh" && method === "POST") {
        const p = profile();
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            accessToken: "prod018-sunday-token",
            expiresAt: "2099-01-01T00:00:00Z",
            user: { id: p.id, email: p.email, displayName: p.displayName, createdAt: p.createdAt },
          }),
        });
      }

      if (path === "/api/users/me" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify(profile()),
        });
      }

      if (path === "/api/users/me/preferences" && method === "PUT") {
        const body = req.postDataJSON() as { language?: "en" | "tr" };
        if (body.language === "en" || body.language === "tr") {
          state.language = body.language;
        }
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify(profile()),
        });
      }

      if (path === "/api/users/me/streaming-services" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            items: [
              {
                platformKey: "tmdb:8",
                streamingPlatformId: "plat-netflix",
                tmdbProviderId: 8,
                displayName: "Netflix",
                logoPath: null,
                websiteUrl: null,
                createdAt: "2026-12-01T10:00:00Z",
              },
              {
                platformKey: "tmdb:15",
                streamingPlatformId: "plat-hulu",
                tmdbProviderId: 15,
                displayName: "Hulu",
                logoPath: null,
                websiteUrl: null,
                createdAt: "2026-12-01T10:00:00Z",
              },
            ],
          }),
        });
      }

      if (path === "/api/regions" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify([
            { code: "US", name: "United States" },
            { code: "TR", name: "Türkiye" },
          ]),
        });
      }

      if (path === "/api/platforms" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify([
            { id: "plat-netflix", name: "Netflix", logoUrl: null, websiteUrl: null, tmdbProviderId: 8 },
            { id: "plat-hulu", name: "Hulu", logoUrl: null, websiteUrl: null, tmdbProviderId: 15 },
          ]),
        });
      }

      if (path === "/api/notifications/unread-count" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ count: 0 }),
        });
      }

      if (path === "/api/notifications/preferences" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            enabled: true,
            channels: ["in_app"],
            airedNotificationsEnabled: true,
            releaseChangeNotificationsEnabled: true,
            quietHoursEnabled: false,
            quietHoursStart: "22:00",
            quietHoursEnd: "08:00",
          }),
        });
      }

      if (path === "/api/notifications/devices" && method === "GET") {
        return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify([]) });
      }

      if (path === "/api/notifications/push/config" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ enabled: false, publicKey: null }),
        });
      }

      if (path === "/api/notifications/email/config" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            enabled: false,
            configured: false,
            configurationStatus: "not_configured",
            canDeliver: false,
            availabilityReason: "not_configured",
            cooldownUntil: null,
            requireVerifiedEmail: false,
            emailConfirmed: false,
            unsubscribedAt: null,
            deliverySuppressedAt: null,
            deliverySuppressionReason: null,
            failureCount: 0,
            lastDeliveredAt: null,
          }),
        });
      }

      if (path === "/api/notifications/rules" && method === "GET") {
        return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify([]) });
      }

      if (path === "/api/auth/sessions" && method === "GET") {
        return route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify([]) });
      }

      if (path === "/api/calendar/feed" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ configured: false, createdAt: null, lastAccessedAt: null }),
        });
      }

      if (path === "/api/platforms/discover" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({ countryCode: "US", source: "catalog", items: [], providers: [] }),
        });
      }

      if (path === "/api/calendar" && method === "GET") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            country: "US",
            timeZone: "UTC",
            from: url.searchParams.get("from") ?? "2026-12-28",
            to: url.searchParams.get("to") ?? "2027-01-31",
            items: [
              {
                releaseId: "rel-sun-sched",
                episodeId: "ep-sun-sched",
                showId: "show-sun-sched",
                showTitle: "Fixture Chronicles",
                showType: "tv",
                posterUrl: null,
                seasonNumber: 1,
                episodeNumber: 2,
                episodeName: "Sunday Signal",
                scheduledAtUtc: "2027-01-03T18:00:00Z",
                isTimeKnown: true,
                countryCode: "US",
                isRegionalMatch: true,
                status: "scheduled",
                confidence: "high",
                source: "tvmaze",
                network: "Netflix",
                platform: null,
                isFollowed: true,
                isWatched: false,
                lastVerifiedAt: "2027-01-01T12:00:00Z",
                isDemo: false,
              },
              {
                releaseId: "rel-sun-aired",
                episodeId: "ep-sun-aired",
                showId: "show-sun-aired",
                showTitle: "The Extraordinary Chronicles Extended",
                showType: "anime",
                posterUrl: null,
                seasonNumber: 1,
                episodeNumber: 7,
                episodeName: "Verified Finale",
                scheduledAtUtc: "2027-01-10T21:00:00Z",
                isTimeKnown: true,
                countryCode: "US",
                isRegionalMatch: true,
                status: "aired_confirmed",
                confidence: "high",
                source: "anilist",
                network: "Hulu",
                platform: null,
                isFollowed: true,
                isWatched: true,
                lastVerifiedAt: "2027-01-10T22:00:00Z",
                isDemo: false,
              },
            ],
          }),
        });
      }

      return route.fulfill({
        status: 404,
        contentType: "application/json",
        body: JSON.stringify({ error: "unmocked", path }),
      });
    });

    const viewports = [
      { width: 390, height: 844, label: "390x844" },
      { width: 768, height: 1024, label: "768x1024" },
      { width: 1280, height: 800, label: "1280x800" },
    ];
    const expectedLabelsByLang = {
      en: { scheduled: "Scheduled", aired_confirmed: "Aired (Verified)" },
      tr: { scheduled: "Planlandı", aired_confirmed: "Yayınlandı (Doğrulandı)" },
    } as const;
    const sundayCases = [
      { dateKey: "2027-01-03", status: "scheduled" as const },
      { dateKey: "2027-01-10", status: "aired_confirmed" as const },
    ];

    for (const lang of ["en", "tr"] as const) {
      await setLanguageViaSettings(page, lang);
      const expectedLabels = expectedLabelsByLang[lang];

      for (const vp of viewports) {
        await page.setViewportSize({ width: vp.width, height: vp.height });
        await page.goto("/calendar?date=2027-01-03&myServices=1");
        await expect(page.locator("html")).toHaveAttribute("lang", lang);
        await expect(page.getByRole("grid")).toBeVisible();
        await expect(page.locator('[data-date="2027-01-03"] a')).toBeVisible();
        await expect(page.locator('[data-date="2027-01-10"] a')).toBeVisible();
        await waitForStylesSettled(page);

        const audit = await page.evaluate(
          ({ cases, labels, width }) => {
            const scrollWidth = document.documentElement.scrollWidth;
            const clientWidth = document.documentElement.clientWidth;
            const main = document.querySelector<HTMLElement>("main");
            const nestedInteractive = main ? main.querySelectorAll("a button, button a").length : -1;
            const controls = main
              ? Array.from(main.querySelectorAll<HTMLElement>("button, select, input, a[href]")).filter(
                  (el) => {
                    const r = el.getBoundingClientRect();
                    return r.width > 0 && r.height > 0;
                  },
                )
              : [];
            const outOfViewport: string[] = [];
            const overlaps: Array<[string, string]> = [];
            for (let i = 0; i < controls.length; i++) {
              const r1 = controls[i].getBoundingClientRect();
              const l1 =
                controls[i].getAttribute("aria-label") ??
                controls[i].textContent?.trim() ??
                controls[i].tagName;
              if (r1.right > clientWidth + 1 || r1.left < -1) {
                outOfViewport.push(`${l1} (right=${r1.right.toFixed(1)})`);
              }
              for (let j = i + 1; j < controls.length; j++) {
                const r2 = controls[j].getBoundingClientRect();
                const ox = Math.min(r1.right, r2.right) - Math.max(r1.left, r2.left);
                const oy = Math.min(r1.bottom, r2.bottom) - Math.max(r1.top, r2.top);
                if (ox > 2 && oy > 2) {
                  const l2 =
                    controls[j].getAttribute("aria-label") ??
                    controls[j].textContent?.trim() ??
                    controls[j].tagName;
                  overlaps.push([l1, l2]);
                }
              }
            }

            const cells = cases.map(({ dateKey, status }) => {
              const cell = document.querySelector<HTMLElement>(`[data-date="${dateKey}"]`);
              const chip = cell?.querySelector<HTMLElement>("a");
              const timeEl = chip?.querySelector<HTMLElement>("span.hidden.sm\\:inline");
              const badge = chip?.querySelector<HTMLElement>(`[data-status="${status}"]`);
              const badgeTextEl = badge?.querySelector<HTMLElement>("span");
              const cellRect = cell?.getBoundingClientRect();
              const chipRect = chip?.getBoundingClientRect();
              const timeRect = timeEl?.getBoundingClientRect();
              const badgeRect = badge?.getBoundingClientRect();
              const badgeTextRect = badgeTextEl?.getBoundingClientRect();
              const expectedText = labels[status];
              return {
                dateKey,
                status,
                hasCell: Boolean(cell),
                hasChip: Boolean(chip),
                chipRightOk:
                  Boolean(cellRect && chipRect) &&
                  chipRect!.right <= cellRect!.right + 1 &&
                  chipRect!.right <= clientWidth + 1,
                chipAriaHasStatus: (chip?.getAttribute("aria-label") ?? "").includes(expectedText),
                timeVisible: Boolean(timeRect && timeRect.width > 0 && timeRect.height > 0),
                timeRightOk:
                  !timeRect ||
                  timeRect.width === 0 ||
                  (Boolean(cellRect) &&
                    timeRect.right <= cellRect!.right + 1 &&
                    timeRect.right <= clientWidth + 1),
                badgeVisible: Boolean(badgeRect && badgeRect.width > 0 && badgeRect.height > 0),
                badgeRightOk:
                  !badgeRect ||
                  badgeRect.width === 0 ||
                  (Boolean(cellRect) &&
                    badgeRect.right <= cellRect!.right + 1 &&
                    badgeRect.right <= clientWidth + 1),
                badgeTitle: badge?.getAttribute("title") ?? null,
                badgeText: badgeTextEl?.textContent?.trim() ?? null,
                badgeLabelVisiblyRendered: Boolean(
                  badgeTextRect && badgeTextRect.width > 1 && badgeTextRect.height > 1,
                ),
                expectedText,
                width,
              };
            });

            return {
              scrollWidth,
              clientWidth,
              nestedInteractive,
              outOfViewport,
              overlaps,
              cells,
            };
          },
          { cases: sundayCases, labels: expectedLabels, width: vp.width },
        );

        expect(
          audit.scrollWidth,
          `Sunday calendar overflow at ${lang} ${vp.label} (scrollWidth=${audit.scrollWidth}, clientWidth=${audit.clientWidth})`,
        ).toBeLessThanOrEqual(audit.clientWidth);
        expect(audit.nestedInteractive, `nested interactive at ${lang} ${vp.label}`).toBe(0);
        expect(audit.outOfViewport, `out of viewport at ${lang} ${vp.label}`).toEqual([]);
        expect(audit.overlaps, `overlaps at ${lang} ${vp.label}`).toEqual([]);

        for (const c of audit.cells) {
          expect(c.hasCell, `missing Sunday cell ${c.dateKey}`).toBe(true);
          expect(c.hasChip, `missing chip in ${c.dateKey}`).toBe(true);
          expect(c.chipRightOk, `chip overflow in ${c.dateKey} at ${lang} ${vp.label}`).toBe(true);
          expect(
            c.chipAriaHasStatus,
            `chip aria-label missing "${c.expectedText}" in ${c.dateKey} (${lang})`,
          ).toBe(true);

          if (vp.width >= 768) {
            expect(c.timeVisible, `time hidden in ${c.dateKey} at ${lang} ${vp.label}`).toBe(true);
            expect(c.timeRightOk, `time overflow in ${c.dateKey} at ${lang} ${vp.label}`).toBe(true);
            expect(c.badgeVisible, `status badge hidden in ${c.dateKey} at ${lang} ${vp.label}`).toBe(true);
            expect(c.badgeRightOk, `status badge overflow in ${c.dateKey} at ${lang} ${vp.label}`).toBe(true);
            expect(c.badgeTitle, `badge title mismatch in ${c.dateKey} (${lang})`).toBe(c.expectedText);
            expect(c.badgeText, `badge accessible text mismatch in ${c.dateKey} (${lang})`).toBe(
              c.expectedText,
            );
          }

          if (vp.width >= 1280) {
            expect(
              c.badgeLabelVisiblyRendered,
              `desktop badge label should be visible in ${c.dateKey} at ${lang} ${vp.label}`,
            ).toBe(true);
          }
        }

        if (vp.width === 390) {
          const targetViolations = await page.evaluate(() => {
            const root = document.querySelector<HTMLElement>("main section[aria-label]");
            if (!root) return [{ label: "MISSING_ROOT" }];
            const targets = Array.from(root.querySelectorAll<HTMLElement>("button, select, input, a[href]"))
              .map((el) => ({ el, r: el.getBoundingClientRect() }))
              .filter(({ r }) => r.width > 0 && r.height > 0);
            const distToRect = (cx: number, cy: number, rect: DOMRect) => {
              const dx = Math.max(rect.left - cx, 0, cx - rect.right);
              const dy = Math.max(rect.top - cy, 0, cy - rect.bottom);
              return Math.hypot(dx, dy);
            };
            const violations: Array<{ label: string; width: number; height: number }> = [];
            for (const { el, r } of targets) {
              const below24 = r.width < 24 || r.height < 24;
              if (!below24) continue;
              const cx = r.left + r.width / 2;
              const cy = r.top + r.height / 2;
              let spacingPass = true;
              for (const other of targets) {
                if (other.el === el) continue;
                const dRect = distToRect(cx, cy, other.r);
                const ocx = other.r.left + other.r.width / 2;
                const ocy = other.r.top + other.r.height / 2;
                const dCenter = Math.hypot(cx - ocx, cy - ocy);
                const otherBelow24 = other.r.width < 24 || other.r.height < 24;
                if (dRect < 12 || (otherBelow24 && dCenter < 24)) {
                  spacingPass = false;
                }
              }
              if (!spacingPass) {
                violations.push({
                  label: el.getAttribute("aria-label") ?? el.textContent?.trim() ?? el.tagName,
                  width: Number(r.width.toFixed(1)),
                  height: Number(r.height.toFixed(1)),
                });
              }
            }
            return violations;
          });
          expect(targetViolations, `WCAG 2.2 SC 2.5.8 target-size violations at ${lang} ${vp.label}`).toEqual(
            [],
          );
        }
      }
    }
  });
});
