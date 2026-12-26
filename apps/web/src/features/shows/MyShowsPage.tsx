import * as React from "react";
import { Link, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Bell,
  BellOff,
  Check,
  ChevronLeft,
  ChevronRight,
  CircleDot,
  Heart,
  Search,
  Trash2,
  X,
} from "lucide-react";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import {
  TRACKING_STATUSES,
  type Language,
  type NextUnwatchedEpisodeDto,
  type Paged,
  type ShowPlatformsDto,
  type ShowType,
  type TrackingStatus,
  type UserShowDto,
  type WatchlistSort,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import {
  applyAuthoritativeTrackingStatus,
  notifyTrackingStatusTransition,
} from "@/hooks/useEpisodeWatchToggle";
import { useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { buildSavedServiceMatcher } from "@/lib/streamingServicesMatching";
import { api, formatCountryName, formatEpisodeCode, formatReleaseDateTime } from "@/lib/utils";
import { Badge, Button, buttonVariants, Card, Input, Select, Skeleton } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock, PosterArtwork } from "@/components/shared";
import { MyServicesFilterControl } from "@/components/MyServicesFilterControl";
import { StreamingPlatformList } from "@/components/StreamingPlatform";
import {
  applyMyShowsUrlPatch,
  buildRegionSelectOptions,
  buildResetMyShowsSearchParams,
  canonicalizeMyShowsSearchParams,
  getCanonicalVisibleShowIds,
  hasActiveMyShowsFilters,
  normalizeCountryCode,
  normalizeMyShowsQuery,
  normalizePlatformId,
  parseMyServicesParam,
  parseMyShowsSearchParams,
  parsePlatformIdParam,
  parseShowCountryParam,
} from "./myShowsUrlState";
import {
  markPersonalizedRecommendationsStale,
  patchShowFollowInRecommendations,
} from "./recommendationCache";

const WATCHLIST_PAGE_SIZE = 20;

export function MyShowsPage() {
  const [searchParams, setSearchParams] = useSearchParams();
  const renderedSearchString = searchParams.toString();
  const lastRouterSearchRef = React.useRef(renderedSearchString);
  const latestSearchParamsRef = React.useRef<URLSearchParams>(new URLSearchParams(searchParams));
  const urlActionSeqRef = React.useRef(0);
  if (renderedSearchString !== lastRouterSearchRef.current) {
    lastRouterSearchRef.current = renderedSearchString;
    latestSearchParamsRef.current = new URLSearchParams(searchParams);
  }
  const renderedUrlActionSeq = urlActionSeqRef.current;

  const updateUserSearchParams = React.useCallback(
    (updater: (prev: URLSearchParams) => URLSearchParams) => {
      urlActionSeqRef.current += 1;
      const next = updater(new URLSearchParams(latestSearchParamsRef.current));
      latestSearchParamsRef.current = next;
      setSearchParams(next, { replace: true });
    },
    [setSearchParams],
  );

  const { t, i18n } = useTranslation(["shows", "common"]);
  const { profile, preferences, primaryCountry } = useAuth();
  const queryClient = useQueryClient();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const [confirmRemoveId, setConfirmRemoveId] = React.useState<string | null>(null);

  const regionsQuery = useQuery({
    queryKey: ["regions"],
    queryFn: () => api.regions.list(),
    staleTime: 300_000,
  });

  const defaultCountry = normalizeCountryCode(primaryCountry) ?? "US";
  const supportedRegionCodes = React.useMemo(() => {
    if (!regionsQuery.isSuccess || regionsQuery.data.length === 0) return undefined;
    const set = new Set<string>();
    for (const region of regionsQuery.data) {
      const code = normalizeCountryCode(region.code);
      if (code) set.add(code);
    }
    return set.size > 0 ? set : undefined;
  }, [regionsQuery.isSuccess, regionsQuery.data]);
  const fallbackRegionCodes = React.useMemo(() => {
    const set = new Set<string>();
    for (const raw of [...(profile?.regions.map((r) => r.countryCode) ?? []), defaultCountry]) {
      const code = normalizeCountryCode(raw);
      if (code) set.add(code);
    }
    return set.size > 0 ? set : undefined;
  }, [profile?.regions, defaultCountry]);
  const activeSupportedRegionCodes = regionsQuery.isSuccess
    ? supportedRegionCodes
    : regionsQuery.isError
      ? fallbackRegionCodes
      : undefined;

  const rawCountryParam = searchParams.get("country");
  const normalizedCountryParam = normalizeCountryCode(rawCountryParam);
  const countryReady =
    rawCountryParam === null ||
    normalizedCountryParam === null ||
    regionsQuery.isSuccess ||
    regionsQuery.isError;
  const effectiveCountry =
    activeSupportedRegionCodes !== undefined
      ? (parseShowCountryParam(searchParams, activeSupportedRegionCodes) ?? defaultCountry)
      : defaultCountry;
  const worldwideLabel = t("common:badges.worldwide");
  const effectiveCountryName = formatCountryName(effectiveCountry, lang, worldwideLabel);

  const platformsQuery = useQuery({
    queryKey: ["platforms", effectiveCountry],
    queryFn: () => api.platforms.list(effectiveCountry),
    enabled: countryReady,
    staleTime: 60_000,
  });

  const savedServicesQuery = useUserStreamingServices();
  const savedServicesCount = savedServicesQuery.data?.items?.length ?? 0;
  const savedServiceMatcher = React.useMemo(
    () =>
      savedServicesQuery.isSuccess
        ? buildSavedServiceMatcher(
            Array.isArray(savedServicesQuery.data?.items) ? savedServicesQuery.data.items : [],
          )
        : null,
    [savedServicesQuery.data?.items, savedServicesQuery.isSuccess],
  );

  const availablePlatformIds = React.useMemo(() => {
    if (!platformsQuery.isSuccess) return undefined;
    const set = new Set<string>();
    for (const platform of platformsQuery.data) {
      const normalized = normalizePlatformId(platform.id);
      if (normalized) set.add(normalized);
    }
    return set;
  }, [platformsQuery.isSuccess, platformsQuery.data]);

  const urlState = React.useMemo(
    () =>
      parseMyShowsSearchParams(searchParams, {
        supportedRegionCodes: activeSupportedRegionCodes,
        availablePlatformIds,
      }),
    [searchParams, activeSupportedRegionCodes, availablePlatformIds],
  );

  const debouncedQ = urlState.q;
  const type = urlState.type;
  const status = urlState.status;
  const favoriteOnly = urlState.favorite;
  const mutedOnly = urlState.muted;
  const unwatchedOnly = urlState.unwatched;
  const sort = urlState.sort;
  const page = urlState.page;
  const effectiveMyServices = urlState.myServices;

  const rawPlatformIdParam = searchParams.get("platformId");
  const normalizedPlatformIdParam = normalizePlatformId(rawPlatformIdParam);
  const effectivePlatformId = effectiveMyServices
    ? ""
    : (parsePlatformIdParam(searchParams, availablePlatformIds) ?? "");
  const platformReady =
    countryReady &&
    (effectiveMyServices ||
      rawPlatformIdParam === null ||
      normalizedPlatformIdParam === null ||
      platformsQuery.isSuccess ||
      platformsQuery.isError);

  const [searchInput, setSearchInput] = React.useState(urlState.q);
  const prevUrlQRef = React.useRef(urlState.q);

  React.useEffect(() => {
    if (urlState.q !== prevUrlQRef.current) {
      prevUrlQRef.current = urlState.q;
      setSearchInput(urlState.q);
    }
  }, [urlState.q]);

  React.useEffect(() => {
    const trimmed = normalizeMyShowsQuery(searchInput);
    if (trimmed === urlState.q) return;
    const handle = window.setTimeout(() => {
      prevUrlQRef.current = trimmed;
      updateUserSearchParams((prev) => applyMyShowsUrlPatch(prev, { q: trimmed }, { resetPage: true }));
    }, 250);
    return () => window.clearTimeout(handle);
  }, [searchInput, updateUserSearchParams, urlState.q]);

  const selectedPlatformOptionValue = React.useMemo(() => {
    if (!effectivePlatformId) return "";
    const matched = platformsQuery.data?.find(
      (platform) => normalizePlatformId(platform.id) === effectivePlatformId,
    );
    return matched ? matched.id : effectivePlatformId;
  }, [effectivePlatformId, platformsQuery.data]);

  const hasSelectedPlatformOption = React.useMemo(
    () =>
      Boolean(effectivePlatformId) &&
      Boolean(
        platformsQuery.data?.some((platform) => normalizePlatformId(platform.id) === effectivePlatformId),
      ),
    [effectivePlatformId, platformsQuery.data],
  );

  React.useEffect(() => {
    if (urlActionSeqRef.current !== renderedUrlActionSeq) return;
    const canonical = canonicalizeMyShowsSearchParams(new URLSearchParams(latestSearchParamsRef.current), {
      defaultCountry,
      supportedRegionCodes: activeSupportedRegionCodes,
      availablePlatformIds,
      validateCountry: countryReady,
      validatePlatform: platformReady,
    });
    if (!canonical) return;
    latestSearchParamsRef.current = canonical;
    setSearchParams(canonical, { replace: true });
  }, [
    searchParams,
    defaultCountry,
    activeSupportedRegionCodes,
    availablePlatformIds,
    countryReady,
    platformReady,
    renderedUrlActionSeq,
    setSearchParams,
  ]);

  const regionOptions = React.useMemo(
    () =>
      buildRegionSelectOptions(
        regionsQuery.data,
        [...(profile?.regions.map((r) => r.countryCode) ?? []), defaultCountry],
        effectiveCountry,
        lang,
        worldwideLabel,
      ),
    [regionsQuery.data, profile?.regions, defaultCountry, effectiveCountry, lang, worldwideLabel],
  );

  const handleCountryChange = React.useCallback(
    (rawCode: string) => {
      const normalized = normalizeCountryCode(rawCode);
      if (!normalized) return;
      const expectedParam = normalized === defaultCountry ? null : normalized;
      if (normalized === effectiveCountry && searchParams.get("country") === expectedParam) {
        return;
      }
      const shouldResetPage = Boolean(effectivePlatformId || effectiveMyServices);
      updateUserSearchParams((prev) =>
        applyMyShowsUrlPatch(prev, { country: normalized }, { defaultCountry, resetPage: shouldResetPage }),
      );
    },
    [
      defaultCountry,
      effectiveCountry,
      effectiveMyServices,
      effectivePlatformId,
      searchParams,
      updateUserSearchParams,
    ],
  );

  const handlePlatformChange = React.useCallback(
    (rawId: string) => {
      if (rawId === "") {
        if (!latestSearchParamsRef.current.has("platformId")) return;
        updateUserSearchParams((prev) => applyMyShowsUrlPatch(prev, { platformId: "" }, { resetPage: true }));
        return;
      }
      const normalized = normalizePlatformId(rawId);
      if (!normalized) return;
      if (
        latestSearchParamsRef.current.get("platformId") === normalized &&
        !latestSearchParamsRef.current.has("myServices")
      ) {
        return;
      }
      updateUserSearchParams((prev) =>
        applyMyShowsUrlPatch(prev, { platformId: normalized }, { resetPage: true }),
      );
    },
    [updateUserSearchParams],
  );

  const handleToggleMyServices = React.useCallback(() => {
    updateUserSearchParams((prev) =>
      applyMyShowsUrlPatch(prev, { myServices: !parseMyServicesParam(prev) }, { resetPage: true }),
    );
  }, [updateUserSearchParams]);

  const platformSelectRef = React.useRef<HTMLSelectElement | null>(null);

  const hasActiveFilters = hasActiveMyShowsFilters({
    ...urlState,
    platformId: effectivePlatformId,
    myServices: effectiveMyServices,
  });

  const resetFilters = React.useCallback(() => {
    prevUrlQRef.current = "";
    setSearchInput("");
    updateUserSearchParams((prev) => buildResetMyShowsSearchParams(prev));
  }, [updateUserSearchParams]);

  React.useEffect(() => {
    if (!confirmRemoveId) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") setConfirmRemoveId(null);
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [confirmRemoveId]);

  const watchlistCountryParam = effectivePlatformId || effectiveMyServices ? effectiveCountry : undefined;
  const watchlistQuery = useQuery({
    queryKey: [
      "watchlist",
      debouncedQ,
      type,
      status,
      favoriteOnly,
      mutedOnly,
      unwatchedOnly,
      sort,
      effectivePlatformId,
      effectiveMyServices,
      watchlistCountryParam ?? "",
      page,
    ],
    queryFn: () =>
      api.watchlist.list({
        q: debouncedQ || undefined,
        type: type || undefined,
        status: status || undefined,
        favorite: favoriteOnly || undefined,
        muted: mutedOnly || undefined,
        unwatchedOnly: unwatchedOnly || undefined,
        sort,
        platformId: effectivePlatformId || undefined,
        myServices: effectiveMyServices || undefined,
        country: watchlistCountryParam,
        page,
        pageSize: WATCHLIST_PAGE_SIZE,
      }),
    enabled: platformReady,
  });

  const isWatchlistLoading = !platformReady || watchlistQuery.isLoading;

  const visibleShowIds = React.useMemo(
    () => getCanonicalVisibleShowIds(watchlistQuery.data?.items),
    [watchlistQuery.data?.items],
  );
  const visibleShowIdsKey = visibleShowIds.join(",");

  const availabilityQuery = useQuery({
    queryKey: ["platforms", "availability", effectiveCountry, visibleShowIdsKey],
    queryFn: () =>
      api.platforms.availability({
        country: effectiveCountry,
        showIds: visibleShowIds,
      }),
    enabled: countryReady && platformReady && visibleShowIds.length > 0,
    staleTime: 60_000,
  });

  const availabilityByShowId = React.useMemo(() => {
    const map = new Map<string, ShowPlatformsDto["platforms"]>();
    for (const entry of availabilityQuery.data ?? []) {
      map.set(entry.showId, entry.platforms);
    }
    return map;
  }, [availabilityQuery.data]);

  React.useEffect(() => {
    if (!platformReady || !watchlistQuery.isSuccess) return;
    if (urlActionSeqRef.current !== renderedUrlActionSeq) return;
    const totalPages = watchlistQuery.data.totalPages;
    if (totalPages === 0 && page > 1) {
      const next = applyMyShowsUrlPatch(new URLSearchParams(latestSearchParamsRef.current), { page: 1 });
      latestSearchParamsRef.current = next;
      setSearchParams(next, { replace: true });
    } else if (totalPages > 0 && page > totalPages) {
      const next = applyMyShowsUrlPatch(new URLSearchParams(latestSearchParamsRef.current), {
        page: totalPages,
      });
      latestSearchParamsRef.current = next;
      setSearchParams(next, { replace: true });
    }
  }, [
    page,
    platformReady,
    renderedUrlActionSeq,
    setSearchParams,
    watchlistQuery.data?.totalPages,
    watchlistQuery.isSuccess,
  ]);

  const unfollowMutation = useMutation({
    mutationFn: (showId: string) => api.shows.unfollow(showId),
    onSuccess: (_, showId) => {
      patchShowFollowInRecommendations(queryClient, showId, false);
      setConfirmRemoveId(null);
      toast.success(t("common:actions.unfollow"));
      void Promise.all([
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
      ]);
    },
    onError: () => {
      toast.error(t("common:states.errorTitle"));
    },
  });

  const pendingFavoriteShowIdsRef = React.useRef<Set<string>>(new Set());
  const [pendingFavoriteShowIds, setPendingFavoriteShowIds] = React.useState<Set<string>>(() => new Set());
  const favoriteMutation = useMutation({
    mutationFn: ({ showId, isFavorite }: { showId: string; isFavorite: boolean }) =>
      api.watchlist.update(showId, { isFavorite }),
    onMutate: async ({ showId, isFavorite }) => {
      pendingFavoriteShowIdsRef.current.add(showId);
      setPendingFavoriteShowIds((prev) => {
        if (prev.has(showId)) return prev;
        const next = new Set(prev);
        next.add(showId);
        return next;
      });

      await queryClient.cancelQueries({ queryKey: ["watchlist"] });
      const previousFavorites: Array<readonly [readonly unknown[], boolean]> = [];
      for (const [queryKey, data] of queryClient.getQueriesData<Paged<UserShowDto>>({
        queryKey: ["watchlist"],
      })) {
        const existing = data?.items.find((item) => item.show.id === showId);
        if (existing) {
          previousFavorites.push([queryKey, existing.isFavorite]);
        }
      }

      queryClient.setQueriesData<Paged<UserShowDto>>({ queryKey: ["watchlist"] }, (old) => {
        if (!old) return old;
        return {
          ...old,
          items: old.items.map((item) => (item.show.id === showId ? { ...item, isFavorite } : item)),
        };
      });

      return { previousFavorites };
    },
    onSuccess: (_, { showId }) => {
      void Promise.all([
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "detail", showId] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        markPersonalizedRecommendationsStale(queryClient),
      ]);
    },
    onError: (err, { showId }, context) => {
      if (context?.previousFavorites) {
        for (const [queryKey, previousFavorite] of context.previousFavorites) {
          queryClient.setQueryData<Paged<UserShowDto>>(queryKey, (old) => {
            if (!old) return old;
            return {
              ...old,
              items: old.items.map((item) =>
                item.show.id === showId ? { ...item, isFavorite: previousFavorite } : item,
              ),
            };
          });
        }
      }
      toast.error(err instanceof ApiError && err.message ? err.message : t("common:states.errorTitle"));
    },
    onSettled: (_, __, { showId }) => {
      pendingFavoriteShowIdsRef.current.delete(showId);
      setPendingFavoriteShowIds((prev) => {
        if (!prev.has(showId)) return prev;
        const next = new Set(prev);
        next.delete(showId);
        return next;
      });
    },
  });

  const handleFavoriteToggle = (entry: UserShowDto) => {
    const showId = entry.show.id!;
    if (pendingFavoriteShowIdsRef.current.has(showId)) {
      return;
    }
    pendingFavoriteShowIdsRef.current.add(showId);
    setPendingFavoriteShowIds((prev) => {
      if (prev.has(showId)) return prev;
      const next = new Set(prev);
      next.add(showId);
      return next;
    });
    favoriteMutation.mutate({ showId, isFavorite: !entry.isFavorite });
  };

  const [pendingMuteShowIds, setPendingMuteShowIds] = React.useState<Set<string>>(() => new Set());
  const muteMutation = useMutation({
    mutationFn: ({ showId, notificationsMuted }: { showId: string; notificationsMuted: boolean }) =>
      api.watchlist.update(showId, { notificationsMuted }),
    onMutate: ({ showId }) => {
      setPendingMuteShowIds((prev) => {
        const next = new Set(prev);
        next.add(showId);
        return next;
      });
    },
    onSuccess: (_, { showId, notificationsMuted }) => {
      toast.success(
        notificationsMuted ? t("shows:notificationsMutedToast") : t("shows:notificationsUnmutedToast"),
      );
      void Promise.all([
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "detail", showId] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
      ]);
    },
    onError: () => {
      toast.error(t("common:states.errorTitle"));
    },
    onSettled: (_, __, { showId }) => {
      setPendingMuteShowIds((prev) => {
        const next = new Set(prev);
        next.delete(showId);
        return next;
      });
    },
  });

  const pendingStatusShowIdsRef = React.useRef<Set<string>>(new Set());
  const [pendingStatusShowIds, setPendingStatusShowIds] = React.useState<Set<string>>(() => new Set());
  const trackingStatusMutation = useMutation({
    mutationFn: ({
      showId,
      trackingStatus,
    }: {
      showId: string;
      showTitle: string;
      trackingStatus: TrackingStatus;
    }) => api.watchlist.update(showId, { trackingStatus }),
    onMutate: async ({ showId, trackingStatus }) => {
      pendingStatusShowIdsRef.current.add(showId);
      setPendingStatusShowIds((prev) => {
        if (prev.has(showId)) return prev;
        const next = new Set(prev);
        next.add(showId);
        return next;
      });

      await queryClient.cancelQueries({ queryKey: ["watchlist"] });
      const previousStatuses: Array<readonly [readonly unknown[], TrackingStatus]> = [];
      for (const [queryKey, data] of queryClient.getQueriesData<Paged<UserShowDto>>({
        queryKey: ["watchlist"],
      })) {
        const existing = data?.items.find((item) => item.show.id === showId);
        if (existing) {
          previousStatuses.push([queryKey, existing.trackingStatus]);
        }
      }

      queryClient.setQueriesData<Paged<UserShowDto>>({ queryKey: ["watchlist"] }, (old) => {
        if (!old) return old;
        return {
          ...old,
          items: old.items.map((item) => (item.show.id === showId ? { ...item, trackingStatus } : item)),
        };
      });

      return { previousStatuses };
    },
    onSuccess: (_, { showId, showTitle, trackingStatus }) => {
      toast.success(
        t("shows:trackingStatusUpdatedToast", {
          title: showTitle,
          status: t(`common:trackingStatus.${trackingStatus}`),
        }),
      );
      void Promise.all([
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "detail", showId] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        markPersonalizedRecommendationsStale(queryClient),
      ]);
    },
    onError: (_, { showId }, context) => {
      if (context?.previousStatuses) {
        for (const [queryKey, previousStatus] of context.previousStatuses) {
          queryClient.setQueryData<Paged<UserShowDto>>(queryKey, (old) => {
            if (!old) return old;
            return {
              ...old,
              items: old.items.map((item) =>
                item.show.id === showId ? { ...item, trackingStatus: previousStatus } : item,
              ),
            };
          });
        }
      }
      toast.error(t("common:states.errorTitle"));
    },
    onSettled: (_, __, { showId }) => {
      pendingStatusShowIdsRef.current.delete(showId);
      setPendingStatusShowIds((prev) => {
        if (!prev.has(showId)) return prev;
        const next = new Set(prev);
        next.delete(showId);
        return next;
      });
    },
  });

  const pendingQuickWatchShowIdsRef = React.useRef<Set<string>>(new Set());
  const [pendingQuickWatchShowIds, setPendingQuickWatchShowIds] = React.useState<Set<string>>(
    () => new Set(),
  );
  const [pendingQuickWatchEpisodeByShowId, setPendingQuickWatchEpisodeByShowId] = React.useState<
    Map<string, NextUnwatchedEpisodeDto>
  >(() => new Map());

  const quickWatchMutation = useMutation({
    mutationFn: ({
      episodeId,
    }: {
      showId: string;
      showTitle: string;
      episodeId: string;
      seasonNumber: number;
      episodeNumber: number;
    }) => api.progress.markWatched(episodeId),
    onMutate: async ({ showId, seasonNumber }) => {
      pendingQuickWatchShowIdsRef.current.add(showId);
      setPendingQuickWatchShowIds((prev) => {
        if (prev.has(showId)) return prev;
        const next = new Set(prev);
        next.add(showId);
        return next;
      });

      await queryClient.cancelQueries({ queryKey: ["watchlist"] });
      const previousSnapshots: Array<
        readonly [
          readonly unknown[],
          {
            watchedCount: number;
            airedUnwatchedCount: number | undefined;
            nextUnwatchedEpisode: NextUnwatchedEpisodeDto | null | undefined;
            trackingStatus: TrackingStatus;
          },
        ]
      > = [];

      for (const [queryKey, data] of queryClient.getQueriesData<Paged<UserShowDto>>({
        queryKey: ["watchlist"],
      })) {
        const existing = data?.items.find((item) => item.show.id === showId);
        if (existing) {
          previousSnapshots.push([
            queryKey,
            {
              watchedCount: existing.watchedCount,
              airedUnwatchedCount: existing.airedUnwatchedCount,
              nextUnwatchedEpisode: existing.nextUnwatchedEpisode,
              trackingStatus: existing.trackingStatus,
            },
          ]);
        }
      }

      queryClient.setQueriesData<Paged<UserShowDto>>({ queryKey: ["watchlist"] }, (old) => {
        if (!old) return old;
        return {
          ...old,
          items: old.items.map((item) => {
            if (item.show.id !== showId) return item;
            const nextWatchedCount =
              item.totalEpisodes > 0
                ? Math.min(item.totalEpisodes, item.watchedCount + 1)
                : item.watchedCount + 1;
            const nextAiredUnwatched = Math.max(0, (item.airedUnwatchedCount ?? 0) - 1);
            const nextTrackingStatus: TrackingStatus =
              seasonNumber > 0 &&
              (item.trackingStatus === "plan_to_watch" || item.trackingStatus === "paused")
                ? "watching"
                : item.trackingStatus;
            return {
              ...item,
              watchedCount: nextWatchedCount,
              airedUnwatchedCount: nextAiredUnwatched,
              nextUnwatchedEpisode: null,
              trackingStatus: nextTrackingStatus,
            };
          }),
        };
      });

      return { previousSnapshots };
    },
    onSuccess: (result, { showId, showTitle, seasonNumber, episodeNumber }) => {
      if (result.currentTrackingStatus) {
        applyAuthoritativeTrackingStatus(queryClient, showId, result.currentTrackingStatus);
      }
      const code = formatEpisodeCode(seasonNumber, episodeNumber, lang);
      toast.success(t("common:progress.markedWatched", { show: showTitle, code }));
      notifyTrackingStatusTransition(t, showTitle, result);
      void Promise.all([
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "detail", showId] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "episodes", showId] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "releases", showId] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        markPersonalizedRecommendationsStale(queryClient),
      ]);
    },
    onError: (err, { showId }, context) => {
      if (context?.previousSnapshots) {
        for (const [queryKey, snapshot] of context.previousSnapshots) {
          queryClient.setQueryData<Paged<UserShowDto>>(queryKey, (old) => {
            if (!old) return old;
            return {
              ...old,
              items: old.items.map((item) => (item.show.id === showId ? { ...item, ...snapshot } : item)),
            };
          });
        }
      }
      toast.error(err instanceof ApiError && err.message ? err.message : t("common:progress.updateFailed"));
    },
    onSettled: (_, __, { showId }) => {
      pendingQuickWatchShowIdsRef.current.delete(showId);
      setPendingQuickWatchShowIds((prev) => {
        if (!prev.has(showId)) return prev;
        const next = new Set(prev);
        next.delete(showId);
        return next;
      });
      setPendingQuickWatchEpisodeByShowId((prev) => {
        if (!prev.has(showId)) return prev;
        const next = new Map(prev);
        next.delete(showId);
        return next;
      });
    },
  });

  const handleQuickWatch = (entry: UserShowDto, ep: NextUnwatchedEpisodeDto) => {
    const showId = entry.show.id!;
    if (
      ep.seasonNumber <= 0 ||
      pendingQuickWatchShowIdsRef.current.has(showId) ||
      pendingStatusShowIdsRef.current.has(showId)
    ) {
      return;
    }
    pendingQuickWatchShowIdsRef.current.add(showId);
    setPendingQuickWatchShowIds((prev) => {
      if (prev.has(showId)) return prev;
      const next = new Set(prev);
      next.add(showId);
      return next;
    });
    setPendingQuickWatchEpisodeByShowId((prev) => {
      const next = new Map(prev);
      next.set(showId, ep);
      return next;
    });
    quickWatchMutation.mutate({
      showId,
      showTitle: entry.show.title,
      episodeId: ep.episodeId,
      seasonNumber: ep.seasonNumber,
      episodeNumber: ep.episodeNumber,
    });
  };

  const handleTrackingStatusChange = (entry: UserShowDto, nextStatus: TrackingStatus) => {
    const showId = entry.show.id!;
    if (
      nextStatus === entry.trackingStatus ||
      pendingStatusShowIdsRef.current.has(showId) ||
      pendingQuickWatchShowIdsRef.current.has(showId)
    ) {
      return;
    }
    pendingStatusShowIdsRef.current.add(showId);
    setPendingStatusShowIds((prev) => {
      if (prev.has(showId)) return prev;
      const next = new Set(prev);
      next.add(showId);
      return next;
    });
    trackingStatusMutation.mutate({
      showId,
      showTitle: entry.show.title,
      trackingStatus: nextStatus,
    });
  };

  return (
    <div className="space-y-8">
      <div>
        <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("shows:myShowsTitle")}</h1>
        <p className="mt-1 text-sm text-[var(--text-muted)]">{t("shows:myShowsSubtitle")}</p>
      </div>

      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div className="relative flex-1 max-w-md">
          <Search className="pointer-events-none absolute top-2.5 left-3 h-5 w-5 text-[var(--text-muted)]" />
          <Input
            type="search"
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder={t("shows:searchPlaceholder")}
            aria-label={t("shows:searchPlaceholder")}
            className="pl-10"
          />
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Select
            aria-label="Sort"
            value={sort}
            onChange={(e) => {
              const nextSort = e.target.value as WatchlistSort;
              updateUserSearchParams((prev) =>
                applyMyShowsUrlPatch(prev, { sort: nextSort }, { resetPage: true }),
              );
            }}
          >
            <option value="title">{t("shows:sortTitle")}</option>
            <option value="next_episode">{t("shows:sortNextEpisode")}</option>
            <option value="added_desc">{t("shows:sortRecentlyAdded")}</option>
          </Select>
          <Select
            aria-label={t("shows:filterStatusLabel")}
            value={status}
            onChange={(e) => {
              const nextStatus = e.target.value as "" | TrackingStatus;
              updateUserSearchParams((prev) =>
                applyMyShowsUrlPatch(prev, { status: nextStatus }, { resetPage: true }),
              );
            }}
          >
            <option value="">{t("shows:filterAllStatuses")}</option>
            {TRACKING_STATUSES.map((st) => (
              <option key={st} value={st}>
                {t(`common:trackingStatus.${st}`)}
              </option>
            ))}
          </Select>
          <Select
            aria-label="Filter type"
            value={type}
            onChange={(e) => {
              const nextType = e.target.value as "" | ShowType;
              updateUserSearchParams((prev) =>
                applyMyShowsUrlPatch(prev, { type: nextType }, { resetPage: true }),
              );
            }}
          >
            <option value="">{t("shows:filterAll")}</option>
            <option value="tv">{t("common:badges.tv")}</option>
            <option value="anime">{t("common:badges.anime")}</option>
          </Select>
          <Select
            aria-label={t("shows:watchlistRegionSelectAria")}
            aria-busy={regionsQuery.isFetching}
            disabled={regionsQuery.isLoading && !regionsQuery.data}
            value={effectiveCountry}
            onChange={(e) => handleCountryChange(e.target.value)}
            className="max-w-[14rem]"
          >
            {regionOptions.map((option) => (
              <option key={option.code} value={option.code}>
                {option.label}
              </option>
            ))}
          </Select>
          <Select
            ref={platformSelectRef}
            aria-label={t("shows:filterPlatformLabel")}
            aria-busy={platformsQuery.isFetching}
            disabled={platformsQuery.isLoading && !platformsQuery.data}
            value={selectedPlatformOptionValue}
            onChange={(e) => handlePlatformChange(e.target.value)}
            className="max-w-[14rem]"
          >
            <option value="">{t("shows:filterAllPlatforms")}</option>
            {effectivePlatformId && !hasSelectedPlatformOption && (
              <option value={effectivePlatformId}>{t("shows:selectedPlatformFallback")}</option>
            )}
            {(platformsQuery.data ?? []).map((platform) => (
              <option key={platform.id} value={platform.id}>
                {platform.name}
              </option>
            ))}
          </Select>
          {effectivePlatformId && (
            <Button
              type="button"
              variant="ghost"
              size="sm"
              onClick={() => {
                handlePlatformChange("");
                platformSelectRef.current?.focus();
              }}
              aria-label={t("shows:clearPlatformFilter")}
            >
              <X className="h-3.5 w-3.5" aria-hidden="true" />
              {t("shows:clearPlatformFilter")}
            </Button>
          )}
          <MyServicesFilterControl
            isActive={effectiveMyServices}
            savedCount={savedServicesCount}
            isLoading={savedServicesQuery.isLoading}
            isError={savedServicesQuery.isError}
            onRetry={() => void savedServicesQuery.refetch()}
            onToggle={handleToggleMyServices}
            toggleLabel={t("shows:myServicesToggle", { count: savedServicesCount })}
            toggleAriaLabel={t("shows:myServicesToggleAria", {
              count: savedServicesCount,
              country: effectiveCountryName,
            })}
            emptyCtaLabel={t("shows:myServicesEmptyCta")}
            emptyCtaAriaLabel={t("shows:myServicesEmptyCtaAria")}
            loadingLabel={t("shows:myServicesLoading")}
            errorLabel={t("shows:myServicesLoadError")}
            retryLabel={t("common:actions.retry")}
            testIdPrefix="my-shows-my-services"
          />
          <Button
            variant={favoriteOnly ? "default" : "secondary"}
            size="sm"
            aria-pressed={favoriteOnly}
            onClick={() => {
              updateUserSearchParams((prev) =>
                applyMyShowsUrlPatch(prev, { favorite: !favoriteOnly }, { resetPage: true }),
              );
            }}
          >
            <Heart className={`h-4 w-4 ${favoriteOnly ? "fill-white" : ""}`} />
            {t("shows:filterFavorites")}
          </Button>
          <Button
            variant={mutedOnly ? "default" : "secondary"}
            size="sm"
            aria-pressed={mutedOnly}
            onClick={() => {
              updateUserSearchParams((prev) =>
                applyMyShowsUrlPatch(prev, { muted: !mutedOnly }, { resetPage: true }),
              );
            }}
          >
            <BellOff className="h-4 w-4" />
            {t("shows:filterMuted")}
          </Button>
          <Button
            type="button"
            variant={unwatchedOnly ? "default" : "secondary"}
            size="sm"
            aria-pressed={unwatchedOnly}
            className={
              unwatchedOnly
                ? "border border-violet-700! dark:border-violet-400!"
                : "border-slate-500! dark:border-slate-400!"
            }
            onClick={() => {
              updateUserSearchParams((prev) =>
                applyMyShowsUrlPatch(prev, { unwatched: !unwatchedOnly }, { resetPage: true }),
              );
            }}
          >
            <CircleDot className="h-4 w-4" aria-hidden="true" />
            {t("shows:filterUnwatched")}
          </Button>
        </div>
      </div>

      {((regionsQuery.isLoading && !regionsQuery.data) ||
        regionsQuery.isError ||
        (platformsQuery.isLoading && !platformsQuery.data) ||
        platformsQuery.isError) && (
        <div className="space-y-2">
          {regionsQuery.isLoading && !regionsQuery.data && (
            <p role="status" className="text-xs text-[var(--text-muted)]">
              {t("shows:detail.regionsLoading")}
            </p>
          )}
          {regionsQuery.isError && (
            <div
              role="status"
              className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-800 dark:text-amber-300"
            >
              <span>{t("shows:detail.regionsLoadError")}</span>
              <Button type="button" variant="ghost" size="sm" onClick={() => void regionsQuery.refetch()}>
                {t("shows:detail.retryRegions")}
              </Button>
            </div>
          )}
          {platformsQuery.isLoading && !platformsQuery.data && (
            <p role="status" className="text-xs text-[var(--text-muted)]">
              {t("shows:platformsLoading")}
            </p>
          )}
          {platformsQuery.isError && (
            <div
              role="status"
              className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-amber-500/35 bg-amber-500/10 px-3 py-2 text-xs text-amber-800 dark:text-amber-300"
            >
              <span>{t("shows:platformsLoadError", { country: effectiveCountryName })}</span>
              <Button type="button" variant="ghost" size="sm" onClick={() => void platformsQuery.refetch()}>
                {t("shows:retryPlatforms")}
              </Button>
            </div>
          )}
        </div>
      )}

      {isWatchlistLoading ? (
        <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
          {Array.from({ length: 4 }).map((_, i) => (
            <Skeleton key={i} className="h-36 w-full" />
          ))}
        </div>
      ) : watchlistQuery.isError ? (
        <ErrorBlock onRetry={() => void watchlistQuery.refetch()} />
      ) : watchlistQuery.data && watchlistQuery.data.items.length > 0 ? (
        <div className="space-y-6">
          {availabilityQuery.isLoading && (
            <p role="status" className="sr-only">
              {t("shows:watchlistAvailabilityLoading", { country: effectiveCountryName })}
            </p>
          )}
          {availabilityQuery.isError && (
            <div
              role="alert"
              className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-4 py-3 text-xs text-red-800 dark:text-red-200"
            >
              <span>{t("shows:watchlistAvailabilityError", { country: effectiveCountryName })}</span>
              <Button
                type="button"
                variant="secondary"
                size="sm"
                onClick={() => void availabilityQuery.refetch()}
              >
                {t("shows:retryAvailability")}
              </Button>
            </div>
          )}
          <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
            {watchlistQuery.data.items.map((entry) => {
              const showId = entry.show.id!;
              const next = entry.nextRelease;
              const nextFmt = next
                ? formatReleaseDateTime(
                    next.scheduledAtUtc,
                    next.isTimeKnown,
                    preferences.timeZone,
                    lang,
                    t("common:badges.timeUnknown"),
                  )
                : null;
              const airedUnwatchedCount = Math.max(0, entry.airedUnwatchedCount ?? 0);
              const isQuickWatchPending = pendingQuickWatchShowIds.has(showId);
              const pendingQuickWatchEp = pendingQuickWatchEpisodeByShowId.get(showId);
              const nextUnwatched =
                isQuickWatchPending && pendingQuickWatchEp
                  ? pendingQuickWatchEp
                  : airedUnwatchedCount > 0
                    ? (entry.nextUnwatchedEpisode ?? null)
                    : null;
              const nextUnwatchedCode = nextUnwatched
                ? formatEpisodeCode(nextUnwatched.seasonNumber, nextUnwatched.episodeNumber, lang)
                : null;
              const nextUnwatchedTitle = nextUnwatched?.episodeName?.trim() || "";
              const nextUnwatchedText = nextUnwatchedCode
                ? nextUnwatchedTitle
                  ? t("shows:nextUnwatchedWithTitleLabel", {
                      code: nextUnwatchedCode,
                      title: nextUnwatchedTitle,
                    })
                  : t("shows:nextUnwatchedLabel", { code: nextUnwatchedCode })
                : null;
              const showPlatforms = availabilityByShowId.get(showId) ?? [];

              return (
                <Card key={showId} className="flex min-w-0 gap-4 p-4">
                  <Link to={`/shows/${showId}`} className="w-20 shrink-0">
                    <PosterArtwork url={entry.show.posterUrl} title={entry.show.title} />
                  </Link>
                  <div className="flex min-w-0 flex-1 flex-col justify-between">
                    <div>
                      <div className="flex min-w-0 items-start justify-between gap-2">
                        <Link
                          to={`/shows/${showId}`}
                          className="min-w-0 flex-1 truncate text-base font-bold hover:text-violet-700 dark:hover:text-violet-400"
                        >
                          {entry.show.title}
                        </Link>
                        <div className="flex shrink-0 items-center gap-1">
                          <Button
                            variant="ghost"
                            size="icon"
                            disabled={pendingMuteShowIds.has(showId)}
                            aria-pressed={Boolean(entry.notificationsMuted)}
                            aria-label={
                              entry.notificationsMuted
                                ? t("shows:unmuteNotifications")
                                : t("shows:muteNotifications")
                            }
                            onClick={() =>
                              muteMutation.mutate({
                                showId,
                                notificationsMuted: !entry.notificationsMuted,
                              })
                            }
                          >
                            {entry.notificationsMuted ? (
                              <BellOff className="h-4 w-4 text-amber-800 dark:text-amber-400" />
                            ) : (
                              <Bell className="h-4 w-4" />
                            )}
                          </Button>
                          <Button
                            variant="ghost"
                            size="icon"
                            disabled={pendingFavoriteShowIds.has(showId)}
                            aria-pressed={Boolean(entry.isFavorite)}
                            aria-label={entry.isFavorite ? t("shows:unfavorite") : t("shows:favorite")}
                            onClick={() => handleFavoriteToggle(entry)}
                          >
                            <Heart
                              className={`h-4 w-4 ${entry.isFavorite ? "fill-pink-500 text-pink-500" : ""}`}
                            />
                          </Button>
                          <Button
                            variant="ghost"
                            size="icon"
                            aria-label={t("common:actions.remove")}
                            onClick={() => setConfirmRemoveId(showId)}
                          >
                            <Trash2 className="h-4 w-4 text-red-700 dark:text-red-400" />
                          </Button>
                        </div>
                      </div>
                      {confirmRemoveId === showId && (
                        <div
                          role="alertdialog"
                          aria-label={t("common:actions.confirmRemove")}
                          className="mt-2 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-red-500/40 bg-red-500/10 px-3 py-2 text-xs"
                        >
                          <span className="font-medium text-red-800 dark:text-red-200">
                            {t("common:actions.confirmRemove")}
                          </span>
                          <div className="flex items-center gap-1.5">
                            <Button variant="secondary" size="sm" onClick={() => setConfirmRemoveId(null)}>
                              {t("common:actions.cancel")}
                            </Button>
                            <Button
                              variant="destructive"
                              size="sm"
                              disabled={unfollowMutation.isPending}
                              onClick={() => unfollowMutation.mutate(showId)}
                            >
                              {t("common:actions.remove")}
                            </Button>
                          </div>
                        </div>
                      )}
                      <div className="mt-1 flex flex-wrap items-center gap-1.5">
                        <Badge variant={entry.show.showType === "anime" ? "cyan" : "default"}>
                          {t(`common:badges.${entry.show.showType}`)}
                        </Badge>
                        <Select
                          aria-label={t("shows:trackingStatusAria", { title: entry.show.title })}
                          value={entry.trackingStatus}
                          disabled={pendingStatusShowIds.has(showId) || isQuickWatchPending}
                          className="h-7 border-slate-500! px-2 py-0.5 text-xs dark:border-slate-400!"
                          onChange={(e) =>
                            handleTrackingStatusChange(entry, e.target.value as TrackingStatus)
                          }
                        >
                          {TRACKING_STATUSES.map((st) => (
                            <option key={st} value={st}>
                              {t(`common:trackingStatus.${st}`)}
                            </option>
                          ))}
                        </Select>
                        {entry.notificationsMuted ? (
                          <Badge variant="warning">{t("shows:mutedBadge")}</Badge>
                        ) : (
                          entry.trackingStatus !== "watching" && (
                            <Badge variant="muted">{t("shows:alertsPausedBadge")}</Badge>
                          )
                        )}
                        {airedUnwatchedCount > 0 && (
                          <Badge variant="default" data-testid="aired-unwatched-badge">
                            {t("shows:airedUnwatchedBadge", { count: airedUnwatchedCount })}
                          </Badge>
                        )}
                      </div>
                    </div>

                    <div className="mt-3 space-y-1.5 text-xs text-[var(--text-muted)]">
                      {(() => {
                        const progressText = t("shows:progressLabel", {
                          watched: entry.watchedCount,
                          total: entry.totalEpisodes,
                        });
                        const clampedWatched =
                          entry.totalEpisodes > 0
                            ? Math.max(0, Math.min(entry.watchedCount, entry.totalEpisodes))
                            : 0;
                        const isCompleted = entry.totalEpisodes > 0 && clampedWatched >= entry.totalEpisodes;
                        const progressPercent =
                          entry.totalEpisodes > 0
                            ? Math.min(
                                100,
                                Math.max(0, Math.round((clampedWatched / entry.totalEpisodes) * 100)),
                              )
                            : 0;
                        return (
                          <>
                            <p>{progressText}</p>
                            {entry.totalEpisodes > 0 && (
                              <div
                                role="progressbar"
                                aria-label={t("shows:progressBarAria", { title: entry.show.title })}
                                aria-valuemin={0}
                                aria-valuemax={entry.totalEpisodes}
                                aria-valuenow={clampedWatched}
                                aria-valuetext={progressText}
                                className="h-1.5 w-full overflow-hidden rounded-full bg-slate-700/40"
                              >
                                <div
                                  className={`h-full rounded-full transition-all ${
                                    isCompleted ? "bg-emerald-500" : "bg-violet-500"
                                  }`}
                                  style={{ width: `${progressPercent}%` }}
                                />
                              </div>
                            )}
                          </>
                        );
                      })()}
                      {(nextUnwatchedText ||
                        (nextUnwatched && nextUnwatched.seasonNumber > 0 && nextUnwatchedCode)) && (
                        <div className="flex flex-wrap items-center justify-between gap-2">
                          {nextUnwatchedText && (
                            <p
                              data-testid="next-unwatched-episode"
                              className="min-w-0 flex-1 truncate font-medium text-emerald-700 dark:text-emerald-300"
                              title={nextUnwatchedText}
                            >
                              {nextUnwatchedText}
                            </p>
                          )}
                          {nextUnwatched && nextUnwatched.seasonNumber > 0 && nextUnwatchedCode && (
                            <Button
                              type="button"
                              variant="secondary"
                              size="sm"
                              data-testid="quick-watch-button"
                              className="border-slate-500! dark:border-slate-400!"
                              disabled={isQuickWatchPending || pendingStatusShowIds.has(showId)}
                              aria-busy={isQuickWatchPending}
                              aria-label={t("shows:quickWatchAria", {
                                title: entry.show.title,
                                code: nextUnwatchedCode,
                              })}
                              onClick={() => handleQuickWatch(entry, nextUnwatched)}
                            >
                              <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
                              {isQuickWatchPending
                                ? t("shows:quickWatchButtonPending")
                                : t("shows:quickWatchButton", { code: nextUnwatchedCode })}
                            </Button>
                          )}
                        </div>
                      )}
                      {next && nextFmt ? (
                        <p className="font-medium text-violet-700 dark:text-violet-300">
                          {t("shows:nextReleaseLabel", {
                            season: String(next.seasonNumber).padStart(2, "0"),
                            episode: String(next.episodeNumber).padStart(2, "0"),
                            date: `${nextFmt.dateLabel} · ${nextFmt.timeLabel}`,
                          })}
                        </p>
                      ) : (
                        <p>{t("shows:noUpcomingRelease")}</p>
                      )}
                      {(availabilityQuery.isLoading || availabilityQuery.isSuccess) && (
                        <div className="mt-2.5 border-t border-[var(--border-subtle)] pt-2.5">
                          {availabilityQuery.isLoading ? (
                            <div aria-hidden="true" className="flex items-center gap-1.5">
                              <Skeleton className="h-6 w-20 rounded-xl" />
                              <Skeleton className="h-6 w-16 rounded-xl" />
                            </div>
                          ) : showPlatforms.length > 0 ? (
                            <StreamingPlatformList
                              items={showPlatforms}
                              size="sm"
                              maxVisible={4}
                              linkToWebsite
                              savedServiceMatcher={savedServiceMatcher}
                            />
                          ) : (
                            <p className="text-xs text-[var(--text-muted)]">
                              {t("shows:watchlistNoAvailability", { country: effectiveCountryName })}
                            </p>
                          )}
                        </div>
                      )}
                    </div>
                  </div>
                </Card>
              );
            })}
          </div>
          {watchlistQuery.data.totalPages > 1 && (
            <nav
              aria-label={t("shows:paginationNavLabel")}
              className="flex flex-wrap items-center justify-between gap-3 border-t border-[var(--border-subtle)] pt-4"
            >
              <p className="text-xs text-[var(--text-muted)]">
                {t("shows:paginationPageOf", {
                  page: watchlistQuery.data.page,
                  totalPages: watchlistQuery.data.totalPages,
                })}{" "}
                · {t("shows:paginationSummary", { total: watchlistQuery.data.totalCount })}
              </p>
              <div className="flex items-center gap-2">
                <Button
                  variant="secondary"
                  size="sm"
                  className="min-h-10"
                  disabled={page <= 1 || watchlistQuery.isFetching}
                  onClick={() => {
                    const nextPage = Math.max(1, page - 1);
                    updateUserSearchParams((prev) => applyMyShowsUrlPatch(prev, { page: nextPage }));
                  }}
                >
                  <ChevronLeft className="h-4 w-4" />
                  {t("shows:paginationPrevious")}
                </Button>
                <Button
                  variant="secondary"
                  size="sm"
                  className="min-h-10"
                  disabled={page >= watchlistQuery.data.totalPages || watchlistQuery.isFetching}
                  onClick={() => {
                    const nextPage = Math.min(watchlistQuery.data!.totalPages, page + 1);
                    updateUserSearchParams((prev) => applyMyShowsUrlPatch(prev, { page: nextPage }));
                  }}
                >
                  {t("shows:paginationNext")}
                  <ChevronRight className="h-4 w-4" />
                </Button>
              </div>
            </nav>
          )}
        </div>
      ) : hasActiveFilters ? (
        <EmptyBlock
          title={
            effectiveMyServices
              ? savedServicesQuery.isSuccess && savedServicesCount === 0
                ? t("shows:emptyMyServicesNoSaved")
                : t("shows:emptyMyServicesFiltered", { country: effectiveCountryName })
              : unwatchedOnly
                ? t("shows:emptyUnwatchedFiltered")
                : t("shows:emptyFilteredWatchlist")
          }
          action={
            <div className="flex flex-wrap items-center justify-center gap-2">
              {effectiveMyServices && (
                <Link
                  to="/settings#streaming-services"
                  className={buttonVariants({ variant: "default", size: "sm" })}
                >
                  {t("shows:manageMyServices")}
                </Link>
              )}
              <Button variant="secondary" size="sm" onClick={resetFilters}>
                {t("shows:resetFilters")}
              </Button>
            </div>
          }
        />
      ) : (
        <EmptyBlock
          title={t("shows:emptyWatchlist")}
          action={
            <Link to="/discover" className={buttonVariants({ size: "sm" })}>
              {t("common:nav.discover")}
            </Link>
          }
        />
      )}
    </div>
  );
}
