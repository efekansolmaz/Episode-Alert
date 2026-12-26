import * as React from "react";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import { Check, CheckCircle2, ChevronDown, ChevronUp, Info, RotateCcw, Search, Tv, X } from "lucide-react";
import { ApiError } from "@episodealert/api-client";
import {
  MAX_USER_STREAMING_SERVICES,
  type DiscoverPlatformDto,
  type Language,
  type RegionDto,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { api, formatCountryName } from "@/lib/utils";
import { useUpdateUserStreamingServices, useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { normalizeDiscoverPlatformKey } from "@/features/discover/discoverUrlState";
import { buildRegionSelectOptions, normalizeCountryCode } from "@/features/shows/showDetailRegionState";
import { PlatformLogo } from "@/components/StreamingPlatform";
import { ErrorBlock } from "@/components/shared";
import { Badge, Button, Card, Input, Select, Skeleton } from "@/components/ui/primitives";

const INITIAL_VISIBLE_PLATFORMS = 18;

interface PlatformDisplayMeta {
  name: string;
  logoUrl: string | null;
}

function compareOrdinal(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

function normalizeCanonicalKeys(keys: readonly string[]): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const raw of keys) {
    const key = normalizeDiscoverPlatformKey(raw);
    if (!key || seen.has(key)) continue;
    seen.add(key);
    result.push(key);
    if (result.length >= MAX_USER_STREAMING_SERVICES) break;
  }
  return result.sort(compareOrdinal);
}

function areKeySetsEqual(a: readonly string[], b: readonly string[]): boolean {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i += 1) {
    if (a[i] !== b[i]) return false;
  }
  return true;
}

export interface StreamingServicesCardProps {
  regions?: readonly RegionDto[];
  regionsLoading?: boolean;
}

export function StreamingServicesCard({ regions, regionsLoading = false }: StreamingServicesCardProps) {
  const { t, i18n } = useTranslation(["settings", "common"]);
  const { user, profile, primaryCountry, isAuthenticated } = useAuth();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;
  const headingId = React.useId();
  const regionSelectId = React.useId();
  const searchInputId = React.useId();

  const defaultRegion = normalizeCountryCode(primaryCountry) ?? "US";
  const [browseRegion, setBrowseRegion] = React.useState(defaultRegion);
  const [userOverrodeRegion, setUserOverrodeRegion] = React.useState(false);

  const [draftKeys, setDraftKeys] = React.useState<string[]>([]);
  const [pendingAdditionRegion, setPendingAdditionRegion] = React.useState<string | null>(null);
  const [mixedRegionError, setMixedRegionError] = React.useState<string | null>(null);
  const [metadataByKey, setMetadataByKey] = React.useState<Map<string, PlatformDisplayMeta>>(() => new Map());
  const [hydratedUserId, setHydratedUserId] = React.useState<string | null>(null);
  const [searchTerm, setSearchTerm] = React.useState("");
  const [expanded, setExpanded] = React.useState(false);
  const [statusMessage, setStatusMessage] = React.useState<string | null>(null);
  const [saveError, setSaveError] = React.useState<string | null>(null);
  const defaultRegionRef = React.useRef(defaultRegion);
  defaultRegionRef.current = defaultRegion;

  const savedQuery = useUserStreamingServices();
  const saveMutation = useUpdateUserStreamingServices();

  const catalogQuery = useQuery({
    queryKey: ["shows", "discover-platforms", browseRegion],
    queryFn: ({ signal }) => api.platforms.discover(browseRegion, signal),
    enabled: isAuthenticated && Boolean(user?.id),
    staleTime: 5 * 60_000,
  });

  // Reset local draft & UI state only when the authenticated user changes (never on primary region updates).
  const activeUserId = user?.id ?? null;
  React.useEffect(() => {
    setHydratedUserId(null);
    setDraftKeys([]);
    setPendingAdditionRegion(null);
    setMixedRegionError(null);
    setMetadataByKey(new Map());
    setSearchTerm("");
    setExpanded(false);
    setStatusMessage(null);
    setSaveError(null);
    setUserOverrodeRegion(false);
    setBrowseRegion(defaultRegionRef.current);
  }, [activeUserId]);

  // Keep browse region aligned with primary country unless user manually browsed another region.
  React.useEffect(() => {
    if (!userOverrodeRegion) {
      setBrowseRegion(defaultRegion);
    }
  }, [defaultRegion, userOverrodeRegion]);

  // Reconcile draft with server data once per user hydration (never overwrite an active failed/unsaved draft).
  const savedItems = React.useMemo(() => savedQuery.data?.items ?? [], [savedQuery.data?.items]);
  const savedKeys = React.useMemo(
    () => normalizeCanonicalKeys(savedItems.map((item) => item.platformKey)),
    [savedItems],
  );

  React.useEffect(() => {
    if (!activeUserId || !savedQuery.isSuccess || hydratedUserId === activeUserId) {
      return;
    }
    const nextMeta = new Map<string, PlatformDisplayMeta>();
    for (const item of savedItems) {
      const key = normalizeDiscoverPlatformKey(item.platformKey) ?? item.platformKey;
      nextMeta.set(key, { name: item.displayName, logoUrl: item.logoPath });
    }
    setDraftKeys(savedKeys);
    setMetadataByKey(nextMeta);
    setHydratedUserId(activeUserId);
  }, [activeUserId, hydratedUserId, savedItems, savedKeys, savedQuery.isSuccess]);

  // Record metadata for discovered regional platforms so chips keep labels/logos across browse-region switches.
  const catalogItems = React.useMemo(() => catalogQuery.data?.items ?? [], [catalogQuery.data?.items]);
  React.useEffect(() => {
    if (catalogItems.length === 0) return;
    setMetadataByKey((prev) => {
      let next: Map<string, PlatformDisplayMeta> | null = null;
      for (const item of catalogItems) {
        const key = normalizeDiscoverPlatformKey(item.key) ?? item.key;
        const existing = prev.get(key);
        if (!existing || existing.name !== item.name || existing.logoUrl !== item.logoUrl) {
          if (!next) next = new Map(prev);
          next.set(key, { name: item.name, logoUrl: item.logoUrl });
        }
      }
      return next ?? prev;
    });
  }, [catalogItems]);

  const worldwideLabel = t("common:badges.worldwide");
  const browseRegionName = formatCountryName(browseRegion, lang, worldwideLabel);
  const regionOptions = React.useMemo(
    () =>
      buildRegionSelectOptions(
        regions,
        [...(profile?.regions.map((r) => r.countryCode) ?? []), defaultRegion],
        browseRegion,
        lang,
        worldwideLabel,
      ).map((option) => ({
        code: option.code,
        label: option.label.replace(/\s*\([A-Z]{2}\)$/, ""),
      })),
    [browseRegion, defaultRegion, lang, profile?.regions, regions, worldwideLabel],
  );

  const catalogByKey = React.useMemo(() => {
    const map = new Map<string, DiscoverPlatformDto>();
    for (const item of catalogItems) {
      const key = normalizeDiscoverPlatformKey(item.key) ?? item.key;
      if (!map.has(key)) map.set(key, item);
    }
    return map;
  }, [catalogItems]);

  const savedKeySet = React.useMemo(() => new Set(savedKeys), [savedKeys]);
  const draftKeySet = React.useMemo(() => new Set(draftKeys), [draftKeys]);
  const isDirty = hydratedUserId === activeUserId && !areKeySetsEqual(draftKeys, savedKeys);
  const maxReached = draftKeys.length >= MAX_USER_STREAMING_SERVICES;
  const hasPendingNewAdditions = React.useMemo(
    () => draftKeys.some((key) => !savedKeySet.has(key)),
    [draftKeys, savedKeySet],
  );
  const activePendingRegion = hasPendingNewAdditions ? pendingAdditionRegion : null;
  const isMixedRegionBlocked = activePendingRegion !== null && activePendingRegion !== browseRegion;
  const pendingRegionName = activePendingRegion
    ? formatCountryName(activePendingRegion, lang, worldwideLabel)
    : "";

  const selectedEntries = React.useMemo(() => {
    const catalogLoaded = catalogQuery.isSuccess && catalogQuery.data.countryCode === browseRegion;
    return draftKeys
      .map((key) => {
        const meta = metadataByKey.get(key);
        const catalogItem = catalogByKey.get(key);
        return {
          key,
          name: catalogItem?.name ?? meta?.name ?? key,
          logoUrl: catalogItem?.logoUrl ?? meta?.logoUrl ?? null,
          isUnavailableInRegion: catalogLoaded && !catalogByKey.has(key),
        };
      })
      .sort((a, b) => {
        const byName = a.name.localeCompare(b.name, lang, { sensitivity: "base" });
        return byName !== 0 ? byName : compareOrdinal(a.key, b.key);
      });
  }, [
    browseRegion,
    catalogByKey,
    catalogQuery.data?.countryCode,
    catalogQuery.isSuccess,
    draftKeys,
    lang,
    metadataByKey,
  ]);

  const outOfRegionCount = React.useMemo(
    () => selectedEntries.filter((entry) => entry.isUnavailableInRegion).length,
    [selectedEntries],
  );

  const filteredCatalogItems = React.useMemo(() => {
    const trimmed = searchTerm.trim().toLocaleLowerCase(lang);
    if (!trimmed) return catalogItems;
    return catalogItems.filter((item) => item.name.toLocaleLowerCase(lang).includes(trimmed));
  }, [catalogItems, lang, searchTerm]);

  const visibleCatalogItems = React.useMemo(() => {
    if (
      expanded ||
      searchTerm.trim().length > 0 ||
      filteredCatalogItems.length <= INITIAL_VISIBLE_PLATFORMS
    ) {
      return filteredCatalogItems;
    }
    return filteredCatalogItems.slice(0, INITIAL_VISIBLE_PLATFORMS);
  }, [expanded, filteredCatalogItems, searchTerm]);

  const hiddenCatalogCount = Math.max(0, filteredCatalogItems.length - visibleCatalogItems.length);
  const canToggleExpand =
    searchTerm.trim().length === 0 &&
    filteredCatalogItems.length > INITIAL_VISIBLE_PLATFORMS &&
    (expanded || hiddenCatalogCount > 0);

  const handleTogglePlatform = (item: DiscoverPlatformDto) => {
    const key = normalizeDiscoverPlatformKey(item.key);
    if (!key) return;
    setStatusMessage(null);
    setSaveError(null);

    if (draftKeySet.has(key)) {
      const nextDraft = draftKeys.filter((k) => k !== key);
      setDraftKeys(nextDraft);
      if (!nextDraft.some((k) => !savedKeySet.has(k))) {
        setPendingAdditionRegion(null);
        setMixedRegionError(null);
      }
      return;
    }

    if (draftKeys.length >= MAX_USER_STREAMING_SERVICES) {
      return;
    }

    const isNewAddition = !savedKeySet.has(key);
    if (isNewAddition && activePendingRegion !== null && activePendingRegion !== browseRegion) {
      setMixedRegionError(
        t("settings:streamingServices.mixedRegionBlocked", {
          name: item.name,
          currentRegion: browseRegionName,
          pendingRegion: pendingRegionName,
        }),
      );
      return;
    }

    setMixedRegionError(null);
    setMetadataByKey((prev) => {
      const next = new Map(prev);
      next.set(key, { name: item.name, logoUrl: item.logoUrl });
      return next;
    });
    setDraftKeys((prev) => [...prev, key].sort(compareOrdinal));
    if (isNewAddition && activePendingRegion === null) {
      setPendingAdditionRegion(browseRegion);
    }
  };

  const handleRemoveKey = (key: string) => {
    setStatusMessage(null);
    setSaveError(null);
    const nextDraft = draftKeys.filter((k) => k !== key);
    setDraftKeys(nextDraft);
    if (!nextDraft.some((k) => !savedKeySet.has(k))) {
      setPendingAdditionRegion(null);
      setMixedRegionError(null);
    }
  };

  const handleReset = () => {
    const nextMeta = new Map<string, PlatformDisplayMeta>();
    for (const item of savedItems) {
      const key = normalizeDiscoverPlatformKey(item.platformKey) ?? item.platformKey;
      nextMeta.set(key, { name: item.displayName, logoUrl: item.logoPath });
    }
    setDraftKeys(savedKeys);
    setPendingAdditionRegion(null);
    setMixedRegionError(null);
    setMetadataByKey((prev) => {
      const merged = new Map(prev);
      for (const [k, v] of nextMeta.entries()) merged.set(k, v);
      return merged;
    });
    setStatusMessage(null);
    setSaveError(null);
  };

  const handleSave = async () => {
    if (saveMutation.isPending || !isDirty) return;
    setStatusMessage(null);
    setSaveError(null);
    setMixedRegionError(null);
    const effectiveCountryCode =
      activePendingRegion && activePendingRegion !== defaultRegion ? activePendingRegion : undefined;
    try {
      const { updated } = await saveMutation.mutateAsync({
        platformKeys: draftKeys,
        countryCode: effectiveCountryCode,
      });
      const updatedKeys = normalizeCanonicalKeys(updated.items.map((i) => i.platformKey));
      const nextMeta = new Map<string, PlatformDisplayMeta>();
      for (const item of updated.items) {
        const key = normalizeDiscoverPlatformKey(item.platformKey) ?? item.platformKey;
        nextMeta.set(key, { name: item.displayName, logoUrl: item.logoPath });
      }
      setDraftKeys(updatedKeys);
      setPendingAdditionRegion(null);
      setMixedRegionError(null);
      setMetadataByKey((prev) => {
        const merged = new Map(prev);
        for (const [k, v] of nextMeta.entries()) merged.set(k, v);
        return merged;
      });
      setStatusMessage(t("settings:streamingServices.savedToast"));
    } catch (err) {
      const detail = err instanceof ApiError && err.status === 429 ? t("common:actions.rateLimited") : null;
      setSaveError(
        detail ??
          (err instanceof ApiError && err.message ? err.message : t("settings:streamingServices.saveError")),
      );
    }
  };

  const isCatalogFallback = catalogQuery.data?.source === "catalog";
  const tmdbStatus = catalogQuery.data?.providers.find((p) => p.provider === "tmdb")?.status;

  return (
    <Card id="streaming-services" role="region" aria-labelledby={headingId} className="p-6 space-y-5 min-w-0">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0 space-y-1">
          <div className="flex items-center gap-2">
            <Tv className="h-5 w-5 shrink-0 text-violet-700 dark:text-violet-400" aria-hidden="true" />
            <h2 id={headingId} className="text-base font-bold">
              {t("settings:streamingServices.title")}
            </h2>
          </div>
          <p className="text-xs text-[var(--text-muted)]">{t("settings:streamingServices.subtitle")}</p>
        </div>

        <Badge
          variant={maxReached ? "warning" : "cyan"}
          aria-label={t("settings:streamingServices.countBadgeAria", {
            count: draftKeys.length,
            max: MAX_USER_STREAMING_SERVICES,
          })}
        >
          {t("settings:streamingServices.countBadge", {
            count: draftKeys.length,
            max: MAX_USER_STREAMING_SERVICES,
          })}
        </Badge>
      </div>

      {statusMessage && (
        <div
          role="status"
          aria-live="polite"
          className="flex items-center gap-2 rounded-xl border border-emerald-500/40 bg-emerald-500/10 px-3.5 py-2.5 text-xs font-medium text-emerald-800 dark:text-emerald-300"
        >
          <CheckCircle2 className="h-4 w-4 shrink-0" aria-hidden="true" />
          <span>{statusMessage}</span>
        </div>
      )}

      {saveError && (
        <div
          role="alert"
          className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3.5 py-2.5 text-xs text-red-800 dark:text-red-300"
        >
          <span>{saveError}</span>
          <Button
            type="button"
            variant="secondary"
            size="sm"
            disabled={saveMutation.isPending}
            onClick={() => void handleSave()}
          >
            {t("common:actions.retry")}
          </Button>
        </div>
      )}

      {savedQuery.isLoading ? (
        <div role="status" aria-live="polite" aria-busy="true" className="space-y-3">
          <span className="sr-only">{t("settings:streamingServices.loading")}</span>
          <div className="flex flex-wrap gap-2">
            <Skeleton className="h-8 w-24 rounded-xl" />
            <Skeleton className="h-8 w-28 rounded-xl" />
            <Skeleton className="h-8 w-20 rounded-xl" />
          </div>
          <Skeleton className="h-24 w-full rounded-xl" />
        </div>
      ) : savedQuery.isError ? (
        <ErrorBlock
          message={t("settings:streamingServices.loadError")}
          onRetry={() => void savedQuery.refetch()}
        />
      ) : (
        <div className="space-y-5">
          {/* Selected / saved services */}
          <div className="space-y-2.5">
            <h3 className="text-xs font-semibold uppercase tracking-wide text-[var(--text-muted)]">
              {t("settings:streamingServices.selectedHeading")}
            </h3>

            {selectedEntries.length === 0 ? (
              <p className="rounded-xl border border-dashed border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3.5 py-3 text-xs text-[var(--text-muted)]">
                {t("settings:streamingServices.emptySaved")}
              </p>
            ) : (
              <ul className="flex flex-wrap gap-2">
                {selectedEntries.map((entry) => (
                  <li key={entry.key} className="max-w-full">
                    <span className="inline-flex max-w-full items-center gap-2 rounded-xl border border-violet-500/50! bg-violet-500/10 px-2.5 py-1.5 text-xs font-medium text-[var(--text-main)]">
                      <PlatformLogo
                        platform={{ name: entry.name, logoUrl: entry.logoUrl }}
                        size="sm"
                        decorative
                      />
                      <span className="truncate">{entry.name}</span>
                      {entry.isUnavailableInRegion && (
                        <Badge variant="warning" className="shrink-0 text-[10px]">
                          {t("settings:streamingServices.unavailableBadge", { country: browseRegionName })}
                        </Badge>
                      )}
                      <button
                        type="button"
                        aria-label={t("settings:streamingServices.removeAria", { name: entry.name })}
                        onClick={() => handleRemoveKey(entry.key)}
                        className="inline-flex h-5 w-5 shrink-0 items-center justify-center rounded-md text-[var(--text-muted)] transition-colors hover:bg-red-500/15 hover:text-red-700 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:hover:text-red-300 cursor-pointer"
                      >
                        <X className="h-3.5 w-3.5" aria-hidden="true" />
                      </button>
                    </span>
                  </li>
                ))}
              </ul>
            )}

            {outOfRegionCount > 0 && (
              <div
                role="note"
                className="flex items-start gap-2 rounded-xl border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
              >
                <Info
                  className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
                  aria-hidden="true"
                />
                <span>
                  {t("settings:streamingServices.outOfRegionNotice", {
                    count: outOfRegionCount,
                    country: browseRegionName,
                  })}
                </span>
              </div>
            )}

            {maxReached && (
              <p
                role="status"
                aria-live="polite"
                className="text-xs font-medium text-amber-800 dark:text-amber-300"
              >
                {t("settings:streamingServices.maxReached", { max: MAX_USER_STREAMING_SERVICES })}
              </p>
            )}
          </div>

          {/* Regional catalog picker */}
          <div className="space-y-3 border-t border-[var(--border-subtle)] pt-4">
            <div className="flex flex-col gap-3 sm:flex-row sm:items-end sm:justify-between">
              <div className="min-w-0 flex-1 sm:max-w-xs">
                <label
                  htmlFor={regionSelectId}
                  className="block text-xs font-medium text-[var(--text-muted)]"
                >
                  {t("settings:streamingServices.browseRegionLabel")}
                </label>
                <Select
                  id={regionSelectId}
                  aria-busy={regionsLoading}
                  disabled={regionsLoading}
                  value={browseRegion}
                  onChange={(e) => {
                    const next = normalizeCountryCode(e.target.value);
                    if (!next) return;
                    setUserOverrodeRegion(next !== defaultRegion);
                    setBrowseRegion(next);
                    setMixedRegionError(null);
                    setExpanded(false);
                  }}
                  className="mt-1 w-full text-xs"
                >
                  {regionOptions.map((option) => (
                    <option key={option.code} value={option.code}>
                      {option.label}
                    </option>
                  ))}
                </Select>
              </div>

              <div className="relative min-w-0 flex-1 sm:max-w-sm">
                <label htmlFor={searchInputId} className="sr-only">
                  {t("settings:streamingServices.searchPlaceholder")}
                </label>
                <Search
                  className="pointer-events-none absolute top-2.5 left-3 h-4 w-4 text-[var(--text-muted)]"
                  aria-hidden="true"
                />
                <Input
                  id={searchInputId}
                  type="search"
                  value={searchTerm}
                  onChange={(e) => setSearchTerm(e.target.value)}
                  placeholder={t("settings:streamingServices.searchPlaceholder")}
                  className="pl-9 pr-10 text-xs"
                />
                {searchTerm && (
                  <button
                    type="button"
                    aria-label={t("settings:streamingServices.searchClear")}
                    onClick={() => setSearchTerm("")}
                    className="absolute top-1/2 right-2 inline-flex h-6 w-6 -translate-y-1/2 items-center justify-center rounded text-[var(--text-muted)] hover:text-[var(--text-main)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 cursor-pointer"
                  >
                    <X className="h-3.5 w-3.5" aria-hidden="true" />
                  </button>
                )}
              </div>
            </div>

            {isMixedRegionBlocked && (
              <div
                role="note"
                className="flex items-start gap-2 rounded-xl border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
              >
                <Info
                  className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
                  aria-hidden="true"
                />
                <span>
                  {t("settings:streamingServices.mixedRegionNotice", {
                    pendingRegion: pendingRegionName,
                    currentRegion: browseRegionName,
                  })}
                </span>
              </div>
            )}

            {mixedRegionError && (
              <div
                role="alert"
                className="flex items-start gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs text-red-800 dark:text-red-300"
              >
                <Info className="mt-0.5 h-4 w-4 shrink-0 text-red-700 dark:text-red-400" aria-hidden="true" />
                <span>{mixedRegionError}</span>
              </div>
            )}

            {isCatalogFallback && (
              <div
                role="note"
                className="flex items-start gap-2 rounded-xl border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
              >
                <Info
                  className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
                  aria-hidden="true"
                />
                <span>
                  {tmdbStatus === "not_configured"
                    ? t("settings:streamingServices.catalogFallbackNotConfigured")
                    : t("settings:streamingServices.catalogFallbackUnavailable")}
                </span>
              </div>
            )}

            <div className="space-y-2">
              <p className="text-xs font-medium text-[var(--text-muted)]">
                {t("settings:streamingServices.catalogLabel", { country: browseRegionName })}
              </p>

              {catalogQuery.isLoading ? (
                <div role="status" aria-live="polite" aria-busy="true" className="flex flex-wrap gap-2">
                  <span className="sr-only">{t("settings:streamingServices.catalogLoading")}</span>
                  {Array.from({ length: 6 }).map((_, idx) => (
                    <Skeleton key={idx} className="h-8 w-24 rounded-xl" />
                  ))}
                </div>
              ) : catalogQuery.isError ? (
                <ErrorBlock
                  message={
                    catalogQuery.error instanceof ApiError && catalogQuery.error.status === 429
                      ? t("common:actions.rateLimited")
                      : t("settings:streamingServices.catalogLoadError", { country: browseRegionName })
                  }
                  onRetry={() => void catalogQuery.refetch()}
                />
              ) : catalogItems.length === 0 ? (
                <p role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
                  {t("settings:streamingServices.catalogEmpty", { country: browseRegionName })}
                </p>
              ) : filteredCatalogItems.length === 0 ? (
                <p role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
                  {t("settings:streamingServices.noSearchMatches", { query: searchTerm.trim() })}
                </p>
              ) : (
                <div className="space-y-2">
                  <div
                    role="group"
                    aria-label={t("settings:streamingServices.catalogGroupAria", {
                      country: browseRegionName,
                    })}
                    className="flex flex-wrap gap-2"
                  >
                    {visibleCatalogItems.map((item) => {
                      const canonicalKey = normalizeDiscoverPlatformKey(item.key) ?? item.key;
                      const isSelected = draftKeySet.has(canonicalKey);
                      const isNewAddition = !savedKeySet.has(canonicalKey);
                      const isDisabled = !isSelected && maxReached;
                      const isBlockedByRegion = !isSelected && isNewAddition && isMixedRegionBlocked;
                      return (
                        <button
                          key={canonicalKey}
                          type="button"
                          aria-pressed={isSelected}
                          disabled={isDisabled}
                          aria-disabled={isBlockedByRegion || undefined}
                          onClick={() => handleTogglePlatform(item)}
                          className={`inline-flex max-w-full items-center gap-2 rounded-xl border px-2.5 py-1.5 text-xs font-medium transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                            isSelected
                              ? "border-violet-600! bg-violet-600 text-white dark:border-violet-400! cursor-pointer"
                              : isDisabled || isBlockedByRegion
                                ? "border-[var(--border-subtle)] bg-[var(--bg-secondary)] text-[var(--text-muted)] opacity-55 cursor-not-allowed"
                                : "border-[var(--border-subtle)] bg-[var(--bg-secondary)] text-[var(--text-main)] hover:border-violet-500/60! cursor-pointer"
                          }`}
                        >
                          <PlatformLogo
                            platform={{ name: item.name, logoUrl: item.logoUrl }}
                            size="sm"
                            decorative
                            className={isSelected ? "border-white/30! bg-white/15 text-white" : undefined}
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
                      className="inline-flex items-center gap-1 rounded px-1.5 py-1 text-xs font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-400 cursor-pointer"
                    >
                      {expanded ? (
                        <>
                          <ChevronUp className="h-3.5 w-3.5" aria-hidden="true" />
                          <span>{t("settings:streamingServices.showFewer")}</span>
                        </>
                      ) : (
                        <>
                          <ChevronDown className="h-3.5 w-3.5" aria-hidden="true" />
                          <span>
                            {t("settings:streamingServices.showMore", { count: hiddenCatalogCount })}
                          </span>
                        </>
                      )}
                    </button>
                  )}
                </div>
              )}
            </div>
          </div>

          {/* Explicit Save / Reset actions */}
          <div className="flex flex-wrap items-center justify-between gap-3 border-t border-[var(--border-subtle)] pt-4">
            <div className="flex flex-wrap items-center gap-2">
              <Button
                type="button"
                size="sm"
                disabled={!isDirty || saveMutation.isPending}
                onClick={() => void handleSave()}
              >
                {saveMutation.isPending
                  ? t("settings:streamingServices.savingButton")
                  : t("settings:streamingServices.saveButton")}
              </Button>
              {isDirty && (
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  disabled={saveMutation.isPending}
                  onClick={handleReset}
                >
                  <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                  <span>{t("settings:streamingServices.resetButton")}</span>
                </Button>
              )}
            </div>

            {isDirty && (
              <span role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
                {t("settings:streamingServices.unsavedChanges")}
              </span>
            )}
          </div>
        </div>
      )}
    </Card>
  );
}
