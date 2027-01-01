import * as React from "react";
import { Link } from "react-router";
import { useTranslation } from "react-i18next";
import {
  AlertTriangle,
  Bell,
  Bookmark,
  BookmarkCheck,
  CalendarClock,
  Check,
  CheckCircle2,
  Clock,
  HelpCircle,
  Loader2,
  Tv,
  Sparkles,
  Globe2,
} from "lucide-react";
import type { CalendarItemDto, Language, ReleaseStatus, ShowSummaryDto } from "@episodealert/shared-types";
import { Badge, Button, Card, Skeleton } from "@/components/ui/primitives";
import { cn, formatCountryName, formatEpisodeCode, formatReleaseDateTime } from "@/lib/utils";

export function PosterArtwork({
  url,
  title,
  className,
}: {
  url: string | null;
  title: string;
  className?: string;
}) {
  const [failed, setFailed] = React.useState(false);
  React.useEffect(() => {
    setFailed(false);
  }, [url]);
  const initial = (title || "?").trim().charAt(0).toUpperCase();

  if (!url || failed) {
    return (
      <div
        className={cn(
          "flex aspect-[2/3] w-full flex-col items-center justify-center rounded-xl bg-gradient-to-br from-violet-950 via-slate-900 to-cyan-950 p-3 text-center select-none border border-[var(--border-subtle)]",
          className,
        )}
      >
        <span className="text-3xl font-bold tracking-tight text-violet-300/90">{initial}</span>
        <span className="mt-1 line-clamp-2 text-xs font-medium text-slate-300/80">{title}</span>
      </div>
    );
  }

  return (
    <img
      src={url}
      alt={title}
      loading="lazy"
      onError={() => setFailed(true)}
      className={cn("aspect-[2/3] w-full rounded-xl object-cover bg-slate-900", className)}
    />
  );
}

export function ReleaseStatusBadge({
  status,
  responsiveCompact = false,
  className,
}: {
  status: ReleaseStatus;
  responsiveCompact?: boolean;
  className?: string;
}) {
  const { t } = useTranslation("common");
  const config: Record<
    ReleaseStatus,
    {
      variant: "default" | "success" | "warning" | "muted";
      icon: React.ComponentType<{ className?: string; "aria-hidden"?: boolean | "true" | "false" }>;
    }
  > = {
    scheduled: { variant: "default", icon: CalendarClock },
    aired_confirmed: { variant: "success", icon: CheckCircle2 },
    delayed: { variant: "warning", icon: AlertTriangle },
    unknown: { variant: "muted", icon: HelpCircle },
  };
  const { variant, icon: Icon } = config[status] ?? config.unknown;
  const label = t(`releaseStatus.${status}`);
  if (responsiveCompact) {
    return (
      <Badge
        variant={variant}
        title={label}
        data-status={status}
        className={cn("max-w-full min-w-0 px-1.5 py-0.5 text-[11px] xl:px-2 xl:text-xs", className)}
      >
        <Icon className="h-3 w-3 shrink-0 xl:h-3.5 xl:w-3.5" aria-hidden="true" />
        <span className="sr-only xl:not-sr-only xl:truncate">{label}</span>
      </Badge>
    );
  }
  return (
    <Badge variant={variant} className={className}>
      <Icon className="h-3.5 w-3.5" aria-hidden="true" />
      <span>{label}</span>
    </Badge>
  );
}

export function ShowPosterCard({
  show,
  onSelect,
  isImporting,
  onToggleFollow,
  isFollowPending,
  extraBadge,
  titleAs = "h3",
}: {
  show: ShowSummaryDto;
  onSelect?: (show: ShowSummaryDto) => void;
  isImporting?: boolean;
  onToggleFollow?: (show: ShowSummaryDto) => void;
  isFollowPending?: boolean;
  extraBadge?: React.ReactNode;
  titleAs?: "h3" | "h4";
}) {
  const { t } = useTranslation("common");
  const TitleTag = titleAs;

  const cardBody = (
    <>
      <div className="relative">
        <PosterArtwork url={show.posterUrl} title={show.title} />
        <div className="absolute top-2 left-2 flex flex-wrap gap-1">
          <Badge variant={show.showType === "anime" ? "cyan" : "default"}>
            {show.showType === "anime" ? <Sparkles className="h-3 w-3" /> : <Tv className="h-3 w-3" />}
            {t(`badges.${show.showType}`)}
          </Badge>
          {show.isDemo && <Badge variant="warning">{t("badges.demo")}</Badge>}
        </div>
        {show.isFollowed && !onToggleFollow && (
          <div className="absolute top-2 right-2">
            <Badge variant="success">{t("actions.following")}</Badge>
          </div>
        )}
        {isImporting && (
          <div className="absolute inset-0 flex items-center justify-center rounded-xl bg-slate-950/75">
            <Loader2 className="h-6 w-6 animate-spin text-violet-400" />
          </div>
        )}
      </div>
      <div className="mt-2.5 flex flex-1 flex-col justify-between">
        <div>
          {extraBadge && <div className="mb-1.5 flex flex-wrap gap-1">{extraBadge}</div>}
          <TitleTag className="line-clamp-1 text-sm font-semibold text-[var(--text-main)] group-hover:text-violet-700 dark:group-hover:text-violet-400">
            {show.title}
          </TitleTag>
          {show.originalTitle && show.originalTitle !== show.title && (
            <p className="line-clamp-1 text-xs text-[var(--text-muted)]">{show.originalTitle}</p>
          )}
        </div>
        <div className="mt-1.5 flex items-center justify-between text-xs text-[var(--text-muted)]">
          <span>{show.year ?? "—"}</span>
          {show.originCountry && <span>{show.originCountry}</span>}
        </div>
      </div>
    </>
  );

  const primaryTrigger =
    show.id && !onSelect ? (
      <Link
        to={`/shows/${show.id}`}
        className="flex flex-1 flex-col focus-visible:rounded-xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
      >
        {cardBody}
      </Link>
    ) : (
      <button
        type="button"
        disabled={isImporting}
        onClick={() => onSelect?.(show)}
        className="flex flex-1 flex-col text-left focus-visible:rounded-xl focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 cursor-pointer"
      >
        {cardBody}
      </button>
    );

  return (
    <Card className="group relative flex h-full flex-col overflow-hidden p-2.5 transition-all hover:-translate-y-0.5 hover:border-violet-500/40">
      {primaryTrigger}
      {onToggleFollow && (
        <div className="mt-2 border-t border-[var(--border-subtle)] pt-2">
          <Button
            type="button"
            size="sm"
            variant={show.isFollowed ? "secondary" : "outline"}
            disabled={isFollowPending || isImporting}
            aria-pressed={show.isFollowed}
            aria-label={
              show.isFollowed
                ? t("actions.unfollowShowAria", { title: show.title })
                : t("actions.followShowAria", { title: show.title })
            }
            onClick={() => onToggleFollow(show)}
            className="w-full min-h-9 text-xs"
          >
            {isFollowPending ? (
              <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
            ) : show.isFollowed ? (
              <BookmarkCheck
                className="h-3.5 w-3.5 text-emerald-800 dark:text-emerald-400"
                aria-hidden="true"
              />
            ) : (
              <Bookmark className="h-3.5 w-3.5" aria-hidden="true" />
            )}
            <span>{show.isFollowed ? t("actions.following") : t("actions.follow")}</span>
          </Button>
        </div>
      )}
    </Card>
  );
}

function useMinuteTick(enabled: boolean): number {
  const [tick, setTick] = React.useState(0);
  React.useEffect(() => {
    if (!enabled) return;
    const id = window.setInterval(() => setTick((v) => v + 1), 60_000);
    return () => window.clearInterval(id);
  }, [enabled]);
  return tick;
}

export function EpisodeReleaseCard({
  item,
  timeZone,
  lang,
  onToggleWatched,
  isWatchPending,
}: {
  item: CalendarItemDto;
  timeZone: string;
  lang: Language;
  onToggleWatched?: (item: CalendarItemDto) => void;
  isWatchPending?: boolean;
}) {
  const { t } = useTranslation(["common", "dashboard"]);
  const diffMs = new Date(item.scheduledAtUtc).getTime() - Date.now();
  const shouldTick = item.isTimeKnown && diffMs > 0 && diffMs < 24 * 60 * 60 * 1000;
  useMinuteTick(shouldTick);
  const { dateLabel, timeLabel } = formatReleaseDateTime(
    item.scheduledAtUtc,
    item.isTimeKnown,
    timeZone,
    lang,
    t("common:badges.timeUnknown"),
  );
  const code = formatEpisodeCode(item.seasonNumber, item.episodeNumber, lang);
  const countryLabel = formatCountryName(item.countryCode, lang, t("common:badges.worldwide"));
  const countdown = computeCountdown(item.scheduledAtUtc, item.isTimeKnown, t);

  return (
    <Card className="flex items-center gap-3.5 p-3.5 transition-colors hover:border-violet-500/40">
      <Link to={`/shows/${item.showId}`} tabIndex={-1} aria-hidden="true" className="w-14 shrink-0">
        <PosterArtwork url={item.posterUrl} title={item.showTitle} className="rounded-lg" />
      </Link>
      <div className="min-w-0 flex-1">
        <div className="flex flex-wrap items-center gap-1.5">
          <Badge variant={item.showType === "anime" ? "cyan" : "default"}>
            {t(`common:badges.${item.showType}`)}
          </Badge>
          <ReleaseStatusBadge status={item.status} />
          {item.isWatched && (
            <Badge variant="success">
              <CheckCircle2 className="h-3.5 w-3.5" aria-hidden="true" />
              <span>{t("common:badges.watched")}</span>
            </Badge>
          )}
          {item.isDemo && <Badge variant="warning">{t("common:badges.demo")}</Badge>}
          {countdown && (
            <Badge variant="cyan">
              <Clock className="h-3 w-3" aria-hidden="true" />
              {countdown}
            </Badge>
          )}
        </div>
        <Link
          to={`/shows/${item.showId}`}
          className="mt-1 block truncate rounded text-sm font-semibold text-[var(--text-main)] hover:text-violet-700 dark:hover:text-violet-400 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
        >
          {item.showTitle}
        </Link>
        <p className="truncate text-xs text-[var(--text-muted)]">
          <span className="font-mono font-semibold text-violet-700 dark:text-violet-300">{code}</span>
          {item.episodeName ? ` · ${item.episodeName}` : ""}
        </p>
        <div className="mt-1.5 flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-[var(--text-muted)]">
          <span className="font-medium text-[var(--text-main)]">
            {dateLabel} · {timeLabel}
          </span>
          <span className="inline-flex items-center gap-1">
            <Globe2 className="h-3.5 w-3.5 text-cyan-800 dark:text-cyan-400" aria-hidden="true" />
            {item.isRegionalMatch
              ? countryLabel
              : t("common:badges.originalBroadcast", { country: item.countryCode })}
          </span>
          {(item.platform?.name || item.network) && (
            <span className="text-violet-700 dark:text-violet-300">
              {item.platform?.name ?? item.network}
            </span>
          )}
        </div>
      </div>
      {onToggleWatched && (
        <Button
          type="button"
          size="sm"
          variant={item.isWatched ? "secondary" : "outline"}
          disabled={isWatchPending}
          aria-pressed={item.isWatched}
          aria-label={`${item.isWatched ? t("common:badges.unmarkWatched") : t("common:badges.markWatched")} ${item.showTitle} ${code}`}
          onClick={() => onToggleWatched(item)}
          className="shrink-0 min-h-10"
        >
          <Check className="h-4 w-4" aria-hidden="true" />
          <span className="hidden sm:inline">
            {item.isWatched ? t("common:badges.watched") : t("common:badges.markWatched")}
          </span>
        </Button>
      )}
    </Card>
  );
}

function computeCountdown(
  scheduledAtUtc: string,
  isTimeKnown: boolean,
  t: (key: string, opts?: Record<string, unknown>) => string,
): string | null {
  if (!isTimeKnown) return null;
  const diffMs = new Date(scheduledAtUtc).getTime() - Date.now();
  if (diffMs <= 0 || diffMs > 7 * 24 * 3600 * 1000) return null;
  const mins = Math.floor(diffMs / 60000);
  if (mins < 60)
    return mins <= 5
      ? t("dashboard:countdown.airingSoon")
      : t("dashboard:countdown.inMinutes", { count: mins });
  const hours = Math.floor(mins / 60);
  if (hours < 48) return t("dashboard:countdown.inHours", { count: hours });
  return t("dashboard:countdown.inDays", { count: Math.floor(hours / 24) });
}

export function ErrorBlock({ message, onRetry }: { message?: string; onRetry?: () => void }) {
  const { t } = useTranslation("common");
  return (
    <Card role="alert" className="flex flex-col items-center justify-center gap-3 p-8 text-center">
      <AlertTriangle className="h-8 w-8 text-red-700 dark:text-red-400" aria-hidden="true" />
      <div>
        <h3 className="text-sm font-semibold">{t("states.errorTitle")}</h3>
        {message && <p className="mt-1 text-xs text-[var(--text-muted)]">{message}</p>}
      </div>
      {onRetry && (
        <Button variant="secondary" size="sm" onClick={onRetry}>
          {t("actions.retry")}
        </Button>
      )}
    </Card>
  );
}

export function EmptyBlock({ title, action }: { title: string; action?: React.ReactNode }) {
  return (
    <Card className="flex flex-col items-center justify-center gap-3 p-8 text-center">
      <Bell className="h-7 w-7 text-[var(--text-muted)]" aria-hidden="true" />
      <p className="max-w-md text-sm text-[var(--text-muted)]">{title}</p>
      {action}
    </Card>
  );
}

export function PosterGridSkeleton({ count = 6 }: { count?: number }) {
  return (
    <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
      {Array.from({ length: count }).map((_, i) => (
        <div key={i} className="space-y-2">
          <Skeleton className="aspect-[2/3] w-full" />
          <Skeleton className="h-4 w-3/4" />
          <Skeleton className="h-3 w-1/2" />
        </div>
      ))}
    </div>
  );
}
