import { expect, test } from "@playwright/test";

test("critical user journey: auth, discovery, import, watchlist, calendar and notifications", async ({
  page,
}) => {
  // Long single-scenario journey (~28-31s on CI runners); triple the test budget without
  // changing any per-action or per-assertion timeouts.
  test.slow();
  const email = `e2e_${Date.now()}@example.com`;
  const password = "SecurePassword123";

  // 1. Authentication: register, sign out, and sign back in
  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill("E2E Viewer");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();

  await expect(page).toHaveURL("/");

  await page.getByRole("button", { name: /sign out|çıkış yap/i }).click();
  await page.goto("/login");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/^password|^şifre/i).fill(password);
  await page.getByRole("button", { name: /sign in|giriş yap/i }).click();
  await expect(page).toHaveURL("/");

  // 2. Discovery: verify popular pagination (Load more -> page 2) and search fixture catalog
  await page.goto("/discover");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await page
    .getByRole("button", { name: /load more|daha fazla yükle/i })
    .first()
    .click();
  await expect(page.getByText("Fixture Horizon").first()).toBeVisible();

  await page.getByPlaceholder(/search tv series or anime|dizi veya anime ara/i).fill("Fixture");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();

  // 3. Show import: open result (triggers POST /api/shows/import) and verify detail view
  await page.getByText("Fixture Chronicles").first().click();
  await expect(page).toHaveURL(/\/shows\/[0-9a-f-]+/i);
  await expect(page.getByRole("heading", { name: "Fixture Chronicles" })).toBeVisible();

  // 4. Watchlist & Up Next: follow, verify Up Next on Dashboard + Mark watched persists across reload, then My Shows status filter & favorite
  await page.getByRole("button", { name: /^follow$|^takip et$/i }).click();
  await expect(page.getByRole("button", { name: /unfollow|takibi bırak/i })).toBeVisible();

  await page.goto("/");
  const upNextRegion = page.getByRole("region", { name: /up next to watch|sıradaki izlenecekler/i });
  await expect(upNextRegion).toBeVisible();
  const markUpNextBtn = upNextRegion.getByRole("button", {
    name: /mark watched fixture chronicles s01e01|izlendi işaretle fixture chronicles s01b01/i,
  });
  await expect(markUpNextBtn).toBeVisible();
  await markUpNextBtn.click();
  await expect(markUpNextBtn).toHaveCount(0);
  await page.reload();
  await expect(upNextRegion).toBeVisible();
  await expect(markUpNextBtn).toHaveCount(0);

  await page.goto("/my-shows");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await page.getByLabel(/filter by status|duruma göre filtrele/i).selectOption("dropped");
  await expect(page.getByText("Fixture Chronicles")).toHaveCount(0);
  await page.getByLabel(/filter by status|duruma göre filtrele/i).selectOption("watching");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await page
    .getByRole("button", { name: /^favorite$|^favori$/i })
    .first()
    .click();
  await expect(page.getByRole("button", { name: /remove favorite|favoriden çıkar/i }).first()).toBeVisible();

  // 5. Calendar: verify upcoming release is visible
  await page.goto("/calendar");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();

  // 6. Notifications & settings: add reminder rule, verify scheduled reminder, update preferences
  await page.goto("/notifications?tab=rules");
  await page.getByRole("button", { name: /24 hours before|24 saat önce/i }).click();
  await expect(page.getByText(/1 day before release|Yayından 1 gün önce/i)).toBeVisible();

  await page.getByRole("button", { name: /upcoming reminders|yaklaşan hatırlatıcılar/i }).click();
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();

  // M3.2: Mute Fixture Chronicles on My Shows -> upcoming reminder disappears; unmute -> restored
  await page.goto("/my-shows");
  await page
    .getByRole("button", { name: /^mute notifications$|^bildirimleri sessize al$/i })
    .first()
    .click();
  await expect(
    page.getByRole("button", { name: /^unmute notifications$|^bildirimleri aç$/i }).first(),
  ).toBeVisible();
  await page.goto("/notifications?tab=upcoming");
  await expect(page.getByText("Fixture Chronicles")).toHaveCount(0);

  await page.goto("/my-shows");
  await page
    .getByRole("button", { name: /^unmute notifications$|^bildirimleri aç$/i })
    .first()
    .click();
  await expect(
    page.getByRole("button", { name: /^mute notifications$|^bildirimleri sessize al$/i }).first(),
  ).toBeVisible();
  await page.goto("/notifications?tab=upcoming");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();

  await page.goto("/settings");
  const quietSwitch = page.getByRole("switch", { name: /quiet hours|sessiz saatleri/i });
  await expect(quietSwitch).toBeVisible();
  await quietSwitch.click();
  await expect(quietSwitch).toHaveAttribute("aria-checked", "true");
  const [saveResponse] = await Promise.all([
    page.waitForResponse(
      (res) => res.url().includes("/api/notifications/preferences") && res.request().method() === "PUT",
    ),
    page
      .getByRole("button", { name: /save changes|değişiklikleri kaydet/i })
      .nth(2)
      .click(),
  ]);
  expect(saveResponse.status()).toBe(200);
  await page.reload();
  await expect(page.getByRole("switch", { name: /quiet hours|sessiz saatleri/i })).toHaveAttribute(
    "aria-checked",
    "true",
  );

  // M3.3: Verify mobile viewport (<768px) retains Notifications in bottom nav and Statistics in top header
  await page.setViewportSize({ width: 390, height: 844 });
  const mobileNav = page.getByRole("navigation", { name: "Mobile navigation" });
  await expect(mobileNav.locator('a[href="/notifications"]')).toBeVisible();
  const mobileStatsLink = page.locator('header a[href="/stats"]');
  await expect(mobileStatsLink).toBeVisible();
  await mobileStatsLink.click();
  await expect(page.getByRole("heading", { name: /statistics|istatistikler/i })).toBeVisible();
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await page.setViewportSize({ width: 1280, height: 720 });

  // M3.3: Generate iCalendar feed on Settings, verify anonymous .ics fetch returns valid VCALENDAR, and test exports
  await page.goto("/settings");
  await page.getByRole("button", { name: /generate feed url|takvim bağlantısı oluştur/i }).click();
  const feedUrlInput = page.getByLabel(
    /private icalendar subscription url|özel icalendar abonelik bağlantısı/i,
  );
  await expect(feedUrlInput).toBeVisible();
  const feedUrl = await feedUrlInput.inputValue();
  expect(feedUrl).toContain("/api/calendar/feed/");

  const icsRes = await page.request.get(feedUrl);
  expect(icsRes.status()).toBe(200);
  const icsBody = await icsRes.text();
  expect(icsBody).toContain("BEGIN:VCALENDAR");
  expect(icsBody).toContain("Fixture Chronicles");

  const [jsonExportRes] = await Promise.all([
    page.waitForResponse((res) => res.url().includes("/api/users/me/export?format=json")),
    page.getByRole("button", { name: /download json|json i̇ndir|json indir/i }).click(),
  ]);
  expect(jsonExportRes.status()).toBe(200);

  const [csvExportRes] = await Promise.all([
    page.waitForResponse((res) => res.url().includes("/api/users/me/export?format=csv")),
    page.getByRole("button", { name: /download csv|csv i̇ndir|csv indir/i }).click(),
  ]);
  expect(csvExportRes.status()).toBe(200);
});
