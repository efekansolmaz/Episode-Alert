import * as React from "react";
import { Link, useNavigate, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useForm } from "react-hook-form";
import { zodResolver } from "@hookform/resolvers/zod";
import { z } from "zod";
import { Radio } from "lucide-react";
import { ApiError } from "@episodealert/api-client";
import type { Language } from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { setAppLanguage } from "@/lib/i18n";
import { api, detectBrowserCountry, detectBrowserTimeZone } from "@/lib/utils";
import { Button, Card, Input } from "@/components/ui/primitives";

export function AuthLayout({
  title,
  subtitle,
  children,
}: {
  title: string;
  subtitle: string;
  children: React.ReactNode;
}) {
  const { t, i18n } = useTranslation(["common", "auth"]);
  const currentLang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  return (
    <div className="flex min-h-screen flex-col justify-between bg-[var(--bg-primary)] px-4 py-8 text-[var(--text-main)]">
      <div className="mx-auto flex w-full max-w-md items-center justify-between">
        <Link to="/" className="flex items-center gap-2.5">
          <div className="flex h-9 w-9 items-center justify-center rounded-xl bg-gradient-to-br from-violet-600 to-cyan-500 text-white shadow">
            <Radio aria-hidden="true" className="h-5 w-5" />
          </div>
          <span className="text-lg font-bold tracking-tight">{t("common:appName")}</span>
        </Link>
        <div
          role="group"
          aria-label={t("auth:languageSwitcherAria")}
          className="flex items-center gap-1 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1 text-xs"
        >
          <button
            type="button"
            aria-pressed={currentLang === "en"}
            onClick={() => setAppLanguage("en")}
            className={`rounded px-2 py-1 font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${currentLang === "en" ? "bg-violet-600 text-white" : "text-[var(--text-muted)]"}`}
          >
            EN
          </button>
          <button
            type="button"
            aria-pressed={currentLang === "tr"}
            onClick={() => setAppLanguage("tr")}
            className={`rounded px-2 py-1 font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${currentLang === "tr" ? "bg-violet-600 text-white" : "text-[var(--text-muted)]"}`}
          >
            TR
          </button>
        </div>
      </div>

      <div className="mx-auto my-8 w-full max-w-md">
        <Card className="p-6 sm:p-8">
          <h1 className="text-2xl font-bold tracking-tight">{title}</h1>
          <p className="mt-1.5 text-sm text-[var(--text-muted)]">{subtitle}</p>
          <div className="mt-6">{children}</div>
        </Card>
      </div>

      <p className="text-center text-xs text-[var(--text-muted)]">{t("common:tagline")}</p>
    </div>
  );
}

export function LoginPage() {
  const { t } = useTranslation("auth");
  const { login } = useAuth();
  const navigate = useNavigate();
  const [serverError, setServerError] = React.useState<string | null>(null);

  const schema = React.useMemo(
    () =>
      z.object({
        email: z.string().email(t("validation.emailRequired")),
        password: z.string().min(1, t("validation.passwordRequired")),
      }),
    [t],
  );
  type FormValues = z.infer<typeof schema>;

  const {
    register,
    handleSubmit,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({ resolver: zodResolver(schema), defaultValues: { email: "", password: "" } });

  const onSubmit = handleSubmit(async (values) => {
    setServerError(null);
    try {
      await login(values);
      void navigate("/");
    } catch (err) {
      setServerError(err instanceof ApiError ? err.message : t("errors.loginFailed"));
    }
  });

  return (
    <AuthLayout title={t("loginTitle")} subtitle={t("loginSubtitle")}>
      <form onSubmit={onSubmit} noValidate className="space-y-4">
        {serverError && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {serverError}
          </div>
        )}
        <div>
          <label htmlFor="login-email" className="block text-xs font-medium text-[var(--text-muted)]">
            {t("email")}
          </label>
          <Input
            id="login-email"
            type="email"
            autoComplete="email"
            aria-invalid={Boolean(errors.email)}
            aria-describedby={errors.email ? "login-email-error" : undefined}
            className="mt-1"
            {...register("email")}
          />
          {errors.email && (
            <p id="login-email-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
              {errors.email.message}
            </p>
          )}
        </div>
        <div>
          <div className="flex items-center justify-between">
            <label htmlFor="login-password" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("password")}
            </label>
            <Link
              to="/forgot-password"
              className="text-xs text-violet-700 dark:text-violet-400 hover:underline"
            >
              {t("forgotPasswordLink")}
            </Link>
          </div>
          <Input
            id="login-password"
            type="password"
            autoComplete="current-password"
            aria-invalid={Boolean(errors.password)}
            aria-describedby={errors.password ? "login-password-error" : undefined}
            className="mt-1"
            {...register("password")}
          />
          {errors.password && (
            <p id="login-password-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
              {errors.password.message}
            </p>
          )}
        </div>
        <Button type="submit" disabled={isSubmitting} className="w-full">
          {isSubmitting ? t("signingIn") : t("signInButton")}
        </Button>
      </form>
      <p className="mt-6 text-center text-xs text-[var(--text-muted)]">
        {t("noAccountPrompt")}{" "}
        <Link to="/register" className="font-semibold text-violet-700 dark:text-violet-400 hover:underline">
          {t("createAccountButton")}
        </Link>
      </p>
    </AuthLayout>
  );
}

export function RegisterPage() {
  const { t, i18n } = useTranslation("auth");
  const { register: registerUser } = useAuth();
  const navigate = useNavigate();
  const [serverError, setServerError] = React.useState<string | null>(null);

  const schema = React.useMemo(
    () =>
      z.object({
        displayName: z
          .string()
          .trim()
          .min(1, t("validation.displayNameRequired"))
          .max(64, t("validation.displayNameTooLong")),
        email: z.string().email(t("validation.emailRequired")),
        password: z
          .string()
          .min(8, t("validation.passwordRules"))
          .regex(/[A-Za-z]/, t("validation.passwordRules"))
          .regex(/[0-9]/, t("validation.passwordRules")),
      }),
    [t],
  );
  type FormValues = z.infer<typeof schema>;

  const {
    register,
    handleSubmit,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({
    resolver: zodResolver(schema),
    defaultValues: { displayName: "", email: "", password: "" },
  });

  const onSubmit = handleSubmit(async (values) => {
    setServerError(null);
    const lang: Language = i18n.language?.startsWith("tr") ? "tr" : "en";
    try {
      await registerUser({
        ...values,
        language: lang,
        timeZone: detectBrowserTimeZone(),
        countryCode: detectBrowserCountry(),
      });
      void navigate("/");
    } catch (err) {
      setServerError(err instanceof ApiError ? err.message : t("errors.registerFailed"));
    }
  });

  return (
    <AuthLayout title={t("registerTitle")} subtitle={t("registerSubtitle")}>
      <form onSubmit={onSubmit} noValidate className="space-y-4">
        {serverError && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {serverError}
          </div>
        )}
        <div>
          <label htmlFor="reg-name" className="block text-xs font-medium text-[var(--text-muted)]">
            {t("displayName")}
          </label>
          <Input
            id="reg-name"
            type="text"
            autoComplete="name"
            aria-invalid={Boolean(errors.displayName)}
            aria-describedby={errors.displayName ? "reg-name-error" : undefined}
            className="mt-1"
            {...register("displayName")}
          />
          {errors.displayName && (
            <p id="reg-name-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
              {errors.displayName.message}
            </p>
          )}
        </div>
        <div>
          <label htmlFor="reg-email" className="block text-xs font-medium text-[var(--text-muted)]">
            {t("email")}
          </label>
          <Input
            id="reg-email"
            type="email"
            autoComplete="email"
            aria-invalid={Boolean(errors.email)}
            aria-describedby={errors.email ? "reg-email-error" : undefined}
            className="mt-1"
            {...register("email")}
          />
          {errors.email && (
            <p id="reg-email-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
              {errors.email.message}
            </p>
          )}
        </div>
        <div>
          <label htmlFor="reg-password" className="block text-xs font-medium text-[var(--text-muted)]">
            {t("password")}
          </label>
          <Input
            id="reg-password"
            type="password"
            autoComplete="new-password"
            aria-invalid={Boolean(errors.password)}
            aria-describedby={errors.password ? "reg-password-hint reg-password-error" : "reg-password-hint"}
            className="mt-1"
            {...register("password")}
          />
          <p id="reg-password-hint" className="mt-1 text-[11px] text-[var(--text-muted)]">
            {t("passwordHint")}
          </p>
          {errors.password && (
            <p id="reg-password-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
              {errors.password.message}
            </p>
          )}
        </div>
        <Button type="submit" disabled={isSubmitting} className="w-full">
          {isSubmitting ? t("creatingAccount") : t("createAccountButton")}
        </Button>
      </form>
      <p className="mt-6 text-center text-xs text-[var(--text-muted)]">
        {t("haveAccountPrompt")}{" "}
        <Link to="/login" className="font-semibold text-violet-700 dark:text-violet-400 hover:underline">
          {t("signInButton")}
        </Link>
      </p>
    </AuthLayout>
  );
}

export function ForgotPasswordPage() {
  const { t } = useTranslation("auth");
  const [submitted, setSubmitted] = React.useState(false);
  const [serverError, setServerError] = React.useState<string | null>(null);

  const schema = React.useMemo(
    () =>
      z.object({
        email: z.string().trim().email(t("validation.emailRequired")),
      }),
    [t],
  );
  type FormValues = z.infer<typeof schema>;

  const {
    register,
    handleSubmit,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({ resolver: zodResolver(schema), defaultValues: { email: "" } });

  const onSubmit = handleSubmit(async (values) => {
    setServerError(null);
    try {
      await api.auth.forgotPassword({ email: values.email });
      setSubmitted(true);
    } catch (err) {
      setServerError(err instanceof ApiError ? err.message : t("errors.forgotFailed"));
    }
  });

  return (
    <AuthLayout title={t("forgotTitle")} subtitle={t("forgotSubtitle")}>
      {submitted ? (
        <div className="space-y-4">
          <div className="rounded-lg border border-emerald-500/40 bg-emerald-500/10 p-3 text-xs text-emerald-800 dark:text-emerald-300">
            {t("forgotSuccess")}
          </div>
          <Link
            to="/login"
            className="block text-center text-xs font-semibold text-violet-700 dark:text-violet-400 hover:underline"
          >
            {t("backToSignIn")}
          </Link>
        </div>
      ) : (
        <>
          <form onSubmit={onSubmit} noValidate className="space-y-4">
            {serverError && (
              <div
                role="alert"
                className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
              >
                {serverError}
              </div>
            )}
            <div>
              <label htmlFor="forgot-email" className="block text-xs font-medium text-[var(--text-muted)]">
                {t("email")}
              </label>
              <Input
                id="forgot-email"
                type="email"
                autoComplete="email"
                aria-invalid={Boolean(errors.email)}
                aria-describedby={errors.email ? "forgot-email-error" : undefined}
                className="mt-1"
                {...register("email")}
              />
              {errors.email && (
                <p id="forgot-email-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
                  {errors.email.message}
                </p>
              )}
            </div>
            <Button type="submit" disabled={isSubmitting} className="w-full">
              {isSubmitting ? t("sendingResetLink") : t("sendResetLink")}
            </Button>
          </form>
          <p className="mt-6 text-center text-xs text-[var(--text-muted)]">
            <Link to="/login" className="font-semibold text-violet-700 dark:text-violet-400 hover:underline">
              {t("backToSignIn")}
            </Link>
          </p>
        </>
      )}
    </AuthLayout>
  );
}

export function ResetPasswordPage() {
  const { t } = useTranslation("auth");
  const [params, setParams] = useSearchParams();
  const [initialEmail] = React.useState(() => params.get("email") ?? "");
  const [initialToken] = React.useState(() => params.get("token")?.trim() ?? "");
  const hasUrlToken = Boolean(initialToken);
  const [done, setDone] = React.useState(false);
  const [error, setError] = React.useState<string | null>(null);

  React.useEffect(() => {
    if (params.has("token") || params.has("email")) {
      setParams({}, { replace: true });
      if (window.location.search) {
        window.history.replaceState(null, "", window.location.pathname);
      }
    }
  }, [params, setParams]);

  const schema = React.useMemo(
    () =>
      z.object({
        email: z.string().trim().email(t("validation.emailRequired")),
        token: z.string().trim().min(1, t("validation.tokenRequired")),
        newPassword: z
          .string()
          .min(8, t("validation.passwordRules"))
          .regex(/[A-Za-z]/, t("validation.passwordRules"))
          .regex(/[0-9]/, t("validation.passwordRules")),
      }),
    [t],
  );
  type FormValues = z.infer<typeof schema>;

  const {
    register,
    handleSubmit,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({
    resolver: zodResolver(schema),
    defaultValues: { email: initialEmail, token: initialToken, newPassword: "" },
  });

  const onSubmit = handleSubmit(async (values) => {
    setError(null);
    try {
      await api.auth.resetPassword(values);
      setDone(true);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : t("errors.resetFailed"));
    }
  });

  return (
    <AuthLayout title={t("resetTitle")} subtitle={t("resetSubtitle")}>
      {done ? (
        <div className="space-y-4">
          <div className="rounded-lg border border-emerald-500/40 bg-emerald-500/10 p-3 text-xs text-emerald-800 dark:text-emerald-300">
            {t("resetSuccess")}
          </div>
          <Link
            to="/login"
            className="block text-center text-xs font-semibold text-violet-700 dark:text-violet-400 hover:underline"
          >
            {t("backToSignIn")}
          </Link>
        </div>
      ) : (
        <>
          <form onSubmit={onSubmit} noValidate className="space-y-4">
            {error && (
              <div
                role="alert"
                className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
              >
                {error}
              </div>
            )}
            <div>
              <label htmlFor="reset-email" className="block text-xs font-medium text-[var(--text-muted)]">
                {t("email")}
              </label>
              <Input
                id="reset-email"
                type="email"
                autoComplete="email"
                aria-invalid={Boolean(errors.email)}
                aria-describedby={errors.email ? "reset-email-error" : undefined}
                className="mt-1"
                {...register("email")}
              />
              {errors.email && (
                <p id="reset-email-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
                  {errors.email.message}
                </p>
              )}
            </div>
            {!hasUrlToken && (
              <div>
                <label htmlFor="reset-token" className="block text-xs font-medium text-[var(--text-muted)]">
                  {t("resetToken")}
                </label>
                <Input
                  id="reset-token"
                  type="text"
                  autoComplete="off"
                  aria-invalid={Boolean(errors.token)}
                  aria-describedby={errors.token ? "reset-token-error" : undefined}
                  className="mt-1"
                  {...register("token")}
                />
                {errors.token && (
                  <p id="reset-token-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
                    {errors.token.message}
                  </p>
                )}
              </div>
            )}
            <div>
              <label htmlFor="reset-password" className="block text-xs font-medium text-[var(--text-muted)]">
                {t("newPassword")}
              </label>
              <Input
                id="reset-password"
                type="password"
                autoComplete="new-password"
                aria-invalid={Boolean(errors.newPassword)}
                aria-describedby={
                  errors.newPassword ? "reset-password-hint reset-password-error" : "reset-password-hint"
                }
                className="mt-1"
                {...register("newPassword")}
              />
              <p id="reset-password-hint" className="mt-1 text-[11px] text-[var(--text-muted)]">
                {t("passwordHint")}
              </p>
              {errors.newPassword && (
                <p id="reset-password-error" className="mt-1 text-xs text-red-700 dark:text-red-400">
                  {errors.newPassword.message}
                </p>
              )}
            </div>
            <Button type="submit" disabled={isSubmitting} className="w-full">
              {isSubmitting ? t("resettingPassword") : t("resetPasswordButton")}
            </Button>
          </form>
          <p className="mt-6 text-center text-xs text-[var(--text-muted)]">
            <Link to="/login" className="font-semibold text-violet-700 dark:text-violet-400 hover:underline">
              {t("backToSignIn")}
            </Link>
          </p>
        </>
      )}
    </AuthLayout>
  );
}
