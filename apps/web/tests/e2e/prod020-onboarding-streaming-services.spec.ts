import { expect, test, type Page } from "@playwright/test";

async function registerFreshUser(page: Page, displayName: string) {
  const email = `e2e_prod020_${Date.now()}_${Math.random().toString(36).slice(2, 7)}@example.com`;
  const password = "SecurePassword123";

  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill(displayName);
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");
}

test.describe("PROD-020 — First-Run Onboarding Activation & Optional My Streaming Services Setup", () => {
  test("populated non-followed calendar does not suppress onboarding; region change clears unsaved additions; explicit Save, multi-follow, and Finish work", async ({
    page,
  }) => {
    const putPayloads: Array<{ platformKeys?: string[]; countryCode?: string }> = [];
    page.on("request", (req) => {
      if (req.method() === "PUT" && req.url().includes("/api/users/me/streaming-services")) {
        try {
          putPayloads.push(req.postDataJSON() as { platformKeys?: string[]; countryCode?: string });
        } catch {
          // ignore malformed test bodies
        }
      }
    });

    // Inject a non-followed regional catalog item into /api/calendar/today to verify onboarding is NOT suppressed.
    await page.route("**/api/calendar/today", async (route) => {
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify([
          {
            releaseId: "00000000-0000-0000-0000-000000000101",
            episodeId: "00000000-0000-0000-0000-000000000102",
            showId: "00000000-0000-0000-0000-000000000103",
            showTitle: "Catalog Release Today",
            showType: "tv",
            posterUrl: null,
            seasonNumber: 1,
            episodeNumber: 1,
            episodeName: "Pilot",
            scheduledAtUtc: new Date().toISOString(),
            isTimeKnown: true,
            countryCode: "US",
            isRegionalMatch: true,
            status: "scheduled",
            confidence: "high",
            source: "tvmaze",
            network: "HBO",
            platform: null,
            isFollowed: false,
            isWatched: false,
            lastVerifiedAt: null,
            isDemo: false,
          },
        ]),
      });
    });

    await registerFreshUser(page, "E2E PROD020 S1");

    await expect(
      page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
    ).toBeVisible();

    const streamingCard = page.locator("#onboarding-streaming-services");
    await expect(streamingCard).toBeVisible();
    // Explicitly select US so availability of Hulu does not depend on browser locale or registration country.
    await page.getByLabel(/primary country|birincil ülke/i).selectOption("US");
    await expect(streamingCard.getByRole("button", { name: "Hulu", exact: true })).toBeVisible();
    await streamingCard.getByRole("button", { name: "Hulu", exact: true }).click();
    await expect(streamingCard.getByText("1 / 30")).toBeVisible();
    expect(putPayloads).toHaveLength(0);

    // Changing country US -> TR clears unsaved US Hulu addition without issuing a PUT.
    await page.getByLabel(/primary country|birincil ülke/i).selectOption("TR");
    await expect(
      streamingCard.getByText(/cleared unsaved selections|kaydedilmemiş seçimler temizlendi/i),
    ).toBeVisible();
    await expect(streamingCard.getByText("0 / 30")).toBeVisible();
    expect(putPayloads).toHaveLength(0);

    // Switch back to US, select Netflix, and click Save services explicitly.
    await page.getByLabel(/primary country|birincil ülke/i).selectOption("US");
    await streamingCard.getByRole("button", { name: "Netflix", exact: true }).click();
    const [saveRes] = await Promise.all([
      page.waitForResponse(
        (r) => r.url().includes("/api/users/me/streaming-services") && r.request().method() === "PUT",
      ),
      streamingCard.getByRole("button", { name: /save services|servisleri kaydet/i }).click(),
    ]);
    expect(saveRes.status()).toBe(200);
    await expect(
      streamingCard.getByText(/streaming services saved|yayın servisleri kaydedildi/i),
    ).toBeVisible();
    expect(putPayloads).toHaveLength(1);
    expect(putPayloads[0].platformKeys).toEqual(["tmdb:8"]);

    // Follow a starter show: onboarding stays open until explicit Finish setup.
    const [followRes] = await Promise.all([
      page.waitForResponse(
        (r) => r.url().includes("/api/shows/") && r.url().endsWith("/follow") && r.status() === 200,
      ),
      page
        .getByRole("button", { name: /follow fixture chronicles|fixture chronicles (?:yapımını )?takip et/i })
        .click(),
    ]);
    expect(followRes.ok()).toBe(true);
    await expect(
      page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
    ).toBeVisible();

    await page.getByRole("button", { name: /finish setup|kurulumu tamamla/i }).click();
    await expect(page.getByRole("region", { name: /up next to watch|sıradaki izlenecekler/i })).toBeVisible();
    await expect(
      page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
    ).toHaveCount(0);

    // Saved service is immediately available on Discover.
    await page.goto("/discover");
    await expect(
      page.getByRole("button", { name: /filter by my services \(1|servislerime göre filtrele/i }),
    ).toBeVisible();
  });

  test("skipping streaming services and dismissing onboarding issues zero service PUTs and allows resuming", async ({
    page,
  }) => {
    let putCount = 0;
    page.on("request", (req) => {
      if (req.method() === "PUT" && req.url().includes("/api/users/me/streaming-services")) {
        putCount += 1;
      }
    });

    await registerFreshUser(page, "E2E PROD020 S2");

    const streamingCard = page.locator("#onboarding-streaming-services");
    await expect(streamingCard).toBeVisible();
    await streamingCard.getByRole("button", { name: "Netflix", exact: true }).click();
    await streamingCard.getByRole("button", { name: /skip this step|bu adımı atla/i }).click();
    await expect(streamingCard.getByText(/streaming services step skipped|adımı atlandı/i)).toBeVisible();
    expect(putCount).toBe(0);

    await page
      .getByRole("button", { name: /skip for now|şimdilik atla/i })
      .first()
      .click();
    await expect(page.getByRole("region", { name: /up next to watch|sıradaki izlenecekler/i })).toBeVisible();

    const resumeBtn = page.getByRole("button", { name: /resume quick setup|hızlı kuruluma devam et/i });
    await expect(resumeBtn).toBeVisible();
    await resumeBtn.click();

    await expect(
      page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
    ).toBeVisible();
    await page.getByRole("button", { name: /finish setup|kurulumu tamamla/i }).click();
    await expect(page.getByRole("region", { name: /up next to watch|sıradaki izlenecekler/i })).toBeVisible();

    await page.reload();
    await expect(
      page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
    ).toHaveCount(0);
    expect(putCount).toBe(0);
  });

  test("mobile 375px layout has no horizontal overflow and Settings hash anchors scroll into view with reduced motion", async ({
    page,
  }) => {
    await registerFreshUser(page, "E2E PROD020 Mobile");
    await page.setViewportSize({ width: 375, height: 812 });

    await expect(
      page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
    ).toBeVisible();

    const overflow = await page.evaluate(() => ({
      scrollWidth: document.documentElement.scrollWidth,
      clientWidth: document.documentElement.clientWidth,
      nestedInteractive: document.querySelectorAll("a button, button a, button button").length,
    }));
    expect(overflow.scrollWidth).toBeLessThanOrEqual(overflow.clientWidth);
    expect(overflow.nestedInteractive).toBe(0);

    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.goto("/settings#calendar-feed");
    await expect(page.locator("#calendar-feed")).toBeInViewport();

    await page.goto("/settings#notification-preferences");
    await expect(page.locator("#notification-preferences")).toBeInViewport();
  });
});
