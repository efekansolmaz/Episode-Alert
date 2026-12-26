import { readFile } from "node:fs/promises";
import { expect, test } from "@playwright/test";

interface ExportPayload {
  schemaVersion: number;
  watchlist: Array<{
    title: string;
    trackingStatus: string;
    isFavorite: boolean;
  }>;
  watchedEpisodes: Array<{
    showTitle: string;
    seasonNumber: number;
    episodeNumber: number;
  }>;
}

test("M3.1-M3.3 journeys: Up Next persistence, Statistics KPIs, iCalendar lifecycle, and verified exports", async ({
  page,
  request,
}) => {
  const email = `e2e_m3_${Date.now()}_${Math.random().toString(36).slice(2, 6)}@example.com`;
  const password = "SecurePassword123";

  // 1. Register isolated user, import Fixture Chronicles, and follow it
  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill("E2E M3 Viewer");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);
  await page.getByRole("button", { name: /create account|hesap oluştur/i }).click();
  await expect(page).toHaveURL("/");

  await page.goto("/discover");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await page.getByText("Fixture Chronicles").first().click();
  await expect(page).toHaveURL(/\/shows\/[0-9a-f-]+/i);
  await expect(page.getByRole("heading", { name: "Fixture Chronicles" })).toBeVisible();

  await page.getByRole("button", { name: /^follow$|^takip et$/i }).click();
  await expect(page.getByRole("button", { name: /unfollow|takibi bırak/i })).toBeVisible();

  // 2. M3.1 Dashboard Up Next: landmark region, mark-watched feedback/transition, and reload persistence
  await page.goto("/");
  const upNextRegion = page.getByRole("region", { name: /up next to watch|sıradaki izlenecekler/i });
  await expect(upNextRegion).toBeVisible();
  await expect(upNextRegion.getByRole("link", { name: "Fixture Chronicles" })).toBeVisible();
  await expect(upNextRegion.getByText(/S01E01|S01B01/i)).toBeVisible();

  const markUpNextBtn = upNextRegion.getByRole("button", {
    name: /mark watched fixture chronicles s01e01|izlendi işaretle fixture chronicles s01b01/i,
  });
  await expect(markUpNextBtn).toBeVisible();
  await markUpNextBtn.click();

  await expect(
    page.getByText(
      /marked fixture chronicles s01e01 as watched|fixture chronicles s01b01 izlendi olarak işaretlendi/i,
    ),
  ).toBeVisible();
  await expect(markUpNextBtn).toHaveCount(0);
  await expect(upNextRegion.getByText(/you're all caught up|hepsini yakaladınız/i)).toBeVisible();

  await page.reload();
  await expect(upNextRegion).toBeVisible();
  await expect(markUpNextBtn).toHaveCount(0);
  await expect(upNextRegion.getByText(/you're all caught up|hepsini yakaladınız/i)).toBeVisible();

  // Favorite Fixture Chronicles on My Shows so Statistics Favorites KPI is verified
  await page.goto("/my-shows");
  await expect(page.getByText("Fixture Chronicles").first()).toBeVisible();
  await page
    .getByRole("button", { name: /^favorite$|^favori$/i })
    .first()
    .click();
  await expect(page.getByRole("button", { name: /remove favorite|favoriden çıkar/i }).first()).toBeVisible();

  // 3. M3.3 Statistics Page: quantitative KPIs, status/type breakdowns, and Recently Watched
  await page.goto("/stats");
  await expect(page.getByRole("heading", { name: /statistics|istatistikler/i })).toBeVisible();

  const totalShowsCard = page.getByText(/total shows|toplam yapım/i).locator("../..");
  await expect(totalShowsCard.locator("p.text-3xl")).toHaveText("1");
  await expect(totalShowsCard.getByText(/1 favorites|1 favori/i)).toBeVisible();

  const watchedEpisodesCard = page.getByText(/watched episodes|izlenen bölümler/i).locator("../..");
  await expect(watchedEpisodesCard.locator("p.text-3xl")).toHaveText("1");

  const byStatusCard = page
    .getByRole("heading", { name: /watchlist by status|duruma göre izleme listesi/i })
    .locator("..");
  await expect(byStatusCard.getByText(/^watching$|^izleniyor$/i)).toBeVisible();
  await expect(byStatusCard.getByText("1 (100%)")).toBeVisible();

  const byTypeCard = page
    .getByRole("heading", { name: /watchlist by type|türe göre izleme listesi/i })
    .locator("..");
  await expect(byTypeCard.getByText(/tv series|diziler/i)).toBeVisible();
  await expect(byTypeCard.getByText("1 (100%)")).toBeVisible();

  const recentlyWatchedCard = page
    .getByRole("heading", { name: /recently watched|son izlenenler/i })
    .locator("..");
  await expect(recentlyWatchedCard.getByText("Fixture Chronicles")).toBeVisible();
  await expect(recentlyWatchedCard.getByText(/S01E01|S01B01/i)).toBeVisible();

  // 4. M3.3 iCalendar Feed Lifecycle: generate -> anonymous 200 -> rotate (old 404, new 200) -> revoke (404)
  await page.goto("/settings");
  const calendarCard = page.locator("#calendar-feed");
  await expect(calendarCard).toBeVisible();
  await expect(calendarCard.getByText(/^not configured$|^yapılandırılmadı$/i)).toBeVisible();

  await calendarCard.getByRole("button", { name: /generate feed url|takvim bağlantısı oluştur/i }).click();
  await expect(calendarCard.getByText(/^active$|^etkin$/i)).toBeVisible();

  const feedUrlInput = calendarCard.getByLabel(
    /private icalendar subscription url|özel icalendar abonelik bağlantısı/i,
  );
  await expect(feedUrlInput).toBeVisible();
  const initialFeedUrl = await feedUrlInput.inputValue();
  expect(initialFeedUrl).toMatch(/\/api\/calendar\/feed\/.+\.ics$/);

  const initialIcsRes = await request.get(initialFeedUrl);
  expect(initialIcsRes.status()).toBe(200);
  expect(initialIcsRes.headers()["content-type"]).toContain("text/calendar");
  expect(initialIcsRes.headers()["cache-control"]).toBe("private, max-age=300");
  const initialIcsBody = await initialIcsRes.text();
  expect(initialIcsBody).toContain("BEGIN:VCALENDAR");
  expect(initialIcsBody).toContain("Fixture Chronicles");

  const [rotateRes] = await Promise.all([
    page.waitForResponse(
      (res) => res.url().includes("/api/calendar/feed/rotate") && res.request().method() === "POST",
    ),
    calendarCard.getByRole("button", { name: /rotate url|bağlantıyı yenile/i }).click(),
  ]);
  expect(rotateRes.status()).toBe(200);
  await expect(feedUrlInput).not.toHaveValue(initialFeedUrl);
  const rotatedFeedUrl = await feedUrlInput.inputValue();
  expect(rotatedFeedUrl).not.toBe(initialFeedUrl);
  expect(rotatedFeedUrl).toMatch(/\/api\/calendar\/feed\/.+\.ics$/);

  const staleIcsRes = await request.get(initialFeedUrl);
  expect(staleIcsRes.status()).toBe(404);

  const rotatedIcsRes = await request.get(rotatedFeedUrl);
  expect(rotatedIcsRes.status()).toBe(200);
  expect(rotatedIcsRes.headers()["content-type"]).toContain("text/calendar");
  const rotatedIcsBody = await rotatedIcsRes.text();
  expect(rotatedIcsBody).toContain("BEGIN:VCALENDAR");
  expect(rotatedIcsBody).toContain("Fixture Chronicles");

  const [revokeRes] = await Promise.all([
    page.waitForResponse(
      (res) => res.url().endsWith("/api/calendar/feed") && res.request().method() === "DELETE",
    ),
    calendarCard.getByRole("button", { name: /^revoke$|^i̇ptal et$|^iptal et$/i }).click(),
  ]);
  expect(revokeRes.status()).toBe(204);
  await expect(feedUrlInput).toHaveCount(0);
  await expect(calendarCard.getByText(/^not configured$|^yapılandırılmadı$/i)).toBeVisible();

  const revokedIcsRes = await request.get(rotatedFeedUrl);
  expect(revokedIcsRes.status()).toBe(404);

  // 5. M3.3 JSON & CSV Export Downloads + Content Validation
  const exportCard = page.locator("#data-export");
  await expect(exportCard).toBeVisible();

  const [jsonDownload, jsonExportRes] = await Promise.all([
    page.waitForEvent("download"),
    page.waitForResponse((res) => res.url().includes("/api/users/me/export?format=json")),
    exportCard.getByRole("button", { name: /download json|json i̇ndir|json indir/i }).click(),
  ]);
  expect(jsonExportRes.status()).toBe(200);
  expect(jsonDownload.suggestedFilename()).toMatch(/^episodealert-export-\d{8}\.json$/);
  await expect(exportCard.getByRole("status")).toHaveText(
    /json export downloaded|json dışa aktarımı indirildi/i,
  );

  const jsonPath = await jsonDownload.path();
  expect(jsonPath).toBeTruthy();
  const rawJson = await readFile(jsonPath!, "utf-8");
  expect(rawJson).not.toMatch(/passwordHash|refreshToken|calendarFeedToken|tokenHash/i);

  const parsedJson = JSON.parse(rawJson) as ExportPayload;
  expect(parsedJson.schemaVersion).toBe(1);
  expect(parsedJson.watchlist).toEqual(
    expect.arrayContaining([
      expect.objectContaining({
        title: "Fixture Chronicles",
        trackingStatus: "watching",
        isFavorite: true,
      }),
    ]),
  );
  expect(parsedJson.watchedEpisodes).toEqual(
    expect.arrayContaining([
      expect.objectContaining({
        showTitle: "Fixture Chronicles",
        seasonNumber: 1,
        episodeNumber: 1,
      }),
    ]),
  );

  const [csvDownload, csvExportRes] = await Promise.all([
    page.waitForEvent("download"),
    page.waitForResponse((res) => res.url().includes("/api/users/me/export?format=csv")),
    exportCard.getByRole("button", { name: /download csv|csv i̇ndir|csv indir/i }).click(),
  ]);
  expect(csvExportRes.status()).toBe(200);
  expect(csvDownload.suggestedFilename()).toMatch(/^episodealert-export-\d{8}\.csv$/);
  await expect(exportCard.getByRole("status")).toHaveText(
    /csv export downloaded|csv dışa aktarımı indirildi/i,
  );

  const csvPath = await csvDownload.path();
  expect(csvPath).toBeTruthy();
  const rawCsv = await readFile(csvPath!, "utf-8");
  const csvLines = rawCsv.trim().split(/\r?\n/);
  expect(csvLines[0]).toBe(
    "record_type,show_title,show_type,tracking_status,is_favorite,notifications_muted,season_number,episode_number,episode_title,runtime_minutes,timestamp_utc,external_ids",
  );
  expect(csvLines.some((line) => /^show,Fixture Chronicles,/.test(line))).toBe(true);
  expect(csvLines.some((line) => /^watched_episode,Fixture Chronicles,.*?,1,1,/.test(line))).toBe(true);
});

test("SEC-002 Nginx proxy permits 1-2 MiB import payloads and rejects >2 MiB with 413 payload_too_large", async ({
  page,
}) => {
  const email = `e2e_sec002_${Date.now()}_${Math.random().toString(36).slice(2, 6)}@example.com`;
  const password = "SecurePassword123";

  await page.goto("/register");
  await page.getByLabel(/display name|görünen ad/i).fill("E2E Import Cap");
  await page.getByLabel(/email/i).fill(email);
  await page.getByLabel(/password|şifre/i).fill(password);

  const [regRes] = await Promise.all([
    page.waitForResponse((r) => r.url().includes("/api/auth/register") && r.request().method() === "POST"),
    page.getByRole("button", { name: /create account|hesap oluştur/i }).click(),
  ]);
  expect(regRes.status()).toBe(201);
  const { accessToken } = (await regRes.json()) as { accessToken: string };
  await expect(page).toHaveURL("/");

  // ~1.4 MiB valid import payload (within MaxWatchlistItems=2000, Title<=300, ExternalId<=128)
  // Previously failed with Nginx default 1m -> 413 HTML; now reaches API cleanly (200 OK).
  const mediumPayload = JSON.stringify({
    schemaVersion: 1,
    watchlist: Array.from({ length: 1400 }, (_, i) => ({
      title: `Import Pad Show ${i} ${"x".repeat(250)}`,
      externalIds: Array.from({ length: 5 }, (_, j) => ({
        provider: "tvmaze",
        externalId: `9999-${i}-${j}-${"z".repeat(95)}`,
      })),
      trackingStatus: "watching",
      isFavorite: false,
      notificationsMuted: false,
    })),
    watchedEpisodes: [],
  });
  expect(Buffer.byteLength(mediumPayload, "utf8")).toBeGreaterThan(1024 * 1024);
  expect(Buffer.byteLength(mediumPayload, "utf8")).toBeLessThan(2 * 1024 * 1024);

  const mediumRes = await page.request.post("/api/users/me/import?dryRun=true", {
    headers: {
      Authorization: `Bearer ${accessToken}`,
      "Content-Type": "application/json",
    },
    data: mediumPayload,
  });
  expect(mediumRes.status()).toBe(200);

  // > 2 MiB payload (< Nginx 3m cap) reaches API controller and returns RFC 7807 413 payload_too_large.
  const hugePayload = JSON.stringify({
    schemaVersion: 1,
    watchlist: [
      {
        title: "y".repeat(2 * 1024 * 1024 + 4096),
        externalIds: [{ provider: "tvmaze", externalId: "9999999" }],
        trackingStatus: "watching",
      },
    ],
    watchedEpisodes: [],
  });
  expect(Buffer.byteLength(hugePayload, "utf8")).toBeGreaterThan(2 * 1024 * 1024);

  const hugeRes = await page.request.post("/api/users/me/import?dryRun=true", {
    headers: {
      Authorization: `Bearer ${accessToken}`,
      "Content-Type": "application/json",
    },
    data: hugePayload,
  });
  expect(hugeRes.status()).toBe(413);
  const hugeJson = (await hugeRes.json()) as { code?: string };
  expect(hugeJson.code).toBe("payload_too_large");
});
