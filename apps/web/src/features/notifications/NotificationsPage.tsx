import * as React from "react";
import { Link, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, Check, ChevronLeft, ChevronRight, Pencil, Plus, Trash2 } from "lucide-react";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import type {
  Language,
  NotificationChannel,
  NotificationType,
  ReminderRuleDto,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { api, formatEpisodeCode, formatInstant, formatOffsetMinutes } from "@/lib/utils";
import { Badge, Button, Card, Input, Select, Skeleton, Switch } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock } from "@/components/shared";
import {
  HISTORY_CHANNEL_FILTERS,
  channelSupportsUnreadFilter,
  getDeliveryRecoveryGuidance,
  getKnownChannel,
  getKnownDeliveryStatus,
  isUnreadInAppNotification,
  type HistoryChannelFilter,
} from "./notificationHistoryHelpers";

type TabKey = "upcoming" | "history" | "rules";
type OffsetUnit = "minutes" | "hours" | "days";

const PAGE_SIZE = 20;

const QUICK_PRESETS = [
  { minutes: 4320, labelKey: "notifications:rules.preset3Days" },
  { minutes: 1440, labelKey: "notifications:rules.preset24Hours" },
  { minutes: 120, labelKey: "notifications:rules.preset2Hours" },
  { minutes: 15, labelKey: "notifications:rules.preset15Minutes" },
] as const;

function PaginationControls({
  page,
  totalPages,
  onPageChange,
  prevLabel,
  nextLabel,
  pageLabel,
}: {
  page: number;
  totalPages: number;
  onPageChange: (nextPage: number) => void;
  prevLabel: string;
  nextLabel: string;
  pageLabel: string;
}) {
  if (totalPages <= 1) return null;
  return (
    <div className="flex items-center justify-between pt-2">
      <Button
        variant="secondary"
        size="sm"
        disabled={page <= 1}
        onClick={() => onPageChange(Math.max(1, page - 1))}
      >
        <ChevronLeft className="h-4 w-4" />
        {prevLabel}
      </Button>
      <span className="text-xs text-[var(--text-muted)]">{pageLabel}</span>
      <Button
        variant="secondary"
        size="sm"
        disabled={page >= totalPages}
        onClick={() => onPageChange(Math.min(totalPages, page + 1))}
      >
        {nextLabel}
        <ChevronRight className="h-4 w-4" />
      </Button>
    </div>
  );
}

export function NotificationsPage() {
  const { user } = useAuth();
  return <NotificationsPageContent key={user?.id ?? "anonymous"} />;
}

function NotificationsPageContent() {
  const { t, i18n } = useTranslation(["notifications", "common"]);
  const { user, preferences, getActiveUserId } = useAuth();
  const queryClient = useQueryClient();
  const [searchParams, setSearchParams] = useSearchParams();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const rawTab = searchParams.get("tab");
  const tab: TabKey = rawTab === "history" || rawTab === "rules" ? rawTab : "upcoming";
  const [historyChannel, setHistoryChannel] = React.useState<HistoryChannelFilter>("all");
  const [historyType, setHistoryType] = React.useState<"" | NotificationType>("");
  const [unreadOnly, setUnreadOnly] = React.useState(false);
  const [upcomingPage, setUpcomingPage] = React.useState(1);
  const [historyPage, setHistoryPage] = React.useState(1);
  const [markingReadIds, setMarkingReadIds] = React.useState<Set<string>>(() => new Set());
  const [isMarkAllPending, setIsMarkAllPending] = React.useState(false);

  const isMountedRef = React.useRef(true);
  const markingReadIdsRef = React.useRef<Set<string>>(new Set());
  const markAllInFlightRef = React.useRef(false);

  React.useEffect(() => {
    isMountedRef.current = true;
    return () => {
      isMountedRef.current = false;
    };
  }, []);

  const supportsUnreadFilter = channelSupportsUnreadFilter(historyChannel);
  const effectiveUnreadOnly = supportsUnreadFilter && unreadOnly;
  const queryChannel: NotificationChannel | undefined = historyChannel === "all" ? undefined : historyChannel;

  const changeTab = (next: TabKey) => {
    setSearchParams({ tab: next }, { replace: true });
  };

  const handleChannelChange = (next: HistoryChannelFilter) => {
    if (next === historyChannel) return;
    setHistoryChannel(next);
    setHistoryPage(1);
    if (!channelSupportsUnreadFilter(next)) {
      setUnreadOnly(false);
    }
  };

  const unreadCountQuery = useQuery({
    queryKey: ["unread-count"],
    queryFn: () => api.notifications.unreadCount(),
  });

  const upcomingQuery = useQuery({
    queryKey: ["notifications", "upcoming", upcomingPage, PAGE_SIZE],
    queryFn: () => api.notifications.upcoming({ page: upcomingPage, pageSize: PAGE_SIZE }),
    enabled: tab === "upcoming",
  });

  const historyQuery = useQuery({
    queryKey: [
      "notifications",
      "history",
      user?.id ?? null,
      historyChannel,
      historyType,
      effectiveUnreadOnly,
      historyPage,
      PAGE_SIZE,
    ],
    queryFn: () =>
      api.notifications.history({
        channel: queryChannel,
        type: historyType || undefined,
        unreadOnly: effectiveUnreadOnly || undefined,
        page: historyPage,
        pageSize: PAGE_SIZE,
      }),
    enabled: tab === "history" && Boolean(user?.id),
  });

  React.useEffect(() => {
    if (!upcomingQuery.data) return;
    const maxPage = Math.max(1, upcomingQuery.data.totalPages);
    if (upcomingPage > maxPage) {
      setUpcomingPage(maxPage);
    }
  }, [upcomingQuery.data, upcomingPage]);

  React.useEffect(() => {
    if (!historyQuery.data) return;
    const maxPage = Math.max(1, historyQuery.data.totalPages);
    if (historyPage > maxPage) {
      setHistoryPage(maxPage);
    }
  }, [historyQuery.data, historyPage]);

  const markReadMutation = useMutation({
    mutationFn: async ({ id, requestUserId }: { id: string; requestUserId: string | null }) => {
      try {
        await api.notifications.markRead(id);
        return { requestUserId };
      } finally {
        if (isMountedRef.current && getActiveUserId() === requestUserId) {
          markingReadIdsRef.current.delete(id);
          setMarkingReadIds((prev) => {
            if (!prev.has(id)) return prev;
            const next = new Set(prev);
            next.delete(id);
            return next;
          });
        }
      }
    },
    onSuccess: ({ requestUserId }) => {
      if (!isMountedRef.current || getActiveUserId() !== requestUserId) return;
      void queryClient.invalidateQueries({ queryKey: ["notifications", "history"] });
      void queryClient.invalidateQueries({ queryKey: ["unread-count"] });
    },
    onError: (err, { requestUserId }) => {
      if (!isMountedRef.current || getActiveUserId() !== requestUserId) return;
      toast.error(err instanceof ApiError ? err.message : t("notifications:markReadError"));
    },
  });

  const markAllReadMutation = useMutation({
    mutationFn: async ({ requestUserId }: { requestUserId: string | null }) => {
      try {
        await api.notifications.markAllRead();
        return { requestUserId };
      } finally {
        if (isMountedRef.current && getActiveUserId() === requestUserId) {
          markAllInFlightRef.current = false;
          setIsMarkAllPending(false);
        }
      }
    },
    onSuccess: ({ requestUserId }) => {
      if (!isMountedRef.current || getActiveUserId() !== requestUserId) return;
      void queryClient.invalidateQueries({ queryKey: ["notifications", "history"] });
      void queryClient.invalidateQueries({ queryKey: ["unread-count"] });
    },
    onError: (err, { requestUserId }) => {
      if (!isMountedRef.current || getActiveUserId() !== requestUserId) return;
      toast.error(err instanceof ApiError ? err.message : t("notifications:markAllReadError"));
    },
  });

  const handleMarkRead = (id: string) => {
    if (markingReadIdsRef.current.has(id) || markAllInFlightRef.current) {
      return;
    }
    markingReadIdsRef.current.add(id);
    setMarkingReadIds((prev) => new Set(prev).add(id));
    markReadMutation.mutate({ id, requestUserId: getActiveUserId() });
  };

  const handleMarkAllRead = () => {
    if (!supportsUnreadFilter || markAllInFlightRef.current || (unreadCountQuery.data?.count ?? 0) === 0) {
      return;
    }
    markAllInFlightRef.current = true;
    setIsMarkAllPending(true);
    markAllReadMutation.mutate({ requestUserId: getActiveUserId() });
  };

  const emptyHistoryMessage = effectiveUnreadOnly
    ? t("notifications:emptyUnreadHistory")
    : historyChannel === "in_app"
      ? t("notifications:emptyHistoryInApp")
      : historyChannel === "web_push"
        ? t("notifications:emptyHistoryWebPush")
        : historyChannel === "email"
          ? t("notifications:emptyHistoryEmail")
          : t("notifications:emptyHistory");

  return (
    <div className="space-y-8">
      <div>
        <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("notifications:title")}</h1>
        <p className="mt-1 text-sm text-[var(--text-muted)]">{t("notifications:subtitle")}</p>
      </div>

      {/* Tabs */}
      <div className="flex flex-wrap gap-2 border-b border-[var(--border-subtle)] pb-3">
        {(["upcoming", "history", "rules"] as const).map((key) => (
          <Button
            key={key}
            variant={tab === key ? "default" : "secondary"}
            size="sm"
            onClick={() => changeTab(key)}
          >
            {key === "upcoming"
              ? t("notifications:tabUpcoming")
              : key === "history"
                ? t("notifications:tabHistory")
                : t("notifications:tabRules")}
          </Button>
        ))}
      </div>

      {tab === "upcoming" && (
        <section className="space-y-4">
          <p className="rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-4 py-2.5 text-xs text-[var(--text-muted)]">
            {t("notifications:statusAwareHint")}
          </p>
          {upcomingQuery.isLoading ? (
            <div className="space-y-2.5">
              <Skeleton className="h-20 w-full" />
              <Skeleton className="h-20 w-full" />
            </div>
          ) : upcomingQuery.isError ? (
            <ErrorBlock onRetry={() => void upcomingQuery.refetch()} />
          ) : upcomingQuery.data && upcomingQuery.data.items.length > 0 ? (
            <div className="space-y-2.5">
              {upcomingQuery.data.items.map((item) => {
                const code = formatEpisodeCode(item.seasonNumber, item.episodeNumber, lang);
                return (
                  <Card key={item.id} className="flex flex-wrap items-center justify-between gap-3 p-4">
                    <div className="space-y-1">
                      <div className="flex flex-wrap items-center gap-2">
                        <Badge variant="default">{t(`notifications:types.${item.type}`)}</Badge>
                        <Badge variant="muted">{t(`common:channels.${item.channel}`)}</Badge>
                        {item.offsetMinutes && (
                          <Badge variant="cyan">
                            {t("notifications:rules.beforeRelease", {
                              offset: formatOffsetMinutes(item.offsetMinutes, lang),
                            })}
                          </Badge>
                        )}
                      </div>
                      <Link
                        to={`/shows/${item.showId}`}
                        className="block text-sm font-bold hover:text-violet-700 dark:hover:text-violet-400"
                      >
                        {item.showTitle} ·{" "}
                        <span className="font-mono text-violet-700 dark:text-violet-300">{code}</span>
                        {item.episodeName ? ` — ${item.episodeName}` : ""}
                      </Link>
                      <p className="text-xs text-[var(--text-muted)]">
                        {t("notifications:dueLabel", {
                          due: formatInstant(item.dueAtUtc, preferences.timeZone, lang),
                          release: formatInstant(item.releaseAtUtc, preferences.timeZone, lang),
                        })}
                      </p>
                    </div>
                  </Card>
                );
              })}
              <PaginationControls
                page={upcomingQuery.data.page}
                totalPages={upcomingQuery.data.totalPages}
                onPageChange={setUpcomingPage}
                prevLabel={t("notifications:previousPage")}
                nextLabel={t("notifications:nextPage")}
                pageLabel={t("notifications:pageOf", {
                  page: upcomingQuery.data.page,
                  totalPages: upcomingQuery.data.totalPages,
                })}
              />
            </div>
          ) : (
            <EmptyBlock title={t("notifications:emptyUpcoming")} />
          )}
        </section>
      )}

      {tab === "history" && (
        <section className="space-y-4">
          <div className="space-y-3">
            <div
              role="group"
              aria-label={t("notifications:channelFilterLabel")}
              className="flex flex-wrap items-center gap-1.5"
            >
              {HISTORY_CHANNEL_FILTERS.map((channelOption) => {
                const isSelected = historyChannel === channelOption;
                const label =
                  channelOption === "all"
                    ? t("notifications:channelFilterAll")
                    : t(`common:channels.${channelOption}`);
                return (
                  <Button
                    key={channelOption}
                    variant={isSelected ? "default" : "secondary"}
                    size="sm"
                    aria-pressed={isSelected}
                    onClick={() => handleChannelChange(channelOption)}
                  >
                    {label}
                  </Button>
                );
              })}
            </div>

            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex flex-wrap items-center gap-3">
                <Select
                  aria-label={t("notifications:filterAll")}
                  value={historyType}
                  onChange={(e) => {
                    setHistoryType(e.target.value as "" | NotificationType);
                    setHistoryPage(1);
                  }}
                >
                  <option value="">{t("notifications:filterAll")}</option>
                  <option value="upcoming_reminder">{t("notifications:filterReminders")}</option>
                  <option value="aired">{t("notifications:filterAired")}</option>
                  <option value="release_changed">{t("notifications:filterChanges")}</option>
                  <option value="test">{t("notifications:filterTest")}</option>
                </Select>
                <label
                  htmlFor="notifications-unread-only"
                  className={`flex items-center gap-2 text-xs font-medium text-[var(--text-muted)] ${
                    supportsUnreadFilter ? "cursor-pointer" : "cursor-not-allowed opacity-70"
                  }`}
                >
                  <Switch
                    id="notifications-unread-only"
                    checked={effectiveUnreadOnly}
                    disabled={!supportsUnreadFilter}
                    aria-label={t("notifications:unreadOnly")}
                    aria-describedby={!supportsUnreadFilter ? "notifications-unread-only-hint" : undefined}
                    onCheckedChange={(checked) => {
                      if (!supportsUnreadFilter) return;
                      setUnreadOnly(checked);
                      setHistoryPage(1);
                    }}
                  />
                  <span>{t("notifications:unreadOnly")}</span>
                </label>
              </div>
              {supportsUnreadFilter && (
                <Button
                  variant="secondary"
                  size="sm"
                  disabled={(unreadCountQuery.data?.count ?? 0) === 0 || isMarkAllPending}
                  onClick={handleMarkAllRead}
                >
                  <Check className="h-4 w-4" aria-hidden="true" />
                  {historyChannel === "all"
                    ? t("notifications:markAllInAppRead")
                    : t("notifications:markAllRead")}
                </Button>
              )}
            </div>

            {!supportsUnreadFilter && (
              <p id="notifications-unread-only-hint" className="text-xs text-[var(--text-muted)]">
                {t("notifications:unreadOnlyInAppHint")}
              </p>
            )}
          </div>

          {historyQuery.isLoading ? (
            <div className="space-y-2.5">
              <Skeleton className="h-20 w-full" />
              <Skeleton className="h-20 w-full" />
            </div>
          ) : historyQuery.isError ? (
            <ErrorBlock onRetry={() => void historyQuery.refetch()} />
          ) : historyQuery.data && historyQuery.data.items.length > 0 ? (
            <div className="space-y-2.5">
              {historyQuery.data.items.map((item) => {
                const isUnread = isUnreadInAppNotification(item);
                const knownChannel = getKnownChannel(item.channel);
                const knownStatus = getKnownDeliveryStatus(item.deliveryStatus);
                const recovery = getDeliveryRecoveryGuidance(item);
                const channelBadgeVariant =
                  knownChannel === "web_push" ? "cyan" : knownChannel === "email" ? "default" : "muted";
                const statusBadgeVariant =
                  knownStatus === "delivered" ? "success" : knownStatus === "failed" ? "danger" : "warning";

                return (
                  <Card
                    key={item.id}
                    data-testid={`history-item-${item.id}`}
                    className={`flex flex-wrap items-start justify-between gap-3 p-4 ${
                      isUnread ? "border-violet-500/40" : ""
                    }`}
                  >
                    <div className="min-w-0 flex-1 space-y-1.5">
                      <div className="flex flex-wrap items-center gap-1.5">
                        <Badge variant={item.type === "aired" ? "success" : "default"}>
                          {t(`notifications:types.${item.type}`)}
                        </Badge>
                        <Badge variant={channelBadgeVariant}>
                          {knownChannel
                            ? t(`common:channels.${knownChannel}`)
                            : t("notifications:unknownChannel")}
                        </Badge>
                        {knownStatus && (
                          <Badge variant={statusBadgeVariant}>
                            {t(`notifications:deliveryStatus.${knownStatus}`)}
                          </Badge>
                        )}
                        {isUnread && <Badge variant="default">{t("notifications:unreadBadge")}</Badge>}
                        <span className="text-xs text-[var(--text-muted)]">
                          {formatInstant(item.sentAt, preferences.timeZone, lang)}
                        </span>
                      </div>
                      {item.url ? (
                        <Link
                          to={item.url}
                          className="block break-words text-sm font-bold hover:text-violet-700 dark:hover:text-violet-400"
                        >
                          {item.title}
                        </Link>
                      ) : (
                        <p className="break-words text-sm font-bold">{item.title}</p>
                      )}
                      <p className="break-words text-xs text-[var(--text-muted)]">{item.body}</p>
                      {recovery && (
                        <div
                          role="note"
                          className={`mt-2 flex flex-wrap items-start justify-between gap-2 rounded-lg border px-3 py-2 text-xs ${
                            recovery.severity === "danger"
                              ? "border-red-500/35 bg-red-500/10 text-red-800 dark:text-red-200"
                              : "border-amber-500/35 bg-amber-500/10 text-amber-900 dark:text-amber-200"
                          }`}
                        >
                          <div className="flex min-w-0 flex-1 items-start gap-2">
                            <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0" aria-hidden="true" />
                            <span className="break-words">{t(recovery.messageKey)}</span>
                          </div>
                          <Link
                            to={recovery.linkTo}
                            className="shrink-0 font-medium underline underline-offset-2 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 rounded-sm"
                          >
                            {t(recovery.linkLabelKey)}
                          </Link>
                        </div>
                      )}
                    </div>
                    {isUnread && (
                      <Button
                        variant="ghost"
                        size="sm"
                        disabled={markingReadIds.has(item.id) || isMarkAllPending}
                        onClick={() => handleMarkRead(item.id)}
                      >
                        {t("notifications:markRead")}
                      </Button>
                    )}
                  </Card>
                );
              })}
              <PaginationControls
                page={historyQuery.data.page}
                totalPages={historyQuery.data.totalPages}
                onPageChange={setHistoryPage}
                prevLabel={t("notifications:previousPage")}
                nextLabel={t("notifications:nextPage")}
                pageLabel={t("notifications:pageOf", {
                  page: historyQuery.data.page,
                  totalPages: historyQuery.data.totalPages,
                })}
              />
            </div>
          ) : (
            <EmptyBlock title={emptyHistoryMessage} />
          )}
        </section>
      )}

      {tab === "rules" && <ReminderRulesManager />}
    </div>
  );
}

export function ReminderRulesManager() {
  const { t, i18n } = useTranslation(["notifications", "common"]);
  const queryClient = useQueryClient();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const [value, setValue] = React.useState<number>(24);
  const [unit, setUnit] = React.useState<OffsetUnit>("hours");
  const [channel, setChannel] = React.useState<NotificationChannel>("in_app");
  const [editingRule, setEditingRule] = React.useState<ReminderRuleDto | null>(null);
  const [error, setError] = React.useState<string | null>(null);
  const [deletingRuleIds, setDeletingRuleIds] = React.useState<Set<string>>(() => new Set());

  const rulesQuery = useQuery({
    queryKey: ["notifications", "rules"],
    queryFn: () => api.notifications.rules(),
  });

  const existingRuleKeys = React.useMemo(
    () => new Set((rulesQuery.data ?? []).map((r) => `${r.offsetMinutes}:${r.channel}`)),
    [rulesQuery.data],
  );

  const devicesQuery = useQuery({
    queryKey: ["notifications", "devices"],
    queryFn: () => api.notifications.devices(),
  });

  const emailConfigQuery = useQuery({
    queryKey: ["notifications", "email-config"],
    queryFn: () => api.notifications.emailConfig(),
  });

  const hasEnabledWebPushRule = (rulesQuery.data ?? []).some((r) => r.isEnabled && r.channel === "web_push");
  const hasActivePushDevice = (devicesQuery.data ?? []).some((d) => d.isActive);
  const showMissingWebPushDeviceWarning =
    devicesQuery.isSuccess && hasEnabledWebPushRule && !hasActivePushDevice;

  const hasEnabledEmailRule = (rulesQuery.data ?? []).some((r) => r.isEnabled && r.channel === "email");
  const emailConfig = emailConfigQuery.data;
  const emailWarning = React.useMemo(() => {
    if (!emailConfigQuery.isSuccess || !emailConfig) return null;
    if (!hasEnabledEmailRule && channel !== "email") return null;
    if (emailConfig.requireVerifiedEmail && !emailConfig.emailConfirmed) {
      return {
        title: t("notifications:rules.emailUnverifiedTitle"),
        body: t("notifications:rules.emailUnverifiedBody"),
      };
    }
    if (emailConfig.unsubscribedAt) {
      return {
        title: t("notifications:rules.emailUnsubscribedTitle"),
        body: t("notifications:rules.emailUnsubscribedBody"),
      };
    }
    if (emailConfig.deliverySuppressedAt) {
      return {
        title: t("notifications:rules.emailSuppressedTitle"),
        body: t("notifications:rules.emailSuppressedBody"),
      };
    }
    if (!emailConfig.canDeliver) {
      return {
        title: t("notifications:rules.emailUnavailableTitle"),
        body: t("notifications:rules.emailUnavailableBody"),
      };
    }
    return null;
  }, [channel, emailConfig, emailConfigQuery.isSuccess, hasEnabledEmailRule, t]);

  const invalidate = async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ["notifications", "rules"] }),
      queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
    ]);
  };

  const createMutation = useMutation({
    mutationFn: (body: { offsetMinutes: number; isEnabled: boolean; channel: NotificationChannel }) =>
      api.notifications.createRule(body),
    onSuccess: () => {
      setError(null);
      void invalidate();
    },
    onError: (err) => {
      const msg =
        err instanceof ApiError && err.code === "email_not_verified"
          ? t("notifications:rules.emailNotVerifiedError")
          : err instanceof ApiError
            ? err.message
            : t("notifications:rules.createError");
      setError(msg);
      toast.error(msg);
    },
  });

  const updateMutation = useMutation({
    mutationFn: ({
      id,
      body,
    }: {
      id: string;
      body: { offsetMinutes: number; isEnabled: boolean; channel: NotificationChannel };
    }) => api.notifications.updateRule(id, body),
    onSuccess: () => {
      setEditingRule(null);
      setError(null);
      void invalidate();
    },
    onError: (err) => {
      const msg =
        err instanceof ApiError && err.code === "email_not_verified"
          ? t("notifications:rules.emailNotVerifiedError")
          : err instanceof ApiError
            ? err.message
            : t("notifications:rules.updateError");
      setError(msg);
      toast.error(msg);
    },
  });

  const deleteMutation = useMutation({
    mutationFn: async (id: string) => {
      setDeletingRuleIds((prev) => new Set(prev).add(id));
      try {
        await api.notifications.deleteRule(id);
      } finally {
        setDeletingRuleIds((prev) => {
          const next = new Set(prev);
          next.delete(id);
          return next;
        });
      }
    },
    onSuccess: () => {
      setError(null);
      void invalidate();
    },
    onError: (err) => {
      const msg = err instanceof ApiError ? err.message : t("notifications:rules.deleteError");
      setError(msg);
      toast.error(msg);
    },
  });

  const toMinutes = (val: number, u: OffsetUnit) =>
    u === "days" ? val * 1440 : u === "hours" ? val * 60 : val;

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    const offsetMinutes = toMinutes(Math.max(1, Number(value) || 1), unit);
    if (editingRule) {
      updateMutation.mutate({
        id: editingRule.id,
        body: { offsetMinutes, isEnabled: editingRule.isEnabled, channel },
      });
    } else {
      createMutation.mutate({ offsetMinutes, isEnabled: true, channel });
    }
  };

  const startEdit = (rule: ReminderRuleDto) => {
    setEditingRule(rule);
    setChannel(rule.channel);
    if (rule.offsetMinutes % 1440 === 0) {
      setUnit("days");
      setValue(rule.offsetMinutes / 1440);
    } else if (rule.offsetMinutes % 60 === 0) {
      setUnit("hours");
      setValue(rule.offsetMinutes / 60);
    } else {
      setUnit("minutes");
      setValue(rule.offsetMinutes);
    }
  };

  const addPreset = (minutes: number) => {
    createMutation.mutate({ offsetMinutes: minutes, isEnabled: true, channel });
  };

  return (
    <div className="space-y-6">
      {showMissingWebPushDeviceWarning && (
        <div
          role="alert"
          className="flex flex-wrap items-start justify-between gap-3 rounded-xl border border-amber-500/40 bg-amber-500/10 p-4 text-xs text-amber-900 dark:text-amber-200"
        >
          <div className="flex items-start gap-2.5">
            <AlertTriangle
              className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
              aria-hidden="true"
            />
            <div className="space-y-1">
              <p className="font-semibold text-amber-900 dark:text-amber-100">
                {t("notifications:rules.noActiveWebPushDeviceTitle")}
              </p>
              <p className="text-amber-900/90 dark:text-amber-200/90">
                {t("notifications:rules.noActiveWebPushDeviceBody")}
              </p>
            </div>
          </div>
          <Link
            to="/settings"
            className="inline-flex items-center rounded-lg border border-amber-600/40 dark:border-amber-400/40 bg-amber-500/15 dark:bg-amber-400/10 px-3 py-1.5 font-medium text-amber-900 dark:text-amber-100 hover:bg-amber-500/25 dark:hover:bg-amber-400/20"
          >
            {t("notifications:rules.openSettings")}
          </Link>
        </div>
      )}

      {emailWarning && (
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
              <p className="font-semibold text-amber-900 dark:text-amber-100">{emailWarning.title}</p>
              <p className="text-amber-900/90 dark:text-amber-200/90">{emailWarning.body}</p>
            </div>
          </div>
          <Link
            to="/settings#email-notifications"
            className="inline-flex items-center rounded-lg border border-amber-600/40 dark:border-amber-400/40 bg-amber-500/15 dark:bg-amber-400/10 px-3 py-1.5 font-medium text-amber-900 dark:text-amber-100 hover:bg-amber-500/25 dark:hover:bg-amber-400/20"
          >
            {t("notifications:rules.openEmailSettings")}
          </Link>
        </div>
      )}

      <Card className="p-6 space-y-4">
        <div>
          <h2 className="text-base font-bold">{t("notifications:rules.title")}</h2>
          <p className="text-xs text-[var(--text-muted)]">{t("notifications:rules.subtitle")}</p>
        </div>

        {error && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {error}
          </div>
        )}

        {/* Quick presets */}
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-xs font-medium text-[var(--text-muted)]">
            {t("notifications:rules.presets")}:
          </span>
          {QUICK_PRESETS.map((preset) => {
            const alreadyExists = existingRuleKeys.has(`${preset.minutes}:${channel}`);
            return (
              <Button
                key={preset.minutes}
                variant="secondary"
                size="sm"
                disabled={alreadyExists || createMutation.isPending}
                title={alreadyExists ? t("notifications:rules.presetAlreadyExists") : undefined}
                onClick={() => addPreset(preset.minutes)}
              >
                {t(preset.labelKey)}
              </Button>
            );
          })}
        </div>

        {/* Custom rule form */}
        <form onSubmit={handleSubmit} className="flex flex-wrap items-end gap-3 pt-2">
          <div>
            <label htmlFor="rule-amount" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("notifications:rules.offsetValue")}
            </label>
            <Input
              id="rule-amount"
              type="number"
              min={1}
              max={43200}
              value={value}
              onChange={(e) => setValue(Number(e.target.value))}
              className="mt-1 w-28"
            />
          </div>
          <div>
            <label htmlFor="rule-unit" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("notifications:rules.offsetUnit")}
            </label>
            <Select
              id="rule-unit"
              value={unit}
              onChange={(e) => setUnit(e.target.value as OffsetUnit)}
              className="mt-1"
            >
              <option value="minutes">{t("notifications:rules.unitMinutes")}</option>
              <option value="hours">{t("notifications:rules.unitHours")}</option>
              <option value="days">{t("notifications:rules.unitDays")}</option>
            </Select>
          </div>
          <div>
            <label htmlFor="rule-channel" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("notifications:rules.channel")}
            </label>
            <Select
              id="rule-channel"
              value={channel}
              onChange={(e) => setChannel(e.target.value as NotificationChannel)}
              className="mt-1"
            >
              <option value="in_app">{t("common:channels.in_app")}</option>
              <option value="web_push">{t("common:channels.web_push")}</option>
              <option value="email">{t("common:channels.email")}</option>
            </Select>
          </div>
          <Button type="submit" disabled={createMutation.isPending || updateMutation.isPending}>
            <Plus className="h-4 w-4" />
            {editingRule ? t("common:actions.save") : t("notifications:rules.addRule")}
          </Button>
          {editingRule && (
            <Button variant="ghost" onClick={() => setEditingRule(null)}>
              {t("common:actions.cancel")}
            </Button>
          )}
        </form>
      </Card>

      {/* Rules list */}
      {rulesQuery.isLoading ? (
        <Skeleton className="h-32 w-full" />
      ) : rulesQuery.isError ? (
        <ErrorBlock onRetry={() => void rulesQuery.refetch()} />
      ) : rulesQuery.data && rulesQuery.data.length > 0 ? (
        <div className="space-y-2.5">
          {rulesQuery.data.map((rule) => (
            <Card key={rule.id} className="flex items-center justify-between gap-4 p-4">
              <div className="flex flex-wrap items-center gap-2.5">
                <Switch
                  checked={rule.isEnabled}
                  aria-label={t("notifications:rules.enabled")}
                  onCheckedChange={(checked) =>
                    updateMutation.mutate({
                      id: rule.id,
                      body: {
                        offsetMinutes: rule.offsetMinutes,
                        isEnabled: checked,
                        channel: rule.channel,
                      },
                    })
                  }
                />
                <span className="text-sm font-semibold">
                  {t("notifications:rules.beforeRelease", {
                    offset: formatOffsetMinutes(rule.offsetMinutes, lang),
                  })}
                </span>
                <Badge variant="muted">{t(`common:channels.${rule.channel}`)}</Badge>
              </div>
              <div className="flex items-center gap-1">
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label={t("common:actions.edit")}
                  onClick={() => startEdit(rule)}
                >
                  <Pencil className="h-4 w-4" />
                </Button>
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label={t("common:actions.delete")}
                  disabled={deletingRuleIds.has(rule.id)}
                  onClick={() => deleteMutation.mutate(rule.id)}
                >
                  <Trash2 className="h-4 w-4 text-red-700 dark:text-red-400" aria-hidden="true" />
                </Button>
              </div>
            </Card>
          ))}
        </div>
      ) : (
        <EmptyBlock title={t("notifications:rules.emptyRules")} />
      )}
    </div>
  );
}
