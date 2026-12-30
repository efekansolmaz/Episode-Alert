import * as React from "react";
import { useTranslation } from "react-i18next";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, CheckCircle2, Mail, Send, ShieldAlert } from "lucide-react";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import type { EmailConfigDto, Language } from "@episodealert/shared-types";
import { api, formatInstant } from "@/lib/utils";
import { Badge, Button, Skeleton } from "@/components/ui/primitives";
import { ErrorBlock } from "@/components/shared";

export interface EmailNotificationsSectionProps {
  userEmail: string | undefined;
  timeZone: string;
  lang: Language;
  emailConfig: EmailConfigDto | undefined;
  isLoading: boolean;
  isError: boolean;
  onRetry: () => void;
}

function getAvailabilityCopy(
  config: EmailConfigDto,
  timeZone: string,
  lang: Language,
  t: (key: string, opts?: Record<string, unknown>) => string,
): { badgeVariant: "success" | "warning" | "danger" | "muted"; badgeLabel: string; explanation: string } {
  if (config.canDeliver) {
    return {
      badgeVariant: "success",
      badgeLabel: t("settings:email.statusReady"),
      explanation: t("settings:email.reasonReady"),
    };
  }

  switch (config.availabilityReason) {
    case "feature_disabled":
      return {
        badgeVariant: "muted",
        badgeLabel: t("settings:email.statusDisabled"),
        explanation: t("settings:email.reasonDisabled"),
      };
    case "smtp_not_configured":
      return {
        badgeVariant: "warning",
        badgeLabel: t("settings:email.statusNotConfigured"),
        explanation: t("settings:email.reasonNotConfigured"),
      };
    case "smtp_invalid_configuration":
      return {
        badgeVariant: "danger",
        badgeLabel: t("settings:email.statusUnavailable"),
        explanation: t("settings:email.reasonInvalidConfig"),
      };
    case "smtp_circuit_open":
    case "smtp_circuit_half_open": {
      const formattedCooldown = config.cooldownUntil
        ? formatInstant(config.cooldownUntil, timeZone, lang)
        : null;
      return {
        badgeVariant: "warning",
        badgeLabel: t("settings:email.statusPaused"),
        explanation: formattedCooldown
          ? t("settings:email.reasonPausedUntil", { until: formattedCooldown })
          : t("settings:email.reasonPaused"),
      };
    }
    default:
      return {
        badgeVariant: "warning",
        badgeLabel: t("settings:email.statusUnavailable"),
        explanation: t("settings:email.reasonUnavailable"),
      };
  }
}

export function EmailNotificationsSection({
  userEmail,
  timeZone,
  lang,
  emailConfig,
  isLoading,
  isError,
  onRetry,
}: EmailNotificationsSectionProps) {
  const { t } = useTranslation(["settings", "common"]);
  const queryClient = useQueryClient();
  const testDisabledHintId = React.useId();
  const verifyDisabledHintId = React.useId();

  const [sectionStatus, setSectionStatus] = React.useState<string | null>(null);
  const [sectionError, setSectionError] = React.useState<string | null>(null);

  const mapEmailError = (err: unknown, fallbackKey: string): string => {
    if (err instanceof ApiError) {
      switch (err.code) {
        case "email_not_verified":
          return t("settings:email.errors.notVerified");
        case "email_unsubscribed":
          return t("settings:email.errors.unsubscribed");
        case "email_delivery_suppressed":
          return t("settings:email.errors.suppressed");
        case "email_unavailable":
          return t("settings:email.errors.unavailable");
        case "rate_limited":
          return err.retryAfter
            ? t("settings:email.errors.rateLimitedWithRetry", { seconds: Math.ceil(err.retryAfter) })
            : t("settings:email.errors.rateLimited");
        default:
          return err.message || t(fallbackKey);
      }
    }
    return t(fallbackKey);
  };

  const sendVerificationMutation = useMutation({
    mutationFn: () => api.notifications.sendVerificationEmail(),
    onMutate: () => {
      setSectionStatus(null);
      setSectionError(null);
    },
    onSuccess: (res) => {
      if (res?.status === "already_verified") {
        setSectionStatus(t("settings:email.alreadyVerified"));
        void queryClient.invalidateQueries({ queryKey: ["notifications", "email-config"] });
        return;
      }
      setSectionStatus(t("settings:email.verificationSent"));
    },
    onError: (err) => {
      const msg = mapEmailError(err, "settings:email.errors.verificationSendFailed");
      setSectionError(msg);
      toast.error(msg);
    },
  });

  const sendTestEmailMutation = useMutation({
    mutationFn: () => api.notifications.sendTestEmail(),
    onMutate: () => {
      setSectionStatus(null);
      setSectionError(null);
    },
    onSuccess: () => {
      setSectionStatus(t("settings:email.testSent"));
    },
    onError: (err) => {
      const msg = mapEmailError(err, "settings:email.errors.testSendFailed");
      setSectionError(msg);
      toast.error(msg);
    },
  });

  const resubscribeMutation = useMutation({
    mutationFn: () => api.notifications.resubscribeEmail(),
    onMutate: () => {
      setSectionStatus(null);
      setSectionError(null);
    },
    onSuccess: (updated) => {
      queryClient.setQueryData(["notifications", "email-config"], updated);
      void queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] });
      setSectionStatus(t("settings:email.resubscribed"));
    },
    onError: (err) => {
      const msg = mapEmailError(err, "settings:email.errors.resubscribeFailed");
      setSectionError(msg);
      toast.error(msg);
    },
  });

  const clearSuppressionMutation = useMutation({
    mutationFn: () => api.notifications.clearEmailSuppression(),
    onMutate: () => {
      setSectionStatus(null);
      setSectionError(null);
    },
    onSuccess: (updated) => {
      queryClient.setQueryData(["notifications", "email-config"], updated);
      void queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] });
      setSectionStatus(t("settings:email.suppressionCleared"));
    },
    onError: (err) => {
      const msg = mapEmailError(err, "settings:email.errors.clearSuppressionFailed");
      setSectionError(msg);
      toast.error(msg);
    },
  });

  const availability = emailConfig ? getAvailabilityCopy(emailConfig, timeZone, lang, t) : null;
  const isUnsubscribed = Boolean(emailConfig?.unsubscribedAt);
  const isSuppressed = Boolean(emailConfig?.deliverySuppressedAt);
  const needsVerification = Boolean(emailConfig?.requireVerifiedEmail && !emailConfig?.emailConfirmed);

  const testEmailBlockedReason = !emailConfig
    ? null
    : !emailConfig.canDeliver
      ? t("settings:email.testDisabledUnavailable")
      : needsVerification
        ? t("settings:email.testDisabledUnverified")
        : isUnsubscribed
          ? t("settings:email.testDisabledUnsubscribed")
          : isSuppressed
            ? t("settings:email.testDisabledSuppressed")
            : null;

  const verifyBlockedReason =
    emailConfig && !emailConfig.canDeliver ? t("settings:email.verifyDisabledUnavailable") : null;

  return (
    <div id="email-notifications" className="border-t border-[var(--border-subtle)] pt-4 space-y-4">
      <div className="flex items-start gap-2.5">
        <Mail className="mt-0.5 h-4 w-4 shrink-0 text-violet-700 dark:text-violet-400" aria-hidden="true" />
        <div className="min-w-0">
          <h3 className="text-sm font-semibold">{t("settings:email.title")}</h3>
          <p className="text-xs text-[var(--text-muted)]">{t("settings:email.subtitle")}</p>
        </div>
      </div>

      {isLoading ? (
        <Skeleton className="h-24 w-full" />
      ) : isError || !emailConfig || !availability ? (
        <ErrorBlock onRetry={onRetry} />
      ) : (
        <div className="space-y-3">
          {sectionStatus && (
            <div
              role="status"
              className="flex items-center gap-2 rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-xs font-medium text-emerald-800 dark:text-emerald-300"
            >
              <CheckCircle2 className="h-4 w-4 shrink-0" aria-hidden="true" />
              <span>{sectionStatus}</span>
            </div>
          )}

          {sectionError && (
            <div
              role="alert"
              className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-700 dark:text-red-300"
            >
              {sectionError}
            </div>
          )}

          <div className="rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-4 space-y-3 text-xs">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex flex-wrap items-center gap-2 min-w-0">
                <span className="font-semibold break-all text-[var(--text-main)]">
                  {userEmail || t("settings:email.accountEmailFallback")}
                </span>
                <Badge variant={emailConfig.emailConfirmed ? "success" : "warning"}>
                  {emailConfig.emailConfirmed
                    ? t("settings:email.verifiedBadge")
                    : t("settings:email.unverifiedBadge")}
                </Badge>
              </div>
              <Badge variant={availability.badgeVariant}>{availability.badgeLabel}</Badge>
            </div>

            <p className="text-[var(--text-muted)]">{availability.explanation}</p>

            {emailConfig.lastDeliveredAt && (
              <p className="text-[var(--text-muted)]">
                {t("settings:email.lastDeliveredLabel", {
                  date: formatInstant(emailConfig.lastDeliveredAt, timeZone, lang),
                })}
              </p>
            )}
          </div>

          {isUnsubscribed && (
            <div
              role="alert"
              className="flex flex-wrap items-start justify-between gap-3 rounded-xl border border-amber-500/40 bg-amber-500/10 p-4 text-xs text-amber-900 dark:text-amber-200"
            >
              <div className="flex items-start gap-2.5 min-w-0 flex-1">
                <AlertTriangle
                  className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
                  aria-hidden="true"
                />
                <div className="space-y-1 min-w-0">
                  <p className="font-semibold text-amber-900 dark:text-amber-100">
                    {t("settings:email.unsubscribedTitle")}
                  </p>
                  <p>
                    {t("settings:email.unsubscribedBody", {
                      date: formatInstant(emailConfig.unsubscribedAt!, timeZone, lang),
                    })}
                  </p>
                  {isSuppressed && <p>{t("settings:email.resubscribeKeepsSuppression")}</p>}
                </div>
              </div>
              <Button
                variant="secondary"
                size="sm"
                disabled={resubscribeMutation.isPending}
                onClick={() => resubscribeMutation.mutate()}
              >
                {resubscribeMutation.isPending
                  ? t("settings:email.resubscribing")
                  : t("settings:email.resubscribeButton")}
              </Button>
            </div>
          )}

          {isSuppressed && (
            <div
              role="alert"
              className="flex flex-wrap items-start justify-between gap-3 rounded-xl border border-red-500/40 bg-red-500/10 p-4 text-xs text-red-800 dark:text-red-200"
            >
              <div className="flex items-start gap-2.5 min-w-0 flex-1">
                <ShieldAlert
                  className="mt-0.5 h-4 w-4 shrink-0 text-red-700 dark:text-red-400"
                  aria-hidden="true"
                />
                <div className="space-y-1 min-w-0">
                  <p className="font-semibold text-red-900 dark:text-red-100">
                    {t("settings:email.suppressedTitle")}
                  </p>
                  <p>
                    {t("settings:email.suppressedBody", {
                      date: formatInstant(emailConfig.deliverySuppressedAt!, timeZone, lang),
                      count: emailConfig.failureCount,
                    })}
                  </p>
                  {isUnsubscribed && <p>{t("settings:email.clearSuppressionKeepsUnsubscribe")}</p>}
                </div>
              </div>
              <Button
                variant="secondary"
                size="sm"
                disabled={clearSuppressionMutation.isPending}
                onClick={() => clearSuppressionMutation.mutate()}
              >
                {clearSuppressionMutation.isPending
                  ? t("settings:email.clearingSuppression")
                  : t("settings:email.clearSuppressionButton")}
              </Button>
            </div>
          )}

          <div className="flex flex-wrap items-center gap-2">
            {!emailConfig.emailConfirmed && (
              <Button
                variant="secondary"
                size="sm"
                disabled={sendVerificationMutation.isPending || Boolean(verifyBlockedReason)}
                aria-describedby={verifyBlockedReason ? verifyDisabledHintId : undefined}
                onClick={() => sendVerificationMutation.mutate()}
              >
                <Mail className="h-4 w-4" aria-hidden="true" />
                {sendVerificationMutation.isPending
                  ? t("settings:email.sendingVerification")
                  : t("settings:email.sendVerification")}
              </Button>
            )}

            <Button
              variant="secondary"
              size="sm"
              disabled={sendTestEmailMutation.isPending || Boolean(testEmailBlockedReason)}
              aria-describedby={testEmailBlockedReason ? testDisabledHintId : undefined}
              onClick={() => sendTestEmailMutation.mutate()}
            >
              <Send className="h-4 w-4" aria-hidden="true" />
              {sendTestEmailMutation.isPending
                ? t("settings:email.sendingTest")
                : t("settings:email.sendTest")}
            </Button>
          </div>

          {!emailConfig.emailConfirmed && verifyBlockedReason && (
            <p id={verifyDisabledHintId} className="text-xs text-[var(--text-muted)]">
              {verifyBlockedReason}
            </p>
          )}
          {testEmailBlockedReason && (
            <p id={testDisabledHintId} className="text-xs text-[var(--text-muted)]">
              {testEmailBlockedReason}
            </p>
          )}
        </div>
      )}
    </div>
  );
}
