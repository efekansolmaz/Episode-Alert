import { Link } from "react-router";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import { CalendarClock, CheckCircle2, Clock, Film, Sparkles, Tv } from "lucide-react";
import type { Language, TrackingStatus } from "@episodealert/shared-types";
import { api, formatEpisodeCode } from "@/lib/utils";
import { Badge, buttonVariants, Card, Skeleton } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock } from "@/components/shared";

const STATUS_ROWS: {
  key: keyof { watching: number; planToWatch: number; completed: number; paused: number; dropped: number };
  status: TrackingStatus;
  barClass: string;
}[] = [
  { key: "watching", status: "watching", barClass: "bg-violet-500" },
  { key: "planToWatch", status: "plan_to_watch", barClass: "bg-cyan-500" },
  { key: "completed", status: "completed", barClass: "bg-emerald-500" },
  { key: "paused", status: "paused", barClass: "bg-amber-500" },
  { key: "dropped", status: "dropped", barClass: "bg-rose-500" },
];

function formatDuration(minutes: number, lang: Language): string {
  if (minutes <= 0) return lang === "tr" ? "0 dk" : "0m";
  const hours = Math.floor(minutes / 60);
  const mins = minutes % 60;
  if (hours === 0) return lang === "tr" ? `${mins} dk` : `${mins}m`;
  if (mins === 0) return lang === "tr" ? `${hours} sa` : `${hours}h`;
  return lang === "tr" ? `${hours} sa ${mins} dk` : `${hours}h ${mins}m`;
}

export function StatsPage() {
  const { t, i18n } = useTranslation(["stats", "common"]);
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const statsQuery = useQuery({
    queryKey: ["users", "stats"],
    queryFn: () => api.users.stats(),
  });

  if (statsQuery.isLoading) {
    return (
      <div className="space-y-6">
        <div>
          <Skeleton className="h-8 w-44" />
          <Skeleton className="mt-2 h-4 w-72" />
        </div>
        <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
          {Array.from({ length: 4 }).map((_, idx) => (
            <Skeleton key={idx} className="h-28 w-full rounded-2xl" />
          ))}
        </div>
        <div className="grid gap-6 md:grid-cols-2">
          <Skeleton className="h-56 w-full rounded-2xl" />
          <Skeleton className="h-56 w-full rounded-2xl" />
        </div>
      </div>
    );
  }

  if (statsQuery.isError || !statsQuery.data) {
    return <ErrorBlock message={t("common:states.errorTitle")} onRetry={() => void statsQuery.refetch()} />;
  }

  const stats = statsQuery.data;
  const isEmpty = stats.totalShows === 0 && stats.totalWatchedEpisodes === 0;

  if (isEmpty) {
    return (
      <div className="space-y-6">
        <div>
          <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("stats:title")}</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">{t("stats:subtitle")}</p>
        </div>
        <EmptyBlock
          title={t("stats:emptyTitle")}
          action={
            <div className="space-y-3">
              <p className="text-xs text-[var(--text-muted)]">{t("stats:emptyDescription")}</p>
              <Link to="/discover" className={buttonVariants()}>
                {t("stats:browseShows")}
              </Link>
            </div>
          }
        />
      </div>
    );
  }

  const totalByType = stats.byType.tv + stats.byType.anime;
  const tvPct = totalByType > 0 ? Math.round((stats.byType.tv / totalByType) * 100) : 0;
  const animePct = totalByType > 0 ? Math.round((stats.byType.anime / totalByType) * 100) : 0;

  return (
    <div className="space-y-8">
      <div>
        <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("stats:title")}</h1>
        <p className="mt-1 text-sm text-[var(--text-muted)]">{t("stats:subtitle")}</p>
      </div>

      {/* Top KPI cards */}
      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <Card className="p-5 space-y-2">
          <div className="flex items-center justify-between text-xs font-medium text-[var(--text-muted)]">
            <span>{t("stats:cards.totalShows")}</span>
            <Tv className="h-4 w-4 text-violet-700 dark:text-violet-400" />
          </div>
          <p className="text-3xl font-bold tracking-tight">{stats.totalShows}</p>
          <div className="flex flex-wrap gap-1.5 text-xs text-[var(--text-muted)]">
            <Badge variant="muted">{t("stats:cards.favorites", { count: stats.favoriteShows })}</Badge>
            {stats.mutedShows > 0 && (
              <Badge variant="muted">{t("stats:cards.muted", { count: stats.mutedShows })}</Badge>
            )}
          </div>
        </Card>

        <Card className="p-5 space-y-2">
          <div className="flex items-center justify-between text-xs font-medium text-[var(--text-muted)]">
            <span>{t("stats:cards.watchedEpisodes")}</span>
            <CheckCircle2 className="h-4 w-4 text-emerald-800 dark:text-emerald-400" />
          </div>
          <p className="text-3xl font-bold tracking-tight">{stats.totalWatchedEpisodes}</p>
          {stats.totalTrackedEpisodes > 0 && (
            <p className="text-xs text-[var(--text-muted)]">
              {t("stats:cards.trackedProgress", {
                watched: stats.watchedTrackedEpisodes,
                total: stats.totalTrackedEpisodes,
              })}
            </p>
          )}
        </Card>

        <Card className="p-5 space-y-2">
          <div className="flex items-center justify-between text-xs font-medium text-[var(--text-muted)]">
            <span>{t("stats:cards.estimatedWatchTime")}</span>
            <Clock className="h-4 w-4 text-cyan-800 dark:text-cyan-400" />
          </div>
          <p className="text-3xl font-bold tracking-tight">
            {stats.estimatedWatchTimeMinutes === null
              ? t("stats:cards.runtimeUnavailable")
              : formatDuration(stats.estimatedWatchTimeMinutes, lang)}
          </p>
          {stats.estimatedWatchTimeMinutes === null ? (
            <p className="text-xs text-[var(--text-muted)]">{t("stats:cards.runtimeUnavailableHint")}</p>
          ) : stats.watchedEpisodesWithoutRuntime > 0 ? (
            <p className="text-xs text-[var(--text-muted)]">
              {t("stats:cards.runtimePartialHint", { count: stats.watchedEpisodesWithoutRuntime })}
            </p>
          ) : null}
        </Card>

        <Card className="p-5 space-y-2">
          <div className="flex items-center justify-between text-xs font-medium text-[var(--text-muted)]">
            <span>{t("stats:cards.upcomingReleases")}</span>
            <CalendarClock className="h-4 w-4 text-amber-800 dark:text-amber-400" />
          </div>
          <p className="text-3xl font-bold tracking-tight">{stats.upcomingNext7Days}</p>
          <p className="text-xs text-[var(--text-muted)]">
            {t("stats:cards.upcoming30Days", { count: stats.upcomingNext30Days })}
          </p>
        </Card>
      </div>

      {/* Breakdown cards */}
      <div className="grid gap-6 md:grid-cols-2">
        <Card className="p-6 space-y-4">
          <h2 className="text-base font-bold">{t("stats:breakdown.byStatus")}</h2>
          <div className="space-y-3">
            {STATUS_ROWS.map(({ key, status, barClass }) => {
              const count = stats.byStatus[key];
              const pct = stats.totalShows > 0 ? Math.round((count / stats.totalShows) * 100) : 0;
              return (
                <div key={status} className="space-y-1">
                  <div className="flex items-center justify-between text-xs">
                    <span className="font-medium">{t(`common:trackingStatus.${status}`)}</span>
                    <span className="text-[var(--text-muted)]">
                      {count} ({pct}%)
                    </span>
                  </div>
                  <div className="h-2 w-full overflow-hidden rounded-full bg-[var(--bg-secondary)]">
                    <div
                      className={`h-full rounded-full transition-all ${barClass}`}
                      style={{ width: `${pct}%` }}
                    />
                  </div>
                </div>
              );
            })}
          </div>
        </Card>

        <Card className="p-6 space-y-4">
          <h2 className="text-base font-bold">{t("stats:breakdown.byType")}</h2>
          <div className="space-y-4">
            <div className="space-y-1.5">
              <div className="flex items-center justify-between text-sm">
                <span className="inline-flex items-center gap-2 font-medium">
                  <Film className="h-4 w-4 text-violet-700 dark:text-violet-400" />
                  {t("stats:breakdown.tv")}
                </span>
                <span className="text-[var(--text-muted)]">
                  {stats.byType.tv} ({tvPct}%)
                </span>
              </div>
              <div className="h-2.5 w-full overflow-hidden rounded-full bg-[var(--bg-secondary)]">
                <div
                  className="h-full rounded-full bg-violet-500 transition-all"
                  style={{ width: `${tvPct}%` }}
                />
              </div>
            </div>

            <div className="space-y-1.5">
              <div className="flex items-center justify-between text-sm">
                <span className="inline-flex items-center gap-2 font-medium">
                  <Sparkles className="h-4 w-4 text-cyan-800 dark:text-cyan-400" />
                  {t("stats:breakdown.anime")}
                </span>
                <span className="text-[var(--text-muted)]">
                  {stats.byType.anime} ({animePct}%)
                </span>
              </div>
              <div className="h-2.5 w-full overflow-hidden rounded-full bg-[var(--bg-secondary)]">
                <div
                  className="h-full rounded-full bg-cyan-500 transition-all"
                  style={{ width: `${animePct}%` }}
                />
              </div>
            </div>
          </div>
        </Card>
      </div>

      {/* Recently watched */}
      <Card className="p-6 space-y-4">
        <h2 className="text-base font-bold">{t("stats:recentlyWatched.title")}</h2>
        {stats.recentlyWatched.length === 0 ? (
          <p className="text-sm text-[var(--text-muted)]">{t("stats:recentlyWatched.empty")}</p>
        ) : (
          <div className="divide-y divide-[var(--border-subtle)]">
            {stats.recentlyWatched.map((item) => {
              const watchedDate = new Intl.DateTimeFormat(lang === "tr" ? "tr-TR" : "en-US", {
                dateStyle: "medium",
                timeStyle: "short",
              }).format(new Date(item.watchedAt));
              return (
                <Link
                  key={item.episodeId}
                  to={`/shows/${item.showId}`}
                  className="flex flex-wrap items-center justify-between gap-2 py-3 text-sm transition hover:text-violet-700 dark:hover:text-violet-300"
                >
                  <div className="min-w-0">
                    <p className="font-semibold truncate">{item.showTitle}</p>
                    <p className="text-xs text-[var(--text-muted)] truncate">
                      {formatEpisodeCode(item.seasonNumber, item.episodeNumber)}
                      {item.episodeTitle ? ` · ${item.episodeTitle}` : ""}
                      {item.runtime
                        ? ` · ${t("stats:recentlyWatched.minutes", { count: item.runtime })}`
                        : ""}
                    </p>
                  </div>
                  <span className="text-xs text-[var(--text-muted)] shrink-0">{watchedDate}</span>
                </Link>
              );
            })}
          </div>
        )}
      </Card>
    </div>
  );
}
