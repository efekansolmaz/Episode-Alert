import * as React from "react";
import { Link, useNavigate } from "react-router";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Bell,
  BellRing,
  Check,
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  Compass,
  Globe2,
  Info,
  RotateCcw,
  Search,
  Sparkles,
  Tv,
  X,
} from "lucide-react";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import {
  MAX_USER_STREAMING_SERVICES,
  type DiscoverPlatformDto,
  type Language,
  type ShowSummaryDto,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { useQuickFollow } from "@/hooks/useQuickFollow";
import { useUpdateUserStreamingServices, useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { normalizeDiscoverPlatformKey } from "@/features/discover/discoverUrlState";
import { normalizeCountryCode } from "@/features/shows/showDetailRegionState";
import { api, formatCountryName, getSupportedTimeZones } from "@/lib/utils";
import { Badge, Button, buttonVariants, Card, Input, Select, Skeleton } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock, PosterGridSkeleton, ShowPosterCard } from "@/components/shared";
import { PlatformLogo } from "@/components/StreamingPlatform";

const INITIAL_VISIBLE_PLATFORMS = 10;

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

export function OnboardingNextStepsBanner({
  followedShowTitle,
  hasSavedServices = false,
  onDismiss,
}: {
  followedShowTitle?: string | null;
  hasSavedServices?: boolean;
  onDismiss: () => void;
}) {
  const { t } = useTranslation(["dashboard", "common"]);

  return (
    <section
      aria-labelledby="onboarding-next-steps-heading"
      className="rounded-2xl border border-emerald-500/35 bg-emerald-500/10 p-5"
    >
      <div className="flex flex-col gap-4 sm:flex-row sm:items-center sm:justify-between">
        <div className="flex items-start gap-3">
          <BellRing
            className="mt-0.5 h-5 w-5 shrink-0 text-emerald-800 dark:text-emerald-400"
            aria-hidden="true"
          />
          <div className="space-y-1">
            <h2 id="onboarding-next-steps-heading" className="text-base font-bold text-[var(--text-main)]">
              {followedShowTitle
                ? t("dashboard:onboarding.nextStepsTitleWithShow", { title: followedShowTitle })
                : t("dashboard:onboarding.nextStepsTitle")}
            </h2>
            <p className="text-xs text-[var(--text-muted)]">
              {t("dashboard:onboarding.nextStepsDescription")}
            </p>
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-2 shrink-0">
          <Link to="/notifications?tab=rules" className={buttonVariants({ size: "sm" })}>
            <Bell className="h-3.5 w-3.5" aria-hidden="true" />
            <span>{t("dashboard:onboarding.configureRemindersCta")}</span>
          </Link>
          <Link
            to="/settings#notification-preferences"
            className={buttonVariants({ variant: "secondary", size: "sm" })}
          >
            <span>{t("dashboard:onboarding.enablePushCta")}</span>
          </Link>
          {!hasSavedServices && (
            <Link
              to="/settings#streaming-services"
              className={buttonVariants({ variant: "outline", size: "sm" })}
            >
              <Tv className="h-3.5 w-3.5" aria-hidden="true" />
              <span>{t("dashboard:onboarding.manageStreamingCta")}</span>
            </Link>
          )}
          <Button
            type="button"
            variant="ghost"
            size="icon"
            aria-label={t("common:actions.close")}
            onClick={onDismiss}
          >
            <X className="h-4 w-4" aria-hidden="true" />
          </Button>
        </div>
      </div>
    </section>
  );
}

export function DashboardOnboarding({
  onDismiss,
  onComplete,
  onShowFollowed,
  onShowUnfollowed,
  followedCount,
}: {
  onDismiss: () => void;
  onComplete: () => void;
  onShowFollowed: (show: ShowSummaryDto) => void;
  onShowUnfollowed?: (show: ShowSummaryDto) => void;
  followedCount: number;
}) {
  const { t, i18n } = useTranslation(["dashboard", "discover", "common"]);
  const { user, profile, preferences, primaryCountry, isAuthenticated, getActiveUserId, refreshProfile } =
    useAuth();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const streamingHeadingId = React.useId();
  const streamingSearchInputId = React.useId();

  const [selectedCountry, setSelectedCountry] = React.useState(primaryCountry);
  const [selectedTimeZone, setSelectedTimeZone] = React.useState(preferences.timeZone);
  const [regionSaved, setRegionSaved] = React.useState(false);
  const [regionError, setRegionError] = React.useState<string | null>(null);

  const [draftKeys, setDraftKeys] = React.useState<string[]>([]);
  const [metadataByKey, setMetadataByKey] = React.useState<Map<string, PlatformDisplayMeta>>(() => new Map());
  const [hydratedUserId, setHydratedUserId] = React.useState<string | null>(null);
  const [searchTerm, setSearchTerm] = React.useState("");
  const [expanded, setExpanded] = React.useState(false);
  const [streamingStepSkipped, setStreamingStepSkipped] = React.useState(false);
  const [streamingStatus, setStreamingStatus] = React.useState<string | null>(null);
  const [streamingSaveError, setStreamingSaveError] = React.useState<string | null>(null);
  const [regionClearedNotice, setRegionClearedNotice] = React.useState<string | null>(null);
  const saveRequestSeqRef = React.useRef(0);
  const activeSaveTokenRef = React.useRef<number | null>(null);
  const [activeSaveToken, setActiveSaveToken] = React.useState<number | null>(null);
  const isSavingServices = activeSaveToken !== null;

  const activeUserId = user?.id ?? null;
  const normalizedPrimaryCountry = normalizeCountryCode(primaryCountry) ?? "US";
  const effectiveRegion = normalizeCountryCode(selectedCountry) ?? "US";
  const worldwideLabel = t("common:badges.worldwide");
  const effectiveRegionName = formatCountryName(effectiveRegion, lang, worldwideLabel);

  const hasManualCountryDraftRef = React.useRef(false);
  const prevPrimaryCountryRef = React.useRef(normalizedPrimaryCountry);
  const prevEffectiveRegionRef = React.useRef(effectiveRegion);
  const prevUserIdForRegionRef = React.useRef<string | null>(activeUserId);
  const draftKeysRef = React.useRef<string[]>(draftKeys);
  const savedKeySetRef = React.useRef<Set<string>>(new Set());
  draftKeysRef.current = draftKeys;

  const reconcileRegionTransition = React.useCallback(
    (previousRegion: string, nextRegion: string) => {
      prevEffectiveRegionRef.current = nextRegion;
      const unsavedAdditions = draftKeysRef.current.filter((key) => !savedKeySetRef.current.has(key));
      const prevRegionName = formatCountryName(previousRegion, lang, worldwideLabel);
      const nextRegionName = formatCountryName(nextRegion, lang, worldwideLabel);
      setSearchTerm("");
      setExpanded(false);
      setStreamingSaveError(null);
      setStreamingStatus(null);
      if (unsavedAdditions.length > 0) {
        setDraftKeys((prev) => prev.filter((key) => savedKeySetRef.current.has(key)));
        setRegionClearedNotice(
          t("dashboard:onboarding.streamingRegionChangedCleared", {
            previousRegion: prevRegionName,
            newRegion: nextRegionName,
          }),
        );
      } else {
        setRegionClearedNotice(null);
      }
    },
    [lang, t, worldwideLabel],
  );

  React.useEffect(() => {
    if (prevUserIdForRegionRef.current !== activeUserId) {
      prevUserIdForRegionRef.current = activeUserId;
      hasManualCountryDraftRef.current = false;
      prevPrimaryCountryRef.current = normalizedPrimaryCountry;
      prevEffectiveRegionRef.current = normalizedPrimaryCountry;
      setSelectedCountry(primaryCountry);
      return;
    }
    if (prevPrimaryCountryRef.current === normalizedPrimaryCountry) {
      return;
    }
    if (activeSaveTokenRef.current !== null) {
      return;
    }
    prevPrimaryCountryRef.current = normalizedPrimaryCountry;
    if (hasManualCountryDraftRef.current) {
      return;
    }
    setSelectedCountry(primaryCountry);
    if (normalizedPrimaryCountry !== prevEffectiveRegionRef.current) {
      reconcileRegionTransition(prevEffectiveRegionRef.current, normalizedPrimaryCountry);
    }
  }, [activeUserId, isSavingServices, normalizedPrimaryCountry, primaryCountry, reconcileRegionTransition]);

  React.useEffect(() => {
    setSelectedTimeZone(preferences.timeZone);
  }, [preferences.timeZone]);

  React.useEffect(() => {
    setHydratedUserId(null);
    setDraftKeys([]);
    setMetadataByKey(new Map());
    setSearchTerm("");
    setExpanded(false);
    setStreamingStepSkipped(false);
    setStreamingStatus(null);
    setStreamingSaveError(null);
    setRegionClearedNotice(null);
    activeSaveTokenRef.current = null;
    setActiveSaveToken(null);
  }, [activeUserId]);

  const { toggleFollow, openShow, isFollowPending, isImportingShow } = useQuickFollow({
    onFollowSuccess: (show) => {
      onShowFollowed(show);
    },
    onUnfollowSuccess: (show) => {
      onShowUnfollowed?.(show);
    },
  });

  const regionsQuery = useQuery({
    queryKey: ["regions"],
    queryFn: () => api.regions.list(),
    staleTime: 300_000,
  });

  const savedQuery = useUserStreamingServices();
  const saveServicesMutation = useUpdateUserStreamingServices();

  const catalogQuery = useQuery({
    queryKey: ["shows", "discover-platforms", effectiveRegion],
    queryFn: ({ signal }) => api.platforms.discover(effectiveRegion, signal),
    enabled: isAuthenticated && Boolean(activeUserId) && !streamingStepSkipped,
    staleTime: 5 * 60_000,
  });

  const starterTvQuery = useQuery({
    queryKey: ["shows", "popular", "onboarding-tv"],
    queryFn: () => api.shows.popular({ type: "tv", sort: "popular", page: 1 }),
  });

  const starterAnimeQuery = useQuery({
    queryKey: ["shows", "popular", "onboarding-anime"],
    queryFn: () => api.shows.popular({ type: "anime", sort: "popular", page: 1 }),
  });

  const savedItems = React.useMemo(() => savedQuery.data?.items ?? [], [savedQuery.data?.items]);
  const savedKeys = React.useMemo(
    () => normalizeCanonicalKeys(savedItems.map((item) => item.platformKey)),
    [savedItems],
  );
  const savedKeySet = React.useMemo(() => new Set(savedKeys), [savedKeys]);
  savedKeySetRef.current = savedKeySet;
  const draftKeySet = React.useMemo(() => new Set(draftKeys), [draftKeys]);

  // Hydrate saved services once per user session without overwriting active unsaved drafts.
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

  const catalogByKey = React.useMemo(() => {
    const map = new Map<string, DiscoverPlatformDto>();
    for (const item of catalogItems) {
      const key = normalizeDiscoverPlatformKey(item.key) ?? item.key;
      if (!map.has(key)) map.set(key, item);
    }
    return map;
  }, [catalogItems]);

  const isStreamingDirty =
    savedQuery.isSuccess && hydratedUserId === activeUserId && !areKeySetsEqual(draftKeys, savedKeys);
  const maxReached = draftKeys.length >= MAX_USER_STREAMING_SERVICES;

  const selectedEntries = React.useMemo(() => {
    const catalogLoaded = catalogQuery.isSuccess && catalogQuery.data.countryCode === effectiveRegion;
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
    catalogByKey,
    catalogQuery.data?.countryCode,
    catalogQuery.isSuccess,
    draftKeys,
    effectiveRegion,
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

  const timeZones = React.useMemo(
    () => getSupportedTimeZones(selectedTimeZone || preferences.timeZone),
    [preferences.timeZone, selectedTimeZone],
  );

  const handleCountryChange = (nextCountry: string) => {
    if (activeSaveTokenRef.current !== null) return;
    const nextNormalized = normalizeCountryCode(nextCountry) ?? "US";
    hasManualCountryDraftRef.current = nextNormalized !== normalizedPrimaryCountry;
    setSelectedCountry(nextCountry);
    setRegionSaved(false);

    if (nextNormalized !== prevEffectiveRegionRef.current) {
      reconcileRegionTransition(prevEffectiveRegionRef.current, nextNormalized);
    }
  };

  const handleTogglePlatform = (item: DiscoverPlatformDto) => {
    if (activeSaveTokenRef.current !== null) return;
    const key = normalizeDiscoverPlatformKey(item.key);
    if (!key) return;
    setStreamingStatus(null);
    setStreamingSaveError(null);
    setRegionClearedNotice(null);

    if (draftKeySet.has(key)) {
      setDraftKeys((prev) => prev.filter((k) => k !== key));
      return;
    }

    if (draftKeys.length >= MAX_USER_STREAMING_SERVICES) {
      return;
    }

    setMetadataByKey((prev) => {
      const next = new Map(prev);
      next.set(key, { name: item.name, logoUrl: item.logoUrl });
      return next;
    });
    setDraftKeys((prev) => [...prev, key].sort(compareOrdinal));
  };

  const handleRemoveKey = (key: string) => {
    if (activeSaveTokenRef.current !== null) return;
    setStreamingStatus(null);
    setStreamingSaveError(null);
    setDraftKeys((prev) => prev.filter((k) => k !== key));
  };

  const handleResetStreaming = () => {
    if (activeSaveTokenRef.current !== null) return;
    const nextMeta = new Map<string, PlatformDisplayMeta>();
    for (const item of savedItems) {
      const key = normalizeDiscoverPlatformKey(item.platformKey) ?? item.platformKey;
      nextMeta.set(key, { name: item.displayName, logoUrl: item.logoPath });
    }
    setDraftKeys(savedKeys);
    setMetadataByKey((prev) => {
      const merged = new Map(prev);
      for (const [k, v] of nextMeta.entries()) merged.set(k, v);
      return merged;
    });
    setStreamingStatus(null);
    setStreamingSaveError(null);
    setRegionClearedNotice(null);
  };

  const handleSkipStreamingStep = () => {
    if (activeSaveTokenRef.current !== null) return;
    handleResetStreaming();
    setSearchTerm("");
    setExpanded(false);
    setStreamingStepSkipped(true);
  };

  const handleSaveServices = async () => {
    if (!isStreamingDirty || activeSaveTokenRef.current !== null) return;
    const initiatingUserId = activeUserId;
    const token = saveRequestSeqRef.current + 1;
    saveRequestSeqRef.current = token;
    activeSaveTokenRef.current = token;
    setActiveSaveToken(token);
    setStreamingStatus(null);
    setStreamingSaveError(null);
    setRegionClearedNotice(null);

    try {
      const { updated, targetUserId } = await saveServicesMutation.mutateAsync({
        platformKeys: draftKeys,
        countryCode: effectiveRegion,
      });
      if (
        activeSaveTokenRef.current !== token ||
        !initiatingUserId ||
        targetUserId !== initiatingUserId ||
        getActiveUserId() !== initiatingUserId
      ) {
        return;
      }
      const updatedKeys = normalizeCanonicalKeys(updated.items.map((item) => item.platformKey));
      const nextMeta = new Map<string, PlatformDisplayMeta>();
      for (const item of updated.items) {
        const key = normalizeDiscoverPlatformKey(item.platformKey) ?? item.platformKey;
        nextMeta.set(key, { name: item.displayName, logoUrl: item.logoPath });
      }
      setDraftKeys(updatedKeys);
      setMetadataByKey((prev) => {
        const merged = new Map(prev);
        for (const [k, v] of nextMeta.entries()) merged.set(k, v);
        return merged;
      });
      setStreamingStatus(t("dashboard:onboarding.streamingSaved"));
    } catch (err) {
      if (activeSaveTokenRef.current !== token || getActiveUserId() !== initiatingUserId) {
        return;
      }
      const detail = err instanceof ApiError && err.status === 429 ? t("common:actions.rateLimited") : null;
      setStreamingSaveError(
        detail ??
          (err instanceof ApiError && err.message
            ? err.message
            : t("dashboard:onboarding.streamingSaveError")),
      );
    } finally {
      if (activeSaveTokenRef.current === token) {
        activeSaveTokenRef.current = null;
        setActiveSaveToken((prev) => (prev === token ? null : prev));
      }
    }
  };

  const saveRegionMutation = useMutation({
    mutationFn: async () => {
      const additional =
        profile?.regions
          .filter((r) => !r.isPrimary && r.countryCode !== selectedCountry)
          .map((r) => r.countryCode) ?? [];
      await api.users.updateRegions({
        primary: selectedCountry,
        additional,
      });
      await api.users.updatePreferences({
        ...preferences,
        defaultCountryCode: selectedCountry,
        timeZone: selectedTimeZone,
      });
    },
    onSuccess: async () => {
      hasManualCountryDraftRef.current = false;
      setRegionError(null);
      setRegionSaved(true);
      await refreshProfile();
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["shows"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
      ]);
      toast.success(t("dashboard:onboarding.regionSaved"));
    },
    onError: (err) => {
      setRegionSaved(false);
      const serverMsg = err instanceof ApiError ? (err.detail ?? err.title) : undefined;
      const msg = serverMsg || t("dashboard:onboarding.regionSaveError");
      setRegionError(msg);
      toast.error(msg);
    },
  });

  const starterShows = React.useMemo(() => {
    const tv = (starterTvQuery.data?.items ?? []).slice(0, 4);
    const anime = (starterAnimeQuery.data?.items ?? []).slice(0, 4);
    const seen = new Set<string>();
    const combined: ShowSummaryDto[] = [];
    for (const item of [...tv, ...anime]) {
      if (seen.has(item.sourceKey)) continue;
      seen.add(item.sourceKey);
      combined.push(item);
    }
    return combined;
  }, [starterAnimeQuery.data?.items, starterTvQuery.data?.items]);

  const regionOptions = React.useMemo(() => {
    const base = regionsQuery.data ?? [];
    if (base.some((r) => r.code === selectedCountry)) {
      return base;
    }
    return [{ code: selectedCountry, name: selectedCountry }, ...base];
  }, [regionsQuery.data, selectedCountry]);

  const starterLoading = starterTvQuery.isLoading || starterAnimeQuery.isLoading;
  const starterError = starterTvQuery.isError && starterAnimeQuery.isError;
  const isCatalogFallback = catalogQuery.data?.source === "catalog";
  const tmdbStatus = catalogQuery.data?.providers.find((p) => p.provider === "tmdb")?.status;

  const handleOpenStarterShow = React.useCallback(
    (show: ShowSummaryDto) => {
      void openShow(show, (path) => void navigate(path));
    },
    [navigate, openShow],
  );

  return (
    <section
      aria-labelledby="dashboard-onboarding-heading"
      className="space-y-6 rounded-3xl border border-violet-500/30 bg-[var(--bg-secondary)] p-4 sm:p-8 min-w-0"
    >
      <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
        <div className="space-y-1 min-w-0">
          <div className="inline-flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-violet-700 dark:text-violet-300">
            <Sparkles className="h-3.5 w-3.5" aria-hidden="true" />
            <span>{t("dashboard:onboarding.eyebrow")}</span>
          </div>
          <h2 id="dashboard-onboarding-heading" className="text-xl font-bold tracking-tight sm:text-2xl">
            {t("dashboard:onboarding.title")}
          </h2>
          <p className="max-w-2xl text-sm text-[var(--text-muted)]">{t("dashboard:onboarding.subtitle")}</p>
        </div>
        <Button type="button" variant="ghost" size="sm" onClick={onDismiss} className="shrink-0 self-start">
          {t("dashboard:onboarding.dismiss")}
        </Button>
      </div>

      {/* Step 1: Confirm primary country & timezone */}
      <Card className="space-y-4 p-4 sm:p-5 min-w-0">
        <div className="flex items-start gap-2.5">
          <Globe2 className="mt-0.5 h-5 w-5 shrink-0 text-cyan-800 dark:text-cyan-400" aria-hidden="true" />
          <div className="min-w-0">
            <h3 className="text-sm font-bold">{t("dashboard:onboarding.regionStepTitle")}</h3>
            <p className="text-xs text-[var(--text-muted)]">
              {t("dashboard:onboarding.regionStepDescription")}
            </p>
          </div>
        </div>

        {regionError && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {regionError}
          </div>
        )}
        {regionSaved && (
          <div
            role="status"
            className="flex items-center gap-2 rounded-lg border border-emerald-500/40 bg-emerald-500/10 p-3 text-xs text-emerald-800 dark:text-emerald-300"
          >
            <CheckCircle2 className="h-4 w-4 shrink-0" aria-hidden="true" />
            <span>{t("dashboard:onboarding.regionSaved")}</span>
          </div>
        )}

        <div className="flex flex-col gap-3 sm:flex-row sm:items-end">
          <div className="flex-1 min-w-0">
            <label
              htmlFor="onboarding-country"
              className="block text-xs font-medium text-[var(--text-muted)]"
            >
              {t("dashboard:onboarding.countryLabel")}
            </label>
            <Select
              id="onboarding-country"
              value={selectedCountry}
              disabled={isSavingServices}
              onChange={(e) => handleCountryChange(e.target.value)}
              className="mt-1 w-full"
            >
              {regionOptions.map((r) => (
                <option key={r.code} value={r.code}>
                  {r.name === r.code ? r.code : `${r.name} (${r.code})`}
                </option>
              ))}
            </Select>
          </div>

          <div className="flex-1 min-w-0">
            <label
              htmlFor="onboarding-timezone"
              className="block text-xs font-medium text-[var(--text-muted)]"
            >
              {t("dashboard:onboarding.timeZoneLabel")}
            </label>
            <Select
              id="onboarding-timezone"
              value={selectedTimeZone}
              onChange={(e) => {
                setSelectedTimeZone(e.target.value);
                setRegionSaved(false);
              }}
              className="mt-1 w-full"
            >
              {timeZones.map((tz) => (
                <option key={tz} value={tz}>
                  {tz}
                </option>
              ))}
            </Select>
          </div>

          <Button
            type="button"
            variant="secondary"
            disabled={saveRegionMutation.isPending}
            onClick={() => saveRegionMutation.mutate()}
            className="shrink-0"
          >
            {saveRegionMutation.isPending
              ? t("common:actions.saving")
              : t("dashboard:onboarding.saveRegionButton")}
          </Button>
        </div>
      </Card>

      {/* Step 2: Optional My Streaming Services selection */}
      <Card
        id="onboarding-streaming-services"
        role="region"
        aria-labelledby={streamingHeadingId}
        className="space-y-4 p-4 sm:p-5 min-w-0"
      >
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="flex items-start gap-2.5 min-w-0 flex-1">
            <Tv className="mt-0.5 h-5 w-5 shrink-0 text-violet-700 dark:text-violet-400" aria-hidden="true" />
            <div className="min-w-0 space-y-1">
              <div className="flex flex-wrap items-center gap-2">
                <h3 id={streamingHeadingId} className="text-sm font-bold">
                  {t("dashboard:onboarding.streamingStepTitle")}
                </h3>
                <Badge variant="muted">{t("dashboard:onboarding.streamingOptionalBadge")}</Badge>
              </div>
              <p className="text-xs text-[var(--text-muted)]">
                {t("dashboard:onboarding.streamingStepDescription")}
              </p>
            </div>
          </div>
          <div className="flex flex-wrap items-center gap-2 shrink-0">
            {!streamingStepSkipped && (
              <Badge
                variant={maxReached ? "warning" : "cyan"}
                aria-label={t("dashboard:onboarding.streamingCountBadgeAria", {
                  count: draftKeys.length,
                  max: MAX_USER_STREAMING_SERVICES,
                })}
              >
                {t("dashboard:onboarding.streamingCountBadge", {
                  count: draftKeys.length,
                  max: MAX_USER_STREAMING_SERVICES,
                })}
              </Badge>
            )}
            {streamingStepSkipped ? (
              <Button
                type="button"
                variant="secondary"
                size="sm"
                onClick={() => setStreamingStepSkipped(false)}
              >
                {t("dashboard:onboarding.streamingReopenStep")}
              </Button>
            ) : (
              <Button
                type="button"
                variant="ghost"
                size="sm"
                disabled={isSavingServices}
                onClick={handleSkipStreamingStep}
              >
                {t("dashboard:onboarding.streamingSkipStep")}
              </Button>
            )}
          </div>
        </div>

        {streamingStepSkipped ? (
          <p
            role="status"
            aria-live="polite"
            className="rounded-xl border border-dashed border-[var(--border-subtle)] bg-[var(--bg-primary)] px-3.5 py-2.5 text-xs text-[var(--text-muted)]"
          >
            {t("dashboard:onboarding.streamingStepSkipped")}
          </p>
        ) : savedQuery.isLoading ? (
          <div role="status" aria-live="polite" aria-busy="true" className="space-y-3">
            <span className="sr-only">{t("dashboard:onboarding.streamingLoading")}</span>
            <div className="flex flex-wrap gap-2">
              <Skeleton className="h-8 w-24 rounded-xl" />
              <Skeleton className="h-8 w-28 rounded-xl" />
              <Skeleton className="h-8 w-20 rounded-xl" />
            </div>
          </div>
        ) : savedQuery.isError ? (
          <ErrorBlock
            message={t("dashboard:onboarding.streamingLoadError")}
            onRetry={() => void savedQuery.refetch()}
          />
        ) : (
          <div className="space-y-4">
            {regionClearedNotice && (
              <div
                role="status"
                aria-live="polite"
                className="flex items-start gap-2 rounded-xl border border-cyan-500/35 bg-cyan-500/10 px-3 py-2 text-xs text-cyan-900 dark:text-cyan-200"
              >
                <Info
                  className="mt-0.5 h-4 w-4 shrink-0 text-cyan-800 dark:text-cyan-400"
                  aria-hidden="true"
                />
                <span>{regionClearedNotice}</span>
              </div>
            )}

            {streamingStatus && (
              <div
                role="status"
                aria-live="polite"
                className="flex items-center gap-2 rounded-xl border border-emerald-500/40 bg-emerald-500/10 px-3.5 py-2.5 text-xs font-medium text-emerald-800 dark:text-emerald-300"
              >
                <CheckCircle2 className="h-4 w-4 shrink-0" aria-hidden="true" />
                <span>{streamingStatus}</span>
              </div>
            )}

            {streamingSaveError && (
              <div
                role="alert"
                className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3.5 py-2.5 text-xs text-red-800 dark:text-red-300"
              >
                <span>{streamingSaveError}</span>
                <Button
                  type="button"
                  variant="secondary"
                  size="sm"
                  disabled={isSavingServices}
                  onClick={() => void handleSaveServices()}
                >
                  {t("common:actions.retry")}
                </Button>
              </div>
            )}

            {/* Selected / saved chips */}
            <div className="space-y-2">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <h4 className="text-xs font-semibold uppercase tracking-wide text-[var(--text-muted)]">
                  {t("dashboard:onboarding.streamingSelectedHeading")}
                </h4>
                <Link
                  to="/settings#streaming-services"
                  className="rounded text-xs font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                >
                  {t("dashboard:onboarding.streamingManageInSettings")}
                </Link>
              </div>

              {selectedEntries.length === 0 ? (
                <p className="rounded-xl border border-dashed border-[var(--border-subtle)] bg-[var(--bg-primary)] px-3.5 py-2.5 text-xs text-[var(--text-muted)]">
                  {t("dashboard:onboarding.streamingEmptySaved")}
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
                            {t("dashboard:onboarding.streamingUnavailableBadge", {
                              country: effectiveRegionName,
                            })}
                          </Badge>
                        )}
                        <button
                          type="button"
                          disabled={isSavingServices}
                          aria-label={t("dashboard:onboarding.streamingRemoveAria", { name: entry.name })}
                          onClick={() => handleRemoveKey(entry.key)}
                          className="inline-flex h-5 w-5 shrink-0 items-center justify-center rounded-md text-[var(--text-muted)] transition-colors hover:bg-red-500/15 hover:text-red-700 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 disabled:opacity-50 disabled:cursor-not-allowed dark:hover:text-red-300 cursor-pointer"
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
                    {t("dashboard:onboarding.streamingOutOfRegionNotice", {
                      count: outOfRegionCount,
                      country: effectiveRegionName,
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
                  {t("dashboard:onboarding.streamingMaxReached", { max: MAX_USER_STREAMING_SERVICES })}
                </p>
              )}
            </div>

            {/* Regional catalog picker */}
            <div className="space-y-3 border-t border-[var(--border-subtle)] pt-3">
              <div className="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between">
                <p className="text-xs font-medium text-[var(--text-muted)]">
                  {t("dashboard:onboarding.streamingCatalogLabel", { country: effectiveRegionName })}
                </p>
                <div className="relative min-w-0 w-full sm:max-w-xs">
                  <label htmlFor={streamingSearchInputId} className="sr-only">
                    {t("dashboard:onboarding.streamingSearchPlaceholder")}
                  </label>
                  <Search
                    className="pointer-events-none absolute top-2.5 left-3 h-4 w-4 text-[var(--text-muted)]"
                    aria-hidden="true"
                  />
                  <Input
                    id={streamingSearchInputId}
                    type="search"
                    value={searchTerm}
                    onChange={(e) => setSearchTerm(e.target.value)}
                    placeholder={t("dashboard:onboarding.streamingSearchPlaceholder")}
                    className="pl-9 pr-9 text-xs"
                  />
                  {searchTerm && (
                    <button
                      type="button"
                      aria-label={t("dashboard:onboarding.streamingSearchClear")}
                      onClick={() => setSearchTerm("")}
                      className="absolute top-1/2 right-2 inline-flex h-6 w-6 -translate-y-1/2 items-center justify-center rounded text-[var(--text-muted)] hover:text-[var(--text-main)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 cursor-pointer"
                    >
                      <X className="h-3.5 w-3.5" aria-hidden="true" />
                    </button>
                  )}
                </div>
              </div>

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
                      ? t("dashboard:onboarding.streamingCatalogFallbackNotConfigured")
                      : t("dashboard:onboarding.streamingCatalogFallbackUnavailable")}
                  </span>
                </div>
              )}

              {catalogQuery.isLoading ? (
                <div role="status" aria-live="polite" aria-busy="true" className="flex flex-wrap gap-2">
                  <span className="sr-only">{t("dashboard:onboarding.streamingCatalogLoading")}</span>
                  {Array.from({ length: 6 }).map((_, idx) => (
                    <Skeleton key={idx} className="h-8 w-24 rounded-xl" />
                  ))}
                </div>
              ) : catalogQuery.isError ? (
                <ErrorBlock
                  message={
                    catalogQuery.error instanceof ApiError && catalogQuery.error.status === 429
                      ? t("common:actions.rateLimited")
                      : t("dashboard:onboarding.streamingCatalogLoadError", {
                          country: effectiveRegionName,
                        })
                  }
                  onRetry={() => void catalogQuery.refetch()}
                />
              ) : catalogItems.length === 0 ? (
                <p role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
                  {t("dashboard:onboarding.streamingCatalogEmpty", { country: effectiveRegionName })}
                </p>
              ) : filteredCatalogItems.length === 0 ? (
                <p role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
                  {t("dashboard:onboarding.streamingNoSearchMatches", { query: searchTerm.trim() })}
                </p>
              ) : (
                <div className="space-y-2">
                  <div
                    role="group"
                    aria-label={t("dashboard:onboarding.streamingCatalogGroupAria", {
                      country: effectiveRegionName,
                    })}
                    className="flex flex-wrap gap-2"
                  >
                    {visibleCatalogItems.map((item) => {
                      const canonicalKey = normalizeDiscoverPlatformKey(item.key) ?? item.key;
                      const isSelected = draftKeySet.has(canonicalKey);
                      const isDisabled = isSavingServices || (!isSelected && maxReached);
                      return (
                        <button
                          key={canonicalKey}
                          type="button"
                          aria-pressed={isSelected}
                          disabled={isDisabled}
                          onClick={() => handleTogglePlatform(item)}
                          className={`inline-flex max-w-full items-center gap-2 rounded-xl border px-2.5 py-1.5 text-xs font-medium transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                            isSelected
                              ? isDisabled
                                ? "border-violet-600! bg-violet-600 text-white dark:border-violet-400! opacity-70 cursor-not-allowed"
                                : "border-violet-600! bg-violet-600 text-white dark:border-violet-400! cursor-pointer"
                              : isDisabled
                                ? "border-[var(--border-subtle)] bg-[var(--bg-primary)] text-[var(--text-muted)] opacity-55 cursor-not-allowed"
                                : "border-[var(--border-subtle)] bg-[var(--bg-primary)] text-[var(--text-main)] hover:border-violet-500/60! cursor-pointer"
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
                          <span>{t("dashboard:onboarding.streamingShowFewer")}</span>
                        </>
                      ) : (
                        <>
                          <ChevronDown className="h-3.5 w-3.5" aria-hidden="true" />
                          <span>
                            {t("dashboard:onboarding.streamingShowMore", { count: hiddenCatalogCount })}
                          </span>
                        </>
                      )}
                    </button>
                  )}
                </div>
              )}
            </div>

            {/* Explicit Save / Reset actions */}
            <div className="flex flex-wrap items-center justify-between gap-3 border-t border-[var(--border-subtle)] pt-3">
              <div className="flex flex-wrap items-center gap-2">
                <Button
                  type="button"
                  size="sm"
                  disabled={!isStreamingDirty || isSavingServices}
                  onClick={() => void handleSaveServices()}
                >
                  {isSavingServices
                    ? t("dashboard:onboarding.streamingSavingButton")
                    : t("dashboard:onboarding.streamingSaveButton")}
                </Button>
                {isStreamingDirty && (
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    disabled={isSavingServices}
                    onClick={handleResetStreaming}
                  >
                    <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>{t("dashboard:onboarding.streamingResetButton")}</span>
                  </Button>
                )}
              </div>

              {isStreamingDirty && (
                <span role="status" aria-live="polite" className="text-xs text-[var(--text-muted)]">
                  {t("dashboard:onboarding.streamingUnsavedNotice")}
                </span>
              )}
            </div>
          </div>
        )}
      </Card>

      {/* Step 3: Follow starter shows */}
      <div className="space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="min-w-0">
            <h3 className="text-sm font-bold">{t("dashboard:onboarding.starterTitle")}</h3>
            <p className="text-xs text-[var(--text-muted)]">{t("dashboard:onboarding.starterDescription")}</p>
          </div>
          <Link to="/discover" className={buttonVariants({ variant: "ghost", size: "sm" })}>
            <Compass className="h-3.5 w-3.5" aria-hidden="true" />
            <span>{t("dashboard:onboarding.browseAllCta")}</span>
          </Link>
        </div>

        {starterLoading ? (
          <PosterGridSkeleton count={4} />
        ) : starterError ? (
          <ErrorBlock
            onRetry={() => {
              void starterTvQuery.refetch();
              void starterAnimeQuery.refetch();
            }}
          />
        ) : starterShows.length > 0 ? (
          <div className="grid grid-cols-2 gap-4 sm:grid-cols-4">
            {starterShows.map((show) => (
              <ShowPosterCard
                key={show.sourceKey}
                show={show}
                onSelect={(s) => void handleOpenStarterShow(s)}
                isImporting={isImportingShow(show.sourceKey)}
                onToggleFollow={toggleFollow}
                isFollowPending={isFollowPending(show.sourceKey)}
              />
            ))}
          </div>
        ) : (
          <EmptyBlock
            title={t("dashboard:onboarding.starterEmpty")}
            action={
              <Link to="/discover" className={buttonVariants({ size: "sm" })}>
                {t("dashboard:actionDiscover")}
              </Link>
            }
          />
        )}
      </div>

      {/* Explicit completion footer */}
      <div className="flex flex-col gap-3 border-t border-[var(--border-subtle)] pt-4 sm:flex-row sm:items-center sm:justify-between">
        <div className="space-y-1 text-xs text-[var(--text-muted)]">
          {followedCount > 0 && (
            <p
              role="status"
              aria-live="polite"
              className="font-medium text-emerald-800 dark:text-emerald-300"
            >
              {t("dashboard:onboarding.followedCount", { count: followedCount })}
            </p>
          )}
          {isStreamingDirty && !streamingStepSkipped && (
            <p role="status" aria-live="polite" className="text-amber-800 dark:text-amber-300">
              {t("dashboard:onboarding.finishUnsavedStreamingHint")}
            </p>
          )}
        </div>
        <div className="flex flex-wrap items-center gap-2 shrink-0">
          <Button type="button" size="sm" onClick={onComplete} className="min-h-10">
            <CheckCircle2 className="h-4 w-4" aria-hidden="true" />
            <span>{t("dashboard:onboarding.finishButton")}</span>
          </Button>
        </div>
      </div>
    </section>
  );
}
