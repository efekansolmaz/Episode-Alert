import * as React from "react";
import { Link, useParams, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Bell,
  BellOff,
  Bookmark,
  BookmarkCheck,
  Check,
  CheckCheck,
  CheckCircle2,
  ExternalLink,
  Heart,
  Info,
  Search,
  X,
} from "lucide-react";
import { toast } from "sonner";
import {
  TRACKING_STATUSES,
  type EpisodeDto,
  type Language,
  type TrackingStatus,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import {
  applyAuthoritativeTrackingStatus,
  notifyTrackingStatusTransition,
  useEpisodeWatchToggle,
} from "@/hooks/useEpisodeWatchToggle";
import { useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { buildSavedServiceMatcher, summarizeShowAvailabilityForUser } from "@/lib/streamingServicesMatching";
import { api, formatCountryName, formatEpisodeCode, formatReleaseDateTime } from "@/lib/utils";
import { Badge, Button, Card, Input, Select, Skeleton } from "@/components/ui/primitives";
import { EpisodeReleaseCard, ErrorBlock, PosterArtwork, ReleaseStatusBadge } from "@/components/shared";
import { StreamingPlatformList } from "@/components/StreamingPlatform";
import { filterEpisodes, type EpisodeWatchFilter } from "./episodeFilter";
import { selectInitialSeason } from "./seasonSelection";
import {
  buildRegionSelectOptions,
  normalizeCountryCode,
  parseShowCountryParam,
} from "./showDetailRegionState";
import { ShowRecommendationsSection } from "./ShowRecommendationsSection";
import {
  markPersonalizedRecommendationsStale,
  patchShowFollowInRecommendations,
} from "./recommendationCache";

export function ShowDetailPage() {
  const { id } = useParams<{ id: string }>();
  const [searchParams, setSearchParams] = useSearchParams();
  const { t, i18n } = useTranslation(["shows", "common"]);
  const { profile, preferences, primaryCountry } = useAuth();
  const queryClient = useQueryClient();
  const { toggleWatched, isEpisodePending } = useEpisodeWatchToggle();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const [seasonState, setSeasonState] = React.useState<{ showId?: string; season?: number }>({
    showId: id,
    season: undefined,
  });
  // Synchronous cross-show guard so navigating from Show A (Season 5) to Show B never fires an
  // intermediate episodes query for Show B with Show A's stale season number.
  const selectedSeason = seasonState.showId === id ? seasonState.season : undefined;

  const [episodeSearch, setEpisodeSearch] = React.useState("");
  const [episodeWatchFilter, setEpisodeWatchFilter] = React.useState<EpisodeWatchFilter>("all");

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

  const rawCountryParam = searchParams.get("country");
  const normalizedCountryParam = normalizeCountryCode(rawCountryParam);
  const hasUnsupportedCountryParam =
    normalizedCountryParam !== null &&
    supportedRegionCodes !== undefined &&
    !supportedRegionCodes.has(normalizedCountryParam);
  const countryReady =
    rawCountryParam === null ||
    normalizedCountryParam === null ||
    regionsQuery.isSuccess ||
    regionsQuery.isError;
  const availabilityCountry = regionsQuery.isSuccess
    ? (parseShowCountryParam(searchParams, supportedRegionCodes) ?? defaultCountry)
    : defaultCountry;
  const worldwideLabel = t("common:badges.worldwide");

  React.useEffect(() => {
    if (rawCountryParam === null) return;
    if (normalizedCountryParam === null || hasUnsupportedCountryParam) {
      setSearchParams(
        (prev) => {
          const next = new URLSearchParams(prev);
          next.delete("country");
          return next;
        },
        { replace: true },
      );
    }
  }, [rawCountryParam, normalizedCountryParam, hasUnsupportedCountryParam, setSearchParams]);

  const regionOptions = React.useMemo(
    () =>
      buildRegionSelectOptions(
        regionsQuery.data,
        [...(profile?.regions.map((r) => r.countryCode) ?? []), defaultCountry],
        availabilityCountry,
        lang,
        worldwideLabel,
      ),
    [regionsQuery.data, profile?.regions, defaultCountry, availabilityCountry, lang, worldwideLabel],
  );

  const handleRegionChange = React.useCallback(
    (rawCode: string) => {
      const normalized = normalizeCountryCode(rawCode);
      if (!normalized) return;
      setSearchParams(
        (prev) => {
          const next = new URLSearchParams(prev);
          if (normalized === defaultCountry) {
            next.delete("country");
          } else {
            next.set("country", normalized);
          }
          return next;
        },
        { replace: true },
      );
    },
    [defaultCountry, setSearchParams],
  );

  React.useEffect(() => {
    setEpisodeSearch("");
    setEpisodeWatchFilter("all");
    setSeasonState({ showId: id, season: undefined });
  }, [id]);

  const detailQuery = useQuery({
    queryKey: ["shows", "detail", id],
    queryFn: () => api.shows.get(id!),
    enabled: Boolean(id),
  });

  React.useEffect(() => {
    const detail = detailQuery.data;
    if (detail && detail.id === id && detail.seasons.length > 0 && selectedSeason === undefined) {
      setSeasonState({ showId: id, season: selectInitialSeason(detail.seasons) });
    }
  }, [detailQuery.data, id, selectedSeason]);

  const episodesQuery = useQuery({
    queryKey: ["shows", "episodes", id, selectedSeason],
    queryFn: () => api.shows.episodes(id!, selectedSeason),
    enabled: Boolean(id) && selectedSeason !== undefined,
  });

  const releasesQuery = useQuery({
    queryKey: ["shows", "releases", id, availabilityCountry],
    queryFn: () => api.shows.releases(id!, { country: availabilityCountry, upcomingOnly: true }),
    enabled: Boolean(id) && countryReady,
  });

  const availabilityQuery = useQuery({
    queryKey: ["shows", "availability", id, availabilityCountry],
    queryFn: () => api.shows.availability(id!, availabilityCountry),
    enabled: Boolean(id) && countryReady,
  });

  const savedServicesQuery = useUserStreamingServices();

  const savedServiceMatcher = React.useMemo(
    () => (savedServicesQuery.isSuccess ? buildSavedServiceMatcher(savedServicesQuery.data.items) : null),
    [savedServicesQuery.data?.items, savedServicesQuery.isSuccess],
  );

  const availabilitySummary = React.useMemo(
    () => summarizeShowAvailabilityForUser(availabilityQuery.data?.platforms, savedServiceMatcher),
    [availabilityQuery.data?.platforms, savedServiceMatcher],
  );

  const invalidateShow = async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ["shows", "detail", id] }),
      queryClient.invalidateQueries({ queryKey: ["shows", "episodes", id] }),
      queryClient.invalidateQueries({ queryKey: ["shows", "releases", id] }),
      queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
      queryClient.invalidateQueries({ queryKey: ["calendar"] }),
      queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
      queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
      queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
      markPersonalizedRecommendationsStale(queryClient),
    ]);
  };

  const followMutation = useMutation({
    mutationFn: () => api.shows.follow(id!),
    onSuccess: () => {
      if (id) patchShowFollowInRecommendations(queryClient, id, true);
      toast.success(t("common:actions.following"));
      void invalidateShow();
    },
    onError: () => toast.error(t("common:states.errorTitle")),
  });

  const unfollowMutation = useMutation({
    mutationFn: () => api.shows.unfollow(id!),
    onSuccess: () => {
      if (id) patchShowFollowInRecommendations(queryClient, id, false);
      toast.success(t("common:actions.unfollow"));
      void invalidateShow();
    },
    onError: () => toast.error(t("common:states.errorTitle")),
  });

  const updateTrackingMutation = useMutation({
    mutationFn: (body: {
      isFavorite?: boolean;
      trackingStatus?: TrackingStatus;
      notificationsMuted?: boolean;
    }) => api.watchlist.update(id!, body),
    onSuccess: (_, body) => {
      if (body.notificationsMuted !== undefined) {
        toast.success(
          body.notificationsMuted ? t("shows:notificationsMutedToast") : t("shows:notificationsUnmutedToast"),
        );
      }
      void invalidateShow();
    },
    onError: () => toast.error(t("common:states.errorTitle")),
  });

  const toggleProgressMutation = useMutation({
    mutationFn: async (ep: EpisodeDto) => {
      if (ep.isWatched) {
        await api.progress.unmarkWatched(ep.id);
        return undefined;
      }
      return await api.progress.markWatched(ep.id);
    },
    onSuccess: (result) => {
      if (result?.trackingStatusChanged && result.currentTrackingStatus && id) {
        applyAuthoritativeTrackingStatus(queryClient, id, result.currentTrackingStatus);
        notifyTrackingStatusTransition(t, detailQuery.data?.title ?? "", result);
      }
      void invalidateShow();
    },
    onError: () => toast.error(t("common:states.errorTitle")),
  });

  const toggleSeasonProgressMutation = useMutation({
    mutationFn: async ({ seasonNumber, allWatched }: { seasonNumber: number; allWatched: boolean }) => {
      if (allWatched) {
        await api.progress.unmarkSeasonWatched(id!, seasonNumber);
        return undefined;
      }
      return await api.progress.markSeasonWatched(id!, seasonNumber);
    },
    onSuccess: (result) => {
      if (result?.trackingStatusChanged && result.currentTrackingStatus && id) {
        applyAuthoritativeTrackingStatus(queryClient, id, result.currentTrackingStatus);
        notifyTrackingStatusTransition(t, detailQuery.data?.title ?? "", result);
      }
      void invalidateShow();
    },
    onError: () => toast.error(t("common:states.errorTitle")),
  });

  const markUpToMutation = useMutation({
    mutationFn: (ep: EpisodeDto) => api.progress.markWatchedUpTo(id!, ep.id),
    onSuccess: (result) => {
      const code = formatEpisodeCode(result.seasonNumber, result.episodeNumber, lang);
      if (result.affectedCount > 0) {
        toast.success(t("shows:detail.markedUpToToast", { count: result.affectedCount, code }));
      } else {
        toast.info(t("shows:detail.alreadyWatchedUpToToast", { code }));
      }
      if (result.trackingStatusChanged && result.currentTrackingStatus && id) {
        applyAuthoritativeTrackingStatus(queryClient, id, result.currentTrackingStatus);
        notifyTrackingStatusTransition(t, detailQuery.data?.title ?? "", result);
      }
      void invalidateShow();
    },
    onError: () => toast.error(t("common:states.errorTitle")),
  });

  const isProgressPending =
    toggleProgressMutation.isPending || toggleSeasonProgressMutation.isPending || markUpToMutation.isPending;

  const { watchedInSeasonCount, unwatchedInSeasonCount } = React.useMemo(() => {
    const list = episodesQuery.data ?? [];
    let watched = 0;
    for (const ep of list) {
      if (ep.isWatched) watched += 1;
    }
    return {
      watchedInSeasonCount: watched,
      unwatchedInSeasonCount: list.length - watched,
    };
  }, [episodesQuery.data]);

  const filteredEpisodes = React.useMemo(
    () => filterEpisodes(episodesQuery.data ?? [], episodeSearch, episodeWatchFilter, lang),
    [episodesQuery.data, episodeSearch, episodeWatchFilter, lang],
  );

  const hasActiveEpisodeFilter = episodeSearch.trim().length > 0 || episodeWatchFilter !== "all";

  if (detailQuery.isLoading) {
    return (
      <div className="space-y-6">
        <Skeleton className="h-64 w-full rounded-3xl" />
        <Skeleton className="h-40 w-full" />
      </div>
    );
  }

  if (detailQuery.isError || !detailQuery.data) {
    return <ErrorBlock onRetry={() => void detailQuery.refetch()} />;
  }

  const show = detailQuery.data;
  const availabilityCountryName = formatCountryName(availabilityCountry, lang, worldwideLabel);

  return (
    <div className="space-y-10">
      {/* Backdrop & header */}
      <section className="relative overflow-hidden rounded-3xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)]">
        {show.backdropUrl && (
          <div className="absolute inset-0 opacity-25">
            <img src={show.backdropUrl} alt="" className="h-full w-full object-cover" />
            <div className="absolute inset-0 bg-gradient-to-t from-[var(--bg-secondary)] via-[var(--bg-secondary)]/80 to-transparent" />
          </div>
        )}
        <div className="relative flex flex-col gap-6 p-6 sm:flex-row sm:p-8">
          <div className="w-36 shrink-0 sm:w-44">
            <PosterArtwork url={show.posterUrl} title={show.title} />
          </div>
          <div className="flex flex-1 flex-col justify-between gap-4">
            <div>
              <div className="flex flex-wrap items-center gap-2">
                <Badge variant={show.showType === "anime" ? "cyan" : "default"}>
                  {t(`common:badges.${show.showType}`)}
                </Badge>
                {show.status && <Badge variant="muted">{show.status}</Badge>}
                {show.isDemo && <Badge variant="warning">{t("common:badges.demo")}</Badge>}
                {show.isFollowed && show.tracking?.notificationsMuted && (
                  <Badge variant="warning">{t("shows:mutedBadge")}</Badge>
                )}
                {show.isFollowed &&
                  show.tracking &&
                  !show.tracking.notificationsMuted &&
                  show.tracking.trackingStatus !== "watching" && (
                    <Badge variant="muted">{t("shows:alertsPausedBadge")}</Badge>
                  )}
                {show.genres.map((g) => (
                  <Badge key={g} variant="muted">
                    {g}
                  </Badge>
                ))}
              </div>
              <h1 className="mt-3 text-2xl font-extrabold tracking-tight sm:text-4xl">{show.title}</h1>
              {show.originalTitle && show.originalTitle !== show.title && (
                <p className="mt-1 text-sm text-[var(--text-muted)]">{show.originalTitle}</p>
              )}

              <div className="mt-3 flex flex-wrap gap-x-5 gap-y-1 text-xs text-[var(--text-muted)]">
                {show.firstAirDate && (
                  <span>
                    <strong className="text-[var(--text-main)]">{t("shows:detail.firstAirDate")}:</strong>{" "}
                    {show.firstAirDate}
                  </span>
                )}
                {show.network && (
                  <span>
                    <strong className="text-[var(--text-main)]">{t("shows:detail.network")}:</strong>{" "}
                    {show.network}
                  </span>
                )}
                {show.originCountry && (
                  <span>
                    <strong className="text-[var(--text-main)]">{t("shows:detail.originCountry")}:</strong>{" "}
                    {show.originCountry}
                  </span>
                )}
              </div>

              <p className="mt-4 max-w-3xl text-sm leading-relaxed text-[var(--text-main)]/90">
                {show.overview || t("shows:detail.noOverview")}
              </p>
            </div>

            {/* Follow & tracking controls */}
            <div className="flex flex-wrap items-center gap-3 pt-2">
              {show.isFollowed ? (
                <>
                  <Button
                    variant="secondary"
                    disabled={unfollowMutation.isPending}
                    onClick={() => unfollowMutation.mutate()}
                  >
                    <BookmarkCheck className="h-4 w-4 text-emerald-800 dark:text-emerald-400" />
                    {t("common:actions.unfollow")}
                  </Button>
                  <Button
                    variant="outline"
                    size="icon"
                    disabled={updateTrackingMutation.isPending}
                    aria-label={show.tracking?.isFavorite ? t("shows:unfavorite") : t("shows:favorite")}
                    onClick={() => updateTrackingMutation.mutate({ isFavorite: !show.tracking?.isFavorite })}
                  >
                    <Heart
                      className={`h-4 w-4 ${show.tracking?.isFavorite ? "fill-pink-500 text-pink-500" : ""}`}
                    />
                  </Button>
                  <Button
                    variant={show.tracking?.notificationsMuted ? "secondary" : "outline"}
                    size="sm"
                    disabled={updateTrackingMutation.isPending}
                    aria-pressed={Boolean(show.tracking?.notificationsMuted)}
                    onClick={() =>
                      updateTrackingMutation.mutate({
                        notificationsMuted: !show.tracking?.notificationsMuted,
                      })
                    }
                  >
                    {show.tracking?.notificationsMuted ? (
                      <BellOff className="h-4 w-4 text-amber-800 dark:text-amber-400" />
                    ) : (
                      <Bell className="h-4 w-4" />
                    )}
                    <span>
                      {show.tracking?.notificationsMuted
                        ? t("shows:unmuteNotifications")
                        : t("shows:muteNotifications")}
                    </span>
                  </Button>
                  <Select
                    aria-label="Tracking status"
                    disabled={updateTrackingMutation.isPending}
                    value={show.tracking?.trackingStatus ?? "watching"}
                    onChange={(e) =>
                      updateTrackingMutation.mutate({ trackingStatus: e.target.value as TrackingStatus })
                    }
                  >
                    {TRACKING_STATUSES.map((st) => (
                      <option key={st} value={st}>
                        {t(`common:trackingStatus.${st}`)}
                      </option>
                    ))}
                  </Select>
                  {show.tracking && (
                    <span className="text-xs text-[var(--text-muted)]">
                      {t("shows:progressLabel", {
                        watched: show.tracking.watchedCount,
                        total: show.tracking.totalEpisodes,
                      })}
                    </span>
                  )}
                </>
              ) : (
                <Button disabled={followMutation.isPending} onClick={() => followMutation.mutate()}>
                  <Bookmark className="h-4 w-4" />
                  {t("common:actions.follow")}
                </Button>
              )}
            </div>
            {show.isFollowed &&
              show.tracking &&
              (show.tracking.notificationsMuted || show.tracking.trackingStatus !== "watching") && (
                <p className="text-xs text-amber-800 dark:text-amber-300">
                  {show.tracking.notificationsMuted
                    ? t("shows:notificationsMutedHint")
                    : t("shows:notificationsPausedByStatusHint", {
                        status: t(`common:trackingStatus.${show.tracking.trackingStatus}`),
                      })}
                </p>
              )}
          </div>
        </div>
      </section>

      {/* Regional streaming availability & upcoming releases */}
      <div className="grid gap-6 lg:grid-cols-2">
        <Card className="p-6 space-y-4">
          <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
            <h2 className="text-base font-bold">
              {t("shows:detail.whereToWatch", { country: availabilityCountryName })}
            </h2>
            <Select
              aria-label={t("shows:detail.regionSelectAria")}
              aria-busy={regionsQuery.isFetching}
              disabled={regionsQuery.isLoading && !regionsQuery.data}
              value={availabilityCountry}
              onChange={(e) => handleRegionChange(e.target.value)}
              className="w-full sm:w-auto sm:max-w-[16rem]"
            >
              {regionOptions.map((option) => (
                <option key={option.code} value={option.code}>
                  {option.label}
                </option>
              ))}
            </Select>
          </div>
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
          <p className="text-xs text-[var(--text-muted)]">{t("shows:detail.availabilityDisclaimer")}</p>
          {availabilityQuery.isLoading ? (
            <Skeleton className="h-16 w-full" />
          ) : availabilityQuery.isError ? (
            <ErrorBlock onRetry={() => void availabilityQuery.refetch()} />
          ) : availabilityQuery.data?.status === "not_configured" ? (
            <p className="text-xs text-amber-800 dark:text-amber-300">
              {t("shows:detail.availabilityNotConfigured")}
            </p>
          ) : availabilityQuery.data && availabilityQuery.data.platforms.length > 0 ? (
            <div className="space-y-4">
              {savedServicesQuery.isSuccess &&
                (availabilitySummary.includedPlatforms.length > 0 ? (
                  <div
                    role="status"
                    data-testid="show-availability-saved-summary"
                    data-match-state="included"
                    className="flex items-start gap-2 rounded-xl border border-emerald-700! bg-emerald-500/10 px-3 py-2 text-xs text-emerald-950 dark:border-emerald-400! dark:text-emerald-200"
                  >
                    <CheckCircle2
                      className="mt-0.5 h-4 w-4 shrink-0 text-emerald-800 dark:text-emerald-300"
                      aria-hidden="true"
                    />
                    <span>
                      {t("shows:detail.availabilitySavedIncluded", {
                        country: availabilityCountryName,
                        platforms: availabilitySummary.includedPlatforms.map((p) => p.name).join(", "),
                      })}
                    </span>
                  </div>
                ) : availabilitySummary.rentOrBuyOnSavedPlatforms.length > 0 ? (
                  <div
                    role="status"
                    data-testid="show-availability-saved-summary"
                    data-match-state="rent-or-buy-only"
                    className="flex items-start gap-2 rounded-xl border border-amber-700! bg-amber-500/10 px-3 py-2 text-xs text-amber-950 dark:border-amber-400! dark:text-amber-200"
                  >
                    <Info
                      className="mt-0.5 h-4 w-4 shrink-0 text-amber-800 dark:text-amber-300"
                      aria-hidden="true"
                    />
                    <span>
                      {t("shows:detail.availabilitySavedRentOrBuyOnly", {
                        country: availabilityCountryName,
                        platforms: availabilitySummary.rentOrBuyOnSavedPlatforms
                          .map((p) => p.name)
                          .join(", "),
                      })}
                    </span>
                  </div>
                ) : availabilitySummary.freeOrAdsOnSavedPlatforms.length > 0 ? (
                  <div
                    role="status"
                    data-testid="show-availability-saved-summary"
                    data-match-state="free-or-ads-only"
                    className="flex items-start gap-2 rounded-xl border border-cyan-700! bg-cyan-500/10 px-3 py-2 text-xs text-cyan-950 dark:border-cyan-400! dark:text-cyan-200"
                  >
                    <Info
                      className="mt-0.5 h-4 w-4 shrink-0 text-cyan-800 dark:text-cyan-300"
                      aria-hidden="true"
                    />
                    <span>
                      {t("shows:detail.availabilitySavedFreeOrAdsOnly", {
                        country: availabilityCountryName,
                        platforms: availabilitySummary.freeOrAdsOnSavedPlatforms
                          .map((p) => p.name)
                          .join(", "),
                      })}
                    </span>
                  </div>
                ) : availabilitySummary.hasSavedServices ? (
                  <div
                    role="status"
                    data-testid="show-availability-saved-summary"
                    data-match-state="no-match"
                    className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-2 text-xs text-[var(--text-muted)]"
                  >
                    <span className="inline-flex min-w-0 items-center gap-2">
                      <Info className="h-4 w-4 shrink-0" aria-hidden="true" />
                      <span>
                        {t("shows:detail.availabilitySavedNoMatch", {
                          country: availabilityCountryName,
                        })}
                      </span>
                    </span>
                    <Link
                      to="/settings#streaming-services"
                      className="inline-flex min-h-6 shrink-0 items-center rounded font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                    >
                      {t("shows:detail.manageStreamingServices")}
                    </Link>
                  </div>
                ) : (
                  <div
                    data-testid="show-availability-saved-cta"
                    className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-2 text-xs text-[var(--text-muted)]"
                  >
                    <span>{t("shows:detail.availabilityNoSavedServices")}</span>
                    <Link
                      to="/settings#streaming-services"
                      className="inline-flex min-h-6 shrink-0 items-center rounded font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                    >
                      {t("shows:detail.manageStreamingServices")}
                    </Link>
                  </div>
                ))}
              <StreamingPlatformList
                items={availabilityQuery.data.platforms}
                grouped
                savedServiceMatcher={savedServiceMatcher}
              />
            </div>
          ) : (
            <p className="text-xs text-[var(--text-muted)]">
              {t("shows:detail.availabilityNoData", { country: availabilityCountryName })}
            </p>
          )}
        </Card>

        <Card className="p-6 space-y-4">
          <h2 className="text-base font-bold">{t("shows:detail.upcomingReleases")}</h2>
          {releasesQuery.isLoading ? (
            <Skeleton className="h-20 w-full" />
          ) : releasesQuery.isError ? (
            <ErrorBlock onRetry={() => void releasesQuery.refetch()} />
          ) : releasesQuery.data && releasesQuery.data.length > 0 ? (
            <div className="space-y-2.5">
              {releasesQuery.data.slice(0, 4).map((rel) => (
                <EpisodeReleaseCard
                  key={rel.releaseId}
                  item={rel}
                  timeZone={preferences.timeZone}
                  lang={lang}
                  onToggleWatched={toggleWatched}
                  isWatchPending={isEpisodePending(rel.episodeId)}
                />
              ))}
            </div>
          ) : (
            <p className="text-xs text-[var(--text-muted)]">{t("shows:detail.noUpcomingReleases")}</p>
          )}
        </Card>
      </div>

      {/* Seasons & episodes */}
      <section className="space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <h2 className="text-lg font-bold tracking-tight">{t("shows:detail.seasonsAndEpisodes")}</h2>
          <div className="flex flex-wrap items-center gap-2">
            <div className="flex flex-wrap gap-1.5">
              {show.seasons.map((s) => {
                const watched = Math.max(0, Math.min(s.watchedCount ?? 0, s.episodeCount));
                const isCompleted = s.episodeCount > 0 && watched >= s.episodeCount;
                const tabLabel = t("shows:detail.seasonTab", { number: s.seasonNumber });
                const countText =
                  s.episodeCount > 0 ? `(${watched}/${s.episodeCount})` : `(${s.episodeCount})`;
                return (
                  <Button
                    key={s.id}
                    variant={selectedSeason === s.seasonNumber ? "default" : "secondary"}
                    size="sm"
                    aria-pressed={selectedSeason === s.seasonNumber}
                    aria-label={
                      s.episodeCount > 0
                        ? t(
                            isCompleted
                              ? "shows:detail.seasonTabCompletedAria"
                              : "shows:detail.seasonTabProgressAria",
                            { number: s.seasonNumber, watched, total: s.episodeCount },
                          )
                        : `${tabLabel} (${s.episodeCount})`
                    }
                    onClick={() => setSeasonState({ showId: id, season: s.seasonNumber })}
                  >
                    {isCompleted && (
                      <Check
                        className="h-3.5 w-3.5 text-emerald-800 dark:text-emerald-400"
                        aria-hidden="true"
                      />
                    )}
                    <span>
                      {tabLabel} {countText}
                    </span>
                  </Button>
                );
              })}
            </div>
            {selectedSeason !== undefined &&
              (episodesQuery.data?.length ?? 0) > 0 &&
              (() => {
                const allWatched = (episodesQuery.data ?? []).every((ep) => ep.isWatched);
                return (
                  <Button
                    variant={allWatched ? "outline" : "default"}
                    size="sm"
                    disabled={isProgressPending}
                    onClick={() =>
                      toggleSeasonProgressMutation.mutate({
                        seasonNumber: selectedSeason,
                        allWatched,
                      })
                    }
                  >
                    <Check className="h-4 w-4" />
                    <span>
                      {allWatched
                        ? t("shows:detail.unmarkSeasonWatched")
                        : t("shows:detail.markSeasonWatched")}
                    </span>
                  </Button>
                );
              })()}
          </div>
        </div>

        {(episodesQuery.data?.length ?? 0) > 0 && (
          <div className="space-y-2">
            <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
              <div className="relative flex-1 sm:max-w-md">
                <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-[var(--text-muted)]" />
                <Input
                  type="search"
                  value={episodeSearch}
                  onChange={(e) => setEpisodeSearch(e.target.value)}
                  aria-label={t("shows:detail.episodeSearchAria")}
                  placeholder={t("shows:detail.episodeSearchPlaceholder")}
                  className="pl-9 pr-9"
                />
                {episodeSearch.length > 0 && (
                  <button
                    type="button"
                    onClick={() => setEpisodeSearch("")}
                    aria-label={t("shows:detail.clearEpisodeSearch")}
                    className="absolute right-2 top-1/2 -translate-y-1/2 rounded-md p-1 text-[var(--text-muted)] transition-colors hover:bg-[var(--bg-surface)] hover:text-[var(--text-main)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 cursor-pointer"
                  >
                    <X className="h-4 w-4" />
                  </button>
                )}
              </div>
              <div
                role="group"
                aria-label={t("shows:detail.episodeFilterGroupAria")}
                className="flex flex-wrap items-center gap-1.5"
              >
                {(
                  [
                    {
                      value: "all",
                      label: t("shows:detail.filterAllEpisodes", { count: episodesQuery.data?.length ?? 0 }),
                    },
                    {
                      value: "unwatched",
                      label: t("shows:detail.filterUnwatchedEpisodes", { count: unwatchedInSeasonCount }),
                    },
                    {
                      value: "watched",
                      label: t("shows:detail.filterWatchedEpisodes", { count: watchedInSeasonCount }),
                    },
                  ] as const
                ).map((option) => (
                  <Button
                    key={option.value}
                    variant={episodeWatchFilter === option.value ? "default" : "secondary"}
                    size="sm"
                    aria-pressed={episodeWatchFilter === option.value}
                    onClick={() => setEpisodeWatchFilter(option.value)}
                  >
                    {option.label}
                  </Button>
                ))}
              </div>
            </div>
            <p
              aria-live="polite"
              className={hasActiveEpisodeFilter ? "text-xs text-[var(--text-muted)]" : "sr-only"}
            >
              {hasActiveEpisodeFilter
                ? t("shows:detail.filteredEpisodesSummary", {
                    shown: filteredEpisodes.length,
                    total: episodesQuery.data?.length ?? 0,
                  })
                : ""}
            </p>
          </div>
        )}

        {selectedSeason === undefined && show.seasons.length === 0 ? (
          <Card className="p-8 text-center">
            <p className="text-sm text-[var(--text-muted)]">{t("shows:detail.noEpisodesInSeason")}</p>
          </Card>
        ) : selectedSeason === undefined || episodesQuery.isLoading ? (
          <div className="space-y-2">
            {Array.from({ length: 4 }).map((_, i) => (
              <Skeleton key={i} className="h-20 w-full" />
            ))}
          </div>
        ) : episodesQuery.isError ? (
          <ErrorBlock onRetry={() => void episodesQuery.refetch()} />
        ) : (episodesQuery.data?.length ?? 0) === 0 ? (
          <Card className="p-8 text-center">
            <p className="text-sm text-[var(--text-muted)]">{t("shows:detail.noEpisodesInSeason")}</p>
          </Card>
        ) : (episodesQuery.data?.length ?? 0) > 0 && filteredEpisodes.length === 0 ? (
          <Card className="flex flex-col items-center justify-center gap-3 p-8 text-center">
            <p className="text-sm text-[var(--text-muted)]">{t("shows:detail.noMatchingEpisodes")}</p>
            <Button
              variant="secondary"
              size="sm"
              onClick={() => {
                setEpisodeSearch("");
                setEpisodeWatchFilter("all");
              }}
            >
              {t("shows:resetFilters")}
            </Button>
          </Card>
        ) : (
          <div className="space-y-2.5">
            {filteredEpisodes.map((ep) => {
              const code = formatEpisodeCode(ep.seasonNumber, ep.episodeNumber, lang);
              return (
                <Card key={ep.id} className="flex items-start justify-between gap-4 p-4">
                  <div className="min-w-0 flex-1 space-y-1">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-mono text-xs font-bold text-violet-700 dark:text-violet-300">
                        {code}
                      </span>
                      <h3 className="text-sm font-semibold">{ep.name || code}</h3>
                      {ep.runtime && (
                        <span className="text-xs text-[var(--text-muted)]">
                          {t("shows:detail.runtimeMinutes", { minutes: ep.runtime })}
                        </span>
                      )}
                    </div>
                    {ep.overview && (
                      <p className="line-clamp-2 text-xs text-[var(--text-muted)]">{ep.overview}</p>
                    )}
                    {ep.releases.length > 0 && (
                      <div className="flex flex-wrap items-center gap-2 pt-1">
                        {ep.releases.map((r) => {
                          const fmt = formatReleaseDateTime(
                            r.scheduledAtUtc,
                            r.isTimeKnown,
                            preferences.timeZone,
                            lang,
                            t("common:badges.timeUnknown"),
                          );
                          return (
                            <span
                              key={r.id}
                              className="inline-flex items-center gap-1.5 text-xs text-[var(--text-muted)]"
                            >
                              <ReleaseStatusBadge status={r.status} />
                              <span>
                                {r.countryCode}: {fmt.dateLabel} · {fmt.timeLabel}
                              </span>
                            </span>
                          );
                        })}
                      </div>
                    )}
                  </div>
                  <div className="flex shrink-0 items-center gap-2">
                    {!((ep.seasonNumber === 1 || ep.seasonNumber === 0) && ep.episodeNumber === 1) && (
                      <Button
                        variant="ghost"
                        size="sm"
                        disabled={isProgressPending}
                        onClick={() => markUpToMutation.mutate(ep)}
                        aria-label={t("shows:detail.markWatchedUpToAria", { code })}
                        title={t("shows:detail.markWatchedUpToHere")}
                      >
                        <CheckCheck className="h-4 w-4" />
                        <span className="hidden md:inline">{t("shows:detail.markWatchedUpToHere")}</span>
                      </Button>
                    )}
                    <Button
                      variant={ep.isWatched ? "default" : "outline"}
                      size="sm"
                      disabled={isProgressPending}
                      onClick={() => toggleProgressMutation.mutate(ep)}
                      aria-label={ep.isWatched ? t("common:badges.watched") : t("common:badges.markWatched")}
                    >
                      <Check className="h-4 w-4" />
                      <span className="hidden sm:inline">
                        {ep.isWatched ? t("common:badges.watched") : t("common:badges.markWatched")}
                      </span>
                    </Button>
                  </div>
                </Card>
              );
            })}
          </div>
        )}
      </section>

      <ShowRecommendationsSection showId={show.id} />

      {/* External links & attribution */}
      {(show.externalIds.length > 0 || show.attribution.length > 0) && (
        <section className="flex flex-wrap items-center justify-between gap-4 border-t border-[var(--border-subtle)] pt-6 text-xs text-[var(--text-muted)]">
          <div className="flex flex-wrap items-center gap-3">
            <span className="font-semibold text-[var(--text-main)]">{t("shows:detail.externalLinks")}:</span>
            {show.externalIds
              .filter((e) => e.url)
              .map((e) => (
                <a
                  key={`${e.provider}-${e.externalId}`}
                  href={e.url!}
                  target="_blank"
                  rel="noreferrer"
                  className="inline-flex items-center gap-1 text-violet-700 dark:text-violet-400 hover:underline"
                >
                  {e.provider.toUpperCase()}
                  <ExternalLink className="h-3 w-3" />
                </a>
              ))}
          </div>
          <div className="space-y-0.5">
            {show.attribution.map((line, i) => (
              <p key={i}>{line}</p>
            ))}
          </div>
        </section>
      )}
    </div>
  );
}
