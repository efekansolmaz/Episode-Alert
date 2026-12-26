import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { QueryClient } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { App } from "@/App";
import { isPasswordResetPath } from "@/lib/auth";
import { server } from "./setup";

describe("C12-H1 — AuthProvider bootstrap skip and password-reset flow integrity", () => {
  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
    window.history.pushState(null, "", "/");
  });

  it("identifies /reset-password path variants accurately via isPasswordResetPath", () => {
    expect(isPasswordResetPath("/reset-password")).toBe(true);
    expect(isPasswordResetPath("/reset-password/")).toBe(true);
    expect(isPasswordResetPath("/RESET-PASSWORD")).toBe(true);
    expect(isPasswordResetPath("/Reset-Password/step")).toBe(true);
    expect(isPasswordResetPath("//reset-password")).toBe(true);

    expect(isPasswordResetPath("/")).toBe(false);
    expect(isPasswordResetPath("/login")).toBe(false);
    expect(isPasswordResetPath("/forgot-password")).toBe(false);
    expect(isPasswordResetPath("/reset-password-help")).toBe(false);
  });

  it("does not trigger /api/auth/refresh on /reset-password variants and completes token scrubbing + reset submission", async () => {
    let refreshCalls = 0;
    let meCalls = 0;
    const resetPayloads: Array<{ email: string; token: string; newPassword: string }> = [];

    server.use(
      http.post("http://localhost:3000/api/auth/refresh", () => {
        refreshCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
      http.get("http://localhost:3000/api/users/me", () => {
        meCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
      http.post("http://localhost:3000/api/auth/reset-password", async ({ request }) => {
        resetPayloads.push((await request.json()) as { email: string; token: string; newPassword: string });
        return new HttpResponse(null, { status: 204 });
      }),
    );

    window.history.pushState(
      null,
      "",
      "/reset-password?email=user%40example.com&token=secret-reset-token-abc",
    );
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(<App queryClient={qc} />);

    // ResetPasswordPage lazy-loads, reads token/email, and scrubs the URL query string.
    const emailInput = (await screen.findByLabelText(/email address/i)) as HTMLInputElement;
    await waitFor(() => {
      expect(window.location.pathname).toBe("/reset-password");
      expect(window.location.search).toBe("");
    });

    expect(refreshCalls).toBe(0);
    expect(meCalls).toBe(0);
    expect(emailInput.value).toBe("user@example.com");
    expect(screen.queryByLabelText(/reset token/i)).toBeNull();

    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/new password/i), "StrongNewPass123!");
    await user.click(screen.getByRole("button", { name: /reset password/i }));

    await waitFor(() => {
      expect(resetPayloads).toHaveLength(1);
    });
    expect(resetPayloads[0]).toEqual({
      email: "user@example.com",
      token: "secret-reset-token-abc",
      newPassword: "StrongNewPass123!",
    });
    expect(await screen.findByText(/your password has been updated/i)).toBeInTheDocument();
    expect(refreshCalls).toBe(0);
    expect(meCalls).toBe(0);
  });

  it("preserves manual reset-token entry on /reset-password/ without triggering refresh", async () => {
    let refreshCalls = 0;
    const resetPayloads: Array<{ email: string; token: string; newPassword: string }> = [];

    server.use(
      http.post("http://localhost:3000/api/auth/refresh", () => {
        refreshCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
      http.post("http://localhost:3000/api/auth/reset-password", async ({ request }) => {
        resetPayloads.push((await request.json()) as { email: string; token: string; newPassword: string });
        return new HttpResponse(null, { status: 204 });
      }),
    );

    window.history.pushState(null, "", "/RESET-PASSWORD/");
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(<App queryClient={qc} />);

    const emailInput = await screen.findByLabelText(/email address/i);
    const tokenInput = await screen.findByLabelText(/reset token/i);
    const passwordInput = await screen.findByLabelText(/new password/i);

    const user = userEvent.setup();
    await user.type(emailInput, "manual@example.com");
    await user.type(tokenInput, "manual-reset-token");
    await user.type(passwordInput, "StrongManual123!");
    await user.click(screen.getByRole("button", { name: /reset password/i }));

    await waitFor(() => {
      expect(resetPayloads).toHaveLength(1);
    });
    expect(resetPayloads[0]).toEqual({
      email: "manual@example.com",
      token: "manual-reset-token",
      newPassword: "StrongManual123!",
    });
    expect(refreshCalls).toBe(0);
  });

  it("preserves normal /api/auth/refresh bootstrap on non-reset routes such as /login", async () => {
    let refreshCalls = 0;
    server.use(
      http.post("http://localhost:3000/api/auth/refresh", () => {
        refreshCalls++;
        return HttpResponse.json({ title: "Unauthorized", status: 401 }, { status: 401 });
      }),
    );

    window.history.pushState(null, "", "/login");
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(<App queryClient={qc} />);

    expect(await screen.findByRole("button", { name: /sign in/i })).toBeInTheDocument();
    await waitFor(() => {
      expect(refreshCalls).toBe(1);
    });
  });
});
