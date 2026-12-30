import * as React from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import { Toaster } from "sonner";
import type { EmailConfigDto, ReminderRuleDto, UserProfileDto } from "@episodealert/shared-types";
import i18n from "@/lib/i18n";
import enAuth from "@/locales/en/auth.json";
import trAuth from "@/locales/tr/auth.json";
import enCommon from "@/locales/en/common.json";
import trCommon from "@/locales/tr/common.json";
import enNotifications from "@/locales/en/notifications.json";
import trNotifications from "@/locales/tr/notifications.json";
import enSettings from "@/locales/en/settings.json";
import trSettings from "@/locales/tr/settings.json";
import { App, AppRoutes } from "@/App";
import { AuthProvider, isAnonymousTokenActionPath } from "@/lib/auth";
import { api } from "@/lib/utils";
import { server } from "./setup";

const BASE = "http://localhost:3000";

function makeProfile(): UserProfileDto {
  return {
    id: "11111111-1111-1111-1111-111111111111",
    email: "viewer@example.com",
    displayName: "EmailViewer",
    createdAt: "2026-12-01T10:00:00Z",
    preferences: {
      language: "en",
      timeZone: "UTC",
      defaultCountryCode: "US",
      theme: "dark",
      quietHoursEnabled: false,
      quietHoursStart: "22:00",
      quietHoursEnd: "08:00",
    },
    regions: [{ countryCode: "US", isPrimary: true }],
  };
}

function makeEmailConfig(overrides: Partial<EmailConfigDto> = {}): EmailConfigDto {
  return {
    enabled: true,
    configured: true,
    configurationStatus: "configured",
    canDeliver: true,
    availabilityReason: null,
    cooldownUntil: null,
    requireVerifiedEmail: false,
    emailConfirmed: true,
    unsubscribedAt: null,
    deliverySuppressedAt: null,
    deliverySuppressionReason: null,
    failureCount: 0,
    lastDeliveredAt: null,
    configFingerprint: "v1:deadbeefdeadbeefdeadbeefdeadbeef",
    configSource: "dedicated_email_smtp",
    effectiveSecurityMode: "starttls",
    credentialMode: "password_file",
    invalidSettingKey: "Notifications:Email:SecretKeyTest",
    ...overrides,
  };
}

function collectKeys(obj: unknown, prefix = ""): string[] {
  if (!obj || typeof obj !== "object" || Array.isArray(obj)) return [];
  return Object.entries(obj as Record<string, unknown>).flatMap(([key, value]) => {
    const path = prefix ? `${prefix}.${key}` : key;
    return value && typeof value === "object" && !Array.isArray(value) ? collectKeys(value, path) : [path];
  });
}

function renderAuthenticatedApp(initialEntry: string, setupHandlers?: () => void) {
  api.setAccessToken("test-access-token");
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
  });

  server.use(
    http.get(`${BASE}/api/users/me`, () => HttpResponse.json(makeProfile())),
    http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
    http.get(`${BASE}/api/calendar/feed`, () =>
      HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
    ),
    http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
    http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
    http.get(`${BASE}/api/notifications/push/config`, () =>
      HttpResponse.json({ enabled: false, publicKey: null }),
    ),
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
  );
  setupHandlers?.();

  return {
    qc,
    ...render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={[initialEntry]}>
            <Toaster />
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    ),
  };
}

afterEach(async () => {
  cleanup();
  await i18n.changeLanguage("en");
  vi.restoreAllMocks();
  window.history.pushState(null, "", "/");
});

describe("Frontend PR4 — Email Notifications UI, Actions & Hardening", () => {
  it("renders EmailNotificationsSection states without exposing technical diagnostics", async () => {
    server.use(
      http.get(`${BASE}/api/notifications/email/config`, () =>
        HttpResponse.json(
          makeEmailConfig({
            canDeliver: true,
            emailConfirmed: true,
            lastDeliveredAt: "2026-12-20T14:30:00Z",
          }),
        ),
      ),
    );

    renderAuthenticatedApp("/settings#email-notifications");

    const heading = await screen.findByText("Email Notifications");
    expect(heading).toBeInTheDocument();
    const sectionEl = document.getElementById("email-notifications")!;
    expect(await within(sectionEl).findByText("Ready")).toBeInTheDocument();
    expect(within(sectionEl).getByText("Verified")).toBeInTheDocument();
    expect(within(sectionEl).getByText("viewer@example.com")).toBeInTheDocument();
    expect(within(sectionEl).getByText(/Last email delivered:/i)).toBeInTheDocument();

    // Decision 3: technical diagnostics must NEVER be rendered to ordinary users.
    const bodyText = document.body.textContent ?? "";
    expect(bodyText).not.toContain("v1:deadbeef");
    expect(bodyText).not.toContain("dedicated_email_smtp");
    expect(bodyText).not.toContain("starttls");
    expect(bodyText).not.toContain("password_file");
    expect(bodyText).not.toContain("Notifications:Email:SecretKeyTest");
  });

  it("renders safe explanations for unconfigured, disabled, invalid, and circuit-open states while allowing preference saves", async () => {
    const user = userEvent.setup();
    let configState = makeEmailConfig({
      configured: false,
      configurationStatus: "not_configured",
      canDeliver: false,
      availabilityReason: "smtp_not_configured",
    });
    const savedPrefs: Array<{ channels: string[] }> = [];

    server.use(
      http.get(`${BASE}/api/notifications/email/config`, () => HttpResponse.json(configState)),
      http.put(`${BASE}/api/notifications/preferences`, async ({ request }) => {
        const body = (await request.json()) as { channels: string[] };
        savedPrefs.push(body);
        return HttpResponse.json(body);
      }),
    );

    const { qc } = renderAuthenticatedApp("/settings");

    await screen.findByText("Email Notifications");
    const sectionEl = document.getElementById("email-notifications")!;
    expect(await within(sectionEl).findByText("Not configured")).toBeInTheDocument();
    expect(within(sectionEl).getByText(/preserved safely/i)).toBeInTheDocument();

    // Saving email preference remains possible while SMTP is unconfigured.
    const emailSwitch = screen.getByRole("switch", { name: /Send alerts via Email/i });
    expect(emailSwitch).toBeEnabled();
    await user.click(emailSwitch);
    expect(emailSwitch).toHaveAttribute("aria-checked", "true");

    const saveButtons = screen.getAllByRole("button", { name: /Save changes/i });
    await user.click(saveButtons[2]);
    await waitFor(() => expect(savedPrefs).toHaveLength(1));
    expect(savedPrefs[0].channels).toContain("email");

    // Disabled state
    configState = makeEmailConfig({
      enabled: false,
      canDeliver: false,
      availabilityReason: "feature_disabled",
    });
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    expect(await screen.findByText("Disabled")).toBeInTheDocument();

    // Invalid configuration state (must NOT leak invalidSettingKey)
    configState = makeEmailConfig({
      configured: false,
      configurationStatus: "invalid_configuration",
      canDeliver: false,
      availabilityReason: "smtp_invalid_configuration",
      invalidSettingKey: "Smtp:SecretHostKey",
    });
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    expect(await screen.findByText(/server configuration issue/i)).toBeInTheDocument();
    expect(document.body.textContent ?? "").not.toContain("Smtp:SecretHostKey");

    // Circuit open with cooldown timestamp
    configState = makeEmailConfig({
      canDeliver: false,
      availabilityReason: "smtp_circuit_open",
      cooldownUntil: "2026-12-30T18:00:00Z",
    });
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    expect(await screen.findByText("Temporarily paused")).toBeInTheDocument();
    expect(screen.getByText(/until approximately/i)).toBeInTheDocument();
  });

  it("handles verification email send (sent, already_verified, 429, 503), test email, and requireVerifiedEmail toggle gating", async () => {
    const user = userEvent.setup();
    let verifyMode: "sent" | "already_verified" | "429" | "503" = "sent";
    let testMode: "ok" | "409_unverified" | "503" = "ok";

    server.use(
      http.get(`${BASE}/api/notifications/email/config`, () =>
        HttpResponse.json(
          makeEmailConfig({
            requireVerifiedEmail: true,
            emailConfirmed: false,
            canDeliver: true,
          }),
        ),
      ),
      http.post(`${BASE}/api/notifications/email/verification/send`, () => {
        if (verifyMode === "already_verified") {
          return HttpResponse.json({ status: "already_verified" }, { status: 200 });
        }
        if (verifyMode === "429") {
          return HttpResponse.json(
            { title: "Too many requests", status: 429, code: "rate_limited" },
            { status: 429, headers: { "retry-after": "120" } },
          );
        }
        if (verifyMode === "503") {
          return HttpResponse.json(
            { title: "Unavailable", status: 503, code: "email_unavailable" },
            { status: 503 },
          );
        }
        return HttpResponse.json({ status: "sent" }, { status: 202 });
      }),
      http.post(`${BASE}/api/notifications/email/test`, () => {
        if (testMode === "409_unverified") {
          return HttpResponse.json(
            { title: "Conflict", status: 409, code: "email_not_verified" },
            { status: 409 },
          );
        }
        if (testMode === "503") {
          return HttpResponse.json(
            { title: "Unavailable", status: 503, code: "email_unavailable" },
            { status: 503 },
          );
        }
        return new HttpResponse(null, { status: 202 });
      }),
    );

    const { qc } = renderAuthenticatedApp("/settings");

    // Enabling email toggle is disabled while requireVerifiedEmail && !emailConfirmed, with aria-describedby forwarded.
    const emailSwitch = await screen.findByRole("switch", { name: /Send alerts via Email/i });
    await waitFor(() => expect(emailSwitch).toBeDisabled());
    expect(emailSwitch).toHaveAttribute("aria-describedby", "email-channel-verify-hint");
    expect(document.getElementById("email-channel-verify-hint")).toHaveTextContent(
      /Verify your email address below/i,
    );
    expect(screen.getByRole("button", { name: /Send test email/i })).toBeDisabled();

    // Send verification -> 202 { status: "sent" }
    const verifyBtn = screen.getByRole("button", { name: /Send verification email/i });
    await user.click(verifyBtn);
    expect(await screen.findByText(/Verification email sent/i)).toBeInTheDocument();

    // 200 { status: "already_verified" }
    verifyMode = "already_verified";
    await user.click(verifyBtn);
    expect(await screen.findByText(/already verified/i)).toBeInTheDocument();

    // 429 rate limited
    verifyMode = "429";
    await user.click(verifyBtn);
    expect((await screen.findAllByText(/about 120 seconds/i)).length).toBeGreaterThan(0);

    // 503 unavailable
    verifyMode = "503";
    await user.click(verifyBtn);
    expect((await screen.findAllByText(/currently unavailable/i)).length).toBeGreaterThan(0);

    // Switch to verified config -> test email succeeds and handles errors
    server.use(
      http.get(`${BASE}/api/notifications/email/config`, () =>
        HttpResponse.json(makeEmailConfig({ requireVerifiedEmail: true, emailConfirmed: true })),
      ),
    );
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });

    const testBtn = await screen.findByRole("button", { name: /Send test email/i });
    await waitFor(() => expect(testBtn).toBeEnabled());
    await user.click(testBtn);
    expect(await screen.findByText(/Test email queued for delivery/i)).toBeInTheDocument();

    testMode = "409_unverified";
    await user.click(testBtn);
    expect(
      (await screen.findAllByText(/Verify your email address before enabling email notifications/i)).length,
    ).toBeGreaterThan(0);

    testMode = "503";
    await user.click(testBtn);
    expect((await screen.findAllByText(/currently unavailable/i)).length).toBeGreaterThan(0);
  });

  it("keeps unsubscribe and bounce suppression recovery strictly independent", async () => {
    const user = userEvent.setup();
    let configState = makeEmailConfig({
      unsubscribedAt: "2026-12-10T10:00:00Z",
      deliverySuppressedAt: "2026-12-12T10:00:00Z",
      deliverySuppressionReason: "smtp_recipient_permanent",
      failureCount: 3,
    });

    server.use(
      http.get(`${BASE}/api/notifications/email/config`, () => HttpResponse.json(configState)),
      http.post(`${BASE}/api/notifications/email/resubscribe`, () => {
        configState = { ...configState, unsubscribedAt: null };
        return HttpResponse.json(configState);
      }),
      http.post(`${BASE}/api/notifications/email/suppression/clear`, () => {
        configState = {
          ...configState,
          deliverySuppressedAt: null,
          deliverySuppressionReason: null,
          failureCount: 0,
        };
        return HttpResponse.json(configState);
      }),
    );

    renderAuthenticatedApp("/settings");

    // Both independent banners are visible simultaneously.
    expect(await screen.findByText("Unsubscribed from email alerts")).toBeInTheDocument();
    expect(await screen.findByText("Email delivery suppressed")).toBeInTheDocument();
    expect(screen.getByText(/Resubscribing does not clear bounce suppression/i)).toBeInTheDocument();
    expect(screen.getByText(/Clearing delivery suppression does not resubscribe/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Send test email/i })).toBeDisabled();

    // Resubscribe clears unsubscribed ONLY; suppression remains active.
    await user.click(screen.getByRole("button", { name: /Resubscribe to email alerts/i }));
    await waitFor(() => expect(screen.queryByText("Unsubscribed from email alerts")).not.toBeInTheDocument());
    expect(screen.getByText("Email delivery suppressed")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Send test email/i })).toBeDisabled();

    // Clear suppression restores test-email availability.
    await user.click(screen.getByRole("button", { name: /Clear delivery suppression/i }));
    await waitFor(() => expect(screen.queryByText("Email delivery suppressed")).not.toBeInTheDocument());
    await waitFor(() => expect(screen.getByRole("button", { name: /Send test email/i })).toBeEnabled());
  });

  it("supports email reminder rules, warning banners, and 409 email_not_verified handling", async () => {
    const user = userEvent.setup();
    let rules: ReminderRuleDto[] = [];
    let failNotVerified = false;

    renderAuthenticatedApp("/notifications?tab=rules", () => {
      server.use(
        http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json(rules)),
        http.get(`${BASE}/api/notifications/email/config`, () =>
          HttpResponse.json(
            makeEmailConfig({
              configured: false,
              configurationStatus: "not_configured",
              canDeliver: false,
              availabilityReason: "smtp_not_configured",
            }),
          ),
        ),
        http.post(`${BASE}/api/notifications/rules`, async ({ request }) => {
          if (failNotVerified) {
            return HttpResponse.json(
              { title: "Conflict", status: 409, code: "email_not_verified" },
              { status: 409 },
            );
          }
          const body = (await request.json()) as {
            offsetMinutes: number;
            isEnabled: boolean;
            channel: "in_app" | "web_push" | "email";
          };
          const created: ReminderRuleDto = {
            id: "rule-email-1",
            offsetMinutes: body.offsetMinutes,
            isEnabled: body.isEnabled,
            channel: body.channel,
            createdAt: "2026-12-30T10:00:00Z",
          };
          rules = [created];
          return HttpResponse.json(created, { status: 201 });
        }),
      );
    });

    const channelSelect = await screen.findByLabelText(/Channel/i);
    await user.selectOptions(channelSelect, "email");

    // Warning banner shows when email delivery is unavailable
    expect(await screen.findByText(/Email delivery is currently unavailable/i)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /Open email settings/i })).toHaveAttribute(
      "href",
      "/settings#email-notifications",
    );

    // Preset creates email reminder rule cleanly
    await user.click(screen.getByRole("button", { name: /24 hours before/i }));
    expect(await screen.findByText(/1 day before release/i)).toBeInTheDocument();
    expect(within(screen.getByText(/1 day before release/i).parentElement!).getByText("Email")).toBeVisible();

    // 409 email_not_verified surfaces localized message
    failNotVerified = true;
    await user.click(screen.getByRole("button", { name: /2 hours before/i }));
    expect(
      (await screen.findAllByText(/Verify your email address in Settings before enabling email reminder/i))
        .length,
    ).toBeGreaterThan(0);
  });

  it("identifies anonymous token action paths accurately", () => {
    expect(isAnonymousTokenActionPath("/verify-email")).toBe(true);
    expect(isAnonymousTokenActionPath("/VERIFY-EMAIL/")).toBe(true);
    expect(isAnonymousTokenActionPath("/unsubscribe")).toBe(true);
    expect(isAnonymousTokenActionPath("//unsubscribe/")).toBe(true);
    expect(isAnonymousTokenActionPath("/reset-password")).toBe(true);

    expect(isAnonymousTokenActionPath("/verify-email-help")).toBe(false);
    expect(isAnonymousTokenActionPath("/unsubscribe-all")).toBe(false);
    expect(isAnonymousTokenActionPath("/login")).toBe(false);
  });

  it("VerifyEmailPage scrubs URL immediately, skips refresh, requires explicit click, and resists StrictMode double-submit", async () => {
    let refreshCalls = 0;
    const verifyPayloads: Array<{ userId: string; token: string }> = [];
    let releaseRequest!: () => void;
    const gate = new Promise<void>((resolve) => {
      releaseRequest = resolve;
    });

    server.use(
      http.post(`${BASE}/api/auth/refresh`, () => {
        refreshCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
      http.post(`${BASE}/api/auth/verify-email`, async ({ request }) => {
        expect(window.location.search).toBe("");
        verifyPayloads.push((await request.json()) as { userId: string; token: string });
        await gate;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const userId = "22222222-2222-2222-2222-222222222222";
    window.history.pushState(null, "", `/verify-email?userId=${userId}&token=secret-verify-tok`);

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <React.StrictMode>
        <App queryClient={qc} />
      </React.StrictMode>,
    );

    const confirmBtn = await screen.findByRole("button", { name: /Verify email address/i });
    await waitFor(() => {
      expect(window.location.pathname).toBe("/verify-email");
      expect(window.location.search).toBe("");
    });

    // Zero automatic mutations or auth refresh calls on mount (even inside StrictMode).
    expect(verifyPayloads).toHaveLength(0);
    expect(refreshCalls).toBe(0);

    // Rapid double-click submits only ONCE.
    const user = userEvent.setup();
    await user.click(confirmBtn);
    await user.click(confirmBtn);
    expect(verifyPayloads).toHaveLength(1);
    expect(verifyPayloads[0]).toEqual({ userId, token: "secret-verify-tok" });

    releaseRequest();
    expect(await screen.findByText(/Your email address has been verified/i)).toBeInTheDocument();
    expect(refreshCalls).toBe(0);
  });

  it("VerifyEmailPage handles invalid_token, retryable 429, and missing params", async () => {
    const user = userEvent.setup();
    let mode: "429" | "400" = "429";

    server.use(
      http.post(`${BASE}/api/auth/verify-email`, () => {
        if (mode === "429") {
          return HttpResponse.json(
            { title: "Rate limited", status: 429, code: "rate_limited" },
            { status: 429, headers: { "retry-after": "30" } },
          );
        }
        return HttpResponse.json({ title: "Invalid", status: 400, code: "invalid_token" }, { status: 400 });
      }),
    );

    const userId = "22222222-2222-2222-2222-222222222222";
    window.history.pushState(null, "", `/verify-email?userId=${userId}&token=tok-1`);
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(<App queryClient={qc} />);

    await user.click(await screen.findByRole("button", { name: /Verify email address/i }));
    expect(await screen.findByText(/about 30 seconds/i)).toBeInTheDocument();

    // Retry keeps token in memory until terminal error (400 invalid_token)
    mode = "400";
    await user.click(screen.getByRole("button", { name: /Try again/i }));
    expect(await screen.findByText(/invalid, expired/i)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Try again/i })).not.toBeInTheDocument();

    cleanup();
    window.history.pushState(null, "", "/verify-email");
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);
    expect(await screen.findByText(/incomplete or invalid/i)).toBeInTheDocument();
  });

  it("UnsubscribeEmailPage scrubs URL immediately, skips refresh, requires explicit click, and handles alreadyUnsubscribed + invalid_token", async () => {
    let refreshCalls = 0;
    let mode: "new" | "already" | "invalid" = "new";
    const capturedTokens: string[] = [];

    server.use(
      http.post(`${BASE}/api/auth/refresh`, () => {
        refreshCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
      http.post(`${BASE}/api/notifications/email/unsubscribe`, async ({ request }) => {
        expect(window.location.search).toBe("");
        const body = (await request.json()) as { token: string };
        capturedTokens.push(body.token);
        if (mode === "invalid") {
          return HttpResponse.json({ title: "Invalid", status: 400, code: "invalid_token" }, { status: 400 });
        }
        return HttpResponse.json({
          unsubscribed: true,
          alreadyUnsubscribed: mode === "already",
        });
      }),
    );

    const user = userEvent.setup();
    window.history.pushState(null, "", "/unsubscribe?token=secret-unsub-tok-1");
    render(
      <React.StrictMode>
        <App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />
      </React.StrictMode>,
    );

    const btn = await screen.findByRole("button", { name: /Confirm unsubscribe/i });
    await waitFor(() => {
      expect(window.location.pathname).toBe("/unsubscribe");
      expect(window.location.search).toBe("");
    });
    expect(capturedTokens).toHaveLength(0);
    expect(refreshCalls).toBe(0);

    await user.click(btn);
    expect(await screen.findByText(/You have been unsubscribed/i)).toBeInTheDocument();
    expect(capturedTokens).toEqual(["secret-unsub-tok-1"]);

    // alreadyUnsubscribed
    cleanup();
    mode = "already";
    window.history.pushState(null, "", "/unsubscribe?token=secret-unsub-tok-2");
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);
    await user.click(await screen.findByRole("button", { name: /Confirm unsubscribe/i }));
    expect(await screen.findByText(/already unsubscribed/i)).toBeInTheDocument();

    // invalid_token
    cleanup();
    mode = "invalid";
    window.history.pushState(null, "", "/unsubscribe?token=expired-tok");
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);
    await user.click(await screen.findByRole("button", { name: /Confirm unsubscribe/i }));
    expect(await screen.findByText(/no longer active/i)).toBeInTheDocument();

    // Missing token
    cleanup();
    window.history.pushState(null, "", "/unsubscribe");
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);
    expect(await screen.findByText(/unsubscribe link is incomplete/i)).toBeInTheDocument();
    expect(refreshCalls).toBe(0);
  });

  it("maintains exact 1:1 EN/TR translation key parity for common, auth, notifications, and settings", () => {
    expect(collectKeys(trCommon).sort()).toEqual(collectKeys(enCommon).sort());
    expect(collectKeys(trAuth).sort()).toEqual(collectKeys(enAuth).sort());
    expect(collectKeys(trNotifications).sort()).toEqual(collectKeys(enNotifications).sort());
    expect(collectKeys(trSettings).sort()).toEqual(collectKeys(enSettings).sort());
  });

  it("M2 — defers auth refresh on /verify-email and /unsubscribe under StrictMode and restores session exactly once after SPA navigation", async () => {
    for (const initialUrl of [
      "/verify-email?userId=22222222-2222-2222-2222-222222222222&token=tok-m2",
      "/unsubscribe?token=unsub-m2",
    ]) {
      cleanup();
      api.setAccessToken(null);
      let refreshCalls = 0;
      const profile = makeProfile();

      server.use(
        http.post(`${BASE}/api/auth/refresh`, () => {
          expect(window.location.search).toBe("");
          refreshCalls += 1;
          return HttpResponse.json({
            accessToken: "restored-token",
            expiresAt: "2027-01-01T00:00:00Z",
            user: profile,
          });
        }),
        http.get(`${BASE}/api/users/me`, () => HttpResponse.json(profile)),
        http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
        http.get(`${BASE}/api/calendar/feed`, () =>
          HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
        ),
        http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
        http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/notifications/push/config`, () =>
          HttpResponse.json({ enabled: false, publicKey: null }),
        ),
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
        http.get(`${BASE}/api/notifications/email/config`, () => HttpResponse.json(makeEmailConfig())),
        http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
        http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
        http.post(`${BASE}/api/auth/verify-email`, () => new HttpResponse(null, { status: 204 })),
        http.post(`${BASE}/api/notifications/email/unsubscribe`, () =>
          HttpResponse.json({ unsubscribed: true, alreadyUnsubscribed: false }),
        ),
      );

      window.history.pushState(null, "", initialUrl);
      const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      render(
        <React.StrictMode>
          <App queryClient={qc} />
        </React.StrictMode>,
      );

      const user = userEvent.setup();
      await waitFor(() => expect(window.location.search).toBe(""));
      expect(refreshCalls).toBe(0);

      // Confirm email action, then click the SPA link to /settings#email-notifications
      const confirmBtn = await screen.findByRole("button", {
        name: /Verify email address|Confirm unsubscribe/i,
      });
      await user.click(confirmBtn);
      const settingsLink = await screen.findByRole("link", { name: /Open email notification settings/i });
      expect(refreshCalls).toBe(0);

      await user.click(settingsLink);
      expect(await screen.findByRole("heading", { name: /^Settings$/i })).toBeInTheDocument();
      expect(refreshCalls).toBe(1);

      // Navigating again to Home must NOT trigger another refresh (no loop).
      await user.click(screen.getAllByRole("link", { name: /^Home$/i })[0]);
      await waitFor(() => expect(window.location.pathname).toBe("/"));
      expect(refreshCalls).toBe(1);
    }
  });

  it("M3 — resets state on SPA navigation to a second token URL, ignores stale callbacks, and rejects Guid.Empty and >2048-char tokens", async () => {
    const user = userEvent.setup();
    const calls: Array<{ userId: string; token: string }> = [];
    let releaseFirst!: () => void;
    const firstGate = new Promise<void>((resolve) => {
      releaseFirst = resolve;
    });

    server.use(
      http.post(`${BASE}/api/auth/verify-email`, async ({ request }) => {
        expect(window.location.search).toBe("");
        const body = (await request.json()) as { userId: string; token: string };
        calls.push(body);
        if (body.token === "first-tok") {
          await firstGate;
          return HttpResponse.json({ title: "Invalid", status: 400, code: "invalid_token" }, { status: 400 });
        }
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const id1 = "22222222-2222-2222-2222-222222222222";
    const id2 = "33333333-3333-3333-3333-333333333333";
    const { VerifyEmailPage } = await import("@/features/auth/EmailActionPages");
    const { useNavigate } = await import("react-router");

    function NavDriver() {
      const navigate = useNavigate();
      return (
        <div>
          <button type="button" onClick={() => void navigate(`/verify-email?userId=${id2}&token=second-tok`)}>
            nav-second
          </button>
          <button
            type="button"
            onClick={() =>
              void navigate("/verify-email?userId=00000000-0000-0000-0000-000000000000&token=ok")
            }
          >
            nav-empty-guid
          </button>
          <button
            type="button"
            onClick={() => void navigate(`/verify-email?userId=${id2}&token=${"a".repeat(2049)}`)}
          >
            nav-oversized
          </button>
        </div>
      );
    }

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={[`/verify-email?userId=${id1}&token=first-tok`]}>
          <NavDriver />
          <VerifyEmailPage />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    // Start slow Token 1 verification
    await user.click(await screen.findByRole("button", { name: /Verify email address/i }));
    await waitFor(() => expect(calls).toEqual([{ userId: id1, token: "first-tok" }]));

    // Navigate via SPA to Token 2 while Token 1 is still in flight
    await user.click(screen.getByRole("button", { name: "nav-second" }));
    const confirmSecond = await screen.findByRole("button", { name: /Verify email address/i });
    expect(confirmSecond).toBeEnabled();

    // Release slow Token 1 failure — must NOT overwrite Token 2's confirm state!
    releaseFirst();
    await new Promise((r) => setTimeout(r, 30));
    expect(screen.queryByText(/invalid, expired/i)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Verify email address/i })).toBeEnabled();

    // Confirm Token 2 succeeds independently
    await user.click(screen.getByRole("button", { name: /Verify email address/i }));
    expect(await screen.findByText(/Your email address has been verified/i)).toBeInTheDocument();
    expect(calls).toEqual([
      { userId: id1, token: "first-tok" },
      { userId: id2, token: "second-tok" },
    ]);

    // Guid.Empty rejected
    await user.click(screen.getByRole("button", { name: "nav-empty-guid" }));
    expect(await screen.findByText(/incomplete or invalid/i)).toBeInTheDocument();

    // Token > 2048 characters rejected
    await user.click(screen.getByRole("button", { name: "nav-oversized" }));
    expect(await screen.findByText(/incomplete or invalid/i)).toBeInTheDocument();
  });

  it("L1 — reconciles Email toggle on 409 email_not_verified, allows disabling when unverified, and localizes fallback error", async () => {
    const user = userEvent.setup();
    let initialChannels: Array<"in_app" | "email"> = ["in_app"];
    let putMode: "409" | "network" | "ok" = "409";

    const { qc } = renderAuthenticatedApp("/settings", () => {
      server.use(
        http.get(`${BASE}/api/notifications/preferences`, () =>
          HttpResponse.json({
            enabled: true,
            channels: initialChannels,
            airedNotificationsEnabled: true,
            releaseChangeNotificationsEnabled: true,
            quietHoursEnabled: false,
            quietHoursStart: "22:00",
            quietHoursEnd: "08:00",
          }),
        ),
        http.get(`${BASE}/api/notifications/email/config`, () =>
          HttpResponse.json(makeEmailConfig({ requireVerifiedEmail: false, emailConfirmed: false })),
        ),
        http.put(`${BASE}/api/notifications/preferences`, async ({ request }) => {
          if (putMode === "409") {
            return HttpResponse.json(
              { title: "Conflict", status: 409, code: "email_not_verified" },
              { status: 409 },
            );
          }
          if (putMode === "network") {
            return HttpResponse.error();
          }
          return HttpResponse.json(await request.json());
        }),
      );
    });

    const notifCard = await screen
      .findByRole("heading", { name: /Notification Preferences/i })
      .then((h) => h.closest("div.rounded-2xl") as HTMLElement);
    const emailSwitch = within(notifCard).getByRole("switch", { name: /Send alerts via Email/i });
    await waitFor(() => expect(emailSwitch).toBeEnabled());

    // Toggle on -> server responds 409 email_not_verified -> switch reverts cleanly to unchecked
    await user.click(emailSwitch);
    expect(emailSwitch).toHaveAttribute("aria-checked", "true");
    await user.click(within(notifCard).getByRole("button", { name: /Save changes/i }));
    await waitFor(() => expect(emailSwitch).toHaveAttribute("aria-checked", "false"));
    expect((await screen.findAllByText(/Verify your email address/i)).length).toBeGreaterThan(0);

    // Previously enabled Email remains toggleable OFF even when requireVerifiedEmail && !emailConfirmed
    initialChannels = ["in_app", "email"];
    server.use(
      http.get(`${BASE}/api/notifications/email/config`, () =>
        HttpResponse.json(makeEmailConfig({ requireVerifiedEmail: true, emailConfirmed: false })),
      ),
    );
    await qc.invalidateQueries({ queryKey: ["notifications", "preferences"] });
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    await waitFor(() => expect(emailSwitch).toHaveAttribute("aria-checked", "true"));
    expect(emailSwitch).toBeEnabled();
    await user.click(emailSwitch);
    putMode = "ok";
    await user.click(within(notifCard).getByRole("button", { name: /Save changes/i }));
    await waitFor(() => expect(emailSwitch).toHaveAttribute("aria-checked", "false"));

    // Non-ApiError rejection uses localized Turkish/English fallback instead of hardcoded text
    await i18n.changeLanguage("tr");
    vi.spyOn(api.notifications, "updatePreferences").mockRejectedValueOnce(new Error("boom"));
    await user.click(await within(notifCard).findByRole("button", { name: /Değişiklikleri kaydet/i }));
    expect((await screen.findAllByText("Bildirim tercihleri kaydedilemedi.")).length).toBeGreaterThan(0);
  });

  it("L2 & extra states — verifies reminder warning priority, circuit half-open/null cooldown, loading/error states, and recovery errors", async () => {
    const user = userEvent.setup();
    let cfg = makeEmailConfig({
      requireVerifiedEmail: true,
      emailConfirmed: false,
      unsubscribedAt: "2026-12-10T10:00:00Z",
      deliverySuppressedAt: "2026-12-11T10:00:00Z",
      canDeliver: false,
      availabilityReason: "smtp_circuit_half_open",
      cooldownUntil: null,
    });
    let failConfig = false;
    let testMode: "unsub" | "suppressed" = "unsub";

    const { qc } = renderAuthenticatedApp("/notifications?tab=rules", () => {
      server.use(
        http.get(`${BASE}/api/notifications/email/config`, () => {
          if (failConfig) {
            return HttpResponse.json({ title: "Server Error", status: 500 }, { status: 500 });
          }
          return HttpResponse.json(cfg);
        }),
        http.get(`${BASE}/api/notifications/rules`, () =>
          HttpResponse.json([
            {
              id: "r-e-1",
              offsetMinutes: 60,
              isEnabled: true,
              channel: "email",
              createdAt: "2026-12-01T00:00:00Z",
            },
          ]),
        ),
      );
    });

    // Priority 1: unverified
    expect(await screen.findByText("Email address not verified")).toBeInTheDocument();

    // Priority 2: unsubscribed
    cfg = { ...cfg, emailConfirmed: true };
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    expect(await screen.findByText("Email notifications are unsubscribed")).toBeInTheDocument();

    // Priority 3: suppressed
    cfg = { ...cfg, unsubscribedAt: null };
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    expect(await screen.findByText("Email delivery is paused")).toBeInTheDocument();

    // Priority 4: unavailable
    cfg = { ...cfg, deliverySuppressedAt: null };
    await qc.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    expect(await screen.findByText("Email delivery is currently unavailable")).toBeInTheDocument();

    // Settings: smtp_circuit_half_open with cooldownUntil=null, error block + retry, resubscribe/clear errors, and Turkish rendering
    cleanup();
    failConfig = true;
    const { qc: qc2 } = renderAuthenticatedApp("/settings", () => {
      server.use(
        http.get(`${BASE}/api/notifications/email/config`, () =>
          failConfig
            ? HttpResponse.json({ title: "Error", status: 500 }, { status: 500 })
            : HttpResponse.json(cfg),
        ),
        http.post(`${BASE}/api/notifications/email/resubscribe`, () =>
          HttpResponse.json({ title: "Error", status: 500 }, { status: 500 }),
        ),
        http.post(`${BASE}/api/notifications/email/suppression/clear`, () =>
          HttpResponse.json(
            { title: "Limited", status: 429, code: "rate_limited" },
            { status: 429, headers: { "retry-after": "45" } },
          ),
        ),
        http.post(`${BASE}/api/notifications/email/test`, () =>
          HttpResponse.json(
            {
              title: "Conflict",
              status: 409,
              code: testMode === "unsub" ? "email_unsubscribed" : "email_delivery_suppressed",
            },
            { status: 409 },
          ),
        ),
      );
    });

    const emailSection = await screen
      .findByText("Email Notifications")
      .then(() => document.getElementById("email-notifications")!);
    expect(await within(emailSection).findByRole("button", { name: /Retry/i })).toBeInTheDocument();

    failConfig = false;
    cfg = makeEmailConfig({
      canDeliver: false,
      availabilityReason: "smtp_circuit_half_open",
      cooldownUntil: null,
      unsubscribedAt: "2026-12-10T10:00:00Z",
      deliverySuppressedAt: "2026-12-11T10:00:00Z",
      failureCount: 3,
    });
    await user.click(within(emailSection).getByRole("button", { name: /Retry/i }));
    expect(await within(emailSection).findByText("Temporarily paused")).toBeInTheDocument();
    expect(within(emailSection).getByText(/remain active/i)).toBeInTheDocument();

    // Resubscribe 500 & suppression clear 429
    await user.click(within(emailSection).getByRole("button", { name: /Resubscribe to email alerts/i }));
    expect(
      (await within(emailSection).findAllByRole("alert")).some((el) =>
        /Error|Resubscribe/i.test(el.textContent ?? ""),
      ),
    ).toBe(true);
    await user.click(within(emailSection).getByRole("button", { name: /Clear delivery suppression/i }));
    expect(await within(emailSection).findByText(/about 45 seconds/i)).toBeInTheDocument();

    // sendTestEmail 409 email_unsubscribed & email_delivery_suppressed (via API client surface)
    cfg = makeEmailConfig({ canDeliver: true, unsubscribedAt: null, deliverySuppressedAt: null });
    await qc2.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    const testBtn = await within(emailSection).findByRole("button", { name: /Send test email/i });
    await waitFor(() => expect(testBtn).toBeEnabled());
    testMode = "unsub";
    await user.click(testBtn);
    expect(await within(emailSection).findByText(/currently unsubscribed/i)).toBeInTheDocument();
    testMode = "suppressed";
    await user.click(testBtn);
    expect(await within(emailSection).findByText(/delivery is suppressed/i)).toBeInTheDocument();

    // Turkish rendering smoke check
    await i18n.changeLanguage("tr");
    expect(await within(emailSection).findByText("E-posta Bildirimleri")).toBeInTheDocument();
    expect(within(emailSection).getByText("Hazır")).toBeInTheDocument();
  });

  it("UnsubscribeEmailPage guards rapid double-click and supports retry after 429 and network failure", async () => {
    const user = userEvent.setup();
    let mode: "429" | "network" | "ok" = "429";
    const calls: string[] = [];
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });

    server.use(
      http.post(`${BASE}/api/notifications/email/unsubscribe`, async ({ request }) => {
        expect(window.location.search).toBe("");
        const body = (await request.json()) as { token: string };
        calls.push(body.token);
        if (mode === "429") {
          await gate;
          return HttpResponse.json(
            { title: "Limited", status: 429, code: "rate_limited" },
            { status: 429, headers: { "retry-after": "20" } },
          );
        }
        if (mode === "network") {
          return HttpResponse.error();
        }
        return HttpResponse.json({ unsubscribed: true, alreadyUnsubscribed: false });
      }),
    );

    window.history.pushState(null, "", "/unsubscribe?token=retry-unsub-tok");
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);

    const btn = await screen.findByRole("button", { name: /Confirm unsubscribe/i });
    await user.click(btn);
    await user.click(btn);
    expect(calls).toHaveLength(1);

    release();
    expect(await screen.findByText(/about 20 seconds/i)).toBeInTheDocument();

    mode = "network";
    await user.click(screen.getByRole("button", { name: /Try again/i }));
    expect(await screen.findByRole("button", { name: /Try again/i })).toBeEnabled();

    mode = "ok";
    await user.click(screen.getByRole("button", { name: /Try again/i }));
    expect(await screen.findByText(/You have been unsubscribed/i)).toBeInTheDocument();
  });

  it("purges User A email-config cache on logout and genuinely renders User B /settings without User A state", async () => {
    const user = userEvent.setup();
    const userA: UserProfileDto = {
      ...makeProfile(),
      id: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
      email: "usera@example.com",
    };
    const userB: UserProfileDto = {
      ...makeProfile(),
      id: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
      email: "userb@example.com",
      displayName: "UserB",
    };
    let activeUser = userA;
    let userBMeCalls = 0;

    api.setAccessToken("tok-a");
    server.use(
      http.get(`${BASE}/api/users/me`, () => {
        if (activeUser.id === userB.id) {
          userBMeCalls += 1;
        }
        return HttpResponse.json(activeUser);
      }),
      http.post(`${BASE}/api/auth/logout`, () => new HttpResponse(null, { status: 204 })),
      http.post(`${BASE}/api/auth/login`, () => {
        activeUser = userB;
        return HttpResponse.json({
          accessToken: "tok-b",
          expiresAt: "2027-01-01T00:00:00Z",
          user: {
            id: userB.id,
            email: userB.email,
            displayName: userB.displayName,
            createdAt: userB.createdAt,
          },
        });
      }),
      http.get(`${BASE}/api/regions`, () => HttpResponse.json([{ code: "US", name: "United States" }])),
      http.get(`${BASE}/api/calendar/feed`, () =>
        HttpResponse.json({ hasActiveFeed: false, createdAt: null, lastAccessedAt: null }),
      ),
      http.get(`${BASE}/api/calendar/upcoming`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/today`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/calendar/missed`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/users/me/up-next`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/auth/sessions`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/unread-count`, () => HttpResponse.json({ count: 0 })),
      http.get(`${BASE}/api/notifications/rules`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/devices`, () => HttpResponse.json([])),
      http.get(`${BASE}/api/notifications/push/config`, () =>
        HttpResponse.json({ enabled: false, publicKey: null }),
      ),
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
      http.get(`${BASE}/api/notifications/email/config`, () =>
        HttpResponse.json(
          activeUser.id === userA.id
            ? makeEmailConfig({
                unsubscribedAt: "2026-12-10T10:00:00Z",
                deliverySuppressedAt: "2026-12-12T10:00:00Z",
                failureCount: 3,
              })
            : makeEmailConfig({
                unsubscribedAt: null,
                deliverySuppressedAt: null,
                failureCount: 0,
              }),
        ),
      ),
    );

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/settings"]}>
            <AppRoutes />
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText("Unsubscribed from email alerts")).toBeInTheDocument();
    expect(screen.getByText("Email delivery suppressed")).toBeInTheDocument();
    expect(qc.getQueryData(["notifications", "email-config"])).toBeDefined();

    // Sign out clears cached User A email-config and lands on /login
    await user.click(screen.getAllByRole("button", { name: /Sign out/i })[0]);
    await waitFor(() => expect(qc.getQueryData(["notifications", "email-config"])).toBeUndefined());
    expect(qc.getQueryData(["notifications", "preferences"])).toBeUndefined();
    expect(await screen.findByRole("button", { name: /^Sign in$/i })).toBeInTheDocument();

    // Authenticate User B through the real login form (same QueryClient & mounted AuthProvider)
    await user.type(screen.getByLabelText(/Email address/i), userB.email);
    await user.type(screen.getByLabelText(/^Password$/i), "ValidPass123");
    await user.click(screen.getByRole("button", { name: /^Sign in$/i }));

    await waitFor(() => expect(userBMeCalls).toBeGreaterThanOrEqual(1));
    await user.click((await screen.findAllByRole("link", { name: /^Settings$/i }))[0]);

    // Verify /settings is genuinely rendered for User B with zero User A email state
    expect(await screen.findByRole("heading", { name: /^Settings$/i })).toBeInTheDocument();
    const emailSection = await screen
      .findByText("Email Notifications")
      .then(() => document.getElementById("email-notifications")!);
    expect(await within(emailSection).findByText("userb@example.com")).toBeInTheDocument();
    expect(within(emailSection).getByText("Ready")).toBeInTheDocument();
    expect(screen.queryByText("usera@example.com")).not.toBeInTheDocument();
    expect(screen.queryByText("Unsubscribed from email alerts")).not.toBeInTheDocument();
    expect(screen.queryByText("Email delivery suppressed")).not.toBeInTheDocument();
  });

  it("handles deferred auth bootstrap failure (401 and network error) after navigating from /verify-email to /settings", async () => {
    for (const mode of ["401", "network"] as const) {
      cleanup();
      api.setAccessToken(null);
      let refreshCalls = 0;

      server.use(
        http.post(`${BASE}/api/auth/refresh`, () => {
          expect(window.location.search).toBe("");
          refreshCalls += 1;
          if (mode === "401") {
            return HttpResponse.json(
              { title: "Unauthorized", status: 401, code: "invalid_refresh_token" },
              { status: 401 },
            );
          }
          return HttpResponse.error();
        }),
        http.post(`${BASE}/api/auth/verify-email`, () => new HttpResponse(null, { status: 204 })),
      );

      window.history.pushState(
        null,
        "",
        "/verify-email?userId=22222222-2222-2222-2222-222222222222&token=tok-fail",
      );
      const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      render(
        <React.StrictMode>
          <App queryClient={qc} />
        </React.StrictMode>,
      );

      const user = userEvent.setup();
      await waitFor(() => expect(window.location.search).toBe(""));
      expect(refreshCalls).toBe(0);

      await user.click(await screen.findByRole("button", { name: /Verify email address/i }));
      const settingsLink = await screen.findByRole("link", { name: /Open email notification settings/i });
      expect(refreshCalls).toBe(0);

      await user.click(settingsLink);
      // Spinner must terminate and ProtectedLayout must redirect cleanly to /login with exactly 1 refresh.
      expect(await screen.findByRole("button", { name: /^Sign in$/i })).toBeInTheDocument();
      expect(window.location.pathname).toBe("/login");
      expect(refreshCalls).toBe(1);
    }
  });

  it("UnsubscribeEmailPage resets state on SPA token replacement, isolates stale callbacks, and rejects >2048-char tokens", async () => {
    const user = userEvent.setup();
    const calls: string[] = [];
    let releaseFirst!: () => void;
    const firstGate = new Promise<void>((resolve) => {
      releaseFirst = resolve;
    });

    server.use(
      http.post(`${BASE}/api/notifications/email/unsubscribe`, async ({ request }) => {
        expect(window.location.search).toBe("");
        const body = (await request.json()) as { token: string };
        calls.push(body.token);
        if (body.token === "first-unsub") {
          await firstGate;
          return HttpResponse.json({ title: "Invalid", status: 400, code: "invalid_token" }, { status: 400 });
        }
        return HttpResponse.json({ unsubscribed: true, alreadyUnsubscribed: false });
      }),
    );

    const { UnsubscribeEmailPage } = await import("@/features/auth/EmailActionPages");
    const { useNavigate } = await import("react-router");

    function UnsubNavDriver() {
      const navigate = useNavigate();
      return (
        <div>
          <button type="button" onClick={() => void navigate("/unsubscribe?token=second-unsub")}>
            nav-second-unsub
          </button>
          <button type="button" onClick={() => void navigate(`/unsubscribe?token=${"b".repeat(2049)}`)}>
            nav-oversized-unsub
          </button>
        </div>
      );
    }

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={["/unsubscribe?token=first-unsub"]}>
          <UnsubNavDriver />
          <UnsubscribeEmailPage />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    // Start slow Token 1 unsubscribe
    await user.click(await screen.findByRole("button", { name: /Confirm unsubscribe/i }));
    await waitFor(() => expect(calls).toEqual(["first-unsub"]));

    // Navigate via SPA to Token 2 while Token 1 is still in flight
    await user.click(screen.getByRole("button", { name: "nav-second-unsub" }));
    const confirmSecond = await screen.findByRole("button", { name: /Confirm unsubscribe/i });
    expect(confirmSecond).toBeEnabled();

    // Release slow Token 1 failure — must NOT overwrite Token 2's confirm state!
    releaseFirst();
    await new Promise((r) => setTimeout(r, 30));
    expect(screen.queryByText(/no longer active/i)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Confirm unsubscribe/i })).toBeEnabled();

    // Confirm Token 2 succeeds independently
    await user.click(screen.getByRole("button", { name: /Confirm unsubscribe/i }));
    expect(await screen.findByText(/You have been unsubscribed/i)).toBeInTheDocument();
    expect(calls).toEqual(["first-unsub", "second-unsub"]);

    // Oversized (>2048 chars) unsubscribe token rejected
    await user.click(screen.getByRole("button", { name: "nav-oversized-unsub" }));
    expect(await screen.findByText(/unsubscribe link is incomplete/i)).toBeInTheDocument();
  });

  it("renders VerifyEmailPage and UnsubscribeEmailPage cleanly in Turkish", async () => {
    await i18n.changeLanguage("tr");
    window.history.pushState(
      null,
      "",
      "/verify-email?userId=22222222-2222-2222-2222-222222222222&token=tr-tok",
    );
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);
    expect(await screen.findByText("E-posta adresinizi doğrulayın")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "E-posta adresini doğrula" })).toBeInTheDocument();

    cleanup();
    window.history.pushState(null, "", "/unsubscribe?token=tr-unsub");
    render(<App queryClient={new QueryClient({ defaultOptions: { queries: { retry: false } } })} />);
    expect(await screen.findByText("E-posta uyarılarından çık")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Abonelikten çıkmayı onayla" })).toBeInTheDocument();
  });
});
