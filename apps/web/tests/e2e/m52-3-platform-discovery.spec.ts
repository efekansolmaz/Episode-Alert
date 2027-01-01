import { expect, test, type Page } from "@playwright/test";

const REC_HEADING = /recommended for you|sana özel öneriler/i;
const STREAMING_REGION_HEADING = /streaming availability|yayın platformları/i;
const STREAMING_IN_LABEL = /streaming in|yayın bölgesi/i;
const AVAILABILITY_GROUP = /filter by availability type|erişim türüne göre filtrele/i;
const PLATFORMS_GROUP = /filter by streaming platform|yayın platformuna göre filtrele/i;
const POPULAR_TV_HEADING = /popular tv series|popüler diziler/i;

async function registerFreshUser(page: Page, displayName: string) {
  const email = `e2e_m523_${Date.now()}_${Math.random().toString(36).slice(2, 6)}@example.com`;
  const password = "SecurePassword123";

  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill(displayName);
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");
}

test("M5.2-3 Task 3 Scenario 1: regional platform discovery, multi-platform OR, monetization, origin vs streaming region, reload, and Show Detail handoff", async ({
  page,
}) => {
  await registerFreshUser(page, "E2E Platforms S1");

  // Follow Fixture Chronicles during onboarding so personalized recommendations are active on Discover
  await expect(
    page.getByRole("heading", { name: /welcome! let's personalize|hoş geldiniz!/i }),
  ).toBeVisible();
  await Promise.all([
    page.waitForResponse(
      (res) => res.url().includes("/api/shows/") && res.url().endsWith("/follow") && res.status() === 200,
    ),
    page
      .getByRole("button", { name: /follow fixture chronicles|fixture chronicles (?:yapımını )?takip et/i })
      .click(),
  ]);
  await page.getByRole("button", { name: /finish setup|kurulumu tamamla/i }).click();

  const dashRecRegion = page.getByRole("region", { name: REC_HEADING });
  await expect(dashRecRegion).toBeVisible();

  // Navigate to Discover via SPA link
  await dashRecRegion.getByRole("link", { name: /discover|keşfet/i }).click();
  await expect(page).toHaveURL(/\/discover$/);

  const discoverRecRegion = page.getByRole("region", { name: REC_HEADING });
  const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
  await expect(discoverRecRegion).toBeVisible();
  await expect(filterBar).toBeVisible();

  // Default primary country is US — verify US catalog loads and TR-only BluTV is absent
  const streamingRegionSelect = filterBar.getByLabel(STREAMING_IN_LABEL);
  await expect(streamingRegionSelect).toHaveValue("US");

  const platformsGroup = filterBar.getByRole("group", { name: PLATFORMS_GROUP });
  await expect(platformsGroup.getByRole("button", { name: "Netflix" })).toBeVisible();
  await expect(platformsGroup.getByRole("button", { name: "Hulu" })).toBeVisible();
  await expect(platformsGroup.getByRole("button", { name: "Disney+" })).toBeVisible();
  await expect(platformsGroup.getByRole("button", { name: "Crunchyroll" })).toBeVisible();
  await expect(platformsGroup.getByRole("button", { name: "BluTV" })).toHaveCount(0);

  // Subscription (flatrate) on Disney+ in US yields zero matches and hides personalized recommendations
  const availabilityGroup = filterBar.getByRole("group", { name: AVAILABILITY_GROUP });
  await platformsGroup.getByRole("button", { name: "Disney+" }).click();
  await availabilityGroup.getByRole("button", { name: /^subscription$|^abonelik$/i }).click();

  await expect(discoverRecRegion).toHaveCount(0);
  await expect(filterBar.getByText(/justwatch/i)).toBeVisible();

  const popularTvSection = page.locator("section", {
    has: page.getByRole("heading", { level: 2, name: POPULAR_TV_HEADING }),
  });
  await expect(
    popularTvSection.getByText(
      /no titles match the selected streaming filters|seçili yayın filtreleriyle eşleşen yapım bulunamadı/i,
    ),
  ).toBeVisible();

  // Switching availability from Subscription to Buy surfaces Fixture Outpost (US Disney+ Buy)
  await availabilityGroup.getByRole("button", { name: /^subscription$|^abonelik$/i }).click();
  await availabilityGroup.getByRole("button", { name: /^buy$|^satın al$/i }).click();
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toBeVisible();
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" })).toHaveCount(
    0,
  );

  // Compose Origin Country (GB) with Streaming Region (US) — Fixture Outpost (origin GB, US Buy) stays visible
  const originCountrySelect = page.getByLabel(/all origin countries|tüm menşe ülkeler/i);
  await originCountrySelect.selectOption("GB");
  await expect(streamingRegionSelect).toHaveValue("US");
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toBeVisible();
  await originCountrySelect.selectOption("");

  // Clear US streaming selection, switch streaming region to TR, then apply multi-platform OR (Netflix + BluTV)
  await filterBar
    .getByRole("button", { name: /clear streaming filters|platform filtrelerini temizle/i })
    .click();
  await streamingRegionSelect.selectOption("TR");
  await expect(platformsGroup.getByRole("button", { name: "BluTV" })).toBeVisible();

  await platformsGroup.getByRole("button", { name: "Netflix" }).click();
  await platformsGroup.getByRole("button", { name: "BluTV" }).click();

  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" })).toBeVisible();
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toBeVisible();
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Horizon" })).toHaveCount(0);

  await expect
    .poll(() => {
      const params = new URL(page.url()).searchParams;
      return `${params.get("watchRegion")}|${params.get("platforms")}`;
    })
    .toBe("TR|tmdb:341,tmdb:8");

  // Full reload preserves region, selected chips, URL params, and filtered results
  await page.reload();
  const reloadedFilterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
  await expect(reloadedFilterBar.getByLabel(STREAMING_IN_LABEL)).toHaveValue("TR");
  const reloadedPlatforms = reloadedFilterBar.getByRole("group", { name: PLATFORMS_GROUP });
  await expect(reloadedPlatforms.getByRole("button", { name: "Netflix" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  await expect(reloadedPlatforms.getByRole("button", { name: "BluTV" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  const reloadedTvSection = page.locator("section", {
    has: page.getByRole("heading", { level: 2, name: POPULAR_TV_HEADING }),
  });
  await expect(
    reloadedTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" }),
  ).toBeVisible();
  await expect(reloadedTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toBeVisible();

  // Clicking Fixture Chronicles hands off ?country=TR to Show Detail
  await reloadedTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" }).click();
  await expect(page).toHaveURL(/\/shows\/[0-9a-f-]+\?country=TR$/i);
  await expect(
    page.getByRole("heading", {
      name: /where to watch in (türkiye|turkey)|(türkiye|turkey) bölgesinde nerede izlenir/i,
    }),
  ).toBeVisible();

  // Browser Back navigation restores Discover with TR streaming filters intact
  await page.goBack();
  await expect(page).toHaveURL(/\/discover\?/);
  await expect
    .poll(() => {
      const params = new URL(page.url()).searchParams;
      return `${params.get("watchRegion")}|${params.get("platforms")}`;
    })
    .toBe("TR|tmdb:341,tmdb:8");
  const backFilterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
  const backPlatforms = backFilterBar.getByRole("group", { name: PLATFORMS_GROUP });
  await expect(backPlatforms.getByRole("button", { name: "Netflix" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  await expect(backPlatforms.getByRole("button", { name: "BluTV" })).toHaveAttribute("aria-pressed", "true");
  await expect(
    page
      .locator("section", {
        has: page.getByRole("heading", { level: 2, name: POPULAR_TV_HEADING }),
      })
      .getByRole("heading", { level: 3, name: "Fixture Outpost" }),
  ).toBeVisible();
});

test("M5.2-3 Task 3 Scenario 2: deep-link TR->US stale platform pruning, search interaction, clear vs reset, and recommendations recovery", async ({
  page,
}) => {
  await registerFreshUser(page, "E2E Platforms S2");

  // Record any stale BluTV (tmdb:341) popular request sent with watchRegion=US
  const staleBlutvUsRequests: string[] = [];
  page.on("request", (req) => {
    if (req.method() !== "GET" || !req.url().includes("/api/shows/popular")) return;
    const params = new URL(req.url()).searchParams;
    const region = params.get("watchRegion");
    const platforms = params.get("platforms") ?? "";
    if (region === "US" && platforms.split(",").includes("tmdb:341")) {
      staleBlutvUsRequests.push(req.url());
    }
  });

  // Deep-link directly to TR with Netflix (tmdb:8) and BluTV (tmdb:341) selected
  await page.goto("/discover?watchRegion=TR&platforms=tmdb:341,tmdb:8");

  const filterBar = page.getByRole("region", { name: STREAMING_REGION_HEADING });
  const streamingRegionSelect = filterBar.getByLabel(STREAMING_IN_LABEL);
  const platformsGroup = filterBar.getByRole("group", { name: PLATFORMS_GROUP });
  const popularTvSection = page.locator("section", {
    has: page.getByRole("heading", { level: 2, name: POPULAR_TV_HEADING }),
  });

  await expect(streamingRegionSelect).toHaveValue("TR");
  await expect(platformsGroup.getByRole("button", { name: "Netflix" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  await expect(platformsGroup.getByRole("button", { name: "BluTV" })).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByRole("region", { name: REC_HEADING })).toHaveCount(0);
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" })).toBeVisible();
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toBeVisible();

  // Switch TR -> US: BluTV must be pruned, Netflix preserved, pruned notice shown, zero stale BluTV requests for US
  await streamingRegionSelect.selectOption("US");

  await expect(
    filterBar.getByText(
      /removed 1 platform filter not available in|bölgesinde bulunmayan 1 platform filtresi kaldırıldı/i,
    ),
  ).toBeVisible();
  await expect(platformsGroup.getByRole("button", { name: "BluTV" })).toHaveCount(0);
  await expect(platformsGroup.getByRole("button", { name: "Netflix" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );
  await expect
    .poll(() => {
      const params = new URL(page.url()).searchParams;
      return `${params.get("watchRegion") ?? ""}|${params.get("platforms") ?? ""}`;
    })
    .toBe("|tmdb:8");
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Chronicles" })).toBeVisible();
  await expect(popularTvSection.getByRole("heading", { level: 3, name: "Fixture Outpost" })).toHaveCount(0);
  expect(staleBlutvUsRequests).toEqual([]);

  // Text search hides the streaming filter bar and shows an explicit notice; clearing search restores it
  const searchInput = page.getByPlaceholder(/search tv series or anime|dizi veya anime ara/i);
  await searchInput.fill("Fixture");
  await expect(filterBar).toHaveCount(0);
  await expect(
    page.getByText(
      /streaming platform and availability filters are not applied while searching by text|metin araması yapılırken yayın platformu ve erişim filtreleri uygulanmaz/i,
    ),
  ).toBeVisible();
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();

  await searchInput.fill("");
  await expect(filterBar).toBeVisible();
  await expect(platformsGroup.getByRole("button", { name: "Netflix" })).toHaveAttribute(
    "aria-pressed",
    "true",
  );

  // Clear streaming filters preserves non-streaming filters (sort=trending) and keeps recommendations hidden
  const sortSelect = page.getByLabel(/^sort$|^sırala$/i);
  await sortSelect.selectOption("trending");
  await expect.poll(() => new URL(page.url()).searchParams.get("sort")).toBe("trending");

  await filterBar
    .getByRole("button", { name: /clear streaming filters|platform filtrelerini temizle/i })
    .click();
  await expect(platformsGroup.getByRole("button", { name: "Netflix" })).toHaveAttribute(
    "aria-pressed",
    "false",
  );
  await expect
    .poll(() => {
      const params = new URL(page.url()).searchParams;
      return `${params.get("platforms") ?? ""}|${params.get("sort") ?? ""}`;
    })
    .toBe("|trending");
  await expect(page.getByRole("region", { name: REC_HEADING })).toHaveCount(0);

  // Reset filters clears everything and restores Recommended for You
  await page.getByRole("button", { name: /reset filters|filtreleri sıfırla/i }).click();
  await expect(page).toHaveURL(/\/discover$/);
  await expect(sortSelect).toHaveValue("popular");
  await expect(page.getByRole("region", { name: REC_HEADING })).toBeVisible();
});
