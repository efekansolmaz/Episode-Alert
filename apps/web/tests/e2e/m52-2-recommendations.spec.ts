import { expect, test } from "@playwright/test";

function makeDeterministicRecommendations(count: number) {
  return {
    mode: "personalized",
    items: Array.from({ length: count }, (_, idx) => {
      const n = idx + 1;
      return {
        id: null,
        sourceKey: `tmdb:910${String(n).padStart(3, "0")}`,
        title: `Personalized Pick ${n}`,
        originalTitle: null,
        overview: `Deterministic recommendation ${n} for E2E cache and limit verification.`,
        posterUrl: null,
        backdropUrl: null,
        showType: "tv",
        status: "running",
        firstAirDate: "2026-06-01",
        year: 2026,
        genres: ["Drama"],
        originCountry: "US",
        isFollowed: false,
        isDemo: false,
        sources: ["tmdb"],
        reason: {
          type: "because_you_follow",
          sourceShowId: "00000000-0000-0000-0000-000000000001",
          sourceShowTitle: "Fixture Chronicles",
          relationType: null,
          genre: null,
        },
      };
    }),
    providers: [{ provider: "tmdb", status: "ok", message: null }],
  };
}

test("M5.2-2 Task 3 Scenario 1: onboarding -> Dashboard recommendations -> SPA Discover cache reuse -> quick-follow in My Shows", async ({
  page,
}) => {
  const email = `e2e_m522_s1_${Date.now()}_${Math.random().toString(36).slice(2, 6)}@example.com`;
  const password = "SecurePassword123";

  let recRequestCount = 0;
  page.on("request", (req) => {
    if (req.method() === "GET" && req.url().includes("/api/users/me/recommendations")) {
      recRequestCount++;
    }
  });

  // 1. Register a brand-new user and verify onboarding renders with zero recommendation requests
  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill("E2E Recs S1");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");

  await expect(
    page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
  ).toBeVisible();
  const recHeadingPattern = /recommended for you|sana özel öneriler/i;
  await expect(page.getByRole("region", { name: recHeadingPattern })).toHaveCount(0);
  expect(recRequestCount).toBe(0);

  // 2. Follow Fixture Chronicles during onboarding, then finish setup explicitly
  const [followRes] = await Promise.all([
    page.waitForResponse(
      (res) => res.url().includes("/api/shows/") && res.url().endsWith("/follow") && res.status() === 200,
    ),
    page
      .getByRole("button", { name: /follow fixture chronicles|fixture chronicles (?:yapımını )?takip et/i })
      .click(),
  ]);
  expect(followRes.ok()).toBe(true);
  await expect(
    page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
  ).toBeVisible();
  expect(recRequestCount).toBe(0);
  await page.getByRole("button", { name: /finish setup|kurulumu tamamla/i }).click();

  // 3. Verify Dashboard recommendations appear from real backend fixtures (TMDB fixture yields 2 shows)
  const dashRecRegion = page.getByRole("region", { name: recHeadingPattern });
  await expect(dashRecRegion).toBeVisible();
  await expect(dashRecRegion.getByRole("heading", { level: 3, name: "Fixture Horizon" })).toBeVisible();
  await expect(dashRecRegion.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toBeVisible();
  const dashCardCount = await dashRecRegion.getByRole("listitem").count();
  expect(dashCardCount).toBeGreaterThanOrEqual(2);
  expect(dashCardCount).toBeLessThanOrEqual(6);
  const requestsAfterDashboard = recRequestCount;
  expect(requestsAfterDashboard).toBe(1);

  // 4. SPA navigate to Discover via the section header link (never page.goto) -> 0 extra requests
  await dashRecRegion.getByRole("link", { name: /discover|keşfet/i }).click();
  await expect(page).toHaveURL(/\/discover$/);

  const discoverRecRegion = page.getByRole("region", { name: recHeadingPattern });
  await expect(discoverRecRegion).toBeVisible();
  await expect(discoverRecRegion.getByRole("heading", { level: 3, name: "Fixture Horizon" })).toBeVisible();
  expect(recRequestCount).toBe(requestsAfterDashboard);

  // 5. Quick-follow Fixture Horizon from recommendations and confirm it appears in My Shows
  await discoverRecRegion
    .getByRole("button", { name: /follow fixture horizon|fixture horizon (?:yapımını )?takip et/i })
    .click();
  await expect(
    discoverRecRegion.getByRole("button", {
      name: /unfollow fixture horizon|fixture horizon takibini? bırak/i,
    }),
  ).toBeVisible();

  await page.locator('aside a[href="/my-shows"], nav[aria-label] a[href="/my-shows"]').first().click();
  await expect(page).toHaveURL(/\/my-shows$/);
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await expect(page.getByText("Fixture Horizon").first()).toBeVisible();
});

test("M5.2-2 Task 3 Scenario 2: Dashboard caps at 6 while SPA Discover displays all 10 from shared cache", async ({
  page,
}) => {
  const email = `e2e_m522_s2_${Date.now()}_${Math.random().toString(36).slice(2, 6)}@example.com`;
  const password = "SecurePassword123";

  let routeCalls = 0;
  await page.route("**/api/users/me/recommendations*", async (route) => {
    routeCalls++;
    await route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify(makeDeterministicRecommendations(10)),
    });
  });

  // 1. Register a separate isolated user and complete onboarding
  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill("E2E Recs S2");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");

  await expect(
    page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
  ).toBeVisible();
  expect(routeCalls).toBe(0);

  await Promise.all([
    page.waitForResponse(
      (res) => res.url().includes("/api/shows/") && res.url().endsWith("/follow") && res.status() === 200,
    ),
    page
      .getByRole("button", { name: /follow fixture chronicles|fixture chronicles (?:yapımını )?takip et/i })
      .click(),
  ]);
  await expect(
    page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
  ).toBeVisible();
  expect(routeCalls).toBe(0);
  await page.getByRole("button", { name: /finish setup|kurulumu tamamla/i }).click();

  // 2. Dashboard displays exactly 6 of the 10 items
  const recHeadingPattern = /recommended for you|sana özel öneriler/i;
  const dashRecRegion = page.getByRole("region", { name: recHeadingPattern });
  await expect(dashRecRegion).toBeVisible();
  await expect(dashRecRegion.getByRole("heading", { level: 3, name: "Personalized Pick 1" })).toBeVisible();
  await expect(dashRecRegion.getByRole("listitem")).toHaveCount(6);
  await expect(dashRecRegion.getByRole("heading", { level: 3, name: "Personalized Pick 7" })).toHaveCount(0);
  expect(routeCalls).toBe(1);

  // 3. SPA navigate to Discover and verify all 10 items render from the shared cache with 0 extra requests
  await dashRecRegion.getByRole("link", { name: /discover|keşfet/i }).click();
  await expect(page).toHaveURL(/\/discover$/);

  const discoverRecRegion = page.getByRole("region", { name: recHeadingPattern });
  await expect(discoverRecRegion).toBeVisible();
  await expect(discoverRecRegion.getByRole("listitem")).toHaveCount(10);
  await expect(
    discoverRecRegion.getByRole("heading", { level: 3, name: "Personalized Pick 10" }),
  ).toBeVisible();
  expect(routeCalls).toBe(1);
});
