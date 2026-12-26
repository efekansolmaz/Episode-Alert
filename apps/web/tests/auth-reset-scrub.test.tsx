import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { BrowserRouter, Route, Routes, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import "@/lib/i18n";
import { ResetPasswordPage } from "@/features/auth/AuthPages";
import { server } from "./setup";

function LocationSpy() {
  const loc = useLocation();
  return <div data-testid="loc">{`${loc.pathname}${loc.search}`}</div>;
}

describe("SEC-001 ResetPasswordPage URL scrubbing", () => {
  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
    window.history.pushState(null, "", "/");
  });

  it("scrubs email and reset token from router and window history while keeping form submission functional", async () => {
    const capturedPayloads: Array<{ email: string; token: string; newPassword: string }> = [];
    server.use(
      http.post("http://localhost:3000/api/auth/reset-password", async ({ request }) => {
        capturedPayloads.push(
          (await request.json()) as { email: string; token: string; newPassword: string },
        );
        return new HttpResponse(null, { status: 204 });
      }),
    );

    window.history.pushState(
      null,
      "",
      "/reset-password?email=user%40example.com&token=secret-reset-token-abc",
    );
    const replaceStateSpy = vi.spyOn(window.history, "replaceState");
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    render(
      <QueryClientProvider client={qc}>
        <BrowserRouter>
          <LocationSpy />
          <Routes>
            <Route path="/reset-password" element={<ResetPasswordPage />} />
          </Routes>
        </BrowserRouter>
      </QueryClientProvider>,
    );

    await waitFor(() => {
      expect(screen.getByTestId("loc").textContent).toBe("/reset-password");
      expect(`${window.location.pathname}${window.location.search}`).toBe("/reset-password");
    });
    expect(replaceStateSpy).toHaveBeenCalled();

    // Hidden manual token input stays hidden even after query params were scrubbed.
    expect(screen.queryByLabelText(/reset token/i)).toBeNull();
    const emailInput = screen.getByLabelText(/email/i) as HTMLInputElement;
    expect(emailInput.value).toBe("user@example.com");

    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/new password/i), "StrongNewPass123!");
    await user.click(screen.getByRole("button", { name: /reset password/i }));

    await waitFor(() => {
      expect(capturedPayloads).toHaveLength(1);
    });
    expect(capturedPayloads[0]).toEqual({
      email: "user@example.com",
      token: "secret-reset-token-abc",
      newPassword: "StrongNewPass123!",
    });
  });
});
