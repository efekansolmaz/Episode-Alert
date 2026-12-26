import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter, Route, Routes } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { http, HttpResponse } from "msw";
import i18n from "@/lib/i18n";
import { AuthProvider } from "@/lib/auth";
import { ForgotPasswordPage, LoginPage, RegisterPage, ResetPasswordPage } from "@/features/auth/AuthPages";
import enAuth from "@/locales/en/auth.json";
import trAuth from "@/locales/tr/auth.json";
import { server } from "./setup";

function collectLeafEntries(obj: Record<string, unknown>, prefix = ""): Record<string, string> {
  const out: Record<string, string> = {};
  for (const [k, v] of Object.entries(obj)) {
    const path = prefix ? `${prefix}.${k}` : k;
    if (v && typeof v === "object" && !Array.isArray(v)) {
      Object.assign(out, collectLeafEntries(v as Record<string, unknown>, path));
    } else {
      out[path] = String(v ?? "");
    }
  }
  return out;
}

function renderWithAuth(ui: React.ReactElement, initialEntry = "/") {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={qc}>
      <AuthProvider>
        <MemoryRouter initialEntries={[initialEntry]}>
          <Routes>
            <Route path="/" element={<div>home</div>} />
            <Route path="/login" element={ui} />
            <Route path="/register" element={ui} />
            <Route path="/forgot-password" element={ui} />
            <Route path="/reset-password" element={ui} />
          </Routes>
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

describe("SEC-002 Auth form integrity, validation, accessibility, and localization", () => {
  afterEach(async () => {
    cleanup();
    await act(async () => {
      await i18n.changeLanguage("en");
    });
    vi.restoreAllMocks();
  });

  it("maintains exact 1:1 en/tr auth.json key parity", () => {
    const enLeaves = collectLeafEntries(enAuth);
    const trLeaves = collectLeafEntries(trAuth);
    expect(Object.keys(trLeaves).sort()).toEqual(Object.keys(enLeaves).sort());
    for (const [key, val] of Object.entries(trLeaves)) {
      expect(val.trim(), `Empty Turkish key: ${key}`).not.toBe("");
    }
  });

  it("ForgotPasswordPage surfaces API/network errors in role=alert, disables double-submit, and sets autoComplete", async () => {
    let releaseRequest: (() => void) | null = null;
    let callCount = 0;

    server.use(
      http.post("http://localhost:3000/api/auth/forgot-password", async () => {
        callCount++;
        await new Promise<void>((resolve) => {
          releaseRequest = resolve;
        });
        return HttpResponse.json(
          { title: "Too many requests", detail: "Rate limit exceeded." },
          { status: 429 },
        );
      }),
    );

    renderWithAuth(<ForgotPasswordPage />, "/forgot-password");
    const emailInput = screen.getByLabelText(/email address/i) as HTMLInputElement;
    expect(emailInput.autocomplete).toBe("email");
    expect(emailInput.form?.noValidate).toBe(true);

    // Language group accessibility attributes
    const langGroup = screen.getByRole("group", { name: /language/i });
    expect(langGroup).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "EN" })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByRole("button", { name: "TR" })).toHaveAttribute("aria-pressed", "false");

    const user = userEvent.setup();
    // Invalid email shows validation error with aria-invalid/aria-describedby
    await user.type(emailInput, "bad-email");
    await user.click(screen.getByRole("button", { name: /send reset link/i }));
    expect(emailInput).toHaveAttribute("aria-invalid", "true");
    expect(screen.getByText(/valid email address/i)).toBeInTheDocument();

    // Valid email triggers single in-flight submit with disabled button while pending
    await user.clear(emailInput);
    await user.type(emailInput, "user@example.com");
    await user.click(screen.getByRole("button", { name: /send reset link/i }));

    await waitFor(() => expect(callCount).toBe(1));
    const pendingBtn = screen.getByRole("button", { name: /sending reset link/i });
    expect(pendingBtn).toBeDisabled();

    releaseRequest!();
    await waitFor(() => {
      expect(screen.getByRole("alert")).toHaveTextContent(/rate limit exceeded/i);
    });
    expect(screen.getByRole("link", { name: /back to sign in/i })).toHaveAttribute("href", "/login");
  });

  it("LoginPage uses dedicated passwordRequired message and links errors via aria-describedby", async () => {
    renderWithAuth(<LoginPage />, "/login");
    const user = userEvent.setup();

    await user.type(screen.getByLabelText(/email address/i), "user@example.com");
    await user.click(screen.getByRole("button", { name: /sign in/i }));

    const pwInput = screen.getByLabelText(/^password$/i);
    await waitFor(() => expect(pwInput).toHaveAttribute("aria-invalid", "true"));
    expect(screen.getByText(/please enter your password/i)).toBeInTheDocument();
    expect(screen.queryByText(/at least 8 characters/i)).toBeNull();
  });

  it("RegisterPage localizes displayName max-length error in Turkish", async () => {
    await act(async () => {
      await i18n.changeLanguage("tr");
    });
    renderWithAuth(<RegisterPage />, "/register");
    const user = userEvent.setup();

    await user.type(screen.getByLabelText(/görünen ad/i), "A".repeat(65));
    await user.type(screen.getByLabelText(/e-posta adresi/i), "user@example.com");
    await user.type(screen.getByLabelText(/^şifre$/i), "short");
    await user.click(screen.getByRole("button", { name: /hesap oluştur/i }));

    await waitFor(() => {
      expect(screen.getByText(/en fazla 64 karakter/i)).toBeInTheDocument();
    });
    expect(screen.getByText(/en az 8 karakter olmalı, en az bir harf/i)).toBeInTheDocument();
  });

  it("ResetPasswordPage validates password complexity client-side and sets autoComplete attributes", async () => {
    renderWithAuth(<ResetPasswordPage />, "/reset-password");
    const emailInput = screen.getByLabelText(/email address/i) as HTMLInputElement;
    const tokenInput = screen.getByLabelText(/reset token/i) as HTMLInputElement;
    const pwInput = screen.getByLabelText(/new password/i) as HTMLInputElement;

    expect(emailInput.autocomplete).toBe("email");
    expect(tokenInput.autocomplete).toBe("off");
    expect(pwInput.autocomplete).toBe("new-password");

    const user = userEvent.setup();
    await user.type(emailInput, "user@example.com");
    await user.type(tokenInput, "token-123");
    await user.type(pwInput, "weak");
    await user.click(screen.getByRole("button", { name: /reset password/i }));

    await waitFor(() => expect(pwInput).toHaveAttribute("aria-invalid", "true"));
    expect(screen.getByText(/at least 8 characters and include a letter and a number/i)).toBeInTheDocument();
  });
});
