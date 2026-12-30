import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type * as WorkboxRoutingModule from "workbox-routing";
import type { NavigationRoute } from "workbox-routing";

const capturedNavigationRoutes: NavigationRoute[] = [];

vi.mock("workbox-core", () => ({
  clientsClaim: vi.fn(),
}));

vi.mock("workbox-precaching", () => ({
  cleanupOutdatedCaches: vi.fn(),
  createHandlerBoundToURL: vi.fn(() => vi.fn(async () => new Response("<html></html>"))),
  precacheAndRoute: vi.fn(),
}));

vi.mock("workbox-routing", async (importOriginal) => {
  const actual = await importOriginal<typeof WorkboxRoutingModule>();
  return {
    ...actual,
    registerRoute: vi.fn((route: unknown) => {
      if (route instanceof actual.NavigationRoute) {
        capturedNavigationRoutes.push(route);
      }
      return route;
    }),
  };
});

async function loadServiceWorkerNavigationRoute(): Promise<NavigationRoute> {
  capturedNavigationRoutes.length = 0;
  vi.resetModules();
  const swModulePath = "../src/sw.ts";
  await import(/* @vite-ignore */ swModulePath);
  expect(capturedNavigationRoutes).toHaveLength(1);
  return capturedNavigationRoutes[0];
}

function matchNavigation(route: NavigationRoute, fullUrl: string, mode: RequestMode = "navigate"): boolean {
  const url = new URL(fullUrl);
  const request = { mode } as Request;
  const options = {
    url,
    request,
    sameOrigin: true,
    event: new Event("fetch"),
  } as unknown as Parameters<NavigationRoute["match"]>[0];
  return Boolean(route.match(options));
}

describe("C12-H1 — Service Worker NavigationRoute bypass for /reset-password", () => {
  const originalSkipWaiting = Object.getOwnPropertyDescriptor(globalThis, "skipWaiting");
  const originalManifest = Object.getOwnPropertyDescriptor(globalThis, "__WB_MANIFEST");

  beforeEach(() => {
    Object.defineProperty(globalThis, "skipWaiting", {
      configurable: true,
      writable: true,
      value: vi.fn(),
    });
    Object.defineProperty(globalThis, "__WB_MANIFEST", {
      configurable: true,
      writable: true,
      value: [{ url: "/index.html", revision: "test" }],
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
    if (originalSkipWaiting) {
      Object.defineProperty(globalThis, "skipWaiting", originalSkipWaiting);
    } else {
      Reflect.deleteProperty(globalThis, "skipWaiting");
    }
    if (originalManifest) {
      Object.defineProperty(globalThis, "__WB_MANIFEST", originalManifest);
    } else {
      Reflect.deleteProperty(globalThis, "__WB_MANIFEST");
    }
  });

  it("excludes /reset-password variants and existing API/health/swagger routes from precached SPA fallback", async () => {
    const navRoute = await loadServiceWorkerNavigationRoute();

    const excludedUrls = [
      "https://episodealert.example/reset-password",
      "https://episodealert.example/reset-password/",
      "https://episodealert.example/reset-password?email=user%40example.com&token=secret-token-123",
      "https://episodealert.example/reset-password/?email=user%40example.com&token=secret-token-123",
      "https://episodealert.example/RESET-PASSWORD?email=user%40example.com&token=secret-token-123",
      "https://episodealert.example/Reset-Password/confirm?token=secret-token-123",
      "https://episodealert.example//reset-password?token=secret-token-123",
      "https://episodealert.example/verify-email",
      "https://episodealert.example/verify-email?userId=11111111-1111-1111-1111-111111111111&token=secret-verify-123",
      "https://episodealert.example/VERIFY-EMAIL/?userId=11111111-1111-1111-1111-111111111111&token=secret-verify-123",
      "https://episodealert.example//verify-email?token=secret-verify-123",
      "https://episodealert.example/unsubscribe",
      "https://episodealert.example/unsubscribe?token=secret-unsub-123",
      "https://episodealert.example/UNSUBSCRIBE/?token=secret-unsub-123",
      "https://episodealert.example//unsubscribe?token=secret-unsub-123",
      "https://episodealert.example/api/auth/refresh",
      "https://episodealert.example/health/ready",
      "https://episodealert.example/swagger/index.html",
    ];

    for (const url of excludedUrls) {
      expect(matchNavigation(navRoute, url), `Expected SW NavigationRoute to exclude ${url}`).toBe(false);
    }

    expect(matchNavigation(navRoute, "https://episodealert.example/discover", "cors")).toBe(false);
  });

  it("retains precached SPA navigation fallback for unrelated app routes", async () => {
    const navRoute = await loadServiceWorkerNavigationRoute();

    const includedUrls = [
      "https://episodealert.example/",
      "https://episodealert.example/login",
      "https://episodealert.example/register",
      "https://episodealert.example/forgot-password",
      "https://episodealert.example/discover?tab=trending",
      "https://episodealert.example/shows/123",
      "https://episodealert.example/notifications",
      "https://episodealert.example/reset-password-help",
      "https://episodealert.example/verify-email-help",
      "https://episodealert.example/unsubscribe-all",
    ];

    for (const url of includedUrls) {
      expect(matchNavigation(navRoute, url), `Expected SW NavigationRoute to match ${url}`).toBe(true);
    }
  });
});
