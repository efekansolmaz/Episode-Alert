import { expect, test, type Page } from "@playwright/test";

interface ContrastFailure {
  tag: string;
  text: string;
  ratio: number;
  required: number;
  color: string;
  background: string;
}

interface ContrastAuditResult {
  checkedCount: number;
  failures: ContrastFailure[];
}

async function auditComputedWcagContrast(page: Page): Promise<ContrastAuditResult> {
  // Wait for any 150ms transition-colors animations triggered by theme switches to settle completely.
  await page.evaluate(async () => {
    const waitSettled = async () => {
      await Promise.allSettled(document.getAnimations().map((a) => a.finished));
      await new Promise<void>((resolve) =>
        requestAnimationFrame(() => requestAnimationFrame(() => resolve())),
      );
    };
    await waitSettled();
    // Catch chained transitions that start on the next frame
    await waitSettled();
  });

  const result = await page.evaluate(() => {
    const canvas = document.createElement("canvas");
    canvas.width = 1;
    canvas.height = 1;
    const ctx = canvas.getContext("2d", { willReadFrequently: true });

    const parseCssColor = (raw: string): [number, number, number, number] | null => {
      if (!ctx || !raw || raw === "transparent" || raw === "none") return null;
      ctx.clearRect(0, 0, 1, 1);
      ctx.fillStyle = "rgba(0, 0, 0, 0)";
      ctx.fillStyle = raw;
      ctx.fillRect(0, 0, 1, 1);
      const data = ctx.getImageData(0, 0, 1, 1).data;
      return [data[0], data[1], data[2], data[3] / 255];
    };

    const srgbToLinear = (c: number): number => {
      const s = c / 255;
      return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
    };

    const luminance = (rgb: [number, number, number]): number =>
      0.2126 * srgbToLinear(rgb[0]) + 0.7152 * srgbToLinear(rgb[1]) + 0.0722 * srgbToLinear(rgb[2]);

    const ratio = (fg: [number, number, number], bg: [number, number, number]): number => {
      const l1 = luminance(fg);
      const l2 = luminance(bg);
      return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
    };

    const composite = (
      fg: [number, number, number, number],
      bg: [number, number, number],
    ): [number, number, number] => [
      fg[3] * fg[0] + (1 - fg[3]) * bg[0],
      fg[3] * fg[1] + (1 - fg[3]) * bg[1],
      fg[3] * fg[2] + (1 - fg[3]) * bg[2],
    ];

    const rootRgba = parseCssColor(getComputedStyle(document.body).backgroundColor) ?? [11, 13, 18, 1];
    const baseBg: [number, number, number] = [rootRgba[0], rootRgba[1], rootRgba[2]];

    const extractGradientColors = (bgImage: string): [number, number, number, number][] => {
      if (!bgImage || !bgImage.includes("gradient")) return [];
      const fnStartRegex = /(?:color-mix|oklch|oklab|lch|lab|hwb|color|rgba?|hsla?)\(/gi;
      const matches: string[] = [];
      let m: RegExpExecArray | null;
      while ((m = fnStartRegex.exec(bgImage)) !== null) {
        let depth = 0;
        let end = m.index;
        for (let i = m.index + m[0].length - 1; i < bgImage.length; i++) {
          if (bgImage[i] === "(") depth++;
          else if (bgImage[i] === ")") {
            depth--;
            if (depth === 0) {
              end = i + 1;
              break;
            }
          }
        }
        if (end > m.index) {
          matches.push(bgImage.slice(m.index, end));
          fnStartRegex.lastIndex = end;
        }
      }
      return matches
        .map((token) => parseCssColor(token))
        .filter((c): c is [number, number, number, number] => c !== null && c[3] > 0.05);
    };

    const resolveEffectiveBgs = (el: HTMLElement, skipSelfGradient: boolean): [number, number, number][] => {
      const chain: Array<{ colors: [number, number, number, number][]; opaque: boolean }> = [];
      let cur: HTMLElement | null = el;
      while (cur) {
        const curStyle = getComputedStyle(cur);
        const bg = parseCssColor(curStyle.backgroundColor);
        const gradStops =
          cur === el && skipSelfGradient ? [] : extractGradientColors(curStyle.backgroundImage);
        if (gradStops.length > 0) {
          const allOpaque = gradStops.every((c) => c[3] >= 0.999);
          chain.unshift({ colors: gradStops, opaque: allOpaque });
          if (allOpaque) break;
        } else if (bg && bg[3] > 0) {
          chain.unshift({ colors: [bg], opaque: bg[3] >= 0.999 });
          if (bg[3] >= 0.999) break;
        }
        cur = cur.parentElement;
      }

      let resolved: [number, number, number][] = [baseBg];
      for (const layer of chain) {
        const next: [number, number, number][] = [];
        for (const base of resolved) {
          for (const fgLayer of layer.colors) {
            next.push(composite(fgLayer, base));
          }
        }
        resolved = next.slice(0, 12);
      }
      return resolved;
    };

    const failures: ContrastFailure[] = [];
    let checkedCount = 0;
    const selector = "a, button, h1, h2, h3, p, span, label, th, td, [role='alert'], [role='status']";
    const candidates = Array.from(document.querySelectorAll<HTMLElement>(selector));

    for (const el of candidates) {
      const rect = el.getBoundingClientRect();
      if (rect.width <= 1 || rect.height <= 1) continue;
      const style = getComputedStyle(el);
      if (style.display === "none" || style.visibility === "hidden" || parseFloat(style.opacity) === 0) {
        continue;
      }
      if (style.position === "absolute" && rect.width <= 1 && rect.height <= 1) continue;

      const directText = Array.from(el.childNodes)
        .filter((n) => n.nodeType === Node.TEXT_NODE)
        .map((n) => n.textContent?.trim() ?? "")
        .join(" ")
        .trim();
      if (!directText) continue;

      const isGradientText = style.webkitBackgroundClip === "text" || style.backgroundClip === "text";
      const bgs = resolveEffectiveBgs(el, isGradientText);
      const fontSize = parseFloat(style.fontSize);
      const fontWeight = parseInt(style.fontWeight, 10) || 400;
      const isLarge = fontSize >= 24 || (fontSize >= 18.66 && fontWeight >= 700);
      const required = isLarge ? 3.0 : 4.5;

      if (isGradientText && style.backgroundImage.includes("gradient")) {
        const colorTokens = Array.from(
          style.backgroundImage.matchAll(/(?:oklch|oklab|color|rgba?|hsla?)\([^)]+\)/gi),
        )
          .map((m) => parseCssColor(m[0]))
          .filter((c): c is [number, number, number, number] => c !== null && c[3] > 0.1);
        if (colorTokens.length > 0) {
          checkedCount++;
          const minRatio = Math.min(
            ...bgs.flatMap((bg) => colorTokens.map((s) => ratio([s[0], s[1], s[2]], bg))),
          );
          if (minRatio < required) {
            failures.push({
              tag: el.tagName.toLowerCase(),
              text: directText.slice(0, 60),
              ratio: Number(minRatio.toFixed(2)),
              required,
              color: style.backgroundImage,
              background: `rgb(${bgs[0].map(Math.round).join(",")})`,
            });
          }
        }
        continue;
      }

      const fgRgba = parseCssColor(style.color);
      if (!fgRgba) continue;
      checkedCount++;
      let worstActual = Infinity;
      let worstBg = bgs[0];
      for (const bg of bgs) {
        const fg =
          fgRgba[3] < 1
            ? composite(fgRgba, bg)
            : ([fgRgba[0], fgRgba[1], fgRgba[2]] as [number, number, number]);
        const r = ratio(fg, bg);
        if (r < worstActual) {
          worstActual = r;
          worstBg = bg;
        }
      }
      if (worstActual < required) {
        failures.push({
          tag: el.tagName.toLowerCase(),
          text: directText.slice(0, 60),
          ratio: Number(worstActual.toFixed(2)),
          required,
          color: style.color,
          background: `rgb(${worstBg.map(Math.round).join(",")})`,
        });
      }
    }

    return { checkedCount, failures };
  });

  expect(result.checkedCount).toBeGreaterThanOrEqual(10);
  expect(result.failures).toEqual([]);
  return result;
}

test.describe("PROD-016 Computed WCAG 2.2 AA Contrast, Region Sync, Mobile Layout & PWA Assets", () => {
  test("serves manifest.webmanifest and crisp PNG icons with exact dimensions", async ({ request }) => {
    const manifestRes = await request.get("/manifest.webmanifest");
    expect(manifestRes.status()).toBe(200);
    const manifest = (await manifestRes.json()) as {
      icons: Array<{ src: string; sizes: string; type: string; purpose?: string }>;
    };

    const expectedIcons: Array<{ path: string; width: number; height: number; inManifest: boolean }> = [
      { path: "/icons/icon-192.png", width: 192, height: 192, inManifest: true },
      { path: "/icons/icon-512.png", width: 512, height: 512, inManifest: true },
      { path: "/icons/icon-maskable-512.png", width: 512, height: 512, inManifest: true },
      { path: "/icons/apple-touch-icon-180.png", width: 180, height: 180, inManifest: false },
      { path: "/icons/badge-96.png", width: 96, height: 96, inManifest: false },
    ];

    for (const icon of expectedIcons) {
      if (icon.inManifest) {
        expect(manifest.icons.some((i) => i.src === icon.path && i.type === "image/png")).toBe(true);
      }

      const res = await request.get(icon.path);
      expect(res.status()).toBe(200);
      expect(res.headers()["content-type"]).toContain("image/png");
      const bytes = await res.body();
      expect(bytes.subarray(0, 8)).toEqual(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
      expect(bytes.readUInt32BE(16)).toBe(icon.width);
      expect(bytes.readUInt32BE(20)).toBe(icon.height);
    }
  });

  test("passes computed-style WCAG 2.2 AA contrast in light and dark themes, mobile layout, and region sync", async ({
    page,
  }) => {
    test.slow();

    await page.addInitScript(() => {
      if (!localStorage.getItem("ea_theme")) {
        localStorage.setItem("ea_theme", "light");
      }
    });

    await page.goto("/");
    await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
    await auditComputedWcagContrast(page);

    await page.goto("/login");
    await expect(page.getByRole("button", { name: /sign in|giriş yap/i })).toBeVisible();
    await auditComputedWcagContrast(page);

    const email = `prod016_e2e_${Date.now()}@example.com`;
    const password = "SecurePassword123";
    await page.goto("/register");
    await page.getByLabel(/display name|görünen ad/i).fill("A11y Tester");
    await page.getByLabel(/email/i).fill(email);
    await page.getByLabel(/password|şifre/i).fill(password);
    await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
    await expect(page).toHaveURL("/");

    await page.goto("/settings");
    await Promise.all([
      page.waitForResponse(
        (r) =>
          r.url().includes("/api/users/me/preferences") &&
          r.request().method() === "PUT" &&
          r.status() === 200,
      ),
      page.getByRole("button", { name: /^light$|^açık$/i }).click(),
    ]);
    await expect(page.locator("html")).toHaveClass(/light/);
    await expect(page.locator('meta[name="theme-color"]')).toHaveAttribute("content", "#F8FAFC");

    await auditComputedWcagContrast(page);

    await page.getByLabel(/primary country|birincil ülke/i).selectOption("TR");
    const saveButtons = page.getByRole("button", {
      name: /^save changes$|^değişiklikleri kaydet$/i,
    });
    await Promise.all([
      page.waitForResponse(
        (r) =>
          r.url().includes("/api/users/me/regions") && r.request().method() === "PUT" && r.status() === 200,
      ),
      page.waitForResponse(
        (r) => r.url().includes("/api/users/me") && r.request().method() === "GET" && r.status() === 200,
      ),
      saveButtons.first().click(),
    ]);
    await expect(
      page.getByRole("status").filter({ hasText: /settings saved|ayarlar kaydedildi/i }),
    ).toBeVisible();

    await page.goto("/notifications");
    await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
    await auditComputedWcagContrast(page);

    await page.goto("/discover");
    await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
    await auditComputedWcagContrast(page);

    // Follow a fixture show with episode data so Dashboard renders the populated Up Next region
    // instead of the first-run empty-watchlist onboarding flow.
    await page.getByText("Fixture Chronicles").first().click();
    await expect(page).toHaveURL(/\/shows\/[0-9a-f-]+/i);
    await expect(page.getByRole("heading", { name: "Fixture Chronicles" })).toBeVisible();
    await page.getByRole("button", { name: /^follow$|^takip et$/i }).click();
    await expect(page.getByRole("button", { name: /unfollow|takibi bırak/i })).toBeVisible();

    await page.goto("/");
    const upNextRegion = page.getByRole("region", { name: /up next|sıradaki/i });
    await expect(upNextRegion).toBeVisible();
    await expect(upNextRegion.getByRole("link", { name: "Fixture Chronicles" })).toBeVisible();
    await auditComputedWcagContrast(page);

    await page.goto("/calendar");
    await expect(page.getByLabel(/^region$|^bölge$/i)).toHaveValue("TR");
    await auditComputedWcagContrast(page);

    await page.goto("/settings");
    await Promise.all([
      page.waitForResponse(
        (r) =>
          r.url().includes("/api/users/me/preferences") &&
          r.request().method() === "PUT" &&
          r.status() === 200,
      ),
      page.getByRole("button", { name: /^dark$|^koyu$/i }).click(),
    ]);
    await expect(page.locator("html")).toHaveClass(/dark/);
    await expect(page.locator('meta[name="theme-color"]')).toHaveAttribute("content", "#0B0D12");

    await auditComputedWcagContrast(page);
    await page.goto("/");
    const darkUpNextRegion = page.getByRole("region", { name: /up next|sıradaki/i });
    await expect(darkUpNextRegion).toBeVisible();
    await expect(darkUpNextRegion.getByRole("link", { name: "Fixture Chronicles" })).toBeVisible();
    await auditComputedWcagContrast(page);

    await page.setViewportSize({ width: 390, height: 844 });
    for (const route of ["/", "/settings", "/notifications"]) {
      await page.goto(route);
      await expect(page.locator("main")).toBeVisible();
      const hasOverflow = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
      expect(hasOverflow, `Route ${route} overflowed 390px viewport`).toBe(false);
    }

    const mobileNav = page.getByRole("navigation", { name: /mobile/i });
    await expect(mobileNav).toBeVisible();
    const navPadBottom = await mobileNav.evaluate((el) => parseFloat(getComputedStyle(el).paddingBottom));
    expect(navPadBottom).toBeGreaterThanOrEqual(8);
  });
});
