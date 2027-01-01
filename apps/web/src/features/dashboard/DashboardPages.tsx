import * as React from "react";
import { Link } from "react-router";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import { Bell, Calendar, Check, CheckCircle2, Compass, Globe2, Radio, Sparkles } from "lucide-react";
import type { Language, ShowSummaryDto } from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { setAppLanguage } from "@/lib/i18n";
import { useEpisodeWatchToggle } from "@/hooks/useEpisodeWatchToggle";
import { useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import { DashboardOnboarding, OnboardingNextStepsBanner } from "@/features/dashboard/DashboardOnboarding";
import {
  clearOnboardingStatus,
  getOnboardingStatus,
  setOnboardingStatus,
  type OnboardingStorageStatus,
} from "@/features/dashboard/onboardingStorage";
import { PersonalizedRecommendationsSection } from "@/features/shows/PersonalizedRecommendationsSection";
import {
  api,
  formatCountryName,
  formatEpisodeCode,
  formatReleaseDateTime,
  getLocalHourInTimeZone,
} from "@/lib/utils";
import { Badge, Button, buttonVariants, Card, Skeleton } from "@/components/ui/primitives";
import {
  EmptyBlock,
  EpisodeReleaseCard,
  ErrorBlock,
  PosterArtwork,
  ReleaseStatusBadge,
  ShowPosterCard,
} from "@/components/shared";

export function LandingPage() {
  const { t, i18n } = useTranslation(["dashboard", "common"]);
  const currentLang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  return (
    <div className="min-h-screen bg-[var(--bg-primary)] text-[var(--text-main)]">
      <header className="mx-auto flex max-w-6xl items-center justify-between px-4 py-6 sm:px-6">
        <div className="flex items-center gap-2.5">
          <div className="flex h-10 w-10 items-center justify-center rounded-xl bg-gradient-to-br from-violet-600 to-cyan-500 text-white shadow">
            <Radio className="h-5 w-5" aria-hidden="true" />
          </div>
          <span className="text-lg font-bold tracking-tight">{t("common:appName")}</span>
        </div>
        <div className="flex items-center gap-3">
          <div
            role="group"
            aria-label={t("common:a11y.languageSwitcher")}
            className="flex items-center gap-1 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1 text-xs"
          >
            <button
              type="button"
              aria-pressed={currentLang === "en"}
              onClick={() => setAppLanguage("en")}
              className={`rounded px-2 py-1 font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${currentLang === "en" ? "bg-violet-600 text-white" : "text-[var(--text-muted)]"}`}
            >
              EN
            </button>
            <button
              type="button"
              aria-pressed={currentLang === "tr"}
              onClick={() => setAppLanguage("tr")}
              className={`rounded px-2 py-1 font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${currentLang === "tr" ? "bg-violet-600 text-white" : "text-[var(--text-muted)]"}`}
            >
              TR
            </button>
          </div>
          <Link to="/login" className={buttonVariants({ variant: "ghost", size: "sm" })}>
            {t("dashboard:landing.ctaSecondary")}
          </Link>
          <Link to="/register" className={buttonVariants({ size: "sm" })}>
            {t("dashboard:landing.ctaPrimary")}
          </Link>
        </div>
      </header>

      <main className="mx-auto max-w-6xl px-4 py-14 sm:px-6 lg:py-20">
        <div className="mx-auto max-w-3xl text-center">
          <Badge variant="cyan" className="px-3 py-1 text-xs">
            <Sparkles className="h-3.5 w-3.5" aria-hidden="true" />
            {t("dashboard:landing.badge")}
          </Badge>
          <h1 className="mt-6 text-4xl font-extrabold tracking-tight sm:text-6xl bg-gradient-to-r from-slate-900 via-violet-700 to-cyan-700 dark:from-white dark:via-violet-200 dark:to-cyan-300 bg-clip-text text-transparent">
            {t("dashboard:landing.heroTitle")}
          </h1>
          <p className="mt-5 text-base sm:text-lg text-[var(--text-muted)] leading-relaxed">
            {t("dashboard:landing.heroSubtitle")}
          </p>
          <div className="mt-8 flex flex-wrap items-center justify-center gap-4">
            <Link to="/register" className={buttonVariants({ size: "lg" })}>
              {t("dashboard:landing.ctaPrimary")}
            </Link>
            <Link to="/login" className={buttonVariants({ variant: "secondary", size: "lg" })}>
              {t("dashboard:landing.ctaSecondary")}
            </Link>
          </div>
        </div>

        <div className="mt-16 grid gap-6 md:grid-cols-3">
          <Card className="p-6">
            <Globe2 className="h-8 w-8 text-cyan-800 dark:text-cyan-400" aria-hidden="true" />
            <h2 className="mt-4 text-lg font-semibold">{t("dashboard:landing.featureRegionalTitle")}</h2>
            <p className="mt-2 text-sm text-[var(--text-muted)]">
              {t("dashboard:landing.featureRegionalDesc")}
            </p>
          </Card>
          <Card className="p-6">
            <Bell className="h-8 w-8 text-violet-700 dark:text-violet-400" aria-hidden="true" />
            <h2 className="mt-4 text-lg font-semibold">{t("dashboard:landing.featureRemindersTitle")}</h2>
            <p className="mt-2 text-sm text-[var(--text-muted)]">
              {t("dashboard:landing.featureRemindersDesc")}
            </p>
          </Card>
          <Card className="p-6">
            <CheckCircle2 className="h-8 w-8 text-emerald-800 dark:text-emerald-400" aria-hidden="true" />
            <h2 className="mt-4 text-lg font-semibold">{t("dashboard:landing.featureVerifiedTitle")}</h2>
            <p className="mt-2 text-sm text-[var(--text-muted)]">
              {t("dashboard:landing.featureVerifiedDesc")}
            </p>
          </Card>
        </div>
      </main>
    </div>
  );
}

export function DashboardPage() {
  const { t, i18n } = useTranslation(["dashboard", "common"]);
  const { user, preferences, primaryCountry, getActiveUserId } = useAuth();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;
  const [missedDays, setMissedDays] = React.useState<7 | 14>(14);
  const { toggleWatched, markWatched, isEpisodePending } = useEpisodeWatchToggle();

  const [onboardingStatus, setOnboardingStatusState] = React.useState<OnboardingStorageStatus | null>(() =>
    getOnboardingStatus(user?.id),
  );
  const [activeOnboardingUserId, setActiveOnboardingUserId] = React.useState<string | null>(null);
  const [recentDataUserId, setRecentDataUserId] = React.useState<string | null>(() => user?.id ?? null);
  const [hasSeenActivity, setHasSeenActivity] = React.useState(false);
  const [followedInSession, setFollowedInSession] = React.useState<Map<string, string>>(() => new Map());
  const [showPostOnboardingBanner, setShowPostOnboardingBanner] = React.useState(false);
  const [postFollowBannerDismissed, setPostFollowBannerDismissed] = React.useState(false);
  const prevDashboardUserIdRef = React.useRef<string | null>(user?.id ?? null);

  const followedInSessionCount = followedInSession.size;
  const followedShowTitle = React.useMemo(() => {
    let lastTitle: string | null = null;
    for (const title of followedInSession.values()) {
      lastTitle = title;
    }
    return lastTitle;
  }, [followedInSession]);

  React.useEffect(() => {
    setOnboardingStatusState(getOnboardingStatus(user?.id));
    setActiveOnboardingUserId(null);
    setHasSeenActivity(false);
    setFollowedInSession(new Map());
    setShowPostOnboardingBanner(false);
    setPostFollowBannerDismissed(false);
  }, [user?.id]);

  const upNextQuery = useQuery({
    queryKey: ["progress", "up-next"],
    queryFn: () => api.progress.upNext(),
  });

  const missedQuery = useQuery({
    queryKey: ["calendar", "missed", missedDays],
    queryFn: () => api.calendar.missed({ days: missedDays, limit: 10 }),
  });

  const upcomingQuery = useQuery({
    queryKey: ["calendar", "upcoming"],
    queryFn: () => api.calendar.upcoming(10),
  });

  const todayQuery = useQuery({
    queryKey: ["calendar", "today"],
    queryFn: () => api.calendar.today(),
  });

  const recentQuery = useQuery({
    queryKey: ["watchlist", "recent"],
    queryFn: async () => {
      const requestUserId = getActiveUserId();
      const data = await api.watchlist.list({ sort: "added_desc", page: 1, pageSize: 6 });
      if (getActiveUserId() === requestUserId) {
        setRecentDataUserId(requestUserId);
      }
      return data;
    },
  });

  const hasFollowedShows = (recentQuery.data?.totalCount ?? 0) > 0;
  const hasFollowedTodayItems = (todayQuery.data ?? []).some((item) => item.isFollowed);
  const hasUserOwnedDashboardActivity =
    hasFollowedShows ||
    (upNextQuery.data?.length ?? 0) > 0 ||
    (missedQuery.data?.length ?? 0) > 0 ||
    (upcomingQuery.data?.length ?? 0) > 0 ||
    hasFollowedTodayItems;

  const recentDataMatchesUser = Boolean(user?.id) && recentDataUserId === user?.id;
  const isSessionActiveForCurrentUser = Boolean(user?.id) && activeOnboardingUserId === user?.id;

  const allDashboardQueriesSucceeded =
    upNextQuery.isSuccess &&
    missedQuery.isSuccess &&
    upcomingQuery.isSuccess &&
    todayQuery.isSuccess &&
    recentQuery.isSuccess;

  const hasPendingStaleActivityQuery =
    (recentQuery.isStale && recentQuery.isFetching) ||
    (upNextQuery.isStale && upNextQuery.isFetching) ||
    (missedQuery.isStale && missedQuery.isFetching) ||
    (upcomingQuery.isStale && upcomingQuery.isFetching) ||
    (todayQuery.isStale && todayQuery.isFetching);

  const isEligibleForAutoOnboarding =
    recentDataMatchesUser &&
    onboardingStatus === null &&
    !hasSeenActivity &&
    allDashboardQueriesSucceeded &&
    !hasPendingStaleActivityQuery &&
    !hasUserOwnedDashboardActivity;

  React.useEffect(() => {
    if (isEligibleForAutoOnboarding && user?.id && activeOnboardingUserId !== user.id) {
      setActiveOnboardingUserId(user.id);
    }
  }, [activeOnboardingUserId, isEligibleForAutoOnboarding, user?.id]);

  React.useEffect(() => {
    if (!recentDataMatchesUser || isSessionActiveForCurrentUser || hasPendingStaleActivityQuery) {
      return;
    }
    if (hasUserOwnedDashboardActivity) {
      setHasSeenActivity(true);
      if (user?.id && onboardingStatus !== "completed") {
        setOnboardingStatus(user.id, "completed");
        setOnboardingStatusState("completed");
      }
    }
  }, [
    hasPendingStaleActivityQuery,
    hasUserOwnedDashboardActivity,
    isSessionActiveForCurrentUser,
    onboardingStatus,
    recentDataMatchesUser,
    user?.id,
  ]);

  React.useEffect(() => {
    const nextUserId = user?.id ?? null;
    if (
      prevDashboardUserIdRef.current !== null &&
      prevDashboardUserIdRef.current !== nextUserId &&
      nextUserId
    ) {
      void upNextQuery.refetch();
      void missedQuery.refetch();
      void upcomingQuery.refetch();
      void todayQuery.refetch();
      void recentQuery.refetch();
    }
    prevDashboardUserIdRef.current = nextUserId;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [user?.id]);

  const showOnboarding = isSessionActiveForCurrentUser || isEligibleForAutoOnboarding;
  const showResumeOnboardingBanner =
    !showOnboarding &&
    recentDataMatchesUser &&
    recentQuery.isSuccess &&
    !hasPendingStaleActivityQuery &&
    !hasUserOwnedDashboardActivity &&
    onboardingStatus === "dismissed";

  const shouldRenderPostOnboardingBanner =
    showPostOnboardingBanner && !postFollowBannerDismissed && !showOnboarding;

  const postOnboardingServicesQuery = useUserStreamingServices({
    enabled: shouldRenderPostOnboardingBanner,
  });
  const hasSavedServices = (postOnboardingServicesQuery.data?.items?.length ?? 0) > 0;

  const showRecommendations =
    !showOnboarding &&
    recentDataMatchesUser &&
    recentQuery.isSuccess &&
    !(recentQuery.isStale && recentQuery.isFetching) &&
    hasFollowedShows;

  const handleDismissOnboarding = () => {
    const nextStatus: OnboardingStorageStatus =
      hasFollowedShows || followedInSessionCount > 0 ? "completed" : "dismissed";
    setOnboardingStatus(user?.id, nextStatus);
    setOnboardingStatusState(nextStatus);
    setActiveOnboardingUserId(null);
  };

  const handleCompleteOnboarding = () => {
    setOnboardingStatus(user?.id, "completed");
    setOnboardingStatusState("completed");
    setActiveOnboardingUserId(null);
    setHasSeenActivity(true);
    setShowPostOnboardingBanner(true);
    setPostFollowBannerDismissed(false);
  };

  const handleResumeOnboarding = () => {
    clearOnboardingStatus(user?.id);
    setOnboardingStatusState(null);
    setHasSeenActivity(false);
    setFollowedInSession(new Map());
    setShowPostOnboardingBanner(false);
    setPostFollowBannerDismissed(false);
    setActiveOnboardingUserId(user?.id ?? null);
  };

  const handleOnboardingShowFollowed = (show: ShowSummaryDto) => {
    setFollowedInSession((prev) => {
      const next = new Map(prev);
      next.delete(show.sourceKey);
      next.set(show.sourceKey, show.title);
      return next;
    });
  };

  const handleOnboardingShowUnfollowed = (show: ShowSummaryDto) => {
    setFollowedInSession((prev) => {
      if (!prev.has(show.sourceKey)) return prev;
      const next = new Map(prev);
      next.delete(show.sourceKey);
      return next;
    });
  };

  const hour = getLocalHourInTimeZone(new Date(), preferences.timeZone);
  const greetingKey = hour < 12 ? "greetingMorning" : hour < 18 ? "greetingAfternoon" : "greetingEvening";
  const countryName = formatCountryName(primaryCountry, lang, t("common:badges.worldwide"));

  return (
    <div className="space-y-10">
      {/* Greeting header */}
      <section
        aria-labelledby="dashboard-greeting-heading"
        className="rounded-3xl border border-violet-500/25 bg-gradient-to-br from-violet-500/10 via-[var(--bg-surface)] to-cyan-500/10 dark:from-violet-950/50 dark:via-[var(--bg-surface)] dark:to-cyan-950/30 p-6 sm:p-8"
      >
        <h1 id="dashboard-greeting-heading" className="text-2xl font-bold tracking-tight sm:text-3xl">
          {t(`dashboard:${greetingKey}`, { name: user?.displayName ?? "" })}
        </h1>
        <p className="mt-1.5 text-sm text-[var(--text-muted)]">
          {t("dashboard:regionHint", { country: countryName, timeZone: preferences.timeZone })}
        </p>

        {/* Quick actions */}
        <div className="mt-6 grid gap-3 sm:grid-cols-3">
          <Link
            to="/discover"
            className="block rounded-2xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
          >
            <Card className="flex items-start gap-3 p-4 transition-colors hover:border-violet-500/50">
              <Compass
                className="mt-0.5 h-5 w-5 shrink-0 text-violet-700 dark:text-violet-400"
                aria-hidden="true"
              />
              <div>
                <p className="text-sm font-semibold">{t("dashboard:actionDiscover")}</p>
                <p className="mt-0.5 text-xs text-[var(--text-muted)]">{t("dashboard:actionDiscoverDesc")}</p>
              </div>
            </Card>
          </Link>
          <Link
            to="/calendar"
            className="block rounded-2xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
          >
            <Card className="flex items-start gap-3 p-4 transition-colors hover:border-cyan-500/50">
              <Calendar
                className="mt-0.5 h-5 w-5 shrink-0 text-cyan-800 dark:text-cyan-400"
                aria-hidden="true"
              />
              <div>
                <p className="text-sm font-semibold">{t("dashboard:actionCalendar")}</p>
                <p className="mt-0.5 text-xs text-[var(--text-muted)]">{t("dashboard:actionCalendarDesc")}</p>
              </div>
            </Card>
          </Link>
          <Link
            to="/notifications?tab=rules"
            className="block rounded-2xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
          >
            <Card className="flex items-start gap-3 p-4 transition-colors hover:border-emerald-500/50">
              <Bell
                className="mt-0.5 h-5 w-5 shrink-0 text-emerald-800 dark:text-emerald-400"
                aria-hidden="true"
              />
              <div>
                <p className="text-sm font-semibold">{t("dashboard:actionReminders")}</p>
                <p className="mt-0.5 text-xs text-[var(--text-muted)]">
                  {t("dashboard:actionRemindersDesc")}
                </p>
              </div>
            </Card>
          </Link>
        </div>
      </section>

      {/* Resume dismissed onboarding banner for zero-followed users */}
      {showResumeOnboardingBanner && (
        <section
          aria-labelledby="onboarding-resume-heading"
          className="rounded-2xl border border-violet-500/35 bg-violet-500/10 p-5"
        >
          <div className="flex flex-col gap-4 sm:flex-row sm:items-center sm:justify-between">
            <div className="flex items-start gap-3">
              <Sparkles
                className="mt-0.5 h-5 w-5 shrink-0 text-violet-700 dark:text-violet-300"
                aria-hidden="true"
              />
              <div className="space-y-1">
                <h2 id="onboarding-resume-heading" className="text-base font-bold text-[var(--text-main)]">
                  {t("dashboard:onboarding.resumeTitle")}
                </h2>
                <p className="text-xs text-[var(--text-muted)]">
                  {t("dashboard:onboarding.resumeDescription")}
                </p>
              </div>
            </div>
            <Button type="button" size="sm" onClick={handleResumeOnboarding} className="shrink-0 min-h-10">
              <Sparkles className="h-4 w-4" aria-hidden="true" />
              <span>{t("dashboard:onboarding.resumeButton")}</span>
            </Button>
          </div>
        </section>
      )}

      {/* Post-onboarding CTA banner for reminders, Web Push & streaming services */}
      {shouldRenderPostOnboardingBanner && (
        <OnboardingNextStepsBanner
          followedShowTitle={followedShowTitle}
          hasSavedServices={hasSavedServices}
          onDismiss={() => setPostFollowBannerDismissed(true)}
        />
      )}

      {showOnboarding ? (
        <DashboardOnboarding
          onDismiss={handleDismissOnboarding}
          onComplete={handleCompleteOnboarding}
          onShowFollowed={handleOnboardingShowFollowed}
          onShowUnfollowed={handleOnboardingShowUnfollowed}
          followedCount={followedInSessionCount}
        />
      ) : (
        <>
          {/* Up next to watch */}
          <section aria-labelledby="dashboard-up-next-heading" className="space-y-4">
            <div className="flex items-center justify-between">
              <h2 id="dashboard-up-next-heading" className="text-lg font-bold tracking-tight">
                {t("dashboard:upNextTitle")}
              </h2>
              <Link
                to="/my-shows"
                className="rounded text-xs font-semibold text-violet-700 dark:text-violet-400 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
              >
                {t("common:nav.myShows")} →
              </Link>
            </div>
            {upNextQuery.isLoading ? (
              <div className="grid gap-3 md:grid-cols-2">
                {Array.from({ length: 2 }).map((_, i) => (
                  <Skeleton key={i} className="h-28 w-full" />
                ))}
              </div>
            ) : upNextQuery.isError ? (
              <ErrorBlock onRetry={() => void upNextQuery.refetch()} />
            ) : upNextQuery.data && upNextQuery.data.length > 0 ? (
              <div className="grid gap-3 md:grid-cols-2">
                {upNextQuery.data.map((item) => {
                  const code = formatEpisodeCode(item.seasonNumber, item.episodeNumber, lang);
                  const isPending = isEpisodePending(item.episodeId);
                  const airLabel = item.scheduledAtUtc
                    ? formatReleaseDateTime(
                        item.scheduledAtUtc,
                        item.isTimeKnown,
                        preferences.timeZone,
                        lang,
                        t("common:badges.timeUnknown"),
                      ).dateLabel
                    : item.airDate
                      ? formatReleaseDateTime(
                          `${item.airDate}T12:00:00Z`,
                          false,
                          preferences.timeZone,
                          lang,
                          t("common:badges.timeUnknown"),
                        ).dateLabel
                      : null;

                  return (
                    <Card key={item.showId} className="flex items-center gap-3.5 p-3.5">
                      <Link
                        to={`/shows/${item.showId}`}
                        tabIndex={-1}
                        aria-hidden="true"
                        className="w-14 shrink-0"
                      >
                        <PosterArtwork url={item.posterUrl} title={item.showTitle} />
                      </Link>
                      <div className="min-w-0 flex-1 space-y-1">
                        <Link
                          to={`/shows/${item.showId}`}
                          className="block truncate rounded text-sm font-bold hover:text-violet-700 dark:hover:text-violet-400 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
                        >
                          {item.showTitle}
                        </Link>
                        <p className="truncate text-xs text-[var(--text-main)]/90">
                          <span className="font-mono font-semibold text-violet-700 dark:text-violet-300">
                            {code}
                          </span>
                          {item.episodeName ? ` · ${item.episodeName}` : ""}
                        </p>
                        <div className="flex flex-wrap items-center gap-2 text-[11px] text-[var(--text-muted)]">
                          {airLabel && <span>{airLabel}</span>}
                          <Badge variant="muted">
                            {t("dashboard:upNextRemaining", { count: item.remainingAiredUnwatchedCount })}
                          </Badge>
                        </div>
                      </div>
                      <Button
                        size="sm"
                        variant="outline"
                        disabled={isPending}
                        onClick={() => markWatched(item)}
                        aria-label={`${t("common:badges.markWatched")} ${item.showTitle} ${code}`}
                        className="shrink-0 min-h-10"
                      >
                        <Check className="h-4 w-4" aria-hidden="true" />
                        <span className="hidden sm:inline">{t("common:badges.markWatched")}</span>
                      </Button>
                    </Card>
                  );
                })}
              </div>
            ) : (
              <EmptyBlock
                title={t("dashboard:upNextEmpty")}
                action={
                  <Link to="/discover" className={buttonVariants({ size: "sm" })}>
                    {t("dashboard:actionDiscover")}
                  </Link>
                }
              />
            )}
          </section>

          {/* Recently aired & unwatched (Missed) */}
          <section aria-labelledby="dashboard-missed-heading" className="space-y-4">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h2 id="dashboard-missed-heading" className="text-lg font-bold tracking-tight">
                {t("dashboard:missedTitle")}
              </h2>
              <div
                role="group"
                aria-label={t("dashboard:missedWindowLabel")}
                className="flex items-center gap-1 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1 text-xs"
              >
                <button
                  type="button"
                  aria-pressed={missedDays === 7}
                  onClick={() => setMissedDays(7)}
                  className={`rounded px-2.5 py-1 font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${missedDays === 7 ? "bg-violet-600 text-white" : "text-[var(--text-muted)] hover:text-[var(--text-main)]"}`}
                >
                  {t("dashboard:missedDays7")}
                </button>
                <button
                  type="button"
                  aria-pressed={missedDays === 14}
                  onClick={() => setMissedDays(14)}
                  className={`rounded px-2.5 py-1 font-medium cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${missedDays === 14 ? "bg-violet-600 text-white" : "text-[var(--text-muted)] hover:text-[var(--text-main)]"}`}
                >
                  {t("dashboard:missedDays14")}
                </button>
              </div>
            </div>
            {missedQuery.isLoading ? (
              <div className="grid gap-3 md:grid-cols-2">
                {Array.from({ length: 2 }).map((_, i) => (
                  <Skeleton key={i} className="h-28 w-full" />
                ))}
              </div>
            ) : missedQuery.isError ? (
              <ErrorBlock onRetry={() => void missedQuery.refetch()} />
            ) : missedQuery.data && missedQuery.data.length > 0 ? (
              <div className="grid gap-3 md:grid-cols-2">
                {missedQuery.data.map((item) => {
                  const code = formatEpisodeCode(item.seasonNumber, item.episodeNumber, lang);
                  const isPending = isEpisodePending(item.episodeId);
                  const { dateLabel, timeLabel } = formatReleaseDateTime(
                    item.scheduledAtUtc,
                    item.isTimeKnown,
                    preferences.timeZone,
                    lang,
                    t("common:badges.timeUnknown"),
                  );
                  const itemCountryLabel = formatCountryName(
                    item.countryCode,
                    lang,
                    t("common:badges.worldwide"),
                  );

                  return (
                    <Card
                      key={item.releaseId}
                      className="flex items-center gap-3.5 p-3.5 transition-colors hover:border-violet-500/40"
                    >
                      <Link
                        to={`/shows/${item.showId}`}
                        tabIndex={-1}
                        aria-hidden="true"
                        className="w-14 shrink-0"
                      >
                        <PosterArtwork url={item.posterUrl} title={item.showTitle} className="rounded-lg" />
                      </Link>
                      <div className="min-w-0 flex-1 space-y-1">
                        <div className="flex flex-wrap items-center gap-1.5">
                          <ReleaseStatusBadge status={item.status} />
                          {item.isDemo && <Badge variant="warning">{t("common:badges.demo")}</Badge>}
                        </div>
                        <Link
                          to={`/shows/${item.showId}`}
                          className="block truncate rounded text-sm font-bold hover:text-violet-700 dark:hover:text-violet-400 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
                        >
                          {item.showTitle}
                        </Link>
                        <p className="truncate text-xs text-[var(--text-main)]/90">
                          <span className="font-mono font-semibold text-violet-700 dark:text-violet-300">
                            {code}
                          </span>
                          {item.episodeName ? ` · ${item.episodeName}` : ""}
                        </p>
                        <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-[11px] text-[var(--text-muted)]">
                          <span className="font-medium text-[var(--text-main)]">
                            {dateLabel} · {timeLabel}
                          </span>
                          <span className="inline-flex items-center gap-1">
                            <Globe2
                              className="h-3.5 w-3.5 text-cyan-800 dark:text-cyan-400"
                              aria-hidden="true"
                            />
                            {item.isRegionalMatch
                              ? itemCountryLabel
                              : t("common:badges.originalBroadcast", { country: item.countryCode })}
                          </span>
                          {(item.platform?.name || item.network) && (
                            <span className="text-violet-700 dark:text-violet-300">
                              {item.platform?.name ?? item.network}
                            </span>
                          )}
                        </div>
                      </div>
                      <Button
                        size="sm"
                        variant="outline"
                        disabled={isPending}
                        onClick={() => markWatched(item)}
                        aria-label={`${t("common:badges.markWatched")} ${item.showTitle} ${code}`}
                        className="shrink-0 min-h-10"
                      >
                        <Check className="h-4 w-4" aria-hidden="true" />
                        <span className="hidden sm:inline">{t("common:badges.markWatched")}</span>
                      </Button>
                    </Card>
                  );
                })}
              </div>
            ) : (
              <EmptyBlock title={t("dashboard:missedEmpty", { days: missedDays })} />
            )}
          </section>

          {/* Upcoming episodes */}
          <section aria-labelledby="dashboard-upcoming-heading" className="space-y-4">
            <div className="flex items-center justify-between">
              <h2 id="dashboard-upcoming-heading" className="text-lg font-bold tracking-tight">
                {t("dashboard:upcomingTitle")}
              </h2>
              <Link
                to="/calendar"
                className="rounded text-xs font-semibold text-violet-700 dark:text-violet-400 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
              >
                {t("common:nav.calendar")} →
              </Link>
            </div>
            {upcomingQuery.isLoading ? (
              <div className="grid gap-3 md:grid-cols-2">
                {Array.from({ length: 4 }).map((_, i) => (
                  <Skeleton key={i} className="h-28 w-full" />
                ))}
              </div>
            ) : upcomingQuery.isError ? (
              <ErrorBlock onRetry={() => void upcomingQuery.refetch()} />
            ) : upcomingQuery.data && upcomingQuery.data.length > 0 ? (
              <div className="grid gap-3 md:grid-cols-2">
                {upcomingQuery.data.map((item) => (
                  <EpisodeReleaseCard
                    key={item.releaseId}
                    item={item}
                    timeZone={preferences.timeZone}
                    lang={lang}
                    onToggleWatched={toggleWatched}
                    isWatchPending={isEpisodePending(item.episodeId)}
                  />
                ))}
              </div>
            ) : (
              <EmptyBlock
                title={t("dashboard:upcomingEmpty")}
                action={
                  <Link to="/discover" className={buttonVariants({ size: "sm" })}>
                    {t("dashboard:actionDiscover")}
                  </Link>
                }
              />
            )}
          </section>

          {/* Today's releases */}
          <section aria-labelledby="dashboard-today-heading" className="space-y-4">
            <h2 id="dashboard-today-heading" className="text-lg font-bold tracking-tight">
              {t("dashboard:todayTitle")}
            </h2>
            {todayQuery.isLoading ? (
              <div className="grid gap-3 md:grid-cols-2">
                <Skeleton className="h-28 w-full" />
                <Skeleton className="h-28 w-full" />
              </div>
            ) : todayQuery.isError ? (
              <ErrorBlock onRetry={() => void todayQuery.refetch()} />
            ) : todayQuery.data && todayQuery.data.length > 0 ? (
              <div className="grid gap-3 md:grid-cols-2">
                {todayQuery.data.map((item) => (
                  <EpisodeReleaseCard
                    key={item.releaseId}
                    item={item}
                    timeZone={preferences.timeZone}
                    lang={lang}
                    onToggleWatched={toggleWatched}
                    isWatchPending={isEpisodePending(item.episodeId)}
                  />
                ))}
              </div>
            ) : (
              <EmptyBlock title={t("dashboard:todayEmpty")} />
            )}
          </section>

          {/* Recently added */}
          <section aria-labelledby="dashboard-recent-heading" className="space-y-4">
            <div className="flex items-center justify-between">
              <h2 id="dashboard-recent-heading" className="text-lg font-bold tracking-tight">
                {t("dashboard:recentlyAddedTitle")}
              </h2>
              <Link
                to="/my-shows"
                className="rounded text-xs font-semibold text-violet-700 dark:text-violet-400 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
              >
                {t("common:nav.myShows")} →
              </Link>
            </div>
            {recentQuery.isLoading ? (
              <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-6">
                {Array.from({ length: 6 }).map((_, i) => (
                  <Skeleton key={i} className="aspect-[2/3] w-full" />
                ))}
              </div>
            ) : recentQuery.isError ? (
              <ErrorBlock onRetry={() => void recentQuery.refetch()} />
            ) : recentQuery.data && recentQuery.data.items.length > 0 ? (
              <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-6">
                {recentQuery.data.items.map((entry) => (
                  <ShowPosterCard key={entry.show.id ?? entry.show.sourceKey} show={entry.show} />
                ))}
              </div>
            ) : (
              <EmptyBlock title={t("dashboard:recentlyAddedEmpty")} />
            )}
          </section>

          {/* Personalized recommendations */}
          <PersonalizedRecommendationsSection
            enabled={showRecommendations}
            maxItems={6}
            headingId="dashboard-recommended-heading"
            headerAction={
              <Link
                to="/discover"
                className="rounded text-xs font-semibold text-violet-700 dark:text-violet-400 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
              >
                {t("common:nav.discover")} <span aria-hidden="true">→</span>
              </Link>
            }
          />
        </>
      )}
    </div>
  );
}
