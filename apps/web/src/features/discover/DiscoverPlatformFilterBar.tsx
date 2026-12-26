import * as React from "react";
import { Link } from "react-router";
import { useTranslation } from "react-i18next";
import { Check, ChevronDown, ChevronUp, Info, Loader2, RotateCcw, Tv } from "lucide-react";
import type { AvailabilityType, DiscoverPlatformsResponse } from "@episodealert/shared-types";
import { PlatformLogo } from "@/components/StreamingPlatform";
import { Button, Card, Select, Skeleton } from "@/components/ui/primitives";
import { MAX_DISCOVER_PLATFORMS } from "@/features/discover/discoverUrlState";
import type { MyServicesRegionResolution } from "@/features/discover/myServicesMatching";

const INITIAL_VISIBLE_PLATFORMS = 12;

const AVAILABILITY_OPTIONS: ReadonlyArray<{ value: AvailabilityType; labelKey: string }> = [
  { value: "flatrate", labelKey: "discover:streaming.availabilityFlatrate" },
  { value: "free", labelKey: "discover:streaming.availabilityFree" },
  { value: "ads", labelKey: "discover:streaming.availabilityAds" },
  { value: "rent", labelKey: "discover:streaming.availabilityRent" },
  { value: "buy", labelKey: "discover:streaming.availabilityBuy" },
];

export interface DiscoverPlatformFilterBarProps {
  watchRegion: string;
  watchRegionName: string;
  regionOptions: ReadonlyArray<{ code: string; label: string }>;
  regionsLoading: boolean;
  regionsError: boolean;
  onRetryRegions: () => void;
  onWatchRegionChange: (code: string) => void;
  platformsData?: DiscoverPlatformsResponse;
  platformsLoading: boolean;
  platformsFetching: boolean;
  platformsError: boolean;
  platformsErrorIsRateLimited: boolean;
  onRetryPlatforms: () => void;
  selectedPlatforms: readonly string[];
  onTogglePlatform: (key: string) => void;
  selectedAvailability: readonly AvailabilityType[];
  onSelectAllAvailability: () => void;
  onToggleAvailability: (type: AvailabilityType) => void;
  onClearStreamingFilters: () => void;
  prunedNotice?: string | null;
  isAuthenticated?: boolean;
  savedServicesLoading?: boolean;
  savedServicesError?: boolean;
  onRetrySavedServices?: () => void;
  myServicesResolution?: MyServicesRegionResolution | null;
  isMyServicesActive?: boolean;
  onToggleMyServices?: () => void;
}

export function DiscoverPlatformFilterBar({
  watchRegion,
  watchRegionName,
  regionOptions,
  regionsLoading,
  regionsError,
  onRetryRegions,
  onWatchRegionChange,
  platformsData,
  platformsLoading,
  platformsFetching,
  platformsError,
  platformsErrorIsRateLimited,
  onRetryPlatforms,
  selectedPlatforms,
  onTogglePlatform,
  selectedAvailability,
  onSelectAllAvailability,
  onToggleAvailability,
  onClearStreamingFilters,
  prunedNotice,
  isAuthenticated = true,
  savedServicesLoading = false,
  savedServicesError = false,
  onRetrySavedServices,
  myServicesResolution = null,
  isMyServicesActive = false,
  onToggleMyServices,
}: DiscoverPlatformFilterBarProps) {
  const { t } = useTranslation(["discover", "common"]);
  const [expanded, setExpanded] = React.useState(false);
  const regionSelectId = React.useId();
  const headingId = React.useId();
  const regionSelectRef = React.useRef<HTMLSelectElement | null>(null);

  const allItems = React.useMemo(() => platformsData?.items ?? [], [platformsData?.items]);
  const selectedPlatformSet = React.useMemo(() => new Set(selectedPlatforms), [selectedPlatforms]);
  const selectedAvailabilitySet = React.useMemo(() => new Set(selectedAvailability), [selectedAvailability]);
  const hasActiveStreaming = selectedPlatforms.length > 0 || selectedAvailability.length > 0;
  const maxSelectedReached = selectedPlatforms.length >= MAX_DISCOVER_PLATFORMS;

  const visibleItems = React.useMemo(() => {
    if (expanded || allItems.length <= INITIAL_VISIBLE_PLATFORMS) {
      return allItems;
    }
    const base = allItems.slice(0, INITIAL_VISIBLE_PLATFORMS);
    const baseKeys = new Set(base.map((item) => item.key));
    const pinnedSelected = allItems.filter(
      (item) => selectedPlatformSet.has(item.key) && !baseKeys.has(item.key),
    );
    return [...base, ...pinnedSelected];
  }, [allItems, expanded, selectedPlatformSet]);

  const hiddenCount = Math.max(0, allItems.length - visibleItems.length);
  const canToggleExpand = allItems.length > INITIAL_VISIBLE_PLATFORMS && (expanded || hiddenCount > 0);
  const isCatalogFallback = platformsData?.source === "catalog";
  const tmdbStatus = platformsData?.providers.find((p) => p.provider === "tmdb")?.status;

  const summaryDetails = React.useMemo(() => {
    const parts: string[] = [];
    if (selectedPlatforms.length > 0) {
      const nameByKey = new Map(allItems.map((item) => [item.key, item.name]));
      const resolvedNames = selectedPlatforms
        .map((key) => nameByKey.get(key))
        .filter((name): name is string => Boolean(name));
      if (resolvedNames.length === selectedPlatforms.length) {
        parts.push(resolvedNames.join(", "));
      } else if (resolvedNames.length > 0) {
        const unresolvedCount = selectedPlatforms.length - resolvedNames.length;
        parts.push(
          `${resolvedNames.join(", ")}, ${t("discover:streaming.selectedPlatformsCount", { count: unresolvedCount })}`,
        );
      } else {
        parts.push(t("discover:streaming.selectedPlatformsCount", { count: selectedPlatforms.length }));
      }
    }
    if (selectedAvailability.length > 0) {
      parts.push(
        AVAILABILITY_OPTIONS.filter((opt) => selectedAvailabilitySet.has(opt.value))
          .map((opt) => t(opt.labelKey))
          .join(", "),
      );
    }
    return parts.join(" · ");
  }, [allItems, selectedAvailability.length, selectedAvailabilitySet, selectedPlatforms, t]);

  return (
    <Card role="region" aria-labelledby={headingId} className="space-y-4 p-4 sm:p-5">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div className="flex min-w-0 flex-wrap items-center gap-3">
          <h2 id={headingId} className="text-sm font-semibold text-[var(--text-main)]">
            {t("discover:streaming.title")}
          </h2>
          <div className="flex min-w-0 flex-wrap items-center gap-2">
            <label htmlFor={regionSelectId} className="text-xs font-medium text-[var(--text-muted)]">
              {t("discover:streaming.regionLabel")}
            </label>
            <Select
              ref={regionSelectRef}
              id={regionSelectId}
              aria-busy={regionsLoading}
              disabled={regionsLoading}
              value={watchRegion}
              onChange={(e) => onWatchRegionChange(e.target.value)}
              className="w-full sm:w-auto sm:max-w-[14rem] py-1.5 text-xs"
            >
              {regionOptions.map((option) => (
                <option key={option.code} value={option.code}>
                  {option.label}
                </option>
              ))}
            </Select>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <div
            role="group"
            aria-label={t("discover:streaming.availabilityGroupAria")}
            className="inline-flex flex-wrap items-center gap-1 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1"
          >
            <button
              type="button"
              aria-pressed={selectedAvailability.length === 0}
              onClick={onSelectAllAvailability}
              className={`rounded-md px-2.5 py-1 text-xs font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                selectedAvailability.length === 0
                  ? "bg-violet-600 text-white"
                  : "text-[var(--text-muted)] hover:text-[var(--text-main)]"
              }`}
            >
              {t("discover:streaming.availabilityAll")}
            </button>
            {AVAILABILITY_OPTIONS.map((option) => {
              const isPressed = selectedAvailabilitySet.has(option.value);
              return (
                <button
                  key={option.value}
                  type="button"
                  aria-pressed={isPressed}
                  onClick={() => onToggleAvailability(option.value)}
                  className={`rounded-md px-2.5 py-1 text-xs font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                    isPressed
                      ? "bg-violet-600 text-white"
                      : "text-[var(--text-muted)] hover:text-[var(--text-main)]"
                  }`}
                >
                  {t(option.labelKey)}
                </button>
              );
            })}
          </div>

          {hasActiveStreaming && (
            <Button type="button" variant="ghost" size="sm" onClick={onClearStreamingFilters}>
              <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
              <span>{t("discover:streaming.clearStreamingFilters")}</span>
            </Button>
          )}
        </div>
      </div>

      {regionsError && (
        <div
          role="alert"
          className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
        >
          <span>{t("discover:streaming.regionsLoadError")}</span>
          <Button type="button" variant="ghost" size="sm" onClick={onRetryRegions}>
            {t("discover:streaming.retryRegions")}
          </Button>
        </div>
      )}

      {prunedNotice && (
        <div
          role="status"
          aria-live="polite"
          className="flex items-center gap-2 rounded-xl border border-cyan-500/30 bg-cyan-500/10 px-3 py-2 text-xs text-cyan-900 dark:text-cyan-200"
        >
          <Info className="h-4 w-4 shrink-0 text-cyan-800 dark:text-cyan-400" aria-hidden="true" />
          <span>{prunedNotice}</span>
        </div>
      )}

      {isCatalogFallback && (
        <div
          role="note"
          className="flex items-center gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
        >
          <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
          <span>
            {tmdbStatus === "not_configured"
              ? t("discover:streaming.catalogFallbackNotConfigured")
              : t("discover:streaming.catalogFallbackUnavailable")}
          </span>
        </div>
      )}

      <div className="space-y-2">
        {isAuthenticated && (
          <div className="min-w-0 space-y-2">
            {savedServicesLoading ? (
              <div
                role="status"
                aria-live="polite"
                aria-busy="true"
                className="inline-flex items-center gap-2 text-xs text-[var(--text-muted)]"
              >
                <Loader2 className="h-3.5 w-3.5 animate-spin shrink-0" aria-hidden="true" />
                <span>{t("discover:streaming.myServices.loading")}</span>
              </div>
            ) : savedServicesError ? (
              <div
                role="alert"
                className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-800 dark:text-red-200"
              >
                <span>{t("discover:streaming.myServices.loadError")}</span>
                {onRetrySavedServices && (
                  <Button type="button" variant="secondary" size="sm" onClick={onRetrySavedServices}>
                    {t("common:actions.retry")}
                  </Button>
                )}
              </div>
            ) : myServicesResolution && myServicesResolution.totalSavedCount === 0 ? (
              <div
                role="note"
                className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-2 text-xs text-[var(--text-muted)]"
              >
                <span className="inline-flex min-w-0 items-center gap-2">
                  <Tv
                    className="h-3.5 w-3.5 shrink-0 text-violet-700 dark:text-violet-400"
                    aria-hidden="true"
                  />
                  <span>{t("discover:streaming.myServices.emptySaved")}</span>
                </span>
                <Link
                  to="/settings#streaming-services"
                  className="shrink-0 rounded font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                >
                  {t("discover:streaming.myServices.manageCta")}
                </Link>
              </div>
            ) : myServicesResolution && myServicesResolution.matchedCount === 0 ? (
              <div
                role="note"
                className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
              >
                <span className="inline-flex min-w-0 items-center gap-2">
                  <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
                  <span>
                    {t("discover:streaming.myServices.noRegionalMatches", { country: watchRegionName })}
                  </span>
                </span>
                <div className="flex flex-wrap items-center gap-3">
                  <button
                    type="button"
                    onClick={() => regionSelectRef.current?.focus()}
                    className="rounded font-medium text-amber-900 underline-offset-2 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-amber-100 cursor-pointer"
                  >
                    {t("discover:streaming.myServices.changeRegion")}
                  </button>
                  <Link
                    to="/settings#streaming-services"
                    className="rounded font-medium text-violet-800 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                  >
                    {t("discover:streaming.myServices.manageCta")}
                  </Link>
                </div>
              </div>
            ) : myServicesResolution && myServicesResolution.matchedCount > 0 ? (
              <div className="space-y-2">
                <div className="flex flex-wrap items-center gap-2.5">
                  <button
                    type="button"
                    aria-pressed={Boolean(isMyServicesActive)}
                    aria-label={t("discover:streaming.myServices.toggleAria", {
                      count: myServicesResolution.matchedCount,
                      country: watchRegionName,
                    })}
                    disabled={platformsLoading || !onToggleMyServices}
                    onClick={onToggleMyServices}
                    className={`inline-flex max-w-full items-center gap-2 rounded-xl border px-3 py-1.5 text-xs font-semibold transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                      isMyServicesActive
                        ? "border-violet-600! bg-violet-600 text-white dark:border-violet-400! cursor-pointer"
                        : platformsLoading || !onToggleMyServices
                          ? "border-[var(--border-subtle)] bg-[var(--bg-secondary)] text-[var(--text-muted)] opacity-55 cursor-not-allowed"
                          : "border-violet-700! bg-violet-500/10 text-violet-800 hover:bg-violet-500/20 dark:border-violet-400! dark:text-violet-200 cursor-pointer"
                    }`}
                  >
                    <Tv className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
                    <span className="truncate">
                      {t("discover:streaming.myServices.toggle", {
                        count: myServicesResolution.matchedCount,
                      })}
                    </span>
                    {isMyServicesActive && <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />}
                  </button>
                  <Link
                    to="/settings#streaming-services"
                    className="rounded px-1 py-0.5 text-xs font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                  >
                    {t("discover:streaming.myServices.manageShort")}
                  </Link>
                </div>

                {isMyServicesActive &&
                  (myServicesResolution.truncatedCount > 0 ||
                    myServicesResolution.unmatchedSavedCount > 0) && (
                    <div
                      role="status"
                      aria-live="polite"
                      className="flex items-start gap-2 rounded-xl border border-cyan-500/30 bg-cyan-500/10 px-3 py-2 text-xs text-cyan-900 dark:text-cyan-200"
                    >
                      <Info
                        className="mt-0.5 h-4 w-4 shrink-0 text-cyan-800 dark:text-cyan-400"
                        aria-hidden="true"
                      />
                      <span>
                        {myServicesResolution.truncatedCount > 0 &&
                        myServicesResolution.unmatchedSavedCount > 0
                          ? t("discover:streaming.myServices.truncatedAndPartialNotice", {
                              applied: myServicesResolution.appliedKeys.length,
                              matched: myServicesResolution.matchedCount,
                              country: watchRegionName,
                              max: MAX_DISCOVER_PLATFORMS,
                              unmatched: myServicesResolution.unmatchedSavedCount,
                              count: myServicesResolution.unmatchedSavedCount,
                            })
                          : myServicesResolution.truncatedCount > 0
                            ? t("discover:streaming.myServices.truncatedNotice", {
                                applied: myServicesResolution.appliedKeys.length,
                                matched: myServicesResolution.matchedCount,
                                country: watchRegionName,
                                max: MAX_DISCOVER_PLATFORMS,
                              })
                            : t("discover:streaming.myServices.partialNotice", {
                                applied: myServicesResolution.appliedKeys.length,
                                total: myServicesResolution.totalSavedCount,
                                country: watchRegionName,
                                unmatched: myServicesResolution.unmatchedSavedCount,
                                count: myServicesResolution.unmatchedSavedCount,
                              })}
                      </span>
                    </div>
                  )}
              </div>
            ) : null}
          </div>
        )}

        <div className="flex flex-wrap items-center justify-between gap-2">
          <span className="text-xs font-medium text-[var(--text-muted)]">
            {t("discover:streaming.platformsLabel")}
          </span>
          {maxSelectedReached && (
            <span role="status" aria-live="polite" className="text-xs text-amber-800 dark:text-amber-300">
              {t("discover:streaming.maxPlatformsHint", { max: MAX_DISCOVER_PLATFORMS })}
            </span>
          )}
        </div>

        {platformsLoading ? (
          <div role="status" aria-live="polite" aria-busy="true" className="flex flex-wrap gap-2">
            <span className="sr-only">{t("discover:streaming.platformsLoading")}</span>
            {Array.from({ length: 6 }).map((_, idx) => (
              <Skeleton key={idx} className="h-8 w-24 rounded-xl" />
            ))}
          </div>
        ) : platformsError ? (
          <div
            role="alert"
            className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3.5 py-2 text-xs text-red-800 dark:text-red-200"
          >
            <span>
              {platformsErrorIsRateLimited
                ? t("common:actions.rateLimited")
                : t("discover:streaming.platformsLoadError", { country: watchRegionName })}
            </span>
            <Button
              type="button"
              variant="secondary"
              size="sm"
              disabled={platformsFetching}
              onClick={onRetryPlatforms}
            >
              {t("common:actions.retry")}
            </Button>
          </div>
        ) : allItems.length === 0 ? (
          <p role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
            {t("discover:streaming.platformsEmpty", { country: watchRegionName })}
          </p>
        ) : (
          <div className="space-y-2">
            <div
              role="group"
              aria-label={t("discover:streaming.platformsGroupAria")}
              className="flex flex-wrap gap-2"
            >
              {visibleItems.map((item) => {
                const isSelected = selectedPlatformSet.has(item.key);
                const isDisabled = !isSelected && maxSelectedReached;
                return (
                  <button
                    key={item.key}
                    type="button"
                    aria-pressed={isSelected}
                    disabled={isDisabled}
                    onClick={() => onTogglePlatform(item.key)}
                    className={`inline-flex max-w-full items-center gap-2 rounded-xl border px-2.5 py-1.5 text-xs font-medium transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                      isSelected
                        ? "border-violet-600 bg-violet-600 text-white cursor-pointer"
                        : isDisabled
                          ? "border-[var(--border-subtle)] bg-[var(--bg-secondary)] text-[var(--text-muted)] opacity-50 cursor-not-allowed"
                          : "border-[var(--border-subtle)] bg-[var(--bg-secondary)] text-[var(--text-main)] hover:border-violet-500/50 cursor-pointer"
                    }`}
                  >
                    <PlatformLogo
                      platform={{ name: item.name, logoUrl: item.logoUrl }}
                      size="sm"
                      decorative
                      className={isSelected ? "border-white/30 bg-white/15 text-white" : undefined}
                    />
                    <span className="truncate">{item.name}</span>
                    {isSelected && <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />}
                  </button>
                );
              })}
            </div>

            {canToggleExpand && (
              <button
                type="button"
                aria-expanded={expanded}
                onClick={() => setExpanded((prev) => !prev)}
                className="inline-flex items-center gap-1 rounded px-1.5 py-1 text-xs font-medium text-violet-700 dark:text-violet-400 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 cursor-pointer"
              >
                {expanded ? (
                  <>
                    <ChevronUp className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>{t("discover:streaming.showFewerPlatforms")}</span>
                  </>
                ) : (
                  <>
                    <ChevronDown className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>{t("discover:streaming.showMorePlatforms", { count: hiddenCount })}</span>
                  </>
                )}
              </button>
            )}
          </div>
        )}
      </div>

      {hasActiveStreaming && (
        <div
          role="status"
          aria-live="polite"
          className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 border-t border-[var(--border-subtle)] pt-3 text-xs text-[var(--text-muted)]"
        >
          <span>
            {t("discover:streaming.activeSummary", { region: watchRegionName, details: summaryDetails })}
          </span>
          <span>{t("common:footer.justWatch")}</span>
        </div>
      )}
    </Card>
  );
}
