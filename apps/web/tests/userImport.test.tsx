import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import i18n from "@/lib/i18n";
import { api } from "@/lib/utils";
import { DataImportCard } from "@/features/settings/DataImportCard";
import enSettings from "@/locales/en/settings.json";
import trSettings from "@/locales/tr/settings.json";
import { server } from "./setup";
import type { UserImportResultDto } from "@episodealert/shared-types";

const BASE = "http://localhost:3000";

function renderImportCard() {
  api.setAccessToken("test-access-token");
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  });
  const utils = render(
    <QueryClientProvider client={qc}>
      <DataImportCard />
    </QueryClientProvider>,
  );
  return { ...utils, qc };
}

afterEach(async () => {
  cleanup();
  await i18n.changeLanguage("en");
  vi.restoreAllMocks();
});

describe("DataImportCard (PROD-002)", () => {
  it("previews valid JSON backup with dryRun=true and commits on confirm with dryRun=false", async () => {
    const user = userEvent.setup();
    const calls: string[] = [];

    server.use(
      http.post(`${BASE}/api/users/me/import`, ({ request }) => {
        const url = new URL(request.url);
        const dryRun = url.searchParams.get("dryRun") === "true";
        calls.push(dryRun ? "dryRun" : "commit");
        const result: UserImportResultDto = {
          dryRun,
          watchlistAdded: 2,
          watchlistUpdated: 1,
          watchlistUnchanged: 0,
          watchlistSkipped: 1,
          episodesImported: 5,
          episodesAlreadyWatched: 2,
          episodesSkipped: 0,
          unmatchedShows: [{ title: "Unknown Drama", reason: "not_found_in_catalog" }],
        };
        return HttpResponse.json(result);
      }),
    );

    renderImportCard();

    const fileInput = screen.getByLabelText("Choose JSON file");
    const validPayload = JSON.stringify({
      schemaVersion: 1,
      watchlist: [],
      watchedEpisodes: [],
    });
    const file = new File([validPayload], "backup.json", { type: "application/json" });
    await user.upload(fileInput, file);

    await screen.findByText("Import Preview");
    expect(screen.getByText("Unknown Drama")).toBeInTheDocument();
    expect(calls).toEqual(["dryRun"]);

    await user.click(screen.getByRole("button", { name: /Import Backup/i }));

    const status = await screen.findByRole("status");
    expect(status).toHaveTextContent("Backup imported successfully.");
    expect(status).toHaveTextContent("Added 2 shows, updated 1 shows, and imported 5 watched episodes.");
    expect(calls).toEqual(["dryRun", "commit"]);
  });

  it("invalidates canonical dashboard, stats, calendar, watchlist, shows, and notification caches on import", async () => {
    const user = userEvent.setup();
    server.use(
      http.post(`${BASE}/api/users/me/import`, ({ request }) => {
        const dryRun = new URL(request.url).searchParams.get("dryRun") === "true";
        const result: UserImportResultDto = {
          dryRun,
          watchlistAdded: 1,
          watchlistUpdated: 0,
          watchlistUnchanged: 0,
          watchlistSkipped: 0,
          episodesImported: 3,
          episodesAlreadyWatched: 0,
          episodesSkipped: 0,
          unmatchedShows: [],
        };
        return HttpResponse.json(result);
      }),
    );

    const { qc } = renderImportCard();

    // Seed canonical queries across all views that must be invalidated on import
    const canonicalKeys: ReadonlyArray<readonly unknown[]> = [
      ["users", "stats"],
      ["progress", "up-next"],
      ["notifications", "upcoming"],
      ["unread-count"],
      ["watchlist", "recent"],
      ["calendar", "today"],
      ["shows", "detail", "show-1"],
    ];
    for (const key of canonicalKeys) {
      qc.setQueryData(key, { stale: false });
    }

    const fileInput = screen.getByLabelText("Choose JSON file");
    const validPayload = JSON.stringify({
      schemaVersion: 1,
      watchlist: [],
      watchedEpisodes: [],
    });
    await user.upload(fileInput, new File([validPayload], "backup.json", { type: "application/json" }));
    await screen.findByText("Import Preview");

    // Dry run must NOT invalidate cached data
    for (const key of canonicalKeys) {
      expect(qc.getQueryState(key)?.isInvalidated).toBe(false);
    }

    await user.click(screen.getByRole("button", { name: /Import Backup/i }));
    await screen.findByRole("status");

    // Commit MUST invalidate every canonical dashboard, stats, calendar, watchlist, shows & notifications cache
    for (const key of canonicalKeys) {
      expect(qc.getQueryState(key)?.isInvalidated, `Expected ${JSON.stringify(key)} to be invalidated`).toBe(
        true,
      );
    }
  });

  it("shows accessible alert on invalid JSON and oversized files without calling the API", async () => {
    const user = userEvent.setup();
    const apiSpy = vi.fn();
    server.use(
      http.post(`${BASE}/api/users/me/import`, () => {
        apiSpy();
        return HttpResponse.json({});
      }),
    );

    renderImportCard();

    const fileInput = screen.getByLabelText("Choose JSON file");

    // 1. Malformed JSON
    const badFile = new File(["{not-json"], "broken.json", { type: "application/json" });
    await user.upload(fileInput, badFile);

    const alert1 = await screen.findByRole("alert");
    expect(alert1).toHaveTextContent(/Invalid EpisodeAlert JSON backup file/i);
    expect(apiSpy).not.toHaveBeenCalled();

    // 2. Oversized file (> 2 MiB)
    const bigFile = new File(["x"], "huge.json", { type: "application/json" });
    Object.defineProperty(bigFile, "size", { value: 2 * 1024 * 1024 + 1 });
    await user.upload(fileInput, bigFile);

    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent(/exceeds the 2 MiB limit/i);
    });
    expect(apiSpy).not.toHaveBeenCalled();
  });

  it("clears file input when preview fails so the same filename can be re-selected", async () => {
    const user = userEvent.setup();
    server.use(
      http.post(`${BASE}/api/users/me/import`, () => {
        return HttpResponse.json(
          { title: "Validation failed", detail: "Unsupported schemaVersion.", code: "validation_failed" },
          { status: 400 },
        );
      }),
    );

    renderImportCard();

    const fileInput = screen.getByLabelText("Choose JSON file") as HTMLInputElement;
    const payload = JSON.stringify({
      schemaVersion: 99,
      watchlist: [],
      watchedEpisodes: [],
    });
    const file = new File([payload], "backup.json", { type: "application/json" });
    await user.upload(fileInput, file);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent(/Unsupported schemaVersion/i);
    expect(fileInput.value).toBe("");
  });

  it("maintains exact en/tr locale key parity for settings.import.*", () => {
    const enKeys = Object.keys(enSettings.import).sort();
    const trKeys = Object.keys(trSettings.import).sort();
    expect(trKeys).toEqual(enKeys);
    expect(enKeys.length).toBeGreaterThan(10);
  });
});
