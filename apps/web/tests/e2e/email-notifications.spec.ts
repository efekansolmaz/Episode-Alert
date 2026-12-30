import { expect, test, type Request } from "@playwright/test";

test("email notification settings, reminder rules, and token action flows work safely", async ({ page }) => {
  const email = `e2e_email_${Date.now()}@example.com`;
  const password = "SecurePassword123";

  // 1. Register user
  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill("Email E2E Viewer");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");

  // 2. Settings shows safe unconfigured status with no technical diagnostics leaked
  await page.goto("/settings#email-notifications");
  const emailSection = page.locator("#email-notifications");
  await expect(emailSection).toBeVisible();
  await expect(emailSection.getByText(/^(not configured|yapılandırılmadı)$/i)).toBeVisible();
  await expect(emailSection.getByText(/preserved safely|güvenle korunuyor/i)).toBeVisible();
  await expect(
    emailSection.getByRole("button", { name: /send test email|test e-postası gönder/i }),
  ).toBeDisabled();

  const sectionText = (await emailSection.textContent()) ?? "";
  expect(sectionText).not.toMatch(/v1:[0-9a-f]{16,}/i);
  expect(sectionText).not.toContain("dedicated_email_smtp");
  expect(sectionText).not.toContain("password_file");

  // 3. Enabling Email channel preference persists while SMTP is unconfigured
  const notifCard = page.locator("#notification-preferences");
  const emailSwitch = notifCard.getByRole("switch", {
    name: /send alerts via email|uyarıları e-posta ile gönder/i,
  });
  await expect(emailSwitch).toBeEnabled();
  await emailSwitch.click();
  await expect(emailSwitch).toHaveAttribute("aria-checked", "true");
  const [prefSaveRes] = await Promise.all([
    page.waitForResponse(
      (res) => res.url().includes("/api/notifications/preferences") && res.request().method() === "PUT",
    ),
    notifCard.getByRole("button", { name: /save changes|değişiklikleri kaydet/i }).click(),
  ]);
  expect(prefSaveRes.status()).toBe(200);
  await page.reload();
  await expect(
    page
      .locator("#notification-preferences")
      .getByRole("switch", { name: /send alerts via email|uyarıları e-posta ile gönder/i }),
  ).toHaveAttribute("aria-checked", "true");

  // 4. Create and verify Email reminder rule persists with warning banner
  await page.goto("/notifications?tab=rules");
  await page.getByLabel(/channel|kanal/i).selectOption("email");
  await expect(
    page.getByText(/email delivery is currently unavailable|e-posta gönderimi şu anda kullanılamıyor/i),
  ).toBeVisible();
  await page.getByRole("button", { name: /24 hours before|24 saat önce/i }).click();
  await expect(page.getByText(/1 day before release|yayından 1 gün önce/i)).toBeVisible();

  await page.reload();
  await expect(page.getByText(/1 day before release|yayından 1 gün önce/i)).toBeVisible();

  // 5. Mobile viewport check (390x844) — no horizontal overflow
  await page.setViewportSize({ width: 390, height: 844 });
  for (const route of ["/settings#email-notifications", "/notifications?tab=rules"]) {
    await page.goto(route);
    await expect(page.locator("main")).toBeVisible();
    const hasOverflow = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
    expect(hasOverflow, `Route ${route} overflowed 390px viewport`).toBe(false);
  }
  await page.setViewportSize({ width: 1280, height: 800 });

  // 6. Anonymous /verify-email and /unsubscribe scrub URLs and perform ZERO requests before explicit click
  let preClickVerifyPosts = 0;
  let preClickUnsubPosts = 0;
  let preClickRefreshes = 0;
  const onRequest = (req: Request) => {
    const url = req.url();
    if (req.method() === "POST" && url.includes("/api/auth/verify-email")) preClickVerifyPosts += 1;
    if (req.method() === "POST" && url.includes("/api/notifications/email/unsubscribe"))
      preClickUnsubPosts += 1;
    if (req.method() === "POST" && url.includes("/api/auth/refresh")) preClickRefreshes += 1;
  };
  page.on("request", onRequest);

  await page.goto("/verify-email?userId=11111111-1111-1111-1111-111111111111&token=invalid-e2e-token");
  await expect(page).toHaveURL(/\/verify-email$/);
  const verifyBtn = page.getByRole("button", { name: /verify email address|e-posta adresini doğrula/i });
  await expect(verifyBtn).toBeVisible();
  expect(preClickVerifyPosts).toBe(0);
  expect(preClickRefreshes).toBe(0);
  await verifyBtn.click();
  await expect(page.getByRole("alert")).toBeVisible();

  await page.goto("/unsubscribe?token=invalid-e2e-unsub-token");
  await expect(page).toHaveURL(/\/unsubscribe$/);
  const unsubBtn = page.getByRole("button", { name: /confirm unsubscribe|abonelikten çıkmayı onayla/i });
  await expect(unsubBtn).toBeVisible();
  expect(preClickUnsubPosts).toBe(0);
  expect(preClickRefreshes).toBe(0);
  await unsubBtn.click();
  await expect(page.getByRole("alert")).toBeVisible();

  page.off("request", onRequest);
});
