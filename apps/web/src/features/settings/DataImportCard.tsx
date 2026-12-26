import * as React from "react";
import { useTranslation } from "react-i18next";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, CheckCircle2, Upload, X } from "lucide-react";
import type { UserImportRequest, UserImportResultDto } from "@episodealert/shared-types";
import { api } from "@/lib/utils";
import { markPersonalizedRecommendationsStale } from "@/features/shows/recommendationCache";
import { Badge, Button, Card } from "@/components/ui/primitives";

const MAX_IMPORT_BYTES = 2 * 1024 * 1024;

function readFileText(file: File): Promise<string> {
  if (typeof file.text === "function") {
    return file.text();
  }
  return new Promise<string>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(typeof reader.result === "string" ? reader.result : "");
    reader.onerror = () => reject(reader.error ?? new Error("Failed to read file"));
    reader.readAsText(file);
  });
}

function isValidImportShape(value: unknown): value is UserImportRequest {
  if (!value || typeof value !== "object" || Array.isArray(value)) return false;
  const candidate = value as Record<string, unknown>;
  return (
    typeof candidate.schemaVersion === "number" &&
    Array.isArray(candidate.watchlist) &&
    Array.isArray(candidate.watchedEpisodes)
  );
}

export function DataImportCard() {
  const { t } = useTranslation(["settings", "common"]);
  const queryClient = useQueryClient();
  const fileInputRef = React.useRef<HTMLInputElement | null>(null);

  const [parsedPayload, setParsedPayload] = React.useState<UserImportRequest | null>(null);
  const [selectedFileName, setSelectedFileName] = React.useState<string | null>(null);
  const [previewResult, setPreviewResult] = React.useState<UserImportResultDto | null>(null);
  const [completedResult, setCompletedResult] = React.useState<UserImportResultDto | null>(null);
  const [error, setError] = React.useState<string | null>(null);

  const previewMutation = useMutation({
    mutationFn: (payload: UserImportRequest) => api.users.importJson(payload, { dryRun: true }),
    onSuccess: (result) => {
      setError(null);
      setCompletedResult(null);
      setPreviewResult(result);
    },
    onError: (err: Error) => {
      setPreviewResult(null);
      setParsedPayload(null);
      setSelectedFileName(null);
      if (fileInputRef.current) {
        fileInputRef.current.value = "";
      }
      setError(err.message || t("common:states.errorTitle"));
    },
  });

  const commitMutation = useMutation({
    mutationFn: (payload: UserImportRequest) => api.users.importJson(payload, { dryRun: false }),
    onSuccess: (result) => {
      setError(null);
      setPreviewResult(null);
      setParsedPayload(null);
      setSelectedFileName(null);
      setCompletedResult(result);
      if (fileInputRef.current) {
        fileInputRef.current.value = "";
      }
      void queryClient.invalidateQueries({ queryKey: ["watchlist"] });
      void queryClient.invalidateQueries({ queryKey: ["shows"] });
      void queryClient.invalidateQueries({ queryKey: ["progress"] });
      void queryClient.invalidateQueries({ queryKey: ["users", "stats"] });
      void queryClient.invalidateQueries({ queryKey: ["calendar"] });
      void queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] });
      void queryClient.invalidateQueries({ queryKey: ["unread-count"] });
      void markPersonalizedRecommendationsStale(queryClient);
    },
    onError: (err: Error) => {
      setError(err.message || t("common:states.errorTitle"));
    },
  });

  const handleReset = () => {
    setParsedPayload(null);
    setSelectedFileName(null);
    setPreviewResult(null);
    setError(null);
    if (fileInputRef.current) {
      fileInputRef.current.value = "";
    }
  };

  const handleFileChange = async (event: React.ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0];
    if (!file) return;

    setError(null);
    setCompletedResult(null);
    setPreviewResult(null);
    setParsedPayload(null);
    setSelectedFileName(file.name);

    if (file.size > MAX_IMPORT_BYTES) {
      setSelectedFileName(null);
      setError(t("settings:import.fileTooLarge"));
      event.target.value = "";
      return;
    }

    let text: string;
    try {
      text = await readFileText(file);
    } catch {
      setSelectedFileName(null);
      setError(t("settings:import.invalidJson"));
      event.target.value = "";
      return;
    }

    let parsed: unknown;
    try {
      parsed = JSON.parse(text);
    } catch {
      setSelectedFileName(null);
      setError(t("settings:import.invalidJson"));
      event.target.value = "";
      return;
    }

    if (!isValidImportShape(parsed)) {
      setSelectedFileName(null);
      setError(t("settings:import.invalidJson"));
      event.target.value = "";
      return;
    }

    setParsedPayload(parsed);
    previewMutation.mutate(parsed);
  };

  const isBusy = previewMutation.isPending || commitMutation.isPending;

  return (
    <Card id="data-import" className="p-6 space-y-4">
      <div className="flex items-start justify-between gap-3">
        <div className="flex items-center gap-2">
          <Upload className="h-5 w-5 text-emerald-800 dark:text-emerald-400 shrink-0" aria-hidden="true" />
          <div>
            <h2 className="text-base font-bold">{t("settings:import.title")}</h2>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:import.subtitle")}</p>
          </div>
        </div>
        {selectedFileName && <Badge variant="muted">{selectedFileName}</Badge>}
      </div>

      <p className="text-xs text-[var(--text-muted)]">{t("settings:import.description")}</p>

      <div className="flex flex-wrap items-center gap-3">
        <input
          ref={fileInputRef}
          id="json-backup-upload"
          type="file"
          accept=".json,application/json"
          aria-label={t("settings:import.selectFile")}
          disabled={isBusy}
          onChange={(e) => void handleFileChange(e)}
          className="sr-only"
        />
        <Button
          type="button"
          size="sm"
          variant="secondary"
          disabled={isBusy}
          onClick={() => fileInputRef.current?.click()}
        >
          <Upload className="h-4 w-4" />
          {previewMutation.isPending ? t("settings:import.previewing") : t("settings:import.selectFile")}
        </Button>
      </div>

      {error && (
        <div
          role="alert"
          className="rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-700 dark:text-red-300"
        >
          {error}
        </div>
      )}

      {previewResult && parsedPayload && (
        <div className="space-y-3 rounded-xl border border-cyan-500/30 bg-[var(--bg-secondary)] p-4">
          <h3 className="text-sm font-semibold text-[var(--text-main)]">
            {t("settings:import.previewTitle")}
          </h3>

          <dl className="grid grid-cols-2 gap-2 text-xs sm:grid-cols-3">
            <div className="rounded-lg border border-[var(--border-subtle)] px-2.5 py-2">
              <dt className="text-[var(--text-muted)]">{t("settings:import.showsToAdd")}</dt>
              <dd className="mt-0.5 text-sm font-semibold text-emerald-800 dark:text-emerald-400">
                {previewResult.watchlistAdded}
              </dd>
            </div>
            <div className="rounded-lg border border-[var(--border-subtle)] px-2.5 py-2">
              <dt className="text-[var(--text-muted)]">{t("settings:import.showsToUpdate")}</dt>
              <dd className="mt-0.5 text-sm font-semibold text-cyan-800 dark:text-cyan-400">
                {previewResult.watchlistUpdated}
              </dd>
            </div>
            <div className="rounded-lg border border-[var(--border-subtle)] px-2.5 py-2">
              <dt className="text-[var(--text-muted)]">{t("settings:import.showsUnchanged")}</dt>
              <dd className="mt-0.5 text-sm font-semibold">{previewResult.watchlistUnchanged}</dd>
            </div>
            <div className="rounded-lg border border-[var(--border-subtle)] px-2.5 py-2">
              <dt className="text-[var(--text-muted)]">{t("settings:import.episodesToImport")}</dt>
              <dd className="mt-0.5 text-sm font-semibold text-emerald-800 dark:text-emerald-400">
                {previewResult.episodesImported}
              </dd>
            </div>
            <div className="rounded-lg border border-[var(--border-subtle)] px-2.5 py-2">
              <dt className="text-[var(--text-muted)]">{t("settings:import.episodesAlreadyWatched")}</dt>
              <dd className="mt-0.5 text-sm font-semibold">{previewResult.episodesAlreadyWatched}</dd>
            </div>
            <div className="rounded-lg border border-[var(--border-subtle)] px-2.5 py-2">
              <dt className="text-[var(--text-muted)]">{t("settings:import.skippedTotal")}</dt>
              <dd className="mt-0.5 text-sm font-semibold text-amber-800 dark:text-amber-300">
                {previewResult.watchlistSkipped + previewResult.episodesSkipped}
              </dd>
            </div>
          </dl>

          {previewResult.unmatchedShows.length > 0 && (
            <div className="rounded-lg border border-amber-500/30 bg-amber-500/10 p-3 text-xs text-amber-900 dark:text-amber-200">
              <div className="flex items-center gap-1.5 font-medium">
                <AlertTriangle className="h-4 w-4 shrink-0" />
                <span>{t("settings:import.unmatchedTitle", { count: previewResult.watchlistSkipped })}</span>
              </div>
              <ul className="mt-1.5 list-disc space-y-0.5 pl-5 text-amber-900/90 dark:text-amber-100/90">
                {previewResult.unmatchedShows.map((show, idx) => (
                  <li key={`${show.title}-${idx}`}>{show.title}</li>
                ))}
              </ul>
            </div>
          )}

          <div className="flex flex-wrap gap-2">
            <Button
              type="button"
              size="sm"
              disabled={commitMutation.isPending}
              onClick={() => commitMutation.mutate(parsedPayload)}
            >
              <CheckCircle2 className="h-4 w-4" />
              {commitMutation.isPending ? t("settings:import.importing") : t("settings:import.confirmImport")}
            </Button>
            <Button
              type="button"
              variant="ghost"
              size="sm"
              disabled={commitMutation.isPending}
              onClick={handleReset}
            >
              <X className="h-4 w-4" />
              {t("settings:import.cancel")}
            </Button>
          </div>
        </div>
      )}

      {completedResult && (
        <div
          role="status"
          className="space-y-1 rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2.5 text-xs text-emerald-800 dark:text-emerald-200"
        >
          <p className="font-medium">{t("settings:import.successMessage")}</p>
          <p>
            {t("settings:import.successDetails", {
              showsAdded: completedResult.watchlistAdded,
              showsUpdated: completedResult.watchlistUpdated,
              episodesImported: completedResult.episodesImported,
            })}
          </p>
        </div>
      )}

      <p className="text-xs text-[var(--text-muted)]">{t("settings:import.mergeNote")}</p>
    </Card>
  );
}
