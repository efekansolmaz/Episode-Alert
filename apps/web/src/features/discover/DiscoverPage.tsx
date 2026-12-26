import * as React from "react";
import { useNavigate, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { AlertCircle, Info, Loader2, RotateCcw, Search } from "lucide-react";
import { ApiError } from "@episodealert/api-client";
import type {
  AvailabilityType,
  Language,
  PopularShowsResponse,
  ProviderStatusDto,
  ShowSummaryDto,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { api, formatCountryName } from "@/lib/utils";
import { useQuickFollow } from "@/hooks/useQuickFollow";
import { useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { resolveAnimeGenreForDiscover } from "@/features/discover/discoverGenreUtils";
import { DiscoverPlatformFilterBar } from "@/features/discover/DiscoverPlatformFilterBar";
import {
  areCanonicalPlatformKeysEqual,
  resolveMyServicesForRegion,
} from "@/features/discover/myServicesMatching";
import {
  buildDiscoverSearchParams,
  canonicalizeDiscoverAvailability,
  canonicalizeDiscoverPlatforms,
  DEFAULT_DISCOVER_FILTERS,
  DEFAULT_DISCOVER_STREAMING_FILTERS,
  hasActiveDiscoverFilters,
  hasActiveStreamingFilters,
  MAX_DISCOVER_PLATFORMS,
  parseDiscoverSearchParams,
  parseDiscoverStreamingParams,
  type DiscoverFilterState,
  type DiscoverSortFilter,
  type DiscoverStreamingFilterState,
  type DiscoverTypeFilter,
} from "@/features/discover/discoverUrlState";
import { buildRegionSelectOptions, normalizeCountryCode } from "@/features/shows/showDetailRegionState";
import { Button, Input, Select } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock, PosterGridSkeleton, ShowPosterCard } from "@/components/shared";
import { PersonalizedRecommendationsSection } from "@/features/shows/PersonalizedRecommendationsSection";

type CombinedDiscoverState = DiscoverFilterState & DiscoverStreamingFilterState;

interface MyServicesSnapshot {
  region: string;
  platforms: string[];
  availability: AvailabilityType[];
  autoAppliedFlatrate: boolean;
}

function deduplicateShows(pages?: PopularShowsResponse[]): ShowSummaryDto[] {
  const seen = new Set<string>();
  const items: ShowSummaryDto[] = [];
  for (const page of pages ?? []) {
    for (const show of page.items) {
      if (seen.has(show.sourceKey)) continue;
      seen.add(show.sourceKey);
      items.push(show);
    }
  }
  return items;
}

export function DiscoverPage() {
  const { t, i18n } = useTranslation(["discover", "common"]);
  const { user, profile, primaryCountry, isAuthenticated } = useAuth();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;
  const navigate = useNavigate();
  const [searchParams, setSearchParams] = useSearchParams();
  const { toggleFollow, openShow, isFollowPending, isImportingShow } = useQuickFollow();

  const urlFilters = React.useMemo(() => parseDiscoverSearchParams(searchParams), [searchParams]);
  const urlStreaming = React.useMemo(() => parseDiscoverStreamingParams(searchParams), [searchParams]);
  const defaultWatchRegion = normalizeCountryCode(primaryCountry) ?? "US";
  const [searchInput, setSearchInput] = React.useState(urlFilters.q);
  const prevUrlQRef = React.useRef(urlFilters.q);
  const latestStateRef = React.useRef<CombinedDiscoverState>({ ...urlFilters, ...urlStreaming });
  const [pendingRegionPrune, setPendingRegionPrune] = React.useState<string | null>(null);
  const [prunedNotice, setPrunedNotice] = React.useState<string | null>(null);
  const preMyServicesSnapshotRef = React.useRef<MyServicesSnapshot | null>(null);
  const userExplicitlySetAvailabilityRef = React.useRef(false);
  const pendingMyServicesRegionSwitchRef = React.useRef<string | null>(null);
  const isMyServicesActiveRef = React.useRef(false);

  const [importError, setImportError] = React.useState<string | null>(null);

  const activeUserId = user?.id ?? null;
  React.useEffect(() => {
    preMyServicesSnapshotRef.current = null;
    userExplicitlySetAvailabilityRef.current = false;
    pendingMyServicesRegionSwitchRef.current = null;
  }, [activeUserId]);

  React.useEffect(() => {
    latestStateRef.current = { ...urlFilters, ...urlStreaming };
  }, [urlFilters, urlStreaming]);

  React.useEffect(() => {
    if (urlFilters.q !== prevUrlQRef.current) {
      prevUrlQRef.current = urlFilters.q;
      setSearchInput(urlFilters.q);
    }
  }, [urlFilters.q]);

  const updateFiltersInUrl = React.useCallback(
    (updater: (prev: CombinedDiscoverState) => CombinedDiscoverState) => {
      const next = updater(latestStateRef.current);
      latestStateRef.current = next;
      prevUrlQRef.current = next.q;
      setSearchParams(buildDiscoverSearchParams(next, { defaultWatchRegion }), { replace: true });
    },
    [defaultWatchRegion, setSearchParams],
  );

  React.useEffect(() => {
    const trimmed = searchInput.trim().slice(0, 100);
    if (trimmed === urlFilters.q) return;
    const handle = window.setTimeout(() => {
      updateFiltersInUrl((prev) => ({ ...prev, q: trimmed }));
    }, 250);
    return () => window.clearTimeout(handle);
  }, [searchInput, updateFiltersInUrl, urlFilters.q]);

  const typeTab = urlFilters.type;
  const sort = urlFilters.sort;
  const genre = urlFilters.genre;
  const debouncedQuery = urlFilters.q;

  const tvGenresQuery = useQuery({
    queryKey: ["genres", "tv"],
    queryFn: () => api.shows.genres("tv"),
    enabled: typeTab !== "anime",
  });

  const animeGenresQuery = useQuery({
    queryKey: ["genres", "anime"],
    queryFn: () => api.shows.genres("anime"),
    enabled: typeTab !== "tv",
  });

  const visibleGenres = typeTab === "anime" ? (animeGenresQuery.data ?? []) : (tvGenresQuery.data ?? []);

  const resolvedAnimeGenre = React.useMemo(
    () => resolveAnimeGenreForDiscover(genre, typeTab, tvGenresQuery.data ?? [], animeGenresQuery.data ?? []),
    [animeGenresQuery.data, genre, tvGenresQuery.data, typeTab],
  );

  const regionsQuery = useQuery({
    queryKey: ["regions"],
    queryFn: () => api.regions.list(),
    staleTime: 300_000,
  });

  const country = React.useMemo(() => {
    if (!urlFilters.country) return "";
    if (
      regionsQuery.isSuccess &&
      regionsQuery.data.length > 0 &&
      !regionsQuery.data.some((r) => r.code === urlFilters.country)
    ) {
      return "";
    }
    return urlFilters.country;
  }, [regionsQuery.data, regionsQuery.isSuccess, urlFilters.country]);

  const validatedUrlWatchRegion = React.useMemo(() => {
    if (!urlStreaming.watchRegion) return "";
    if (
      regionsQuery.isSuccess &&
      regionsQuery.data.length > 0 &&
      !regionsQuery.data.some((r) => r.code === urlStreaming.watchRegion)
    ) {
      return "";
    }
    return urlStreaming.watchRegion;
  }, [regionsQuery.data, regionsQuery.isSuccess, urlStreaming.watchRegion]);

  const effectiveWatchRegion = validatedUrlWatchRegion || defaultWatchRegion;
  const worldwideLabel = t("common:badges.worldwide");
  const effectiveWatchRegionName = formatCountryName(effectiveWatchRegion, lang, worldwideLabel);

  const regionOptions = React.useMemo(
    () =>
      buildRegionSelectOptions(
        regionsQuery.data,
        [...(profile?.regions.map((r) => r.countryCode) ?? []), defaultWatchRegion],
        effectiveWatchRegion,
        lang,
        worldwideLabel,
      ).map((option) => ({
        code: option.code,
        label: option.label.replace(/\s*\([A-Z]{2}\)$/, ""),
      })),
    [defaultWatchRegion, effectiveWatchRegion, lang, profile?.regions, regionsQuery.data, worldwideLabel],
  );

  React.useEffect(() => {
    const invalidCountry =
      Boolean(urlFilters.country) &&
      regionsQuery.isSuccess &&
      regionsQuery.data.length > 0 &&
      !regionsQuery.data.some((r) => r.code === urlFilters.country);
    const invalidWatchRegion =
      Boolean(urlStreaming.watchRegion) &&
      regionsQuery.isSuccess &&
      regionsQuery.data.length > 0 &&
      !regionsQuery.data.some((r) => r.code === urlStreaming.watchRegion);

    if (invalidCountry || invalidWatchRegion) {
      updateFiltersInUrl((prev) => ({
        ...prev,
        country: invalidCountry ? "" : prev.country,
        watchRegion: invalidWatchRegion ? "" : prev.watchRegion,
      }));
    }
  }, [
    regionsQuery.data,
    regionsQuery.isSuccess,
    updateFiltersInUrl,
    urlFilters.country,
    urlStreaming.watchRegion,
  ]);

  const clearStreamingFilters = React.useCallback(() => {
    preMyServicesSnapshotRef.current = null;
    userExplicitlySetAvailabilityRef.current = false;
    pendingMyServicesRegionSwitchRef.current = null;
    isMyServicesActiveRef.current = false;
    setPendingRegionPrune(null);
    setPrunedNotice(null);
    updateFiltersInUrl((prev) => ({
      ...prev,
      platforms: [],
      availability: [],
    }));
  }, [updateFiltersInUrl]);

  const resetFilters = React.useCallback(() => {
    preMyServicesSnapshotRef.current = null;
    userExplicitlySetAvailabilityRef.current = false;
    pendingMyServicesRegionSwitchRef.current = null;
    isMyServicesActiveRef.current = false;
    setSearchInput("");
    setPendingRegionPrune(null);
    setPrunedNotice(null);
    updateFiltersInUrl(() => ({
      ...DEFAULT_DISCOVER_FILTERS,
      ...DEFAULT_DISCOVER_STREAMING_FILTERS,
    }));
  }, [updateFiltersInUrl]);

  const clearSearch = React.useCallback(() => {
    setSearchInput("");
    updateFiltersInUrl((prev) => ({ ...prev, q: "" }));
  }, [updateFiltersInUrl]);

  const handleWatchRegionChange = React.useCallback(
    (rawCode: string) => {
      const normalized = normalizeCountryCode(rawCode);
      if (!normalized || normalized === effectiveWatchRegion) return;
      setPrunedNotice(null);
      if (isMyServicesActiveRef.current) {
        pendingMyServicesRegionSwitchRef.current = normalized;
        setPendingRegionPrune(normalized);
      } else {
        pendingMyServicesRegionSwitchRef.current = null;
        if (latestStateRef.current.platforms.length > 0) {
          setPendingRegionPrune(normalized);
        } else {
          setPendingRegionPrune(null);
        }
      }
      updateFiltersInUrl((prev) => ({
        ...prev,
        watchRegion: normalized === defaultWatchRegion ? "" : normalized,
      }));
    },
    [defaultWatchRegion, effectiveWatchRegion, updateFiltersInUrl],
  );

  const handleTogglePlatform = React.useCallback(
    (key: string) => {
      setPrunedNotice(null);
      preMyServicesSnapshotRef.current = null;
      pendingMyServicesRegionSwitchRef.current = null;
      isMyServicesActiveRef.current = false;
      updateFiltersInUrl((prev) => {
        const exists = prev.platforms.includes(key);
        if (!exists && prev.platforms.length >= MAX_DISCOVER_PLATFORMS) {
          return prev;
        }
        const nextPlatforms = exists
          ? prev.platforms.filter((item) => item !== key)
          : canonicalizeDiscoverPlatforms([...prev.platforms, key]);
        return { ...prev, platforms: nextPlatforms };
      });
    },
    [updateFiltersInUrl],
  );

  const handleSelectAllAvailability = React.useCallback(() => {
    userExplicitlySetAvailabilityRef.current = true;
    if (preMyServicesSnapshotRef.current) {
      preMyServicesSnapshotRef.current.autoAppliedFlatrate = false;
    }
    updateFiltersInUrl((prev) => ({ ...prev, availability: [] }));
  }, [updateFiltersInUrl]);

  const handleToggleAvailability = React.useCallback(
    (type: AvailabilityType) => {
      userExplicitlySetAvailabilityRef.current = true;
      if (preMyServicesSnapshotRef.current) {
        preMyServicesSnapshotRef.current.autoAppliedFlatrate = false;
      }
      updateFiltersInUrl((prev) => {
        const exists = prev.availability.includes(type);
        const nextAvailability = exists
          ? prev.availability.filter((item) => item !== type)
          : canonicalizeDiscoverAvailability([...prev.availability, type]);
        return { ...prev, availability: nextAvailability };
      });
    },
    [updateFiltersInUrl],
  );

  const combinedStateForActiveCheck = React.useMemo(
    () => ({
      ...urlFilters,
      country,
      ...urlStreaming,
      watchRegion: validatedUrlWatchRegion,
    }),
    [country, urlFilters, urlStreaming, validatedUrlWatchRegion],
  );

  const hasStreamingFilters = hasActiveStreamingFilters(urlStreaming);
  const hasActiveFilters = hasActiveDiscoverFilters(combinedStateForActiveCheck, searchInput);

  const isSearching = debouncedQuery.length >= 2;
  const isDefaultUnfilteredDiscover =
    !isSearching && !hasActiveDiscoverFilters(combinedStateForActiveCheck, "");
  const countryReady = !urlFilters.country || regionsQuery.isSuccess || regionsQuery.isError;
  const watchRegionReady = !urlStreaming.watchRegion || regionsQuery.isSuccess || regionsQuery.isError;

  const discoverPlatformsQuery = useQuery({
    // Nested under ["shows"] so AuthProvider's AUTH_SCOPED_QUERY_PREFIXES cancels and clears it on sign-out / account switch.
    queryKey: ["shows", "discover-platforms", effectiveWatchRegion],
    queryFn: ({ signal }) => api.platforms.discover(effectiveWatchRegion, signal),
    enabled: isAuthenticated && !isSearching && watchRegionReady,
    staleTime: 5 * 60_000,
  });

  const savedServicesQuery = useUserStreamingServices({ enabled: !isSearching });

  const myServicesResolution = React.useMemo(() => {
    if (
      !savedServicesQuery.isSuccess ||
      !discoverPlatformsQuery.isSuccess ||
      discoverPlatformsQuery.data.countryCode !== effectiveWatchRegion
    ) {
      return null;
    }
    return resolveMyServicesForRegion(
      savedServicesQuery.data.items,
      discoverPlatformsQuery.data.items,
      MAX_DISCOVER_PLATFORMS,
    );
  }, [
    discoverPlatformsQuery.data,
    discoverPlatformsQuery.isSuccess,
    effectiveWatchRegion,
    savedServicesQuery.data,
    savedServicesQuery.isSuccess,
  ]);

  const isMyServicesActive = Boolean(
    myServicesResolution &&
    myServicesResolution.appliedKeys.length > 0 &&
    areCanonicalPlatformKeysEqual(urlStreaming.platforms, myServicesResolution.appliedKeys),
  );
  isMyServicesActiveRef.current = isMyServicesActive;

  const handleToggleMyServices = React.useCallback(() => {
    if (!myServicesResolution || myServicesResolution.appliedKeys.length === 0) return;
    setPrunedNotice(null);

    if (isMyServicesActive) {
      const snap = preMyServicesSnapshotRef.current;
      preMyServicesSnapshotRef.current = null;
      pendingMyServicesRegionSwitchRef.current = null;
      isMyServicesActiveRef.current = false;
      const availableKeys = new Set(discoverPlatformsQuery.data?.items.map((item) => item.key) ?? []);
      const restoredPlatforms =
        snap && snap.region === effectiveWatchRegion
          ? canonicalizeDiscoverPlatforms(snap.platforms.filter((key) => availableKeys.has(key)))
          : [];
      updateFiltersInUrl((prev) => ({
        ...prev,
        platforms: restoredPlatforms,
        availability:
          snap?.autoAppliedFlatrate === true &&
          prev.availability.length === 1 &&
          prev.availability[0] === "flatrate"
            ? []
            : prev.availability,
      }));
      return;
    }

    const shouldDefaultFlatrate =
      latestStateRef.current.availability.length === 0 && !userExplicitlySetAvailabilityRef.current;
    preMyServicesSnapshotRef.current = {
      region: effectiveWatchRegion,
      platforms: [...latestStateRef.current.platforms],
      availability: [...latestStateRef.current.availability],
      autoAppliedFlatrate: shouldDefaultFlatrate,
    };
    isMyServicesActiveRef.current = true;
    updateFiltersInUrl((prev) => ({
      ...prev,
      platforms: myServicesResolution.appliedKeys,
      availability: shouldDefaultFlatrate ? ["flatrate"] : prev.availability,
    }));
  }, [
    discoverPlatformsQuery.data?.items,
    effectiveWatchRegion,
    isMyServicesActive,
    myServicesResolution,
    updateFiltersInUrl,
  ]);

  React.useEffect(() => {
    if (!pendingRegionPrune || pendingRegionPrune !== effectiveWatchRegion) return;
    if (discoverPlatformsQuery.isError) {
      pendingMyServicesRegionSwitchRef.current = null;
      setPendingRegionPrune(null);
      return;
    }
    if (
      !discoverPlatformsQuery.isSuccess ||
      discoverPlatformsQuery.data.countryCode !== effectiveWatchRegion
    ) {
      return;
    }

    if (pendingMyServicesRegionSwitchRef.current === effectiveWatchRegion) {
      if (savedServicesQuery.isLoading) {
        return;
      }
      pendingMyServicesRegionSwitchRef.current = null;
      preMyServicesSnapshotRef.current = null;
      if (savedServicesQuery.isSuccess) {
        const nextResolution = resolveMyServicesForRegion(
          savedServicesQuery.data.items,
          discoverPlatformsQuery.data.items,
          MAX_DISCOVER_PLATFORMS,
        );
        if (!areCanonicalPlatformKeysEqual(urlStreaming.platforms, nextResolution.appliedKeys)) {
          updateFiltersInUrl((prev) => ({ ...prev, platforms: nextResolution.appliedKeys }));
          // Keep pendingRegionPrune active until URL state commits with the re-intersected keys.
          return;
        }
        setPendingRegionPrune(null);
        return;
      }
    }

    const availableKeys = new Set(discoverPlatformsQuery.data.items.map((item) => item.key));
    const kept = urlStreaming.platforms.filter((key) => availableKeys.has(key));
    const removedCount = urlStreaming.platforms.length - kept.length;
    if (removedCount > 0) {
      setPrunedNotice(
        t("discover:streaming.prunedNotice", {
          count: removedCount,
          country: effectiveWatchRegionName,
        }),
      );
      updateFiltersInUrl((prev) => ({ ...prev, platforms: kept }));
      // Keep pendingRegionPrune active until URL state commits without the stale platform keys.
      return;
    }
    setPendingRegionPrune(null);
  }, [
    discoverPlatformsQuery.data,
    discoverPlatformsQuery.isError,
    discoverPlatformsQuery.isSuccess,
    effectiveWatchRegion,
    effectiveWatchRegionName,
    pendingRegionPrune,
    savedServicesQuery.data?.items,
    savedServicesQuery.isLoading,
    savedServicesQuery.isSuccess,
    t,
    updateFiltersInUrl,
    urlStreaming.platforms,
  ]);

  const awaitingRegionPrune =
    pendingRegionPrune === effectiveWatchRegion &&
    !discoverPlatformsQuery.isError &&
    (urlStreaming.platforms.length > 0 ||
      (pendingMyServicesRegionSwitchRef.current === effectiveWatchRegion && savedServicesQuery.isLoading));

  const platformsKey = urlStreaming.platforms.join(",");
  const availabilityKey = urlStreaming.availability.join(",");
  const activeWatchRegionKey = hasStreamingFilters ? effectiveWatchRegion : "";

  const searchQuery = useQuery({
    queryKey: ["shows", "search", debouncedQuery, typeTab],
    queryFn: ({ signal }) => api.shows.search({ q: debouncedQuery, type: typeTab }, signal),
    enabled: isSearching,
  });

  const popularTvQuery = useInfiniteQuery({
    queryKey: [
      "shows",
      "popular",
      "tv",
      sort,
      genre,
      country,
      activeWatchRegionKey,
      platformsKey,
      availabilityKey,
    ],
    initialPageParam: 1,
    queryFn: ({ pageParam, signal }) =>
      api.shows.popular(
        {
          type: "tv",
          sort,
          genre: genre || undefined,
          country: country || undefined,
          page: pageParam,
          watchRegion: hasStreamingFilters ? effectiveWatchRegion : undefined,
          platforms: hasStreamingFilters ? urlStreaming.platforms : undefined,
          availability: hasStreamingFilters ? urlStreaming.availability : undefined,
        },
        signal,
      ),
    getNextPageParam: (lastPage, allPages) =>
      lastPage.items.length === 0 || allPages.length >= 20 ? undefined : allPages.length + 1,
    enabled:
      !isSearching &&
      countryReady &&
      watchRegionReady &&
      !awaitingRegionPrune &&
      (typeTab === "all" || typeTab === "tv"),
  });

  const isResolvingAllTabAnimeGenre =
    typeTab === "all" && Boolean(genre) && !hasStreamingFilters && animeGenresQuery.isLoading;

  const popularAnimeQuery = useInfiniteQuery({
    queryKey: [
      "shows",
      "popular",
      "anime",
      sort,
      hasStreamingFilters ? genre : (resolvedAnimeGenre ?? ""),
      country,
      activeWatchRegionKey,
      platformsKey,
      availabilityKey,
    ],
    initialPageParam: 1,
    queryFn: ({ pageParam, signal }) =>
      api.shows.popular(
        {
          type: "anime",
          sort,
          genre: (hasStreamingFilters ? genre : resolvedAnimeGenre) || undefined,
          country: country || undefined,
          page: pageParam,
          watchRegion: hasStreamingFilters ? effectiveWatchRegion : undefined,
          platforms: hasStreamingFilters ? urlStreaming.platforms : undefined,
          availability: hasStreamingFilters ? urlStreaming.availability : undefined,
        },
        signal,
      ),
    getNextPageParam: (lastPage, allPages) =>
      lastPage.items.length === 0 || allPages.length >= 20 ? undefined : allPages.length + 1,
    enabled:
      !isSearching &&
      countryReady &&
      watchRegionReady &&
      !awaitingRegionPrune &&
      (typeTab === "anime" ||
        (typeTab === "all" &&
          (hasStreamingFilters || !genre || (!animeGenresQuery.isLoading && resolvedAnimeGenre !== null)))),
  });

  const tvItems = React.useMemo(
    () => deduplicateShows(popularTvQuery.data?.pages),
    [popularTvQuery.data?.pages],
  );
  const animeItems = React.useMemo(
    () => deduplicateShows(popularAnimeQuery.data?.pages),
    [popularAnimeQuery.data?.pages],
  );

  const handleSelectShow = React.useCallback(
    (show: ShowSummaryDto) => {
      setImportError(null);
      void openShow(
        show,
        (path) => {
          const target =
            hasStreamingFilters || Boolean(validatedUrlWatchRegion)
              ? `${path}?country=${encodeURIComponent(effectiveWatchRegion)}`
              : path;
          void navigate(target);
        },
        (message) => setImportError(message),
      );
    },
    [effectiveWatchRegion, hasStreamingFilters, navigate, openShow, validatedUrlWatchRegion],
  );

  const tvSource = popularTvQuery.data?.pages.at(-1)?.source;
  const animeSource = popularAnimeQuery.data?.pages.at(-1)?.source;
  const getErrorMessage = (error: unknown) =>
    error instanceof ApiError && error.status === 429 ? t("common:actions.rateLimited") : undefined;

  const providerNotices: ProviderStatusDto[] = [];
  const collectStatuses = (list?: ProviderStatusDto[]) => {
    for (const p of list ?? []) {
      if (
        p.status !== "ok" &&
        !providerNotices.some((x) => x.provider === p.provider && x.status === p.status)
      ) {
        providerNotices.push(p);
      }
    }
  };
  if (isSearching) collectStatuses(searchQuery.data?.providers);
  else {
    collectStatuses(popularTvQuery.data?.pages.at(-1)?.providers);
    collectStatuses(popularAnimeQuery.data?.pages.at(-1)?.providers);
  }

  return (
    <div className="space-y-8">
      <div>
        <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("discover:title")}</h1>
        <p className="mt-1 text-sm text-[var(--text-muted)]">{t("discover:subtitle")}</p>
      </div>

      {importError && (
        <div
          role="alert"
          className="flex items-center justify-between gap-3 rounded-xl border border-red-500/40 bg-red-500/10 px-4 py-3 text-sm text-red-800 dark:text-red-200"
        >
          <span className="inline-flex items-center gap-2">
            <AlertCircle className="h-4 w-4 shrink-0 text-red-700 dark:text-red-400" aria-hidden="true" />
            {importError}
          </span>
          <Button variant="ghost" size="sm" onClick={() => setImportError(null)}>
            {t("common:actions.close")}
          </Button>
        </div>
      )}

      {/* Search & filters bar */}
      <div className="flex flex-col gap-3 lg:flex-row lg:items-center lg:justify-between">
        <div className="relative flex-1">
          <Search className="pointer-events-none absolute top-2.5 left-3 h-5 w-5 text-[var(--text-muted)]" />
          <Input
            type="search"
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder={t("discover:searchPlaceholder")}
            aria-label={t("discover:searchPlaceholder")}
            className="pl-10"
          />
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <div className="inline-flex rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1">
            {(["all", "tv", "anime"] as const).map((tab) => (
              <button
                key={tab}
                type="button"
                aria-pressed={typeTab === tab}
                onClick={() =>
                  updateFiltersInUrl((prev) => ({
                    ...prev,
                    type: tab as DiscoverTypeFilter,
                    genre: "",
                  }))
                }
                className={`rounded-md px-3 py-1 text-xs font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                  typeTab === tab
                    ? "bg-violet-600 text-white"
                    : "text-[var(--text-muted)] hover:text-[var(--text-main)]"
                }`}
              >
                {tab === "all"
                  ? t("discover:typeAll")
                  : tab === "tv"
                    ? t("discover:typeTv")
                    : t("discover:typeAnime")}
              </button>
            ))}
          </div>

          {!isSearching && (
            <>
              <Select
                aria-label={t("discover:sortLabel")}
                value={sort}
                onChange={(e) =>
                  updateFiltersInUrl((prev) => ({
                    ...prev,
                    sort: e.target.value as DiscoverSortFilter,
                  }))
                }
              >
                <option value="popular">{t("discover:sortPopular")}</option>
                <option value="trending">{t("discover:sortTrending")}</option>
              </Select>

              <Select
                aria-label={t("discover:genreAll")}
                value={genre}
                onChange={(e) =>
                  updateFiltersInUrl((prev) => ({
                    ...prev,
                    genre: e.target.value,
                  }))
                }
              >
                <option value="">{t("discover:genreAll")}</option>
                {visibleGenres.map((g) => (
                  <option key={g.id} value={g.id}>
                    {g.name}
                  </option>
                ))}
              </Select>

              <Select
                aria-label={t("discover:countryAll")}
                value={country}
                onChange={(e) =>
                  updateFiltersInUrl((prev) => ({
                    ...prev,
                    country: e.target.value,
                  }))
                }
              >
                <option value="">{t("discover:countryAll")}</option>
                {(regionsQuery.data ?? []).map((r) => (
                  <option key={r.code} value={r.code}>
                    {r.name} ({r.code})
                  </option>
                ))}
              </Select>
            </>
          )}

          {hasActiveFilters && (
            <Button type="button" variant="ghost" size="sm" onClick={resetFilters}>
              <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
              <span>{t("discover:resetFilters")}</span>
            </Button>
          )}
        </div>
      </div>

      {/* Regional streaming platform & availability filters */}
      {!isSearching && (
        <DiscoverPlatformFilterBar
          watchRegion={effectiveWatchRegion}
          watchRegionName={effectiveWatchRegionName}
          regionOptions={regionOptions}
          regionsLoading={regionsQuery.isLoading}
          regionsError={regionsQuery.isError}
          onRetryRegions={() => void regionsQuery.refetch()}
          onWatchRegionChange={handleWatchRegionChange}
          platformsData={discoverPlatformsQuery.data}
          platformsLoading={discoverPlatformsQuery.isLoading}
          platformsFetching={discoverPlatformsQuery.isFetching}
          platformsError={discoverPlatformsQuery.isError}
          platformsErrorIsRateLimited={
            discoverPlatformsQuery.error instanceof ApiError && discoverPlatformsQuery.error.status === 429
          }
          onRetryPlatforms={() => void discoverPlatformsQuery.refetch()}
          selectedPlatforms={urlStreaming.platforms}
          onTogglePlatform={handleTogglePlatform}
          selectedAvailability={urlStreaming.availability}
          onSelectAllAvailability={handleSelectAllAvailability}
          onToggleAvailability={handleToggleAvailability}
          onClearStreamingFilters={clearStreamingFilters}
          prunedNotice={prunedNotice}
          isAuthenticated={isAuthenticated}
          savedServicesLoading={savedServicesQuery.isLoading}
          savedServicesError={savedServicesQuery.isError}
          onRetrySavedServices={() => void savedServicesQuery.refetch()}
          myServicesResolution={myServicesResolution}
          isMyServicesActive={isMyServicesActive}
          onToggleMyServices={handleToggleMyServices}
        />
      )}

      {/* Honest provider status notices */}
      {providerNotices.length > 0 && (
        <div className="space-y-1.5">
          {providerNotices.map((p) => {
            const msg = p.message ?? "";
            const isLocalOnlyLimitation =
              hasStreamingFilters &&
              p.provider === "tmdb" &&
              p.status === "unavailable" &&
              msg.includes("only known in the local catalog");
            const isUnsupportedGenreLimitation =
              hasStreamingFilters &&
              p.provider === "tmdb" &&
              p.status === "unavailable" &&
              msg.includes("not supported by TMDB");
            return (
              <div
                key={`${p.provider}-${p.status}-${isLocalOnlyLimitation ? "local" : isUnsupportedGenreLimitation ? "genre" : "std"}`}
                role="note"
                className="flex items-center gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2 text-xs text-amber-900 dark:text-amber-200"
              >
                <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
                <span>
                  {isLocalOnlyLimitation
                    ? t("discover:streaming.providerLimitationLocalOnly")
                    : isUnsupportedGenreLimitation
                      ? t("discover:streaming.providerLimitationGenre")
                      : p.status === "not_configured"
                        ? t("discover:providerNoticeNotConfigured", { provider: p.provider.toUpperCase() })
                        : t("discover:providerNoticeUnavailable", { provider: p.provider.toUpperCase() })}
                </span>
              </div>
            );
          })}
        </div>
      )}

      {/* Search results */}
      {isSearching ? (
        <section className="space-y-4">
          <div className="flex items-center justify-between">
            <h2 className="text-lg font-bold tracking-tight">
              {t("discover:searchResultsTitle", { query: debouncedQuery })}
            </h2>
            <Button variant="ghost" size="sm" onClick={clearSearch}>
              {t("common:actions.clear")}
            </Button>
          </div>
          {hasStreamingFilters && (
            <div
              role="note"
              className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2 text-xs text-amber-900 dark:text-amber-200"
            >
              <span className="inline-flex items-center gap-2">
                <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
                {t("discover:streaming.searchDisabledNotice")}
              </span>
              <div className="flex flex-wrap items-center gap-2">
                <Button type="button" variant="ghost" size="sm" onClick={clearStreamingFilters}>
                  {t("discover:streaming.clearStreamingFilters")}
                </Button>
              </div>
            </div>
          )}
          {searchQuery.isLoading ? (
            <PosterGridSkeleton count={12} />
          ) : searchQuery.isError ? (
            <ErrorBlock
              message={getErrorMessage(searchQuery.error)}
              onRetry={() => void searchQuery.refetch()}
            />
          ) : searchQuery.data && searchQuery.data.items.length > 0 ? (
            <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
              {searchQuery.data.items.map((show) => (
                <ShowPosterCard
                  key={show.sourceKey}
                  show={show}
                  onSelect={(s) => void handleSelectShow(s)}
                  isImporting={isImportingShow(show.sourceKey)}
                  onToggleFollow={toggleFollow}
                  isFollowPending={isFollowPending(show.sourceKey)}
                />
              ))}
            </div>
          ) : (
            <EmptyBlock
              title={t("discover:noSearchResults")}
              action={
                hasActiveFilters ? (
                  <Button type="button" variant="secondary" size="sm" onClick={resetFilters}>
                    <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>{t("discover:resetFilters")}</span>
                  </Button>
                ) : undefined
              }
            />
          )}
        </section>
      ) : (
        <div className="space-y-10">
          <PersonalizedRecommendationsSection
            enabled={isDefaultUnfilteredDiscover}
            maxItems={12}
            onSelectStart={() => setImportError(null)}
            onImportError={setImportError}
            headingId="discover-recommended-heading"
          />

          {(typeTab === "all" || typeTab === "tv") && (
            <section className="space-y-4">
              <h2 className="text-lg font-bold tracking-tight">{t("discover:popularTvTitle")}</h2>
              {hasStreamingFilters && tvSource === "catalog" && (
                <div
                  role="note"
                  className="flex items-center gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2 text-xs text-amber-900 dark:text-amber-200"
                >
                  <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
                  <span>
                    {t("discover:streaming.resultsCatalogFallback", {
                      country: effectiveWatchRegionName,
                    })}
                  </span>
                </div>
              )}
              {popularTvQuery.isLoading || awaitingRegionPrune ? (
                <PosterGridSkeleton count={6} />
              ) : popularTvQuery.isError && tvItems.length === 0 ? (
                <ErrorBlock
                  message={getErrorMessage(popularTvQuery.error)}
                  onRetry={() => void popularTvQuery.refetch()}
                />
              ) : tvItems.length > 0 ? (
                <div className="space-y-4">
                  <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
                    {tvItems.map((show) => (
                      <ShowPosterCard
                        key={show.sourceKey}
                        show={show}
                        onSelect={(s) => void handleSelectShow(s)}
                        isImporting={isImportingShow(show.sourceKey)}
                        onToggleFollow={toggleFollow}
                        isFollowPending={isFollowPending(show.sourceKey)}
                      />
                    ))}
                  </div>
                  {popularTvQuery.isFetchNextPageError ? (
                    <div
                      role="alert"
                      className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3.5 py-2 text-xs text-red-800 dark:text-red-200"
                    >
                      <span>{t("discover:loadMoreError")}</span>
                      <Button
                        variant="secondary"
                        size="sm"
                        className="min-h-10"
                        disabled={popularTvQuery.isFetchingNextPage}
                        onClick={() => void popularTvQuery.fetchNextPage()}
                      >
                        {popularTvQuery.isFetchingNextPage && <Loader2 className="h-4 w-4 animate-spin" />}
                        {t("common:actions.retry")}
                      </Button>
                    </div>
                  ) : (
                    <div className="flex justify-center pt-1">
                      {popularTvQuery.hasNextPage ? (
                        <Button
                          variant="secondary"
                          size="sm"
                          className="min-h-10"
                          disabled={popularTvQuery.isFetchingNextPage}
                          onClick={() => void popularTvQuery.fetchNextPage()}
                        >
                          {popularTvQuery.isFetchingNextPage && <Loader2 className="h-4 w-4 animate-spin" />}
                          {popularTvQuery.isFetchingNextPage
                            ? t("discover:loadingMore")
                            : t("discover:loadMore")}
                        </Button>
                      ) : (
                        <p className="text-xs text-[var(--text-muted)]">{t("discover:endOfResults")}</p>
                      )}
                    </div>
                  )}
                </div>
              ) : (
                <EmptyBlock
                  title={
                    hasStreamingFilters
                      ? t("discover:streaming.noFilteredResults", { country: effectiveWatchRegionName })
                      : t("discover:noSearchResults")
                  }
                  action={
                    hasActiveFilters ? (
                      <div className="flex flex-wrap justify-center gap-2">
                        {hasStreamingFilters && (
                          <Button type="button" variant="secondary" size="sm" onClick={clearStreamingFilters}>
                            <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                            <span>{t("discover:streaming.clearStreamingFilters")}</span>
                          </Button>
                        )}
                        <Button type="button" variant="secondary" size="sm" onClick={resetFilters}>
                          <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                          <span>{t("discover:resetFilters")}</span>
                        </Button>
                      </div>
                    ) : undefined
                  }
                />
              )}
            </section>
          )}

          {(typeTab === "all" || typeTab === "anime") && (
            <section className="space-y-4">
              <h2 className="text-lg font-bold tracking-tight">{t("discover:popularAnimeTitle")}</h2>
              {hasStreamingFilters && animeSource !== undefined && (
                <div
                  role="note"
                  className="flex items-center gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2 text-xs text-amber-900 dark:text-amber-200"
                >
                  <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
                  <span>
                    {animeSource === "catalog"
                      ? t("discover:streaming.animeLimitationCatalog")
                      : t("discover:streaming.animeLimitationTmdb")}
                  </span>
                </div>
              )}
              {isResolvingAllTabAnimeGenre || popularAnimeQuery.isLoading || awaitingRegionPrune ? (
                <PosterGridSkeleton count={6} />
              ) : popularAnimeQuery.isError && animeItems.length === 0 ? (
                <ErrorBlock
                  message={getErrorMessage(popularAnimeQuery.error)}
                  onRetry={() => void popularAnimeQuery.refetch()}
                />
              ) : animeItems.length > 0 ? (
                <div className="space-y-4">
                  <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
                    {animeItems.map((show) => (
                      <ShowPosterCard
                        key={show.sourceKey}
                        show={show}
                        onSelect={(s) => void handleSelectShow(s)}
                        isImporting={isImportingShow(show.sourceKey)}
                        onToggleFollow={toggleFollow}
                        isFollowPending={isFollowPending(show.sourceKey)}
                      />
                    ))}
                  </div>
                  {popularAnimeQuery.isFetchNextPageError ? (
                    <div
                      role="alert"
                      className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3.5 py-2 text-xs text-red-800 dark:text-red-200"
                    >
                      <span>{t("discover:loadMoreError")}</span>
                      <Button
                        variant="secondary"
                        size="sm"
                        className="min-h-10"
                        disabled={popularAnimeQuery.isFetchingNextPage}
                        onClick={() => void popularAnimeQuery.fetchNextPage()}
                      >
                        {popularAnimeQuery.isFetchingNextPage && <Loader2 className="h-4 w-4 animate-spin" />}
                        {t("common:actions.retry")}
                      </Button>
                    </div>
                  ) : (
                    <div className="flex justify-center pt-1">
                      {popularAnimeQuery.hasNextPage ? (
                        <Button
                          variant="secondary"
                          size="sm"
                          className="min-h-10"
                          disabled={popularAnimeQuery.isFetchingNextPage}
                          onClick={() => void popularAnimeQuery.fetchNextPage()}
                        >
                          {popularAnimeQuery.isFetchingNextPage && (
                            <Loader2 className="h-4 w-4 animate-spin" />
                          )}
                          {popularAnimeQuery.isFetchingNextPage
                            ? t("discover:loadingMore")
                            : t("discover:loadMore")}
                        </Button>
                      ) : (
                        <p className="text-xs text-[var(--text-muted)]">{t("discover:endOfResults")}</p>
                      )}
                    </div>
                  )}
                </div>
              ) : (
                <EmptyBlock
                  title={
                    hasStreamingFilters
                      ? t("discover:streaming.noFilteredResults", { country: effectiveWatchRegionName })
                      : t("discover:noSearchResults")
                  }
                  action={
                    hasActiveFilters ? (
                      <div className="flex flex-wrap justify-center gap-2">
                        {hasStreamingFilters && (
                          <Button type="button" variant="secondary" size="sm" onClick={clearStreamingFilters}>
                            <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                            <span>{t("discover:streaming.clearStreamingFilters")}</span>
                          </Button>
                        )}
                        <Button type="button" variant="secondary" size="sm" onClick={resetFilters}>
                          <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                          <span>{t("discover:resetFilters")}</span>
                        </Button>
                      </div>
                    ) : undefined
                  }
                />
              )}
            </section>
          )}
        </div>
      )}
    </div>
  );
}
