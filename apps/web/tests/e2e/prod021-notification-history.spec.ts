import { expect, test, type Page } from "@playwright/test";

async function registerFreshUser(page: Page, displayName: string) {
  const email = `e2e_prod021_${Date.now()}_${Math.random().toString(36).slice(2, 7)}@example.com`;
  const password = "SecurePassword123";

  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill(displayName);
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");
}

test.describe("PROD-021 T2 — Multi-Channel Notification History", () => {
  test("supports channel filtering, unread-only compatibility, strict In-App read rules, recovery navigation, and mobile layout", async ({
    page,
  }) => {
    const historyRequests: URL[] = [];
    const settingsWriteRequests: string[] = [];
    let inAppReadAt: string | null = null;

    page.on("request", (req) => {
      const method = req.method();
      const url = req.url();
      if (
        (method === "PUT" || method === "POST" || method === "DELETE") &&
        (url.includes("/api/notifications/preferences") ||
          url.includes("/api/notifications/email/") ||
          url.includes("/api/notifications/devices"))
      ) {
        settingsWriteRequests.push(`${method} ${url}`);
      }
    });

    await page.route("**/api/notifications/unread-count", async (route) => {
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ count: inAppReadAt ? 0 : 1 }),
      });
    });

    await page.route(
      (url) => url.pathname === "/api/notifications/history",
      async (route) => {
        if (route.request().method() !== "GET") {
          await route.fallback();
          return;
        }
        const url = new URL(route.request().url());
        historyRequests.push(url);
        const channel = url.searchParams.get("channel");
        const unreadOnly = url.searchParams.get("unreadOnly") === "true";

        const allItems = [
          {
            id: "00000000-0000-0000-0000-000000000201",
            type: "aired",
            channel: "in_app",
            title: "InApp Episode Aired",
            body: "Season 1 Episode 1 is available.",
            url: null,
            showId: null,
            episodeReleaseId: null,
            sentAt: "2026-12-02T12:00:00Z",
            deliveryStatus: "delivered",
            readAt: inAppReadAt,
          },
          {
            id: "00000000-0000-0000-0000-000000000202",
            type: "aired",
            channel: "web_push",
            title: "Push Expired Alert",
            body: "Push delivery attempt.",
            url: null,
            showId: null,
            episodeReleaseId: null,
            sentAt: "2026-12-02T11:55:00Z",
            deliveryStatus: "expired_subscription",
            readAt: null,
          },
          {
            id: "00000000-0000-0000-0000-000000000203",
            type: "upcoming_reminder",
            channel: "email",
            title: "Email Failed Reminder",
            body: "Email delivery attempt.",
            url: null,
            showId: null,
            episodeReleaseId: null,
            sentAt: "2026-12-02T11:50:00Z",
            deliveryStatus: "failed",
            readAt: null,
          },
        ];

        const filtered = allItems.filter((item) => {
          if (channel && item.channel !== channel) return false;
          if (unreadOnly && (item.channel !== "in_app" || item.readAt !== null)) return false;
          return true;
        });

        await route.fulfill({
          status: 200,
          contentType: "application/json",
          body: JSON.stringify({
            items: filtered,
            page: 1,
            pageSize: 20,
            totalCount: filtered.length,
            totalPages: filtered.length > 0 ? 1 : 0,
          }),
        });
      },
    );

    await page.route("**/api/notifications/history/*/read", async (route) => {
      inAppReadAt = "2026-12-02T14:00:00Z";
      await route.fulfill({ status: 204 });
    });

    await registerFreshUser(page, "E2E PROD021 Viewer");
    await page.goto("/notifications?tab=history");

    // 1. All channels view omits channel param, clarifies In-app scope for Mark all read, and shows badges.
    await expect(page.getByText("InApp Episode Aired")).toBeVisible();
    await expect(page.getByText("Push Expired Alert")).toBeVisible();
    await expect(page.getByText("Email Failed Reminder")).toBeVisible();
    await expect(
      page.getByRole("button", {
        name: /mark all as read \(in-app\)|tümünü okundu işaretle \(uygulama içi\)/i,
      }),
    ).toBeVisible();
    expect(historyRequests[0].searchParams.has("channel")).toBe(false);

    // 2. External rows with readAt=null never expose Mark read.
    const pushCard = page.getByTestId("history-item-00000000-0000-0000-0000-000000000202");
    await expect(pushCard.getByText(/^(subscription expired|abonelik süresi doldu)$/i)).toBeVisible();
    await expect(pushCard.getByRole("button", { name: /mark read|okundu işaretle/i })).toHaveCount(0);

    const emailCard = page.getByTestId("history-item-00000000-0000-0000-0000-000000000203");
    await expect(emailCard.getByText(/^(delivery failed|gönderim başarısız)$/i)).toBeVisible();
    await expect(emailCard.getByRole("button", { name: /mark read|okundu işaretle/i })).toHaveCount(0);

    // 3. In-App Mark read works and removes Unread state.
    const inAppCard = page.getByTestId("history-item-00000000-0000-0000-0000-000000000201");
    await expect(inAppCard.getByText(/delivered|teslim edildi/i)).toBeVisible();
    await inAppCard.getByRole("button", { name: /mark read|okundu işaretle/i }).click();
    await expect(inAppCard.getByRole("button", { name: /mark read|okundu işaretle/i })).toHaveCount(0);

    // 4. Enable Unread only on In-App, then switch to Email and Browser Push -> clears unreadOnly, zero invalid requests.
    const filterGroup = page.getByRole("group", { name: /filter by channel|kanala göre filtrele/i });
    await filterGroup.getByRole("button", { name: /^(in-app|uygulama içi)$/i }).click();
    const unreadSwitch = page.getByRole("switch", { name: /unread only|yalnızca okunmamış/i });
    await unreadSwitch.click();
    await expect(unreadSwitch).toHaveAttribute("aria-checked", "true");

    await filterGroup.getByRole("button", { name: /^(email|e-posta)$/i }).click();
    await expect(page.getByText("Email Failed Reminder")).toBeVisible();
    await expect(unreadSwitch).toBeDisabled();
    await expect(unreadSwitch).toHaveAttribute("aria-checked", "false");
    await expect(page.getByRole("button", { name: /mark all as read|tümünü okundu işaretle/i })).toHaveCount(
      0,
    );

    await filterGroup.getByRole("button", { name: /^(browser push|tarayıcı bildirimi)$/i }).click();
    await expect(page.getByText("Push Expired Alert")).toBeVisible();
    await expect(unreadSwitch).toBeDisabled();
    await expect(page.getByRole("button", { name: /mark all as read|tümünü okundu işaretle/i })).toHaveCount(
      0,
    );

    expect(historyRequests.some((url) => url.searchParams.get("channel") === "email")).toBe(true);
    expect(historyRequests.some((url) => url.searchParams.get("channel") === "web_push")).toBe(true);
    for (const url of historyRequests) {
      const ch = url.searchParams.get("channel");
      if (ch === "email" || ch === "web_push") {
        expect(url.searchParams.get("unreadOnly")).not.toBe("true");
      }
    }

    // 5. Recovery links navigate to verified Settings anchors with zero settings mutations.
    await filterGroup.getByRole("button", { name: /^(all channels|tüm kanallar)$/i }).click();
    await page
      .getByTestId("history-item-00000000-0000-0000-0000-000000000203")
      .getByRole("link", { name: /review email settings|e-posta ayarlarını incele/i })
      .click();
    await expect(page).toHaveURL(/\/settings#email-notifications$/);
    await expect(page.locator("#email-notifications")).toBeVisible();

    await page.goto("/notifications?tab=history");
    await page
      .getByTestId("history-item-00000000-0000-0000-0000-000000000202")
      .getByRole("link", { name: /review notification settings|bildirim ayarlarını incele/i })
      .click();
    await expect(page).toHaveURL(/\/settings#notification-preferences$/);
    await expect(page.locator("#notification-preferences")).toBeVisible();
    expect(settingsWriteRequests).toEqual([]);

    // 6. Mobile 375x812 viewport smoke check — no horizontal overflow.
    await page.setViewportSize({ width: 375, height: 812 });
    await page.goto("/notifications?tab=history");
    await expect(page.getByText("Email Failed Reminder")).toBeVisible();
    const hasOverflow = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
    expect(hasOverflow).toBe(false);
  });
});
