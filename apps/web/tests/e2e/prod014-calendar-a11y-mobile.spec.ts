import { expect, test, type Page } from "@playwright/test";
import type { CalendarItemDto, ThemePreference, UserProfileDto } from "@episodealert/shared-types";

interface ContrastMeasurement {
  label: string;
  foreground: string;
  background: string;
  effectiveOpacity: number;
  ratio: number;
  required: number;
  pass: boolean;
}

interface ThemeAuditReport {
  theme: "light" | "dark";
  view: string;
  measurements: ContrastMeasurement[];
  missingSelectors: string[];
}

const EXPECTED_MONTH_LABELS = [
  "watched-chip.title",
  "watched-chip.code",
  "watched-chip.time",
  "watched-chip.icon",
  "watched-chip.border",
  "unwatched-chip.title",
  "unwatched-chip.code",
  "unwatched-chip.time",
  "day-cell.today-number",
  "day-cell.today-label",
  "day-cell.focus-indicator",
  "day-cell.in-month-number",
  "day-cell.out-of-month-number",
] as const;

const EXPECTED_AGENDA_LABELS = [
  "agenda.date-heading",
  "agenda.watched-badge",
  "agenda.card-title",
  "agenda.watch-toggle",
] as const;

const EXPECTED_EMPTY_AGENDA_LABELS = ["empty-state.message", "empty-state.reset-button"] as const;

function assertExactCoverage(report: ThemeAuditReport, expectedLabels: readonly string[]) {
  expect(
    report.missingSelectors,
    `Missing required selectors in ${report.theme}/${report.view}: ${JSON.stringify(report.missingSelectors)}`,
  ).toEqual([]);
  expect(
    report.measurements,
    `Expected exactly ${expectedLabels.length} measurements in ${report.theme}/${report.view}`,
  ).toHaveLength(expectedLabels.length);
  expect(
    report.measurements.map((m) => m.label).sort(),
    `Measurement labels mismatch in ${report.theme}/${report.view}`,
  ).toEqual([...expectedLabels].sort());
}

function getTodayUtcKey(): string {
  return new Date().toISOString().slice(0, 10);
}

function addDaysUtcKey(dateKey: string, deltaDays: number): string {
  const [y, m, d] = dateKey.split("-").map(Number);
  const dt = new Date(Date.UTC(y, m - 1, d + deltaDays));
  return dt.toISOString().slice(0, 10);
}

function makeProfile(theme: ThemePreference): UserProfileDto {
  return {
    id: "prod014-e2e-user",
    email: "prod014.e2e@example.com",
    displayName: "Calendar Auditor",
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language: "en",
      timeZone: "UTC",
      defaultCountryCode: "US",
      theme,
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: "US", isPrimary: true }],
  };
}

function makeCalendarItems(todayKey: string, watchedState: { ep1: boolean }): CalendarItemDto[] {
  const nextDayKey = addDaysUtcKey(todayKey, 1);
  return [
    {
      releaseId: "rel-e2e-watched",
      episodeId: "ep-e2e-watched",
      showId: "show-e2e-watched",
      showTitle: "The Extraordinary Chronicles of the Intergalactic Federation Extended Edition",
      showType: "tv",
      posterUrl: null,
      seasonNumber: 1,
      episodeNumber: 3,
      episodeName: "Signal Beyond the Outer Rim",
      scheduledAtUtc: `${todayKey}T18:00:00Z`,
      isTimeKnown: true,
      countryCode: "US",
      isRegionalMatch: true,
      status: "aired_confirmed",
      confidence: "high",
      source: "tvmaze",
      network: "HBO",
      platform: null,
      isFollowed: true,
      isWatched: watchedState.ep1,
      lastVerifiedAt: `${todayKey}T19:00:00Z`,
      isDemo: false,
    },
    {
      releaseId: "rel-e2e-unwatched-long",
      episodeId: "ep-e2e-unwatched-long",
      showId: "show-e2e-unwatched-long",
      showTitle: "Midnight Observatory of Forgotten Constellations",
      showType: "tv",
      posterUrl: null,
      seasonNumber: 2,
      episodeNumber: 11,
      episodeName: "Eclipse Protocol",
      scheduledAtUtc: `${todayKey}T20:00:00Z`,
      isTimeKnown: true,
      countryCode: "US",
      isRegionalMatch: true,
      status: "scheduled",
      confidence: "high",
      source: "tvmaze",
      network: "FX",
      platform: null,
      isFollowed: true,
      isWatched: false,
      lastVerifiedAt: `${todayKey}T12:00:00Z`,
      isDemo: false,
    },
    {
      releaseId: "rel-e2e-anime",
      episodeId: "ep-e2e-anime",
      showId: "show-e2e-anime",
      showTitle: "Neon Horizon",
      showType: "anime",
      posterUrl: null,
      seasonNumber: 1,
      episodeNumber: 5,
      episodeName: "Glass Sky",
      scheduledAtUtc: `${todayKey}T22:00:00Z`,
      isTimeKnown: true,
      countryCode: "US",
      isRegionalMatch: true,
      status: "delayed",
      confidence: "medium",
      source: "anilist",
      network: "Crunchyroll",
      platform: null,
      isFollowed: true,
      isWatched: false,
      lastVerifiedAt: `${todayKey}T12:00:00Z`,
      isDemo: false,
    },
    {
      releaseId: "rel-e2e-next-day",
      episodeId: "ep-e2e-next-day",
      showId: "show-e2e-next-day",
      showTitle: "Amber Line",
      showType: "tv",
      posterUrl: null,
      seasonNumber: 1,
      episodeNumber: 2,
      episodeName: "Crossing",
      scheduledAtUtc: `${nextDayKey}T19:00:00Z`,
      isTimeKnown: true,
      countryCode: "US",
      isRegionalMatch: true,
      status: "scheduled",
      confidence: "high",
      source: "tvmaze",
      network: "HBO",
      platform: null,
      isFollowed: true,
      isWatched: false,
      lastVerifiedAt: `${todayKey}T12:00:00Z`,
      isDemo: false,
    },
  ];
}

async function setupCalendarApiMocks(
  page: Page,
  options: {
    initialTheme: "light" | "dark";
    initialWatched?: boolean;
  },
) {
  const todayKey = getTodayUtcKey();
  const state = {
    theme: options.initialTheme as ThemePreference,
    ep1Watched: options.initialWatched ?? true,
    putCount: 0,
    deleteCount: 0,
  };

  await page.addInitScript((theme: string) => {
    localStorage.setItem("ea_theme", theme);
  }, options.initialTheme);

  await page.route("**/api/**", async (route) => {
    const req = route.request();
    const url = new URL(req.url());
    const path = url.pathname;
    const method = req.method();

    if (path === "/api/auth/refresh" && method === "POST") {
      const profile = makeProfile(state.theme);
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          accessToken: "prod014-e2e-token",
          expiresAt: "2099-01-01T00:00:00Z",
          user: {
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
            createdAt: profile.createdAt,
          },
        }),
      });
    }

    if (path === "/api/users/me" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(makeProfile(state.theme)),
      });
    }

    if (path === "/api/users/me/preferences" && method === "PUT") {
      const body = req.postDataJSON() as { theme?: ThemePreference };
      if (body?.theme) state.theme = body.theme;
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(makeProfile(state.theme)),
      });
    }

    if (path === "/api/notifications/unread-count") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ count: 0 }),
      });
    }

    if (path === "/api/users/me/streaming-services" && method === "GET") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({ items: [] }),
      });
    }

    if (path === "/api/regions") {
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify([
          { code: "US", name: "United States" },
          { code: "TR", name: "Türkiye" },
          { code: "GB", name: "United Kingdom" },
        ]),
      });
    }

    if (path === "/api/platforms") {
      const country = url.searchParams.get("country") ?? "US";
      const platforms =
        country === "TR"
          ? [{ id: "plat-tr-blutv", name: "BluTV", logoUrl: null, websiteUrl: null }]
          : country === "GB"
            ? [{ id: "plat-gb-bbc", name: "BBC iPlayer", logoUrl: null, websiteUrl: null }]
            : [{ id: "plat-us-hulu", name: "Hulu", logoUrl: null, websiteUrl: null }];
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(platforms),
      });
    }

    if (path === "/api/calendar" && method === "GET") {
      const statusFilter = url.searchParams.get("status");
      const typeFilter = url.searchParams.get("showType");
      let items = makeCalendarItems(todayKey, { ep1: state.ep1Watched });
      if (statusFilter) {
        items = items.filter((item) => item.status === statusFilter);
      }
      if (typeFilter) {
        items = items.filter((item) => item.showType === typeFilter);
      }
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          country: url.searchParams.get("country") ?? "US",
          timeZone: url.searchParams.get("timeZone") ?? "UTC",
          from: url.searchParams.get("from") ?? todayKey,
          to: url.searchParams.get("to") ?? todayKey,
          items,
        }),
      });
    }

    if (path.startsWith("/api/episodes/") && path.endsWith("/progress") && method === "PUT") {
      state.putCount += 1;
      state.ep1Watched = true;
      const episodeId = path.split("/")[3] ?? "ep-e2e-watched";
      return route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          episodeId,
          showId: "show-e2e-watched",
          watchedAt: `${todayKey}T23:00:00Z`,
        }),
      });
    }

    if (path.startsWith("/api/episodes/") && path.endsWith("/progress") && method === "DELETE") {
      state.deleteCount += 1;
      state.ep1Watched = false;
      return route.fulfill({ status: 204 });
    }

    return route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify([]),
    });
  });

  return { todayKey, state };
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

async function auditCalendarContrast(
  page: Page,
  theme: "light" | "dark",
  view: "month" | "agenda" | "empty-agenda",
  todayKey: string,
): Promise<ThemeAuditReport> {
  await waitForStylesSettled(page);
  const { measurements, missingSelectors } = await page.evaluate(
    ({ viewMode, targetDateKey }) => {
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
        const data = ctx.getImageData(0, 0, 1, 1).data;
        return [data[0], data[1], data[2], data[3] / 255];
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

      const contrastRatio = (fg: [number, number, number], bg: [number, number, number]) => {
        const l1 = luminance(fg);
        const l2 = luminance(bg);
        return Number(((Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05)).toFixed(2));
      };

      const rgbLabel = (rgb: [number, number, number]) => `rgb(${rgb.map((v) => Math.round(v)).join(", ")})`;

      const getEffectiveOpacity = (el: HTMLElement): number => {
        let opacity = 1;
        let cur: HTMLElement | null = el;
        while (cur) {
          const parsed = Number.parseFloat(getComputedStyle(cur).opacity);
          if (Number.isFinite(parsed)) opacity *= parsed;
          cur = cur.parentElement;
        }
        return opacity;
      };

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
        let resolved = baseBg;
        for (const layer of layers) {
          resolved = composite(layer, resolved);
        }
        return resolved;
      };

      const measure = (
        label: string,
        fgRaw: string,
        bgRgb: [number, number, number],
        required: number,
        effectiveOpacity = 1,
      ): ContrastMeasurement => {
        const fgRgba = parseColor(fgRaw) ?? [0, 0, 0, 1];
        const fgAlpha = fgRgba[3] * effectiveOpacity;
        const fg = composite([fgRgba[0], fgRgba[1], fgRgba[2], fgAlpha], bgRgb);
        const ratio = contrastRatio(fg, bgRgb);
        return {
          label,
          foreground: rgbLabel(fg),
          background: rgbLabel(bgRgb),
          effectiveOpacity: Number(effectiveOpacity.toFixed(2)),
          ratio,
          required,
          pass: ratio >= required,
        };
      };

      const results: ContrastMeasurement[] = [];
      const missing: string[] = [];

      if (viewMode === "month") {
        const watchedChip = document.querySelector<HTMLElement>('[data-watched="true"]');
        if (!watchedChip) {
          missing.push(
            "watched-chip.title",
            "watched-chip.code",
            "watched-chip.time",
            "watched-chip.icon",
            "watched-chip.border",
          );
        } else {
          const chipBg = resolveBg(watchedChip);
          const cellBg = resolveBg(watchedChip, true);
          const chipOpacity = getEffectiveOpacity(watchedChip);
          const titleEl = watchedChip.querySelector("span.truncate");
          const codeEl = watchedChip.querySelector("span.font-mono");
          const timeEl = watchedChip.querySelector("span.hidden.sm\\:inline");
          const iconEl = watchedChip.querySelector<HTMLElement>('[data-testid="calendar-chip-watched-icon"]');

          if (titleEl) {
            results.push(
              measure("watched-chip.title", getComputedStyle(titleEl).color, chipBg, 4.5, chipOpacity),
            );
          } else {
            missing.push("watched-chip.title");
          }
          if (codeEl) {
            results.push(
              measure("watched-chip.code", getComputedStyle(codeEl).color, chipBg, 4.5, chipOpacity),
            );
          } else {
            missing.push("watched-chip.code");
          }
          if (timeEl) {
            results.push(
              measure("watched-chip.time", getComputedStyle(timeEl).color, chipBg, 4.5, chipOpacity),
            );
          } else {
            missing.push("watched-chip.time");
          }
          if (iconEl) {
            results.push(
              measure("watched-chip.icon", getComputedStyle(iconEl).color, chipBg, 3.0, chipOpacity),
            );
          } else {
            missing.push("watched-chip.icon");
          }
          results.push(
            measure(
              "watched-chip.border",
              getComputedStyle(watchedChip).borderTopColor,
              cellBg,
              3.0,
              chipOpacity,
            ),
          );
        }

        const unwatchedChip = Array.from(document.querySelectorAll<HTMLElement>('[role="gridcell"] a')).find(
          (el) => el.getAttribute("data-watched") !== "true",
        );
        if (!unwatchedChip) {
          missing.push("unwatched-chip.title", "unwatched-chip.code", "unwatched-chip.time");
        } else {
          const chipBg = resolveBg(unwatchedChip);
          const chipOpacity = getEffectiveOpacity(unwatchedChip);
          const titleEl = unwatchedChip.querySelector("span.truncate");
          const codeEl = unwatchedChip.querySelector("span.font-mono");
          const timeEl = unwatchedChip.querySelector("span.hidden.sm\\:inline");

          if (titleEl) {
            results.push(
              measure("unwatched-chip.title", getComputedStyle(titleEl).color, chipBg, 4.5, chipOpacity),
            );
          } else {
            missing.push("unwatched-chip.title");
          }
          if (codeEl) {
            results.push(
              measure("unwatched-chip.code", getComputedStyle(codeEl).color, chipBg, 4.5, chipOpacity),
            );
          } else {
            missing.push("unwatched-chip.code");
          }
          if (timeEl) {
            results.push(
              measure("unwatched-chip.time", getComputedStyle(timeEl).color, chipBg, 4.5, chipOpacity),
            );
          } else {
            missing.push("unwatched-chip.time");
          }
        }

        const todayCell = document.querySelector<HTMLElement>(`[data-date="${targetDateKey}"]`);
        if (!todayCell) {
          missing.push("day-cell.today-number", "day-cell.today-label", "day-cell.focus-indicator");
        } else {
          const todayBg = resolveBg(todayCell);
          const todayNum = todayCell.querySelector<HTMLElement>("span");
          if (todayNum) {
            const numBg = resolveBg(todayNum);
            results.push(measure("day-cell.today-number", getComputedStyle(todayNum).color, numBg, 4.5));
          } else {
            missing.push("day-cell.today-number");
          }
          const todayLabel = Array.from(todayCell.querySelectorAll<HTMLElement>("span")).find(
            (s) => s.textContent?.trim().toLowerCase() === "today",
          );
          if (todayLabel) {
            results.push(measure("day-cell.today-label", getComputedStyle(todayLabel).color, todayBg, 4.5));
          } else {
            missing.push("day-cell.today-label");
          }
          todayCell.focus();
          const focusedStyle = getComputedStyle(todayCell);
          const parentBg = resolveBg(todayCell, true);
          const ringColorMatch = focusedStyle.boxShadow.match(/rgba?\([^)]+\)/);
          const indicatorColor =
            focusedStyle.outlineStyle !== "none" && parseFloat(focusedStyle.outlineWidth) > 0
              ? focusedStyle.outlineColor
              : (ringColorMatch?.[0] ?? focusedStyle.borderTopColor);
          results.push(measure("day-cell.focus-indicator", indicatorColor, parentBg, 3.0));
        }

        const allCells = Array.from(document.querySelectorAll<HTMLElement>('[role="gridcell"]'));
        const currentMonthCell = allCells.find(
          (cell) => !cell.hasAttribute("data-today") && !cell.hasAttribute("data-outside-month"),
        );
        if (!currentMonthCell) {
          missing.push("day-cell.in-month-number");
        } else {
          const numEl = currentMonthCell.querySelector<HTMLElement>("span");
          if (numEl) {
            results.push(
              measure(
                "day-cell.in-month-number",
                getComputedStyle(numEl).color,
                resolveBg(currentMonthCell),
                4.5,
              ),
            );
          } else {
            missing.push("day-cell.in-month-number");
          }
        }

        const outOfMonthCell = allCells.find((cell) => cell.getAttribute("data-outside-month") === "true");
        if (!outOfMonthCell) {
          missing.push("day-cell.out-of-month-number");
        } else {
          const numEl = outOfMonthCell.querySelector<HTMLElement>("span");
          if (numEl) {
            const effOpacity = getEffectiveOpacity(numEl);
            const cellOuterBg = resolveBg(outOfMonthCell, true);
            const cellOwnBg = parseColor(getComputedStyle(outOfMonthCell).backgroundColor);
            const effectiveCellBg = cellOwnBg
              ? composite([cellOwnBg[0], cellOwnBg[1], cellOwnBg[2], cellOwnBg[3] * effOpacity], cellOuterBg)
              : cellOuterBg;
            results.push(
              measure(
                "day-cell.out-of-month-number",
                getComputedStyle(numEl).color,
                effectiveCellBg,
                4.5,
                effOpacity,
              ),
            );
          } else {
            missing.push("day-cell.out-of-month-number");
          }
        }
      }

      if (viewMode === "agenda") {
        const heading = document.querySelector<HTMLElement>("main h3");
        if (heading) {
          results.push(
            measure("agenda.date-heading", getComputedStyle(heading).color, resolveBg(heading), 4.5),
          );
        } else {
          missing.push("agenda.date-heading");
        }
        const watchedBadge = Array.from(document.querySelectorAll<HTMLElement>("main span")).find(
          (el) => el.textContent?.trim() === "Watched" && !el.closest("button"),
        );
        if (watchedBadge) {
          const badgeContainer = watchedBadge.closest("span.rounded-full") as HTMLElement | null;
          results.push(
            measure(
              "agenda.watched-badge",
              getComputedStyle(watchedBadge).color,
              resolveBg(badgeContainer ?? watchedBadge),
              4.5,
            ),
          );
        } else {
          missing.push("agenda.watched-badge");
        }
        const cardTitle = document.querySelector<HTMLElement>("main a[href^='/shows/'].font-semibold");
        if (cardTitle) {
          results.push(
            measure("agenda.card-title", getComputedStyle(cardTitle).color, resolveBg(cardTitle), 4.5),
          );
        } else {
          missing.push("agenda.card-title");
        }
        const toggleBtn = document.querySelector<HTMLElement>("main button[aria-pressed]");
        if (toggleBtn) {
          results.push(
            measure("agenda.watch-toggle", getComputedStyle(toggleBtn).color, resolveBg(toggleBtn), 4.5),
          );
        } else {
          missing.push("agenda.watch-toggle");
        }
      }

      if (viewMode === "empty-agenda") {
        const emptyText = Array.from(document.querySelectorAll<HTMLElement>("main p")).find((el) =>
          el.textContent?.includes("No episode releases match"),
        );
        if (emptyText) {
          results.push(
            measure("empty-state.message", getComputedStyle(emptyText).color, resolveBg(emptyText), 4.5),
          );
        } else {
          missing.push("empty-state.message");
        }
        const resetBtn = Array.from(document.querySelectorAll<HTMLElement>("main button")).find((el) =>
          el.textContent?.includes("Reset filters"),
        );
        if (resetBtn) {
          results.push(
            measure("empty-state.reset-button", getComputedStyle(resetBtn).color, resolveBg(resetBtn), 4.5),
          );
        } else {
          missing.push("empty-state.reset-button");
        }
      }

      return { measurements: results, missingSelectors: missing };
    },
    { viewMode: view, targetDateKey: todayKey },
  );

  return { theme, view, measurements, missingSelectors };
}

test.describe("PROD-014 Task 4 — WCAG 2.2 AA Contrast, 390px Mobile Overflow & URL/Watch E2E", () => {
  for (const theme of ["light", "dark"] as const) {
    test(`audits computed WCAG 2.2 AA contrast in ${theme} theme across Month, Agenda, and Empty states`, async ({
      page,
    }) => {
      const { todayKey } = await setupCalendarApiMocks(page, { initialTheme: theme, initialWatched: true });

      await page.goto("/calendar");
      await expect(page.getByRole("grid")).toBeVisible();
      await expect(page.locator("html")).toHaveClass(new RegExp(theme));

      const monthReport = await auditCalendarContrast(page, theme, "month", todayKey);
      console.log(`CONTRAST_REPORT ${JSON.stringify(monthReport)}`);

      await page.getByRole("button", { name: "Agenda" }).click();
      await expect(page.getByRole("button", { name: /unmark watched/i })).toBeVisible();
      const agendaReport = await auditCalendarContrast(page, theme, "agenda", todayKey);
      console.log(`CONTRAST_REPORT ${JSON.stringify(agendaReport)}`);

      await page.getByLabel("Release status").selectOption("unknown");
      await expect(page.getByText(/no episode releases match/i)).toBeVisible();
      const emptyReport = await auditCalendarContrast(page, theme, "empty-agenda", todayKey);
      console.log(`CONTRAST_REPORT ${JSON.stringify(emptyReport)}`);

      assertExactCoverage(monthReport, EXPECTED_MONTH_LABELS);
      assertExactCoverage(agendaReport, EXPECTED_AGENDA_LABELS);
      assertExactCoverage(emptyReport, EXPECTED_EMPTY_AGENDA_LABELS);

      const failures = [
        ...monthReport.measurements,
        ...agendaReport.measurements,
        ...emptyReport.measurements,
      ].filter((m) => !m.pass);
      expect(failures, `WCAG contrast failures in ${theme}: ${JSON.stringify(failures, null, 2)}`).toEqual(
        [],
      );
    });
  }

  test("verifies zero horizontal overflow, truncation, icon visibility, and no overlap at 390px across Month, Week, and Agenda", async ({
    page,
  }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    const { todayKey } = await setupCalendarApiMocks(page, { initialTheme: "dark", initialWatched: true });

    await page.goto("/calendar?type=tv");
    await expect(page.getByRole("grid")).toBeVisible();

    const inspectMobileLayout = async (viewName: string) => {
      await waitForStylesSettled(page);
      const metrics = await page.evaluate(
        ({ name, targetDateKey }) => {
          const doc = document.documentElement;
          const scrollWidth = doc.scrollWidth;
          const clientWidth = doc.clientWidth;
          const nestedInteractive = document.querySelectorAll("a button, button a").length;

          const controls = Array.from(
            document.querySelectorAll<HTMLElement>(
              'main button, main select, main a[href="/settings#calendar-feed"]',
            ),
          ).filter((el) => {
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
          });

          const outOfViewportControls: Array<{ text: string; right: number }> = [];
          const overlaps: Array<{ a: string; b: string }> = [];
          for (let i = 0; i < controls.length; i++) {
            const r1 = controls[i].getBoundingClientRect();
            const label1 =
              controls[i].getAttribute("aria-label") ??
              controls[i].textContent?.trim() ??
              controls[i].tagName;
            if (r1.right > clientWidth + 1 || r1.left < -1) {
              outOfViewportControls.push({ text: label1, right: Number(r1.right.toFixed(1)) });
            }
            for (let j = i + 1; j < controls.length; j++) {
              const r2 = controls[j].getBoundingClientRect();
              const horizOverlap = Math.min(r1.right, r2.right) - Math.max(r1.left, r2.left);
              const vertOverlap = Math.min(r1.bottom, r2.bottom) - Math.max(r1.top, r2.top);
              if (horizOverlap > 2 && vertOverlap > 2) {
                const label2 =
                  controls[j].getAttribute("aria-label") ??
                  controls[j].textContent?.trim() ??
                  controls[j].tagName;
                overlaps.push({ a: label1, b: label2 });
              }
            }
          }

          let watchedIconVisible = false;
          let watchedIconRight = 0;
          let chipOverflowCount = 0;
          let longTitleTruncated = false;
          let codeVisibleCount = 0;

          if (name === "month" || name === "week") {
            const todayCell = document.querySelector<HTMLElement>(`[data-date="${targetDateKey}"]`);
            const cellRect = todayCell?.getBoundingClientRect();
            const chips = Array.from(todayCell?.querySelectorAll<HTMLElement>("a") ?? []);
            for (const chip of chips) {
              const chipRect = chip.getBoundingClientRect();
              if (cellRect && chipRect.right > cellRect.right + 1.5) {
                chipOverflowCount += 1;
              }
              const codeEl = chip.querySelector<HTMLElement>("span.font-mono");
              if (codeEl) {
                const codeRect = codeEl.getBoundingClientRect();
                if (codeRect.width > 0 && codeRect.height > 0 && codeRect.right <= chipRect.right + 1.5) {
                  codeVisibleCount += 1;
                }
              }
              const titleEl = chip.querySelector<HTMLElement>("span.truncate");
              if (titleEl && titleEl.scrollWidth > titleEl.clientWidth) {
                longTitleTruncated = true;
              }
            }
            const icon = todayCell?.querySelector<HTMLElement>('[data-testid="calendar-chip-watched-icon"]');
            if (icon) {
              const r = icon.getBoundingClientRect();
              watchedIconRight = Number(r.right.toFixed(1));
              watchedIconVisible = r.width >= 10 && r.height >= 10 && r.right <= clientWidth + 1;
            }
          }

          return {
            name,
            scrollWidth,
            clientWidth,
            nestedInteractive,
            outOfViewportControls,
            overlaps,
            watchedIconVisible,
            watchedIconRight,
            chipOverflowCount,
            longTitleTruncated,
            codeVisibleCount,
          };
        },
        { name: viewName, targetDateKey: todayKey },
      );

      console.log(`MOBILE_390_REPORT ${JSON.stringify(metrics)}`);
      expect(metrics.scrollWidth, `${viewName} horizontal overflow`).toBeLessThanOrEqual(metrics.clientWidth);
      expect(metrics.nestedInteractive, `${viewName} nested interactive elements`).toBe(0);
      expect(metrics.outOfViewportControls, `${viewName} controls out of 390px viewport`).toEqual([]);
      expect(metrics.overlaps, `${viewName} overlapping interactive controls`).toEqual([]);
      if (viewName === "month" || viewName === "week") {
        expect(metrics.watchedIconVisible, `${viewName} watched icon visibility at 390px`).toBe(true);
        expect(metrics.chipOverflowCount, `${viewName} chips overflowing parent cell`).toBe(0);
        expect(metrics.longTitleTruncated, `${viewName} long title should truncate`).toBe(true);
        expect(
          metrics.codeVisibleCount,
          `${viewName} episode codes visible inside chips`,
        ).toBeGreaterThanOrEqual(2);
      }
    };

    // Wait for Reset filters to confirm active filter bar renders at 390px too
    await expect(page.getByRole("button", { name: "Reset filters" })).toBeVisible();
    await inspectMobileLayout("month");

    await page.getByRole("button", { name: "Week" }).click();
    await expect(page.getByRole("grid")).toBeVisible();
    await inspectMobileLayout("week");

    await page.getByRole("button", { name: "Agenda" }).click();
    await expect(page.getByRole("button", { name: /unmark watched/i })).toBeVisible();
    await inspectMobileLayout("agenda");
  });

  test("preserves URL state across reload/reset and syncs Agenda watch toggles to Month and Week live", async ({
    page,
  }) => {
    const { state } = await setupCalendarApiMocks(page, { initialTheme: "dark", initialWatched: false });

    await page.goto("/calendar");
    await expect(page.getByRole("grid")).toBeVisible();

    // Verify initially unwatched in Month view
    const watchedChipLocator = page.locator('[data-watched="true"]');
    await expect(watchedChipLocator).toHaveCount(0);

    // Apply view, region, status, and switch to Agenda -> verify reload preserves state
    await page.getByRole("button", { name: "Agenda" }).click();
    await page.getByLabel("Region").selectOption("TR");
    await page.getByLabel("Release status").selectOption("aired_confirmed");
    await expect(page).toHaveURL(/view=agenda/);
    await expect(page).toHaveURL(/country=TR/);
    await expect(page).toHaveURL(/status=aired_confirmed/);

    await page.reload();
    await expect(page.getByRole("button", { name: "Agenda" })).toHaveAttribute("aria-pressed", "true");
    await expect(page.getByLabel("Region")).toHaveValue("TR");
    await expect(page.getByLabel("Release status")).toHaveValue("aired_confirmed");

    // Reset filters preserves view=agenda while resetting filter fields
    await page.getByRole("button", { name: "Reset filters" }).first().click();
    await expect(page).toHaveURL(/view=agenda/);
    await expect(page).not.toHaveURL(/country=/);
    await expect(page).not.toHaveURL(/status=/);

    // Mark watched in Agenda -> switch to Month and Week without reload
    await page.getByRole("button", { name: /mark watched .*S01E03/i }).click();
    await expect(page.getByRole("button", { name: /unmark watched .*S01E03/i })).toBeVisible();
    expect(state.putCount).toBe(1);

    await page.getByRole("button", { name: "Month" }).click();
    await expect(page.locator('[data-watched="true"]')).toHaveCount(1);
    await expect(page.getByTestId("calendar-chip-watched-icon")).toBeVisible();

    await page.getByRole("button", { name: "Week" }).click();
    await expect(page.locator('[data-watched="true"]')).toHaveCount(1);
    await expect(page.getByTestId("calendar-chip-watched-icon")).toBeVisible();

    // Unmark in Agenda -> Month clears live
    await page.getByRole("button", { name: "Agenda" }).click();
    await page.getByRole("button", { name: /unmark watched .*S01E03/i }).click();
    await expect(page.getByRole("button", { name: /mark watched .*S01E03/i })).toBeVisible();
    expect(state.deleteCount).toBe(1);

    await page.getByRole("button", { name: "Month" }).click();
    await expect(page.locator('[data-watched="true"]')).toHaveCount(0);
  });
});
