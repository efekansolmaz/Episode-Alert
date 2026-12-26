import { expect, test, type Page } from "@playwright/test";
import type { DiscoverPlatformDto, UserStreamingServiceDto } from "@episodealert/shared-types";

const STREAMING_REGION_HEADING = /streaming availability|yayın platformları/i;
const STREAMING_IN_LABEL = /streaming in|yayın bölgesi/i;
const AVAILABILITY_GROUP = /filter by availability type|erişim türüne göre filtrele/i;
const PLATFORMS_GROUP = /filter by streaming platform|yayın platformuna göre filtrele/i;
const POPULAR_TV_HEADING = /popular tv series|popüler diziler/i;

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

async function registerFreshUser(
  page: Page,
  displayName: string,
): Promise<{ email: string; password: string }> {
  const email = `e2e_prod017_${Date.now()}_${Math.random().toString(36).slice(2, 7)}@example.com`;
  const password = "SecurePassword123";

  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill(displayName);
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");
  return { email, password };
}

async function signOut(page: Page) {
  await page
    .getByRole("button", { name: /sign out|çıkış yap/i })
    .first()
    .click();
  await expect(page).toHaveURL(/\/(?:login)?$/);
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
    // Enter keyboard focus modality so subsequent programmatic focus triggers :focus-visible in Chromium.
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
        const ringMatch = st.boxShadow.match(/(?:rgba?|oklch|lab|lch|color)\([^)]+\)/);
        const hasOutline = st.outlineStyle !== "none" && parseFloat(st.outlineWidth) > 0;
        const rawColor =
          isFocusVisible && hasOutline ? st.outlineColor : isFocusVisible ? ringMatch?.[0] : undefined;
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

test.describe("PROD-017 T4 — My Streaming Services E2E, Mobile Responsiveness & WCAG 2.2 AA Audit", () => {
  test("Real full-stack journey: empty CTA, save/remove, reload & re-login, flatrate vs Buy, deactivate restore, US->TR re-intersection, deep link/back/forward", async ({
    page,
  }) => {
    test.slow();

    const { email, password } = await registerFreshUser(page, "E2E PROD017 S1");

    // Record any stale regional provider requests sent for TR or US
    const stalePopularRequests: string[] = [];
    page.on("request", (req) => {
      if (req.method() !== "GET" || !req.url().includes("/api/shows/popular")) return;
      const params = new URL(req.url()).searchParams;
      const region = params.get("watchRegion");
      const platforms = (params.get("platforms") ?? "").split(",");
      if (region === "TR" && platforms.includes("tmdb:15")) {
        stalePopularRequests.push(req.url());
      }
      if (region === "US" && platforms.includes("tmdb:341")) {
        stalePopularRequests.push(req.url());
      }
    });

    // 1. Discover with 0 saved services shows prompt + Settings CTA (no misleading My Services (0) button)
    await page.goto("/discover");
    const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
    await expect(filterBar).toBeVisible();
    const manageCta = filterBar.getByRole("link", {
      name: /manage streaming services|yayın servislerini yönet/i,
    });
    await expect(manageCta).toBeVisible();
    await expect(manageCta).toHaveAttribute("href", "/settings#streaming-services");
    await expect(filterBar.getByRole("button", { name: /my services \(|servislerim \(/i })).toHaveCount(0);

    // 2. Reduced-motion navigation via Settings CTA to #streaming-services
    await page.emulateMedia({ reducedMotion: "reduce" });
    await manageCta.click();
    await expect(page).toHaveURL(/\/settings#streaming-services$/);
    const settingsCard = page.locator("#streaming-services");
    await expect(settingsCard).toBeVisible();

    // 3. Save Netflix, Hulu, Disney+ via real backend PUT -> reload persistence -> remove Disney+ -> save
    const settingsGroup = settingsCard.getByRole("group", {
      name: /select streaming services available in|yayın servislerini seç/i,
    });
    await expect(settingsGroup.getByRole("button", { name: "Netflix", exact: true })).toBeVisible();
    await settingsGroup.getByRole("button", { name: "Netflix", exact: true }).click();
    await settingsGroup.getByRole("button", { name: "Hulu", exact: true }).click();
    await settingsGroup.getByRole("button", { name: "Disney+", exact: true }).click();
    await expect(settingsCard.getByText("3 / 30")).toBeVisible();

    const [saveRes1] = await Promise.all([
      page.waitForResponse(
        (r) => r.url().includes("/api/users/me/streaming-services") && r.request().method() === "PUT",
      ),
      settingsCard.getByRole("button", { name: /save services|servisleri kaydet/i }).click(),
    ]);
    expect(saveRes1.status()).toBe(200);
    await expect(
      settingsCard.getByText(/streaming services saved|yayın servisleri kaydedildi/i),
    ).toBeVisible();

    await page.reload();
    await expect(settingsCard.getByText("3 / 30")).toBeVisible();
    await settingsCard.getByRole("button", { name: /remove disney\+|disney\+ servisini kaldır/i }).click();
    await expect(settingsCard.getByText("2 / 30")).toBeVisible();
    const [saveRes2] = await Promise.all([
      page.waitForResponse(
        (r) => r.url().includes("/api/users/me/streaming-services") && r.request().method() === "PUT",
      ),
      settingsCard.getByRole("button", { name: /save services|servisleri kaydet/i }).click(),
    ]);
    expect(saveRes2.status()).toBe(200);
    await expect(settingsCard.getByText("2 / 30")).toBeVisible();

    // 4. Sign out and re-login -> verify persistence and NO automatic activation on Discover
    await signOut(page);
    await page.goto("/login");
    await page.getByLabel(/email/i).fill(email);
    await page.getByLabel(/^password|^şifre/i).fill(password);
    await page.getByRole("button", { name: /sign in|giriş yap/i }).click();
    await expect(page).toHaveURL("/");

    await page.goto("/discover");
    const myServicesBtn = filterBar.getByRole("button", {
      name: /filter by my services \(2|servislerime göre filtrele/i,
    });
    await expect(myServicesBtn).toBeVisible();
    await expect(myServicesBtn).toHaveAttribute("aria-pressed", "false");
    expect(new URL(page.url()).searchParams.has("platforms")).toBe(false);

    // 5. Select manual Disney+, activate My Services (default flatrate excludes US Disney+ Buy Fixture Outpost)
    const platformsGroup = filterBar.getByRole("group", { name: PLATFORMS_GROUP });
    const popularTvSection = page.locator("section", {
      has: page.getByRole("heading", { level: 2, name: POPULAR_TV_HEADING }),
    });

    await platformsGroup.getByRole("button", { name: "Disney+", exact: true }).click();
    await expect.poll(() => new URL(page.url()).searchParams.get("platforms")).toBe("tmdb:337");

    await myServicesBtn.click();
    await expect(myServicesBtn).toHaveAttribute("aria-pressed", "true");
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("platforms")}|${p.get("availability")}`;
      })
      .toBe("tmdb:15,tmdb:8|flatrate");
    await expect(
      popularTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" }),
    ).toBeVisible();
    await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Horizon" })).toBeVisible();
    await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toHaveCount(0);

    // 6. Deactivate restores previous manual selection (Disney+) and clears auto-applied flatrate
    await myServicesBtn.click();
    await expect(myServicesBtn).toHaveAttribute("aria-pressed", "false");
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("platforms")}|${p.get("availability") ?? ""}`;
      })
      .toBe("tmdb:337|");

    // 7. Manual Buy availability is preserved across activation/deactivation
    await filterBar
      .getByRole("button", { name: /clear streaming filters|platform filtrelerini temizle/i })
      .click();
    const availGroup = filterBar.getByRole("group", { name: AVAILABILITY_GROUP });
    await availGroup.getByRole("button", { name: /^buy$|^satın al$/i }).click();
    await expect.poll(() => new URL(page.url()).searchParams.get("availability")).toBe("buy");

    await myServicesBtn.click();
    await expect(myServicesBtn).toHaveAttribute("aria-pressed", "true");
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("platforms")}|${p.get("availability")}`;
      })
      .toBe("tmdb:15,tmdb:8|buy");

    await myServicesBtn.click();
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("platforms") ?? ""}|${p.get("availability")}`;
      })
      .toBe("|buy");

    // 8. Region switch US -> TR re-intersects (Netflix kept, Hulu excluded) with zero stale requests
    await filterBar
      .getByRole("button", { name: /clear streaming filters|platform filtrelerini temizle/i })
      .click();
    await myServicesBtn.click();
    await expect.poll(() => new URL(page.url()).searchParams.get("platforms")).toBe("tmdb:15,tmdb:8");

    await filterBar.getByLabel(STREAMING_IN_LABEL).selectOption("TR");
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("watchRegion")}|${p.get("platforms")}|${p.get("availability")}`;
      })
      .toBe("TR|tmdb:8|flatrate");
    const trMyServicesBtn = filterBar.getByRole("button", {
      name: /filter by my services \(1|servislerime göre filtrele/i,
    });
    await expect(trMyServicesBtn).toHaveAttribute("aria-pressed", "true");
    await expect(filterBar.getByText(/using 1 of 2 saved services available in/i)).toBeVisible();
    expect(stalePopularRequests).toEqual([]);

    // 9. Deep-link reload & browser Back/Forward
    await page.reload();
    await expect(filterBar.getByLabel(STREAMING_IN_LABEL)).toHaveValue("TR");
    await expect(trMyServicesBtn).toHaveAttribute("aria-pressed", "true");

    await popularTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" }).click();
    await expect(page).toHaveURL(/\/shows\/[0-9a-f-]+\?country=TR$/i);
    await page.goBack();
    await expect(page).toHaveURL(/\/discover\?/);
    await expect(trMyServicesBtn).toHaveAttribute("aria-pressed", "true");
    await page.goForward();
    await expect(page).toHaveURL(/\/shows\/[0-9a-f-]+\?country=TR$/i);

    // 10. Global saved list preserved in Settings (Hulu was NOT deleted by switching to TR)
    await page.goto("/settings#streaming-services");
    await expect(settingsCard.getByText("2 / 30")).toBeVisible();
    await expect(settingsCard.locator("ul").first().getByText("Hulu")).toBeVisible();
    await expect(settingsCard.locator("ul").first().getByText("Netflix")).toBeVisible();
  });

  test("Real full-stack account switching: User A saved services never leak to User B", async ({ page }) => {
    await registerFreshUser(page, "E2E PROD017 UserA");

    await page.goto("/settings#streaming-services");
    const settingsCard = page.locator("#streaming-services");
    const settingsGroup = settingsCard.getByRole("group", {
      name: /select streaming services available in|yayın servislerini seç/i,
    });
    await settingsGroup.getByRole("button", { name: "Netflix", exact: true }).click();
    await settingsGroup.getByRole("button", { name: "Hulu", exact: true }).click();
    await Promise.all([
      page.waitForResponse(
        (r) =>
          r.url().includes("/api/users/me/streaming-services") &&
          r.request().method() === "PUT" &&
          r.status() === 200,
      ),
      settingsCard.getByRole("button", { name: /save services|servisleri kaydet/i }).click(),
    ]);

    await page.goto("/discover");
    const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
    await expect(filterBar.getByRole("button", { name: /filter by my services \(2/i })).toBeVisible();

    await signOut(page);
    await registerFreshUser(page, "E2E PROD017 UserB");

    await page.goto("/discover");
    await expect(filterBar.getByRole("link", { name: /manage streaming services/i })).toBeVisible();
    await expect(filterBar.getByRole("button", { name: /my services \(/i })).toHaveCount(0);
  });

  test("Route-augmented catalog + real backend PUT/GET: Amazon Prime Video regional equivalence (tmdb:119 <-> tmdb:9)", async ({
    page,
  }) => {
    await registerFreshUser(page, "E2E PROD017 Prime");

    const stalePrimeRequests: string[] = [];
    page.on("request", (req) => {
      if (req.method() !== "GET" || !req.url().includes("/api/shows/popular")) return;
      const params = new URL(req.url()).searchParams;
      const region = params.get("watchRegion");
      const platforms = (params.get("platforms") ?? "").split(",");
      if (region === "US" && platforms.includes("tmdb:119")) stalePrimeRequests.push(req.url());
      if (region === "TR" && platforms.includes("tmdb:9")) stalePrimeRequests.push(req.url());
    });

    // Augment ONLY GET /api/platforms/discover to surface Amazon Prime (tmdb:9 US / tmdb:119 TR).
    // Backend GET/PUT /api/users/me/streaming-services and /api/shows/popular remain 100% real.
    await page.route("**/api/platforms/discover*", async (route) => {
      const url = new URL(route.request().url());
      const country = (url.searchParams.get("country") ?? "US").toUpperCase();
      const response = await route.fetch();
      const body = (await response.json()) as {
        countryCode: string;
        source: string;
        items: DiscoverPlatformDto[];
        providers: unknown[];
      };
      const primeEntry: DiscoverPlatformDto =
        country === "TR"
          ? {
              key: "tmdb:119",
              id: null,
              tmdbProviderId: 119,
              name: "Amazon Prime Video",
              logoUrl: null,
              websiteUrl: "https://www.primevideo.com",
              displayPriority: 1,
            }
          : {
              key: "tmdb:9",
              id: null,
              tmdbProviderId: 9,
              name: "Amazon Prime Video",
              logoUrl: null,
              websiteUrl: "https://www.primevideo.com",
              displayPriority: 1,
            };
      if (!body.items.some((i) => i.key === primeEntry.key)) {
        body.items = [primeEntry, ...body.items];
      }
      await route.fulfill({ response, json: body });
    });

    // Save TR Amazon Prime Video (tmdb:119) via real PUT endpoint (validated against PostgreSQL seeded row)
    await page.goto("/settings#streaming-services");
    const settingsCard = page.locator("#streaming-services");
    await settingsCard.locator("select").first().selectOption("TR");
    const trGroup = settingsCard.getByRole("group", { name: /select streaming services available in/i });
    await trGroup.getByRole("button", { name: "Amazon Prime Video", exact: true }).click();
    const [putRes] = await Promise.all([
      page.waitForResponse(
        (r) => r.url().includes("/api/users/me/streaming-services") && r.request().method() === "PUT",
      ),
      settingsCard.getByRole("button", { name: /save services/i }).click(),
    ]);
    expect(putRes.status()).toBe(200);
    const savedPayload = (await putRes.json()) as { items: UserStreamingServiceDto[] };
    expect(savedPayload.items.map((i) => i.platformKey)).toEqual(["tmdb:119"]);

    // In Discover (US), real saved tmdb:119 bridges cleanly to US tmdb:9
    await page.goto("/discover");
    const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
    const primeToggleUs = filterBar.getByRole("button", { name: /filter by my services \(1/i });
    await primeToggleUs.click();
    await expect(primeToggleUs).toHaveAttribute("aria-pressed", "true");
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("platforms")}|${p.get("availability")}`;
      })
      .toBe("tmdb:9|flatrate");

    // Switching US -> TR bridges back to tmdb:119 with zero stale tmdb:9 requests
    await filterBar.getByLabel(STREAMING_IN_LABEL).selectOption("TR");
    await expect
      .poll(() => {
        const p = new URL(page.url()).searchParams;
        return `${p.get("watchRegion")}|${p.get("platforms")}|${p.get("availability")}`;
      })
      .toBe("TR|tmdb:119|flatrate");
    expect(stalePrimeRequests).toEqual([]);
  });

  test("Route-augmented UI edge cases: loading/error/retry, zero regional matches, and >10 deterministic displayPriority cap", async ({
    page,
  }) => {
    await registerFreshUser(page, "E2E PROD017 Edge");

    // 4A. Loading -> Error -> Retry (manual platform chips stay interactive)
    let savedMode: "error" | "zero-match" | "twelve" = "error";
    await page.route("**/api/users/me/streaming-services", async (route) => {
      if (savedMode === "error") {
        await new Promise((r) => setTimeout(r, 400));
        return route.fulfill({
          status: 500,
          contentType: "application/json",
          body: JSON.stringify({ title: "Internal Error" }),
        });
      }
      if (savedMode === "zero-match") {
        return route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            items: [
              {
                platformKey: "tmdb:341",
                streamingPlatformId: null,
                tmdbProviderId: 341,
                displayName: "BluTV",
                logoPath: null,
                websiteUrl: null,
                createdAt: "2026-12-25T18:00:00Z",
              },
            ],
          }),
        });
      }
      const items: UserStreamingServiceDto[] = Array.from({ length: 12 }, (_, idx) => {
        const id = 100 + idx;
        return {
          platformKey: `tmdb:${id}`,
          streamingPlatformId: null,
          tmdbProviderId: id,
          displayName: `Service ${id}`,
          logoPath: null,
          websiteUrl: null,
          createdAt: "2026-12-25T18:00:00Z",
        };
      });
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ items }),
      });
    });

    await page.goto("/discover");
    const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
    await expect(filterBar.getByText(/loading your saved streaming services/i)).toBeVisible();
    const alert = filterBar.getByRole("alert");
    await expect(alert).toBeVisible();
    await expect(alert).toContainText(/could not load your saved streaming services/i);
    await expect(
      filterBar.getByRole("group", { name: PLATFORMS_GROUP }).getByRole("button", { name: "Netflix" }),
    ).toBeEnabled();

    // Retry recovers to zero-regional-match (BluTV saved, browsing US)
    savedMode = "zero-match";
    await alert.getByRole("button", { name: /retry/i }).click();
    await expect(
      filterBar.getByText(/none of your saved streaming services are available in/i),
    ).toBeVisible();
    await filterBar.getByRole("button", { name: /change region/i }).click();
    await expect(filterBar.getByLabel(STREAMING_IN_LABEL)).toBeFocused();
    await expect(filterBar.getByRole("link", { name: /manage streaming services/i })).toHaveAttribute(
      "href",
      "/settings#streaming-services",
    );

    // 4B. >10 matching services (12 matched, reversed displayPriority so 111 is #1 and 100/101 excluded)
    savedMode = "twelve";
    await page.route("**/api/platforms/discover*", async (route) => {
      const country = (new URL(route.request().url()).searchParams.get("country") ?? "US").toUpperCase();
      const items: DiscoverPlatformDto[] = Array.from({ length: 12 }, (_, idx) => {
        const id = 100 + idx;
        return {
          key: `tmdb:${id}`,
          id: null,
          tmdbProviderId: id,
          name: `Service ${id}`,
          logoUrl: null,
          websiteUrl: null,
          displayPriority: 12 - idx,
        };
      });
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          countryCode: country,
          source: "tmdb",
          items,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      });
    });

    await page.goto("/discover");
    const twelveToggle = filterBar.getByRole("button", { name: /filter by my services \(12/i });
    await expect(twelveToggle).toBeVisible();
    await expect(twelveToggle).toContainText("My Services (12)");
    await twelveToggle.click();

    await expect
      .poll(() => new URL(page.url()).searchParams.get("platforms"))
      .toBe("tmdb:102,tmdb:103,tmdb:104,tmdb:105,tmdb:106,tmdb:107,tmdb:108,tmdb:109,tmdb:110,tmdb:111");
    await expect(filterBar.getByText(/applying top 10 of 12 matching services in/i)).toBeVisible();
  });

  test("Mobile responsiveness (360px, 390px, 640px 200% reflow, 1280px) in EN & TR + WCAG 2.2 SC 2.5.8 target-size audit", async ({
    page,
  }) => {
    test.slow();
    await registerFreshUser(page, "E2E PROD017 Mobile");

    await page.goto("/settings#streaming-services");
    const settingsCard = page.locator("#streaming-services");
    const settingsGroup = settingsCard.getByRole("group", {
      name: /select streaming services available in/i,
    });
    await settingsGroup.getByRole("button", { name: "Netflix", exact: true }).click();
    await settingsGroup.getByRole("button", { name: "Hulu", exact: true }).click();
    await Promise.all([
      page.waitForResponse(
        (r) =>
          r.url().includes("/api/users/me/streaming-services") &&
          r.request().method() === "PUT" &&
          r.status() === 200,
      ),
      settingsCard.getByRole("button", { name: /save services/i }).click(),
    ]);

    const viewports = [
      { width: 360, height: 800, label: "360x800" },
      { width: 390, height: 844, label: "390x844" },
      { width: 640, height: 800, label: "640x800-reflow" },
      { width: 1280, height: 800, label: "1280x800" },
    ];

    const mobileReport: unknown[] = [];
    const targetSizeReport: Array<{ surface: string; lang: string; entries: TargetSizeEntry[] }> = [];

    for (const lang of ["en", "tr"] as const) {
      await setLanguageViaSettings(page, lang);

      for (const vp of viewports) {
        await page.setViewportSize({ width: vp.width, height: vp.height });

        // Audit Settings #streaming-services (switch browse region to TR so out-of-region badge + notice render)
        await page.goto("/settings#streaming-services");
        await expect(settingsCard).toBeVisible();
        await settingsCard.locator("select").first().selectOption("TR");
        await waitForStylesSettled(page);

        const settingsMetrics = await page.evaluate(() => {
          const card = document.querySelector<HTMLElement>("#streaming-services");
          if (!card) return null;
          const docOverflow = document.documentElement.scrollWidth > document.documentElement.clientWidth;
          const nestedInteractive = card.querySelectorAll("a button, button a").length;
          const controls = Array.from(
            card.querySelectorAll<HTMLElement>("button, select, input, a[href]"),
          ).filter((el) => {
            const r = el.getBoundingClientRect();
            return r.width > 0 && r.height > 0;
          });
          const outOfViewport: string[] = [];
          const overlaps: Array<[string, string]> = [];
          for (let i = 0; i < controls.length; i++) {
            const r1 = controls[i].getBoundingClientRect();
            const l1 =
              controls[i].getAttribute("aria-label") ??
              controls[i].textContent?.trim() ??
              controls[i].tagName;
            if (r1.right > document.documentElement.clientWidth + 1 || r1.left < -1) {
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
            scrollWidth: document.documentElement.scrollWidth,
            clientWidth: document.documentElement.clientWidth,
            docOverflow,
            nestedInteractive,
            outOfViewport,
            overlaps,
          };
        });
        expect(settingsMetrics).not.toBeNull();
        mobileReport.push({ lang, vp: vp.label, surface: "settings", ...settingsMetrics });
        expect(settingsMetrics!.docOverflow, `Settings overflow at ${lang} ${vp.label}`).toBe(false);
        expect(settingsMetrics!.nestedInteractive).toBe(0);
        expect(settingsMetrics!.outOfViewport).toEqual([]);
        expect(settingsMetrics!.overlaps).toEqual([]);

        // Audit Discover filter bar with active partial-match notice in TR
        await page.goto("/discover?watchRegion=TR&platforms=tmdb:8&availability=flatrate");
        const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
        await expect(filterBar).toBeVisible();
        await waitForStylesSettled(page);

        const discoverMetrics = await page.evaluate(() => {
          const region =
            document
              .querySelector<HTMLElement>("[aria-labelledby]")
              ?.closest<HTMLElement>('div[role="region"]') ?? document.querySelector<HTMLElement>("main");
          if (!region) return null;
          const docOverflow = document.documentElement.scrollWidth > document.documentElement.clientWidth;
          const nestedInteractive = region.querySelectorAll("a button, button a").length;
          const controls = Array.from(
            region.querySelectorAll<HTMLElement>("button, select, input, a[href]"),
          ).filter((el) => {
            const r = el.getBoundingClientRect();
            return r.width > 0 && r.height > 0;
          });
          const outOfViewport: string[] = [];
          const overlaps: Array<[string, string]> = [];
          for (let i = 0; i < controls.length; i++) {
            const r1 = controls[i].getBoundingClientRect();
            const l1 =
              controls[i].getAttribute("aria-label") ??
              controls[i].textContent?.trim() ??
              controls[i].tagName;
            if (r1.right > document.documentElement.clientWidth + 1 || r1.left < -1) {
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
            scrollWidth: document.documentElement.scrollWidth,
            clientWidth: document.documentElement.clientWidth,
            docOverflow,
            nestedInteractive,
            outOfViewport,
            overlaps,
          };
        });
        expect(discoverMetrics).not.toBeNull();
        mobileReport.push({ lang, vp: vp.label, surface: "discover", ...discoverMetrics });
        expect(discoverMetrics!.docOverflow, `Discover overflow at ${lang} ${vp.label}`).toBe(false);
        expect(discoverMetrics!.nestedInteractive).toBe(0);
        expect(discoverMetrics!.outOfViewport).toEqual([]);
        expect(discoverMetrics!.overlaps).toEqual([]);

        // Measure WCAG 2.2 SC 2.5.8 target size + spacing exception once per lang at 390px
        if (vp.width === 390) {
          for (const [surfaceName, rootSel] of [
            ["settings", "#streaming-services"],
            ["discover", '[role="region"]'],
          ] as const) {
            if (surfaceName === "settings") {
              await page.goto("/settings#streaming-services");
              await expect(settingsCard).toBeVisible();
              await settingsCard.locator('input[type="search"]').fill("Net");
              await waitForStylesSettled(page);
            } else {
              await page.goto("/discover?watchRegion=TR&platforms=tmdb:8&availability=flatrate");
              await expect(filterBar).toBeVisible();
              await waitForStylesSettled(page);
            }

            const entries = await page.evaluate((sel) => {
              const root =
                sel === "#streaming-services"
                  ? document.querySelector<HTMLElement>(sel)
                  : Array.from(document.querySelectorAll<HTMLElement>(sel)).find((el) =>
                      /streaming availability|yayın platformları/i.test(el.textContent ?? ""),
                    );
              if (!root) return [];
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
                    // SC 2.5.8 spacing check: 24px diameter circle (radius 12) centered on target must not intersect another target or its 24px circle.
                    const dRect = distToRect(cx, cy, other.r);
                    const ocx = other.r.left + other.r.width / 2;
                    const ocy = other.r.top + other.r.height / 2;
                    const dCenter = Math.hypot(cx - ocx, cy - ocy);
                    if (minCenterDist === null || dCenter < minCenterDist)
                      minCenterDist = Number(dCenter.toFixed(1));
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
            }, rootSel);
            targetSizeReport.push({ surface: surfaceName, lang, entries });
          }
        }
      }
    }

    console.log(`MOBILE_AUDIT_REPORT ${JSON.stringify(mobileReport)}`);
    console.log(`TARGET_SIZE_REPORT ${JSON.stringify(targetSizeReport)}`);

    // Report genuine SC 2.5.8 violations if any exist
    const violations = targetSizeReport.flatMap((r) =>
      r.entries.filter((e) => e.violatesSc258).map((e) => ({ surface: r.surface, lang: r.lang, ...e })),
    );
    expect(
      violations,
      `WCAG 2.2 SC 2.5.8 target-size violations: ${JSON.stringify(violations, null, 2)}`,
    ).toEqual([]);
  });

  test("Computed-style WCAG 2.2 AA contrast & keyboard-only audit in light and dark themes", async ({
    page,
  }) => {
    test.slow();
    await registerFreshUser(page, "E2E PROD017 A11y");

    await page.goto("/settings#streaming-services");
    const settingsCard = page.locator("#streaming-services");
    const settingsGroup = settingsCard.getByRole("group", {
      name: /select streaming services available in/i,
    });
    await settingsGroup.getByRole("button", { name: "Netflix", exact: true }).click();
    await settingsGroup.getByRole("button", { name: "Hulu", exact: true }).click();
    await Promise.all([
      page.waitForResponse(
        (r) =>
          r.url().includes("/api/users/me/streaming-services") &&
          r.request().method() === "PUT" &&
          r.status() === 200,
      ),
      settingsCard.getByRole("button", { name: /save services/i }).click(),
    ]);

    for (const theme of ["light", "dark"] as const) {
      await setThemeViaSettings(page, theme);

      // 1. Settings #streaming-services (browse TR so unavailable badge + out-of-region notice render)
      await page.goto("/settings#streaming-services");
      await expect(settingsCard).toBeVisible();
      await settingsCard.locator("select").first().selectOption("TR");
      await expect(settingsCard.getByText(/unavailable in/i)).toBeVisible();

      const settingsReport = await auditContrastInScope(page, theme, "settings-streaming-services", [
        { label: "settings.heading", selector: "#streaming-services h2", mode: "text", required: 4.5 },
        {
          label: "settings.count-badge",
          selector: "#streaming-services span",
          textContains: "2 / 30",
          mode: "text",
          required: 4.5,
        },
        {
          label: "settings.unavailable-badge",
          selector: "#streaming-services span",
          textContains: "Unavailable in",
          mode: "text",
          required: 4.5,
        },
        {
          label: "settings.out-of-region-notice",
          selector: '#streaming-services [role="note"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "settings.inactive-chip-text",
          selector: '#streaming-services [role="group"] button[aria-pressed="false"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "settings.active-chip-text",
          selector: '#streaming-services [role="group"] button[aria-pressed="true"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "settings.active-chip-border",
          selector: '#streaming-services [role="group"] button[aria-pressed="true"]',
          mode: "border",
          required: 3.0,
        },
        {
          label: "settings.save-button-text",
          selector: "#streaming-services button",
          textContains: "Save services",
          mode: "text",
          required: 4.5,
        },
        {
          label: "settings.focus-ring",
          selector: '#streaming-services [role="group"] button[aria-pressed="false"]',
          mode: "focus",
          required: 3.0,
        },
      ]);
      console.log(`CONTRAST_REPORT ${JSON.stringify(settingsReport)}`);
      expect(settingsReport.missingSelectors, `Missing selectors in ${theme} settings`).toEqual([]);
      const settingsFailures = settingsReport.measurements.filter((m) => !m.pass);
      expect(
        settingsFailures,
        `Contrast failures in ${theme} settings: ${JSON.stringify(settingsFailures)}`,
      ).toEqual([]);

      // 2. Discover filter bar (inactive My Services first, then active partial-match in TR)
      await page.goto("/discover?watchRegion=TR");
      const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
      const toggle = filterBar.getByRole("button", { name: /filter by my services \(1/i });
      await expect(toggle).toBeVisible();

      const discoverInactiveReport = await auditContrastInScope(page, theme, "discover-inactive", [
        {
          label: "discover.my-services-inactive-text",
          selector: 'button[aria-pressed="false"]',
          textContains: "My Services",
          mode: "text",
          required: 4.5,
        },
        {
          label: "discover.my-services-inactive-border",
          selector: 'button[aria-pressed="false"]',
          textContains: "My Services",
          mode: "border",
          required: 3.0,
        },
        {
          label: "discover.manage-link",
          selector: 'a[href="/settings#streaming-services"]',
          mode: "text",
          required: 4.5,
        },
        {
          label: "discover.my-services-focus-ring",
          selector: "button",
          textContains: "My Services",
          mode: "focus",
          required: 3.0,
        },
      ]);
      console.log(`CONTRAST_REPORT ${JSON.stringify(discoverInactiveReport)}`);
      expect(
        discoverInactiveReport.missingSelectors,
        `Missing selectors in ${theme} discover-inactive`,
      ).toEqual([]);
      const inactiveFailures = discoverInactiveReport.measurements.filter((m) => !m.pass);
      expect(
        inactiveFailures,
        `Contrast failures in ${theme} discover-inactive: ${JSON.stringify(inactiveFailures)}`,
      ).toEqual([]);

      // Keyboard-only activation check (Enter & Space)
      await toggle.focus();
      await page.keyboard.press("Enter");
      await expect(toggle).toHaveAttribute("aria-pressed", "true");
      await expect(filterBar.getByText(/using 1 of 2 saved services available in/i)).toBeVisible();

      const discoverActiveReport = await auditContrastInScope(page, theme, "discover-active", [
        {
          label: "discover.my-services-active-text",
          selector: 'button[aria-pressed="true"]',
          textContains: "My Services",
          mode: "text",
          required: 4.5,
        },
        {
          label: "discover.partial-notice-text",
          selector: '[role="status"]',
          textContains: "Using 1 of 2",
          mode: "text",
          required: 4.5,
        },
      ]);
      console.log(`CONTRAST_REPORT ${JSON.stringify(discoverActiveReport)}`);
      expect(discoverActiveReport.missingSelectors, `Missing selectors in ${theme} discover-active`).toEqual(
        [],
      );
      const activeFailures = discoverActiveReport.measurements.filter((m) => !m.pass);
      expect(
        activeFailures,
        `Contrast failures in ${theme} discover-active: ${JSON.stringify(activeFailures)}`,
      ).toEqual([]);

      await toggle.focus();
      await page.keyboard.press("Space");
      await expect(toggle).toHaveAttribute("aria-pressed", "false");
    }
  });
});
