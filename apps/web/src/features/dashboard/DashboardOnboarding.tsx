import * as React from "react";
import { Link, useNavigate } from "react-router";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Bell, BellRing, CheckCircle2, Compass, Globe2, Sparkles, X } from "lucide-react";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import type { ShowSummaryDto } from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { useQuickFollow } from "@/hooks/useQuickFollow";
import { api, getSupportedTimeZones } from "@/lib/utils";
import { Button, buttonVariants, Card, Select } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock, PosterGridSkeleton, ShowPosterCard } from "@/components/shared";

export function OnboardingNextStepsBanner({
  followedShowTitle,
  onDismiss,
}: {
  followedShowTitle?: string | null;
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
          <Link to="/settings" className={buttonVariants({ variant: "secondary", size: "sm" })}>
            <span>{t("dashboard:onboarding.enablePushCta")}</span>
          </Link>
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
  onShowFollowed,
}: {
  onDismiss: () => void;
  onShowFollowed: (show: ShowSummaryDto) => void;
}) {
  const { t } = useTranslation(["dashboard", "discover", "common"]);
  const { profile, preferences, primaryCountry, refreshProfile } = useAuth();
  const queryClient = useQueryClient();
  const navigate = useNavigate();

  const [selectedCountry, setSelectedCountry] = React.useState(primaryCountry);
  const [selectedTimeZone, setSelectedTimeZone] = React.useState(preferences.timeZone);
  const [regionSaved, setRegionSaved] = React.useState(false);
  const [regionError, setRegionError] = React.useState<string | null>(null);

  React.useEffect(() => {
    setSelectedCountry(primaryCountry);
  }, [primaryCountry]);

  React.useEffect(() => {
    setSelectedTimeZone(preferences.timeZone);
  }, [preferences.timeZone]);

  const { toggleFollow, openShow, isFollowPending, isImportingShow } = useQuickFollow({
    onFollowSuccess: (show) => {
      onShowFollowed(show);
    },
  });

  const regionsQuery = useQuery({
    queryKey: ["regions"],
    queryFn: () => api.regions.list(),
    staleTime: 300_000,
  });

  const starterTvQuery = useQuery({
    queryKey: ["shows", "popular", "onboarding-tv"],
    queryFn: () => api.shows.popular({ type: "tv", sort: "popular", page: 1 }),
  });

  const starterAnimeQuery = useQuery({
    queryKey: ["shows", "popular", "onboarding-anime"],
    queryFn: () => api.shows.popular({ type: "anime", sort: "popular", page: 1 }),
  });

  const timeZones = React.useMemo(
    () => getSupportedTimeZones(selectedTimeZone || preferences.timeZone),
    [preferences.timeZone, selectedTimeZone],
  );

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

  const handleOpenStarterShow = React.useCallback(
    (show: ShowSummaryDto) => {
      void openShow(show, (path) => void navigate(path));
    },
    [navigate, openShow],
  );

  return (
    <section
      aria-labelledby="dashboard-onboarding-heading"
      className="space-y-6 rounded-3xl border border-violet-500/30 bg-[var(--bg-secondary)] p-6 sm:p-8"
    >
      <div className="flex flex-col gap-3 sm:flex-row sm:items-start sm:justify-between">
        <div className="space-y-1">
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
      <Card className="space-y-4 p-5">
        <div className="flex items-start gap-2.5">
          <Globe2 className="mt-0.5 h-5 w-5 shrink-0 text-cyan-800 dark:text-cyan-400" aria-hidden="true" />
          <div>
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
          <div className="flex-1">
            <label
              htmlFor="onboarding-country"
              className="block text-xs font-medium text-[var(--text-muted)]"
            >
              {t("dashboard:onboarding.countryLabel")}
            </label>
            <Select
              id="onboarding-country"
              value={selectedCountry}
              onChange={(e) => {
                setSelectedCountry(e.target.value);
                setRegionSaved(false);
              }}
              className="mt-1 w-full"
            >
              {regionOptions.map((r) => (
                <option key={r.code} value={r.code}>
                  {r.name === r.code ? r.code : `${r.name} (${r.code})`}
                </option>
              ))}
            </Select>
          </div>

          <div className="flex-1">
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

      {/* Step 2: Follow starter shows */}
      <div className="space-y-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div>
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
    </section>
  );
}
