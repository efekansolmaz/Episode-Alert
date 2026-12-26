import * as React from "react";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Calendar, Check, Copy, Download, RefreshCw, ShieldAlert, Trash2 } from "lucide-react";
import { api } from "@/lib/utils";
import { Badge, Button, Card, Input } from "@/components/ui/primitives";
import { DataImportCard } from "./DataImportCard";

function triggerBrowserDownload(blob: Blob, filename: string) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export function CalendarAndExportCards() {
  const { t, i18n } = useTranslation(["settings", "common"]);
  const queryClient = useQueryClient();
  const locale = i18n.language?.startsWith("tr") ? "tr-TR" : "en-US";

  const [generatedUrl, setGeneratedUrl] = React.useState<string | null>(null);
  const [copied, setCopied] = React.useState(false);
  const [feedError, setFeedError] = React.useState<string | null>(null);
  const [exportStatus, setExportStatus] = React.useState<string | null>(null);
  const [exportError, setExportError] = React.useState<string | null>(null);

  const feedStatusQuery = useQuery({
    queryKey: ["calendar", "feed-status"],
    queryFn: () => api.calendar.feedStatus(),
  });

  const rotateMutation = useMutation({
    mutationFn: () => api.calendar.rotateFeed(),
    onSuccess: (data) => {
      setFeedError(null);
      setCopied(false);
      const origin = typeof window !== "undefined" ? window.location.origin : "";
      setGeneratedUrl(`${origin}${data.feedPath}`);
      void queryClient.invalidateQueries({ queryKey: ["calendar", "feed-status"] });
    },
    onError: (err: Error) => setFeedError(err.message || t("common:states.errorTitle")),
  });

  const revokeMutation = useMutation({
    mutationFn: () => api.calendar.revokeFeed(),
    onSuccess: () => {
      setFeedError(null);
      setGeneratedUrl(null);
      setCopied(false);
      void queryClient.invalidateQueries({ queryKey: ["calendar", "feed-status"] });
    },
    onError: (err: Error) => setFeedError(err.message || t("common:states.errorTitle")),
  });

  const exportJsonMutation = useMutation({
    mutationFn: () => api.users.exportJson(),
    onSuccess: (data) => {
      setExportError(null);
      const stamp = new Date().toISOString().slice(0, 10).replace(/-/g, "");
      const blob = new Blob([JSON.stringify(data, null, 2)], { type: "application/json;charset=utf-8" });
      triggerBrowserDownload(blob, `episodealert-export-${stamp}.json`);
      setExportStatus(t("settings:export.jsonSuccess"));
    },
    onError: (err: Error) => {
      setExportStatus(null);
      setExportError(err.message || t("common:states.errorTitle"));
    },
  });

  const exportCsvMutation = useMutation({
    mutationFn: () => api.users.exportCsv(),
    onSuccess: (csvText) => {
      setExportError(null);
      const stamp = new Date().toISOString().slice(0, 10).replace(/-/g, "");
      const blob = new Blob([csvText], { type: "text/csv;charset=utf-8" });
      triggerBrowserDownload(blob, `episodealert-export-${stamp}.csv`);
      setExportStatus(t("settings:export.csvSuccess"));
    },
    onError: (err: Error) => {
      setExportStatus(null);
      setExportError(err.message || t("common:states.errorTitle"));
    },
  });

  const handleCopy = async () => {
    if (!generatedUrl) return;
    try {
      await navigator.clipboard.writeText(generatedUrl);
      setCopied(true);
      setTimeout(() => setCopied(false), 2500);
    } catch {
      setFeedError(t("settings:calendarFeed.copyFailed"));
    }
  };

  const status = feedStatusQuery.data;
  const formatTimestamp = (iso: string | null) =>
    iso
      ? new Intl.DateTimeFormat(locale, { dateStyle: "medium", timeStyle: "short" }).format(new Date(iso))
      : null;

  return (
    <div className="grid gap-6 md:grid-cols-2">
      {/* iCalendar Subscription */}
      <Card id="calendar-feed" className="p-6 space-y-4">
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-center gap-2">
            <Calendar className="h-5 w-5 text-cyan-800 dark:text-cyan-400 shrink-0" aria-hidden="true" />
            <div>
              <h2 className="text-base font-bold">{t("settings:calendarFeed.title")}</h2>
              <p className="text-xs text-[var(--text-muted)]">{t("settings:calendarFeed.subtitle")}</p>
            </div>
          </div>
          {status && (
            <Badge variant={status.hasActiveFeed ? "success" : "muted"}>
              {status.hasActiveFeed
                ? t("settings:calendarFeed.statusActive")
                : t("settings:calendarFeed.statusInactive")}
            </Badge>
          )}
        </div>

        <p className="text-xs text-[var(--text-muted)]">{t("settings:calendarFeed.privacyNote")}</p>

        {feedStatusQuery.isError && (
          <div
            role="alert"
            className="flex items-center justify-between gap-2 rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-700 dark:text-red-300"
          >
            <span>{t("common:states.errorTitle")}</span>
            <Button variant="ghost" size="sm" onClick={() => void feedStatusQuery.refetch()}>
              {t("common:actions.retry")}
            </Button>
          </div>
        )}

        {feedError && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-700 dark:text-red-300"
          >
            {feedError}
          </div>
        )}

        {status?.hasActiveFeed && (
          <div className="space-y-1 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-2.5 text-xs text-[var(--text-muted)]">
            {status.createdAt && (
              <p>
                {t("settings:calendarFeed.createdAt")}: {formatTimestamp(status.createdAt)}
              </p>
            )}
            <p>
              {t("settings:calendarFeed.lastAccessed")}:{" "}
              {status.lastAccessedAt
                ? formatTimestamp(status.lastAccessedAt)
                : t("settings:calendarFeed.neverAccessed")}
            </p>
          </div>
        )}

        {generatedUrl && (
          <div className="space-y-2 rounded-xl border border-cyan-500/40 bg-cyan-500/10 p-3">
            <div className="flex items-center gap-1.5 text-xs font-medium text-cyan-800 dark:text-cyan-200">
              <ShieldAlert className="h-4 w-4 shrink-0" />
              <span>{t("settings:calendarFeed.onceWarning")}</span>
            </div>
            <div className="flex gap-2">
              <Input
                readOnly
                value={generatedUrl}
                aria-label={t("settings:calendarFeed.urlLabel")}
                className="font-mono text-xs"
              />
              <Button variant="secondary" size="sm" onClick={() => void handleCopy()}>
                {copied ? (
                  <Check className="h-4 w-4 text-emerald-800 dark:text-emerald-400" aria-hidden="true" />
                ) : (
                  <Copy className="h-4 w-4" aria-hidden="true" />
                )}
                {copied ? t("settings:calendarFeed.copied") : t("settings:calendarFeed.copy")}
              </Button>
            </div>
          </div>
        )}

        <div className="flex flex-wrap gap-2">
          <Button size="sm" disabled={rotateMutation.isPending} onClick={() => rotateMutation.mutate()}>
            <RefreshCw className="h-4 w-4" />
            {status?.hasActiveFeed ? t("settings:calendarFeed.rotate") : t("settings:calendarFeed.generate")}
          </Button>
          {status?.hasActiveFeed && (
            <Button
              variant="secondary"
              size="sm"
              disabled={revokeMutation.isPending}
              onClick={() => revokeMutation.mutate()}
            >
              <Trash2 className="h-4 w-4 text-red-700 dark:text-red-400" aria-hidden="true" />
              {t("settings:calendarFeed.revoke")}
            </Button>
          )}
        </div>

        <details className="rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-2 text-xs text-[var(--text-muted)]">
          <summary className="cursor-pointer font-medium text-[var(--text-main)]">
            {t("settings:calendarFeed.compatibilityTitle")}
          </summary>
          <ul className="mt-2 list-disc space-y-1 pl-4">
            <li>{t("settings:calendarFeed.compatGoogle")}</li>
            <li>{t("settings:calendarFeed.compatApple")}</li>
            <li>{t("settings:calendarFeed.compatOutlook")}</li>
          </ul>
        </details>
      </Card>

      {/* Data Export */}
      <Card id="data-export" className="p-6 space-y-4">
        <div className="flex items-center gap-2">
          <Download className="h-5 w-5 text-violet-700 dark:text-violet-400 shrink-0" aria-hidden="true" />
          <div>
            <h2 className="text-base font-bold">{t("settings:export.title")}</h2>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:export.subtitle")}</p>
          </div>
        </div>

        <p className="text-xs text-[var(--text-muted)]">{t("settings:export.description")}</p>

        {exportStatus && (
          <div
            role="status"
            className="rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-xs text-emerald-800 dark:text-emerald-300"
          >
            {exportStatus}
          </div>
        )}
        {exportError && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-700 dark:text-red-300"
          >
            {exportError}
          </div>
        )}

        <div className="flex flex-wrap gap-2">
          <Button
            size="sm"
            disabled={exportJsonMutation.isPending}
            onClick={() => exportJsonMutation.mutate()}
          >
            <Download className="h-4 w-4" />
            {exportJsonMutation.isPending
              ? t("settings:export.exporting")
              : t("settings:export.downloadJson")}
          </Button>
          <Button
            variant="secondary"
            size="sm"
            disabled={exportCsvMutation.isPending}
            onClick={() => exportCsvMutation.mutate()}
          >
            <Download className="h-4 w-4" />
            {exportCsvMutation.isPending ? t("settings:export.exporting") : t("settings:export.downloadCsv")}
          </Button>
        </div>

        <p className="text-xs text-[var(--text-muted)]">{t("settings:export.securityNote")}</p>
      </Card>

      {/* Data Import */}
      <div className="md:col-span-2">
        <DataImportCard />
      </div>
    </div>
  );
}
