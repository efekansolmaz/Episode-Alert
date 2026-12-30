import * as React from "react";
import { Link, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useQueryClient } from "@tanstack/react-query";
import { CheckCircle2, MailCheck, MailX } from "lucide-react";
import { ApiError } from "@episodealert/api-client";
import { useOptionalAuth } from "@/lib/auth";
import { api } from "@/lib/utils";
import { Button } from "@/components/ui/primitives";
import { AuthLayout } from "@/features/auth/AuthPages";

type ActionPhase = "missing" | "confirm" | "submitting" | "success" | "invalid_token" | "error";

const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";
const MAX_TOKEN_LENGTH = 2048;

const VERIFY_EMAIL_PARAM_KEYS = ["userId", "token"] as const;
const UNSUBSCRIBE_PARAM_KEYS = ["token"] as const;

function parseVerifyCredentials(searchParams: URLSearchParams): { userId: string; token: string } | null {
  const userId = searchParams.get("userId")?.trim() ?? "";
  const token = searchParams.get("token")?.trim() ?? "";
  if (
    !userId ||
    !token ||
    token.length > MAX_TOKEN_LENGTH ||
    !GUID_PATTERN.test(userId) ||
    userId.toLowerCase() === EMPTY_GUID
  ) {
    return null;
  }
  return { userId, token };
}

function parseUnsubscribeToken(searchParams: URLSearchParams): string | null {
  const raw = searchParams.get("token")?.trim() ?? "";
  return raw.length > 0 && raw.length <= MAX_TOKEN_LENGTH ? raw : null;
}

function scrubWindowSearch() {
  if (typeof window !== "undefined" && window.location.search) {
    window.history.replaceState(null, "", window.location.pathname);
  }
}

export function VerifyEmailPage() {
  const { t } = useTranslation("auth");
  const auth = useOptionalAuth();
  const queryClient = useQueryClient();
  const [params, setParams] = useSearchParams();

  const [credentials, setCredentials] = React.useState<{ userId: string; token: string } | null>(() =>
    parseVerifyCredentials(params),
  );
  const [phase, setPhase] = React.useState<ActionPhase>(() => (credentials ? "confirm" : "missing"));
  const [errorMessage, setErrorMessage] = React.useState<string | null>(null);

  const actionIdRef = React.useRef(0);
  const inFlightRef = React.useRef(false);
  const completedRef = React.useRef(false);
  const lastHandledQueryRef = React.useRef<string>(params.toString());

  React.useEffect(() => {
    const rawQuery = params.toString();
    const hasSensitiveParam = VERIFY_EMAIL_PARAM_KEYS.some((key) => params.has(key));

    if (!hasSensitiveParam) {
      if (rawQuery === "") {
        lastHandledQueryRef.current = "";
        scrubWindowSearch();
      }
      return;
    }

    if (rawQuery !== lastHandledQueryRef.current) {
      actionIdRef.current += 1;
      inFlightRef.current = false;
      completedRef.current = false;
      const nextCredentials = parseVerifyCredentials(params);
      setCredentials(nextCredentials);
      setPhase(nextCredentials ? "confirm" : "missing");
      setErrorMessage(null);
      lastHandledQueryRef.current = rawQuery;
    }

    setParams({}, { replace: true });
    scrubWindowSearch();
  }, [params, setParams]);

  const handleConfirmVerify = async () => {
    if (!credentials || inFlightRef.current || completedRef.current) {
      return;
    }

    const requestActionId = actionIdRef.current;
    inFlightRef.current = true;
    setPhase("submitting");
    setErrorMessage(null);
    scrubWindowSearch();

    try {
      await api.auth.verifyEmail(credentials);
      if (actionIdRef.current !== requestActionId) {
        return;
      }
      completedRef.current = true;
      setCredentials(null);
      setPhase("success");
      await queryClient.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    } catch (err) {
      if (actionIdRef.current !== requestActionId) {
        return;
      }
      if (err instanceof ApiError && (err.code === "invalid_token" || err.status === 400)) {
        completedRef.current = true;
        setCredentials(null);
        setPhase("invalid_token");
        setErrorMessage(t("verifyEmail.invalidToken"));
      } else if (err instanceof ApiError && err.status === 429) {
        setPhase("error");
        setErrorMessage(
          err.retryAfter
            ? t("verifyEmail.rateLimitedWithRetry", { seconds: Math.ceil(err.retryAfter) })
            : t("verifyEmail.rateLimited"),
        );
      } else {
        setPhase("error");
        setErrorMessage(err instanceof ApiError ? err.message : t("verifyEmail.genericError"));
      }
    } finally {
      if (actionIdRef.current === requestActionId) {
        inFlightRef.current = false;
      }
    }
  };

  const isAuthenticated = Boolean(auth?.isAuthenticated);
  const showSettingsLink = isAuthenticated || phase === "success";

  return (
    <AuthLayout title={t("verifyEmail.title")} subtitle={t("verifyEmail.subtitle")}>
      <div className="space-y-4">
        {phase === "missing" && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {t("verifyEmail.missingParams")}
          </div>
        )}

        {(phase === "confirm" || phase === "submitting") && (
          <>
            <div className="flex items-start gap-2.5 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-3 text-xs text-[var(--text-muted)]">
              <MailCheck
                className="mt-0.5 h-4 w-4 shrink-0 text-violet-700 dark:text-violet-400"
                aria-hidden="true"
              />
              <p>{t("verifyEmail.confirmBody")}</p>
            </div>
            <Button
              type="button"
              className="w-full"
              disabled={phase === "submitting"}
              onClick={() => void handleConfirmVerify()}
            >
              {phase === "submitting" ? t("verifyEmail.verifying") : t("verifyEmail.confirmButton")}
            </Button>
          </>
        )}

        {phase === "success" && (
          <div
            role="status"
            className="flex items-start gap-2.5 rounded-lg border border-emerald-500/40 bg-emerald-500/10 p-3 text-xs text-emerald-800 dark:text-emerald-300"
          >
            <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0" aria-hidden="true" />
            <span>{t("verifyEmail.success")}</span>
          </div>
        )}

        {phase === "invalid_token" && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {errorMessage ?? t("verifyEmail.invalidToken")}
          </div>
        )}

        {phase === "error" && (
          <>
            <div
              role="alert"
              className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
            >
              {errorMessage ?? t("verifyEmail.genericError")}
            </div>
            {credentials && (
              <Button type="button" className="w-full" onClick={() => void handleConfirmVerify()}>
                {t("verifyEmail.retryButton")}
              </Button>
            )}
          </>
        )}

        <div className="flex flex-wrap items-center justify-center gap-x-4 gap-y-2 pt-2 text-xs">
          {showSettingsLink && (
            <Link
              to="/settings#email-notifications"
              className="font-semibold text-violet-700 dark:text-violet-400 hover:underline"
            >
              {t("verifyEmail.goToSettings")}
            </Link>
          )}
          {!isAuthenticated && (
            <Link to="/login" className="font-semibold text-violet-700 dark:text-violet-400 hover:underline">
              {t("backToSignIn")}
            </Link>
          )}
        </div>
      </div>
    </AuthLayout>
  );
}

export function UnsubscribeEmailPage() {
  const { t } = useTranslation("auth");
  const auth = useOptionalAuth();
  const queryClient = useQueryClient();
  const [params, setParams] = useSearchParams();

  const [token, setToken] = React.useState<string | null>(() => parseUnsubscribeToken(params));
  const [phase, setPhase] = React.useState<ActionPhase>(() => (token ? "confirm" : "missing"));
  const [alreadyUnsubscribed, setAlreadyUnsubscribed] = React.useState(false);
  const [errorMessage, setErrorMessage] = React.useState<string | null>(null);

  const actionIdRef = React.useRef(0);
  const inFlightRef = React.useRef(false);
  const completedRef = React.useRef(false);
  const lastHandledQueryRef = React.useRef<string>(params.toString());

  React.useEffect(() => {
    const rawQuery = params.toString();
    const hasSensitiveParam = UNSUBSCRIBE_PARAM_KEYS.some((key) => params.has(key));

    if (!hasSensitiveParam) {
      if (rawQuery === "") {
        lastHandledQueryRef.current = "";
        scrubWindowSearch();
      }
      return;
    }

    if (rawQuery !== lastHandledQueryRef.current) {
      actionIdRef.current += 1;
      inFlightRef.current = false;
      completedRef.current = false;
      const nextToken = parseUnsubscribeToken(params);
      setToken(nextToken);
      setAlreadyUnsubscribed(false);
      setPhase(nextToken ? "confirm" : "missing");
      setErrorMessage(null);
      lastHandledQueryRef.current = rawQuery;
    }

    setParams({}, { replace: true });
    scrubWindowSearch();
  }, [params, setParams]);

  const handleConfirmUnsubscribe = async () => {
    if (!token || inFlightRef.current || completedRef.current) {
      return;
    }

    const requestActionId = actionIdRef.current;
    inFlightRef.current = true;
    setPhase("submitting");
    setErrorMessage(null);
    scrubWindowSearch();

    try {
      const result = await api.notifications.unsubscribeEmail({ token });
      if (actionIdRef.current !== requestActionId) {
        return;
      }
      completedRef.current = true;
      setToken(null);
      setAlreadyUnsubscribed(result.alreadyUnsubscribed);
      setPhase("success");
      await queryClient.invalidateQueries({ queryKey: ["notifications", "email-config"] });
    } catch (err) {
      if (actionIdRef.current !== requestActionId) {
        return;
      }
      if (err instanceof ApiError && (err.code === "invalid_token" || err.status === 400)) {
        completedRef.current = true;
        setToken(null);
        setPhase("invalid_token");
        setErrorMessage(t("unsubscribeEmail.invalidToken"));
      } else if (err instanceof ApiError && err.status === 429) {
        setPhase("error");
        setErrorMessage(
          err.retryAfter
            ? t("unsubscribeEmail.rateLimitedWithRetry", { seconds: Math.ceil(err.retryAfter) })
            : t("unsubscribeEmail.rateLimited"),
        );
      } else {
        setPhase("error");
        setErrorMessage(err instanceof ApiError ? err.message : t("unsubscribeEmail.genericError"));
      }
    } finally {
      if (actionIdRef.current === requestActionId) {
        inFlightRef.current = false;
      }
    }
  };

  const isAuthenticated = Boolean(auth?.isAuthenticated);
  const showSettingsLink = isAuthenticated || phase === "success";

  return (
    <AuthLayout title={t("unsubscribeEmail.title")} subtitle={t("unsubscribeEmail.subtitle")}>
      <div className="space-y-4">
        {phase === "missing" && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {t("unsubscribeEmail.missingToken")}
          </div>
        )}

        {(phase === "confirm" || phase === "submitting") && (
          <>
            <div className="flex items-start gap-2.5 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-3 text-xs text-[var(--text-muted)]">
              <MailX
                className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
                aria-hidden="true"
              />
              <p>{t("unsubscribeEmail.confirmBody")}</p>
            </div>
            <Button
              type="button"
              className="w-full"
              disabled={phase === "submitting"}
              onClick={() => void handleConfirmUnsubscribe()}
            >
              {phase === "submitting"
                ? t("unsubscribeEmail.unsubscribing")
                : t("unsubscribeEmail.confirmButton")}
            </Button>
          </>
        )}

        {phase === "success" && (
          <div className="space-y-3">
            <div
              role="status"
              className="flex items-start gap-2.5 rounded-lg border border-emerald-500/40 bg-emerald-500/10 p-3 text-xs text-emerald-800 dark:text-emerald-300"
            >
              <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0" aria-hidden="true" />
              <span>
                {alreadyUnsubscribed
                  ? t("unsubscribeEmail.alreadyUnsubscribed")
                  : t("unsubscribeEmail.success")}
              </span>
            </div>
            <p className="text-center text-xs text-[var(--text-muted)]">
              {t("unsubscribeEmail.resubscribeHint")}
            </p>
          </div>
        )}

        {phase === "invalid_token" && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {errorMessage ?? t("unsubscribeEmail.invalidToken")}
          </div>
        )}

        {phase === "error" && (
          <>
            <div
              role="alert"
              className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
            >
              {errorMessage ?? t("unsubscribeEmail.genericError")}
            </div>
            {token && (
              <Button type="button" className="w-full" onClick={() => void handleConfirmUnsubscribe()}>
                {t("unsubscribeEmail.retryButton")}
              </Button>
            )}
          </>
        )}

        <div className="flex flex-wrap items-center justify-center gap-x-4 gap-y-2 pt-2 text-xs">
          {showSettingsLink && (
            <Link
              to="/settings#email-notifications"
              className="font-semibold text-violet-700 dark:text-violet-400 hover:underline"
            >
              {t("unsubscribeEmail.goToSettings")}
            </Link>
          )}
          {!isAuthenticated && (
            <Link to="/login" className="font-semibold text-violet-700 dark:text-violet-400 hover:underline">
              {t("backToSignIn")}
            </Link>
          )}
        </div>
      </div>
    </AuthLayout>
  );
}
