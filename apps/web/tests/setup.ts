import "@testing-library/jest-dom/vitest";
import { afterAll, afterEach, beforeAll, beforeEach } from "vitest";
import { cleanup, configure } from "@testing-library/react";
import { setupServer } from "msw/node";
import { http, HttpResponse } from "msw";
import { api } from "@/lib/utils";
import { setAppLanguage } from "@/lib/i18n";

configure({ asyncUtilTimeout: 5000 });

export const server = setupServer();

beforeAll(() => {
  server.listen({ onUnhandledRequest: "bypass" });
});

beforeEach(() => {
  server.use(
    http.get("*/api/shows/:id/recommendations", ({ params }) =>
      HttpResponse.json({
        showId: String(params.id ?? ""),
        items: [],
        providers: [],
      }),
    ),
    http.get("*/api/users/me/recommendations", () =>
      HttpResponse.json({
        mode: "empty_watchlist",
        items: [],
        providers: [],
      }),
    ),
    http.get("*/api/platforms/discover", ({ request }) => {
      const url = new URL(request.url);
      const countryCode = (url.searchParams.get("country") ?? "US").trim().toUpperCase();
      return HttpResponse.json({
        countryCode,
        source: "tmdb",
        items: [],
        providers: [{ provider: "tmdb", status: "ok", message: null }],
      });
    }),
    http.get("*/api/users/me/streaming-services", () => HttpResponse.json({ items: [] })),
    http.get("*/api/notifications/email/config", () =>
      HttpResponse.json({
        enabled: true,
        configured: false,
        configurationStatus: "not_configured",
        canDeliver: false,
        availabilityReason: "smtp_not_configured",
        cooldownUntil: null,
        requireVerifiedEmail: false,
        emailConfirmed: false,
        unsubscribedAt: null,
        deliverySuppressedAt: null,
        deliverySuppressionReason: null,
        failureCount: 0,
        lastDeliveredAt: null,
      }),
    ),
  );
});

afterEach(() => {
  cleanup();
  server.resetHandlers();
  api.setAccessToken(null);
  setAppLanguage("en");
});

afterAll(() => {
  server.close();
});
