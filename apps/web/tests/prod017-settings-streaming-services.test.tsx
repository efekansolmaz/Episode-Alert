import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import type {
  DiscoverPlatformDto,
  DiscoverPlatformsResponse,
  RegionDto,
  UpdateUserStreamingServicesRequest,
  UserProfileDto,
  UserStreamingServiceDto,
} from "@episodealert/shared-types";
import i18n, { setAppLanguage } from "@/lib/i18n";
import enSettings from "@/locales/en/settings.json";
import trSettings from "@/locales/tr/settings.json";
import { AuthProvider, useAuth } from "@/lib/auth";
import { SettingsPage } from "@/features/settings/SettingsPage";
import { userStreamingServicesQueryKey } from "@/hooks/useUserStreamingServices";
import { api } from "@/lib/utils";
import { server } from "./setup";

const BASE = "http://localhost:3000";

const REGIONS: RegionDto[] = [
  { code: "US", name: "United States" },
  { code: "TR", name: "Türkiye" },
];

const US_CATALOG: DiscoverPlatformDto[] = [
  {
    key: "tmdb:8",
    id: "plat-netflix",
    tmdbProviderId: 8,
    name: "Netflix",
    logoUrl: null,
    websiteUrl: "https://www.netflix.com",
    displayPriority: 1,
  },
  {
    key: "tmdb:15",
    id: "plat-hulu",
    tmdbProviderId: 15,
    name: "Hulu",
    logoUrl: "https://image.tmdb.org/t/p/w92/hulu.png",
    websiteUrl: "https://www.hulu.com",
    displayPriority: 2,
  },
  {
    key: "tmdb:337",
    id: "plat-disney",
    tmdbProviderId: 337,
    name: "Disney+",
    logoUrl: null,
    websiteUrl: "https://www.disneyplus.com",
    displayPriority: 3,
  },
];

const TR_CATALOG: DiscoverPlatformDto[] = [
  {
    key: "tmdb:8",
    id: "plat-netflix",
    tmdbProviderId: 8,
    name: "Netflix",
    logoUrl: null,
    websiteUrl: "https://www.netflix.com",
    displayPriority: 1,
  },
  {
    key: "tmdb:341",
    id: "plat-blutv",
    tmdbProviderId: 341,
    name: "BluTV",
    logoUrl: null,
    websiteUrl: "https://www.blutv.com",
    displayPriority: 2,
  },
];

function collectKeyPaths(obj: Record<string, unknown>, prefix = ""): string[] {
  const keys: string[] = [];
  for (const [k, v] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      keys.push(...collectKeyPaths(v as Record<string, unknown>, full));
    } else {
      keys.push(full);
    }
  }
  return keys.sort();
}

function collectPlaceholders(obj: Record<string, unknown>, prefix = ""): Map<string, string[]> {
  const map = new Map<string, string[]>();
  for (const [k, v] of Object.entries(obj)) {
    const full = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      for (const [ck, cv] of collectPlaceholders(v as Record<string, unknown>, full)) {
        map.set(ck, cv);
      }
    } else if (typeof v === "string") {
      const vars = Array.from(v.matchAll(/\{\{(\w+)\}\}/g))
        .map((m) => m[1])
        .sort();
      map.set(full, vars);
    }
  }
  return map;
}

function makeProfile(id = "user-a", primaryCountry = "US", language: "en" | "tr" = "en"): UserProfileDto {
  return {
    id,
    email: `${id}@example.com`,
    displayName: `User ${id}`,
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language,
      timeZone: "UTC",
      defaultCountryCode: primaryCountry,
      theme: "dark",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: primaryCountry, isPrimary: true }],
  };
}

function makeSavedItem(
  platformKey: string,
  displayName: string,
  overrides: Partial<UserStreamingServiceDto> = {},
): UserStreamingServiceDto {
  return {
    platformKey,
    streamingPlatformId: null,
    tmdbProviderId: platformKey.startsWith("tmdb:") ? Number(platformKey.slice(5)) : null,
    displayName,
    logoPath: null,
    websiteUrl: null,
    createdAt: "2026-12-25T12:00:00Z",
    ...overrides,
  };
}

function setupDefaultSettingsHandlers(profile: UserProfileDto) {
  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json(REGIONS)),
    http.get(`${BASE}/api/notifications/preferences`, () =>
      HttpResponse.json({
        enabled: true,
        channels: ["in_app"],
        airedNotificationsEnabled: true,
        releaseChangeNotificationsEnabled: true,
        quietHoursEnabled: false,
        quietHoursStart: "22:00",
        quietHoursEnd: "08:00",
      }),
    ),
    http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/push/config`, () =>
      HttpResponse.json({ enabled: false, publicKey: null }),
    ),
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
    http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/platforms/discover`, ({ request }) => {
      const url = new URL(request.url);
      const country = (url.searchParams.get("country") ?? "US").toUpperCase();
      const body: DiscoverPlatformsResponse = {
        countryCode: country,
        source: "tmdb",
        items: country === "TR" ? TR_CATALOG : US_CATALOG,
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      };
      return HttpResponse.json(body);
    }),
  );
}

function renderSettings(language: "en" | "tr" = "en", extraChild?: React.ReactNode) {
  api.setAccessToken("test-access-token");
  if (i18n.language !== language) {
    void i18n.changeLanguage(language);
  }
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  const result = render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={["/settings"]}>
          <SettingsPage />
          {extraChild}
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );

  return { qc, ...result };
}

afterEach(async () => {
  cleanup();
  await setAppLanguage("en");
  api.setAccessToken(null);
});

describe("SettingsPage — My Streaming Services (PROD-017-T2)", () => {
  it("renders empty state, selects platforms, saves full canonical PUT payload, and prevents duplicate submits", async () => {
    const user = userEvent.setup();
    const putPayloads: UpdateUserStreamingServicesRequest[] = [];
    let releasePut!: () => void;
    const putGate = new Promise<void>((resolve) => {
      releasePut = resolve;
    });

    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    let savedItems: UserStreamingServiceDto[] = [];
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: savedItems })),
      http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
        const body = (await request.json()) as UpdateUserStreamingServicesRequest;
        putPayloads.push(body);
        await putGate;
        savedItems = body.platformKeys.map((key) => {
          const match = US_CATALOG.find((p) => p.key === key);
          return makeSavedItem(key, match?.name ?? key, { logoPath: match?.logoUrl ?? null });
        });
        return HttpResponse.json({ items: savedItems });
      }),
    );

    const { qc } = renderSettings("en");

    const section = await screen.findByRole("region", { name: /my streaming services/i });
    expect(await within(section).findByText(/no streaming services saved yet/i)).toBeInTheDocument();
    expect(within(section).getByText("0 / 30")).toBeInTheDocument();

    const netflixBtn = await within(section).findByRole("button", { name: /netflix/i });
    const huluBtn = within(section).getByRole("button", { name: /hulu/i });
    expect(netflixBtn).toHaveAttribute("aria-pressed", "false");

    await user.click(netflixBtn);
    await user.click(huluBtn);

    expect(netflixBtn).toHaveAttribute("aria-pressed", "true");
    expect(huluBtn).toHaveAttribute("aria-pressed", "true");
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();
    expect(within(section).getByText(/unsaved changes/i)).toBeInTheDocument();

    const saveBtn = within(section).getByRole("button", { name: /save services/i });
    await user.click(saveBtn);

    // While pending, button is disabled and shows Saving... to prevent duplicate PUTs.
    expect(await within(section).findByRole("button", { name: /saving\.\.\./i })).toBeDisabled();
    expect(putPayloads).toHaveLength(1);
    expect(putPayloads[0]).toEqual({ platformKeys: ["tmdb:15", "tmdb:8"] });

    await act(async () => {
      releasePut();
    });

    expect(await within(section).findByText(/streaming services saved\./i)).toBeInTheDocument();
    expect(qc.getQueryData(userStreamingServicesQueryKey("user-a"))).toEqual(
      expect.objectContaining({
        items: expect.arrayContaining([
          expect.objectContaining({ platformKey: "tmdb:8", displayName: "Netflix" }),
          expect.objectContaining({ platformKey: "tmdb:15", displayName: "Hulu" }),
        ]),
      }),
    );
  });

  it("preserves unsaved selections when save fails and succeeds on retry", async () => {
    const user = userEvent.setup();
    let attempts = 0;

    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({ items: [makeSavedItem("tmdb:8", "Netflix")] }),
      ),
      http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
        attempts += 1;
        const body = (await request.json()) as UpdateUserStreamingServicesRequest;
        if (attempts === 1) {
          return HttpResponse.json(
            { title: "Server Error", status: 500, detail: "Temporary failure." },
            { status: 500 },
          );
        }
        return HttpResponse.json({
          items: body.platformKeys.map((k) =>
            makeSavedItem(k, US_CATALOG.find((p) => p.key === k)?.name ?? k),
          ),
        });
      }),
    );

    renderSettings("en");
    const section = await screen.findByRole("region", { name: /my streaming services/i });
    const disneyBtn = await within(section).findByRole("button", { name: /disney\+/i });
    await user.click(disneyBtn);

    await user.click(within(section).getByRole("button", { name: /save services/i }));

    const alert = await within(section).findByRole("alert");
    expect(alert).toHaveTextContent(/temporary failure/i);
    // Unsaved draft is preserved.
    expect(disneyBtn).toHaveAttribute("aria-pressed", "true");
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();

    await user.click(within(alert).getByRole("button", { name: /retry/i }));
    expect(await within(section).findByText(/streaming services saved\./i)).toBeInTheDocument();
    expect(attempts).toBe(2);
  });

  it("keeps out-of-region saved services visible and removable when browsing another region", async () => {
    const user = userEvent.setup();
    let savedPayload: UpdateUserStreamingServicesRequest | null = null;

    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items: [makeSavedItem("tmdb:8", "Netflix"), makeSavedItem("tmdb:341", "BluTV")],
        }),
      ),
      http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
        savedPayload = (await request.json()) as UpdateUserStreamingServicesRequest;
        return HttpResponse.json({
          items: savedPayload.platformKeys.map((k) => makeSavedItem(k, k === "tmdb:8" ? "Netflix" : k)),
        });
      }),
    );

    renderSettings("en");
    const section = await screen.findByRole("region", { name: /my streaming services/i });

    // BluTV is not in US catalog -> marked unavailable with explanatory notice, still removable.
    expect(await within(section).findByText(/unavailable in united states/i)).toBeInTheDocument();
    expect(
      within(section).getByText(/1 saved service is not listed in the united states catalog/i),
    ).toBeInTheDocument();

    // Switching browse region to TR does not drop saved services.
    await user.selectOptions(within(section).getByLabelText(/browse catalog for/i), "TR");
    await waitFor(() => {
      expect(within(section).queryByText(/unavailable in/i)).not.toBeInTheDocument();
    });
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();

    // Switch back to US and remove BluTV, then save.
    await user.selectOptions(within(section).getByLabelText(/browse catalog for/i), "US");
    await user.click(await within(section).findByRole("button", { name: /remove blutv/i }));
    expect(within(section).getByText("1 / 30")).toBeInTheDocument();

    await user.click(within(section).getByRole("button", { name: /save services/i }));
    expect(await within(section).findByText(/streaming services saved\./i)).toBeInTheDocument();
    expect(savedPayload).toEqual({ platformKeys: ["tmdb:8"] });
  });

  it("enforces the 30-service maximum in UI and re-enables selection after removal", async () => {
    const user = userEvent.setup();
    const thirtySaved = Array.from({ length: 30 }, (_, i) =>
      makeSavedItem(`tmdb:${100 + i}`, `Svc ${i + 1}`),
    );
    const catalogWithExtra: DiscoverPlatformDto[] = [
      {
        key: "tmdb:999",
        id: null,
        tmdbProviderId: 999,
        name: "ExtraStream",
        logoUrl: null,
        websiteUrl: null,
        displayPriority: 1,
      },
    ];

    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: thirtySaved })),
      http.get(`${BASE}/api/platforms/discover`, () =>
        HttpResponse.json({
          countryCode: "US",
          source: "tmdb",
          items: catalogWithExtra,
          providers: [{ provider: "tmdb", status: "ok", message: null }],
        }),
      ),
    );

    renderSettings("en");
    const section = await screen.findByRole("region", { name: /my streaming services/i });

    expect(await within(section).findByText("30 / 30")).toBeInTheDocument();
    expect(
      within(section).getByText(/reached the maximum of 30 saved streaming services/i),
    ).toBeInTheDocument();

    const extraBtn = await within(section).findByRole("button", { name: /extrastream/i });
    expect(extraBtn).toBeDisabled();

    // Remove one saved service -> 31st button re-enables.
    await user.click(within(section).getByRole("button", { name: /remove svc 1$/i }));
    expect(within(section).getByText("29 / 30")).toBeInTheDocument();
    expect(extraBtn).not.toBeDisabled();
  });

  it("handles saved-services load error, empty catalog, catalog error with retry, and fallback notices", async () => {
    const user = userEvent.setup();
    let savedAttempts = 0;
    let catalogAttempts = 0;

    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () => {
        savedAttempts += 1;
        if (savedAttempts === 1) {
          return HttpResponse.json({ status: 500 }, { status: 500 });
        }
        return HttpResponse.json({ items: [] });
      }),
      http.get(`${BASE}/api/platforms/discover`, () => {
        catalogAttempts += 1;
        if (catalogAttempts === 1) {
          return HttpResponse.json({ status: 503 }, { status: 503 });
        }
        return HttpResponse.json({
          countryCode: "US",
          source: "catalog",
          items: [],
          providers: [{ provider: "tmdb", status: "not_configured", message: null }],
        });
      }),
    );

    renderSettings("en");
    const section = await screen.findByRole("region", { name: /my streaming services/i });

    expect(
      await within(section).findByText(/could not load your saved streaming services/i),
    ).toBeInTheDocument();
    await user.click(within(section).getByRole("button", { name: /retry/i }));

    expect(await within(section).findByText(/could not load streaming platforms/i)).toBeInTheDocument();
    await user.click(within(section).getByRole("button", { name: /retry/i }));

    expect(await within(section).findByText(/tmdb is not configured on this server/i)).toBeInTheDocument();
    expect(within(section).getByText(/no streaming platforms available/i)).toBeInTheDocument();
  });

  it("clears streaming-services cache on logout and isolates across account switch", async () => {
    function AuthControls() {
      const { logout, login } = useAuth();
      return (
        <div>
          <button type="button" onClick={() => void logout()}>
            DoLogout
          </button>
          <button
            type="button"
            onClick={() => void login({ email: "user-b@example.com", password: "Password123!" })}
          >
            LoginB
          </button>
        </div>
      );
    }

    let currentProfile = makeProfile("user-a", "US", "en");
    setupDefaultSettingsHandlers(currentProfile);
    server.use(
      http.get(`${BASE}/api/users/me`, () => HttpResponse.json(currentProfile)),
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({
          items:
            currentProfile.id === "user-a"
              ? [makeSavedItem("tmdb:8", "Netflix")]
              : [makeSavedItem("tmdb:341", "BluTV")],
        }),
      ),
      http.post(`${BASE}/api/auth/logout`, () => new HttpResponse(null, { status: 204 })),
      http.post(`${BASE}/api/auth/login`, () => {
        currentProfile = makeProfile("user-b", "TR", "en");
        return HttpResponse.json({
          accessToken: "token-b",
          expiresAt: "2027-01-01T00:00:00Z",
          user: {
            id: currentProfile.id,
            email: currentProfile.email,
            displayName: currentProfile.displayName,
            createdAt: currentProfile.createdAt,
          },
        });
      }),
    );

    const user = userEvent.setup();
    const { qc } = renderSettings("en", <AuthControls />);
    const section = await screen.findByRole("region", { name: /my streaming services/i });
    expect(await within(section).findByRole("button", { name: /remove netflix/i })).toBeInTheDocument();
    expect(qc.getQueryData(userStreamingServicesQueryKey("user-a"))).toBeDefined();

    // Switching to User B removes User A's cached streaming services and shows User B's list.
    await user.click(screen.getByRole("button", { name: "LoginB" }));
    await waitFor(() => {
      expect(qc.getQueryData(userStreamingServicesQueryKey("user-a"))).toBeUndefined();
    });
    expect(await within(section).findByRole("button", { name: /remove blutv/i })).toBeInTheDocument();

    // Logout removes User B's cached streaming services.
    await user.click(screen.getByRole("button", { name: "DoLogout" }));
    await waitFor(() => {
      expect(qc.getQueryData(userStreamingServicesQueryKey("user-b"))).toBeUndefined();
    });
  });

  it("renders Turkish translations accurately and maintains 1:1 EN/TR settings key and placeholder parity", async () => {
    expect(collectKeyPaths(enSettings)).toEqual(collectKeyPaths(trSettings));
    const enVars = collectPlaceholders(enSettings);
    const trVars = collectPlaceholders(trSettings);
    for (const [k, vars] of enVars.entries()) {
      expect(trVars.get(k)).toEqual(vars);
    }

    setupDefaultSettingsHandlers(makeProfile("user-tr", "TR", "tr"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({ items: [makeSavedItem("tmdb:15", "Hulu")] }),
      ),
    );

    renderSettings("tr");
    const section = await screen.findByRole("region", { name: /yayın servislerim/i });
    expect(await within(section).findByText(/türkiye bölgesinde yok/i)).toBeInTheDocument();
    expect(within(section).getByRole("button", { name: /servisleri kaydet/i })).toBeInTheDocument();
    expect(within(section).getByRole("button", { name: /hulu servisini kaldır/i })).toBeInTheDocument();
  });

  it("blocks mixed-region unsaved additions, allows saving Region A then adding Region B, and keeps out-of-region removals working", async () => {
    const user = userEvent.setup();
    const putPayloads: UpdateUserStreamingServicesRequest[] = [];
    let serverSaved: UserStreamingServiceDto[] = [makeSavedItem("tmdb:8", "Netflix")];

    const nameByKey: Record<string, string> = {
      "tmdb:8": "Netflix",
      "tmdb:15": "Hulu",
      "tmdb:337": "Disney+",
      "tmdb:341": "BluTV",
    };

    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () => HttpResponse.json({ items: serverSaved })),
      http.put(`${BASE}/api/users/me/streaming-services`, async ({ request }) => {
        const body = (await request.json()) as UpdateUserStreamingServicesRequest;
        putPayloads.push(body);
        serverSaved = body.platformKeys.map((key) => makeSavedItem(key, nameByKey[key] ?? key));
        return HttpResponse.json({ items: serverSaved });
      }),
    );

    renderSettings("en");
    const section = await screen.findByRole("region", { name: /my streaming services/i });
    expect(await within(section).findByText("1 / 30")).toBeInTheDocument();

    // 1. Add new service Hulu in Region A (US).
    const huluBtn = await within(section).findByRole("button", { name: /hulu/i });
    await user.click(huluBtn);
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();

    // 2. Switch browse region to Region B (TR).
    const regionSelect = within(section).getByLabelText(/browse catalog for/i);
    await user.selectOptions(regionSelect, "TR");

    expect(
      await within(section).findByText(
        /you have unsaved additions from united states\. save or reset your changes before adding new services from türkiye\./i,
      ),
    ).toBeInTheDocument();
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();

    // 3. Attempt to add new service BluTV in Region B (TR) -> blocked with alert.
    const blutvBtn = await within(section).findByRole("button", { name: /blutv/i });
    expect(blutvBtn).toHaveAttribute("aria-disabled", "true");
    await user.click(blutvBtn);

    expect(blutvBtn).toHaveAttribute("aria-pressed", "false");
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();
    expect(await within(section).findByRole("alert")).toHaveTextContent(
      /cannot add blutv from türkiye while you have unsaved additions from united states\. save or reset your current changes first\./i,
    );

    // 4. Save Region A while still viewing TR -> PUT omits TR countryCode (uses US pending region / default).
    await user.click(within(section).getByRole("button", { name: /save services/i }));
    expect(await within(section).findByText(/streaming services saved\./i)).toBeInTheDocument();
    expect(putPayloads[0]).toEqual({ platformKeys: ["tmdb:15", "tmdb:8"] });

    // 5. After saving Region A, adding BluTV from Region B (TR) is now allowed and sends countryCode: "TR".
    await waitFor(() => {
      expect(within(section).getByRole("button", { name: /blutv/i })).not.toHaveAttribute("aria-disabled");
    });
    await user.click(within(section).getByRole("button", { name: /blutv/i }));
    expect(within(section).getByText("3 / 30")).toBeInTheDocument();

    await user.click(within(section).getByRole("button", { name: /save services/i }));
    expect(await within(section).findByText(/streaming services saved\./i)).toBeInTheDocument();
    expect(putPayloads[1]).toEqual({ platformKeys: ["tmdb:15", "tmdb:341", "tmdb:8"], countryCode: "TR" });

    // 6. Services from Region A remain present, and removing out-of-region Hulu while browsing TR works.
    expect(within(section).getByRole("button", { name: /remove netflix/i })).toBeInTheDocument();
    expect(within(section).getByRole("button", { name: /remove hulu/i })).toBeInTheDocument();
    expect(within(section).getByRole("button", { name: /remove blutv/i })).toBeInTheDocument();

    await user.click(within(section).getByRole("button", { name: /remove hulu/i }));
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();
    await user.click(within(section).getByRole("button", { name: /save services/i }));
    expect(await within(section).findByText(/streaming services saved\./i)).toBeInTheDocument();
    expect(putPayloads[2]).toEqual({ platformKeys: ["tmdb:341", "tmdb:8"] });
  });

  it("clears mixed-region pending tracking when resetting unsaved changes", async () => {
    const user = userEvent.setup();
    setupDefaultSettingsHandlers(makeProfile("user-a", "US", "en"));
    server.use(
      http.get(`${BASE}/api/users/me/streaming-services`, () =>
        HttpResponse.json({ items: [makeSavedItem("tmdb:8", "Netflix")] }),
      ),
    );

    renderSettings("en");
    const section = await screen.findByRole("region", { name: /my streaming services/i });
    await user.click(await within(section).findByRole("button", { name: /hulu/i }));

    await user.selectOptions(within(section).getByLabelText(/browse catalog for/i), "TR");
    expect(await within(section).findByRole("button", { name: /blutv/i })).toHaveAttribute(
      "aria-disabled",
      "true",
    );

    await user.click(within(section).getByRole("button", { name: /reset changes/i }));
    expect(within(section).getByText("1 / 30")).toBeInTheDocument();

    const blutvBtn = within(section).getByRole("button", { name: /blutv/i });
    expect(blutvBtn).not.toHaveAttribute("aria-disabled");
    await user.click(blutvBtn);
    expect(blutvBtn).toHaveAttribute("aria-pressed", "true");
    expect(within(section).getByText("2 / 30")).toBeInTheDocument();
  });
});
