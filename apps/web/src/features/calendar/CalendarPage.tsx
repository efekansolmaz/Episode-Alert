import * as React from "react";
import { Link, useSearchParams } from "react-router";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import {
  addDays,
  addMonths,
  addWeeks,
  endOfMonth,
  endOfWeek,
  format,
  startOfMonth,
  startOfWeek,
  subMonths,
  subWeeks,
} from "date-fns";
import { CheckCircle2, ChevronLeft, ChevronRight, RotateCcw, Sparkles, Tv } from "lucide-react";
import {
  RELEASE_STATUSES,
  type CalendarItemDto,
  type Language,
  type ReleaseStatus,
  type ShowType,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { useEpisodeWatchToggle } from "@/hooks/useEpisodeWatchToggle";
import { useUserStreamingServices } from "@/hooks/useUserStreamingServices";
import {
  buildCalendarSearchParams,
  hasActiveCalendarFilters,
  parseCalendarSearchParams,
  resetCalendarFilters,
  type CalendarUrlState,
  type CalendarView,
} from "@/features/calendar/calendarUrlState";
import { normalizeCountryCode } from "@/features/shows/showDetailRegionState";
import {
  api,
  formatCountryName,
  formatEpisodeCode,
  formatReleaseDateTime,
  getLocalDateKeyInTimeZone,
  parseLocalDateKeyToCalendarDate,
} from "@/lib/utils";
import { Button, buttonVariants, Card, Select, Skeleton, Switch } from "@/components/ui/primitives";
import { EmptyBlock, EpisodeReleaseCard, ErrorBlock, ReleaseStatusBadge } from "@/components/shared";
import { MyServicesFilterControl } from "@/components/MyServicesFilterControl";

export function CalendarPage() {
  const { t, i18n } = useTranslation(["calendar", "common"]);
  const { preferences, primaryCountry } = useAuth();
  const { toggleWatched, isEpisodePending } = useEpisodeWatchToggle();
  const [searchParams, setSearchParams] = useSearchParams();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const todayKey = React.useMemo(
    () => getLocalDateKeyInTimeZone(new Date(), preferences.timeZone),
    [preferences.timeZone],
  );

  const resolvedDefaultCountry =
    normalizeCountryCode(preferences.defaultCountryCode) ?? normalizeCountryCode(primaryCountry) ?? "US";

  const urlState = React.useMemo(() => parseCalendarSearchParams(searchParams), [searchParams]);
  const latestUrlStateRef = React.useRef<CalendarUrlState>(urlState);
  const searchParamsStringRef = React.useRef<string>(searchParams.toString());

  React.useEffect(() => {
    latestUrlStateRef.current = urlState;
    searchParamsStringRef.current = searchParams.toString();
  }, [searchParams, urlState]);

  const updateUrlState = React.useCallback(
    (updater: (prev: CalendarUrlState) => CalendarUrlState, options?: { replace?: boolean }) => {
      const next = updater(latestUrlStateRef.current);
      const nextParams = buildCalendarSearchParams(next, {
        todayKey,
        defaultCountry: resolvedDefaultCountry,
      });
      const nextStr = nextParams.toString();
      if (nextStr === searchParamsStringRef.current) {
        return;
      }
      latestUrlStateRef.current = parseCalendarSearchParams(nextParams);
      searchParamsStringRef.current = nextStr;
      setSearchParams(nextParams, { replace: options?.replace ?? true });
    },
    [resolvedDefaultCountry, setSearchParams, todayKey],
  );

  const view: CalendarView = urlState.view;
  const cursorDateKey = urlState.date || todayKey;
  const cursor = React.useMemo(() => parseLocalDateKeyToCalendarDate(cursorDateKey), [cursorDateKey]);
  const [focusedDateKey, setFocusedDateKey] = React.useState<string>(() => urlState.date || todayKey);
  const dayCellRefs = React.useRef<Map<string, HTMLDivElement>>(new Map());
  const pendingFocusDateKeyRef = React.useRef<string | null>(null);
  const showType: "" | ShowType = urlState.type;
  const status: "" | ReleaseStatus = urlState.status;
  const followedOnly = urlState.followedOnly;
  const includeOriginal = urlState.includeOriginal;
  const myServices = urlState.myServices;
  const savedServicesQuery = useUserStreamingServices();
  const savedServicesCount = savedServicesQuery.data?.items?.length ?? 0;

  const prevDefaultCountryRef = React.useRef<string>(resolvedDefaultCountry);

  React.useEffect(() => {
    if (prevDefaultCountryRef.current !== resolvedDefaultCountry) {
      prevDefaultCountryRef.current = resolvedDefaultCountry;
      if (!latestUrlStateRef.current.country && latestUrlStateRef.current.platform) {
        updateUrlState((prev) => ({ ...prev, platform: "" }), { replace: true });
      }
    }
  }, [resolvedDefaultCountry, updateUrlState]);

  const { fromDate, toDate, days } = React.useMemo(() => {
    if (view === "week") {
      const start = startOfWeek(cursor, { weekStartsOn: 1 });
      const end = endOfWeek(cursor, { weekStartsOn: 1 });
      return { fromDate: start, toDate: end, days: buildDayRange(start, end) };
    }
    const start = startOfWeek(startOfMonth(cursor), { weekStartsOn: 1 });
    const end = endOfWeek(endOfMonth(cursor), { weekStartsOn: 1 });
    return {
      fromDate: view === "agenda" ? startOfMonth(cursor) : start,
      toDate: view === "agenda" ? endOfMonth(cursor) : end,
      days: buildDayRange(start, end),
    };
  }, [cursor, view]);

  const fromStr = format(fromDate, "yyyy-MM-dd");
  const toStr = format(toDate, "yyyy-MM-dd");

  const regionsQuery = useQuery({
    queryKey: ["regions"],
    queryFn: () => api.regions.list(),
    staleTime: 300_000,
  });

  const hasExplicitUrlCountry = Boolean(urlState.country);
  const isUrlCountryAwaitingValidation =
    hasExplicitUrlCountry && urlState.country !== resolvedDefaultCountry && regionsQuery.isPending;
  const isUrlCountryInvalid =
    hasExplicitUrlCountry &&
    regionsQuery.isSuccess &&
    regionsQuery.data.length > 0 &&
    !regionsQuery.data.some((r) => r.code.toUpperCase() === urlState.country);
  const effectiveCountry =
    hasExplicitUrlCountry && !isUrlCountryInvalid ? urlState.country : resolvedDefaultCountry;
  const effectiveCountryName = formatCountryName(effectiveCountry, lang, t("common:badges.worldwide"));

  const platformsQuery = useQuery({
    queryKey: ["platforms", effectiveCountry],
    queryFn: () => api.platforms.list(effectiveCountry),
    enabled: !isUrlCountryAwaitingValidation,
  });

  const hasUrlPlatform = Boolean(urlState.platform);
  const isUrlPlatformAwaitingValidation =
    hasUrlPlatform && (isUrlCountryAwaitingValidation || platformsQuery.isPending);
  const isUrlPlatformInvalid =
    hasUrlPlatform &&
    !isUrlCountryInvalid &&
    platformsQuery.isSuccess &&
    !platformsQuery.data.some((p) => p.id === urlState.platform);
  const effectivePlatformId =
    hasUrlPlatform && !isUrlCountryInvalid && !isUrlPlatformInvalid && platformsQuery.isSuccess
      ? urlState.platform
      : "";

  React.useEffect(() => {
    if (isUrlCountryInvalid) {
      updateUrlState((prev) => ({ ...prev, country: "", platform: "" }), { replace: true });
    } else if (isUrlPlatformInvalid) {
      updateUrlState((prev) => ({ ...prev, platform: "" }), { replace: true });
    }
  }, [isUrlCountryInvalid, isUrlPlatformInvalid, updateUrlState]);

  const calendarQuery = useQuery({
    queryKey: [
      "calendar",
      "range",
      effectiveCountry,
      fromStr,
      toStr,
      preferences.timeZone,
      showType,
      effectivePlatformId,
      status,
      followedOnly,
      includeOriginal,
      myServices,
    ],
    queryFn: () =>
      api.calendar.range({
        country: effectiveCountry,
        from: fromStr,
        to: toStr,
        timeZone: preferences.timeZone,
        showType: showType || undefined,
        platform: effectivePlatformId || undefined,
        status: status || undefined,
        followedOnly,
        includeOriginal,
        myServices: myServices || undefined,
      }),
    enabled: !isUrlCountryAwaitingValidation && !isUrlPlatformAwaitingValidation,
  });

  const isCalendarLoading =
    calendarQuery.isLoading || isUrlCountryAwaitingValidation || isUrlPlatformAwaitingValidation;

  const hasActiveFilters = hasActiveCalendarFilters(
    { ...urlState, country: effectiveCountry, platform: effectivePlatformId },
    resolvedDefaultCountry,
  );

  const resetFilters = () => updateUrlState((prev) => resetCalendarFilters(prev));

  const groupedByDate = React.useMemo(() => {
    const map = new Map<string, CalendarItemDto[]>();
    for (const item of calendarQuery.data?.items ?? []) {
      const { localDateKey } = formatReleaseDateTime(
        item.scheduledAtUtc,
        item.isTimeKnown,
        preferences.timeZone,
        lang,
        t("common:badges.timeUnknown"),
      );
      const list = map.get(localDateKey) ?? [];
      list.push(item);
      map.set(localDateKey, list);
    }
    return map;
  }, [calendarQuery.data?.items, lang, preferences.timeZone, t]);

  const headerLabel = React.useMemo(() => {
    const locale = lang === "tr" ? "tr-TR" : "en-US";
    return new Intl.DateTimeFormat(locale, { month: "long", year: "numeric" }).format(cursor);
  }, [cursor, lang]);

  const setCursorDate = (nextDate: Date) => {
    updateUrlState((prev) => ({ ...prev, date: format(nextDate, "yyyy-MM-dd") }));
  };

  const goPrev = () => setCursorDate(view === "week" ? subWeeks(cursor, 1) : subMonths(cursor, 1));
  const goNext = () => setCursorDate(view === "week" ? addWeeks(cursor, 1) : addMonths(cursor, 1));
  const goToday = () => {
    const newTodayKey = getLocalDateKeyInTimeZone(new Date(), preferences.timeZone);
    updateUrlState((prev) => ({ ...prev, date: newTodayKey }));
    setFocusedDateKey(newTodayKey);
  };

  const weeks = React.useMemo(() => chunkWeeks(days), [days]);

  const visibleDateKeys = React.useMemo(() => new Set(days.map((day) => format(day, "yyyy-MM-dd"))), [days]);

  const activeFocusedKey = React.useMemo(() => {
    if (visibleDateKeys.has(focusedDateKey)) return focusedDateKey;
    if (urlState.date && visibleDateKeys.has(urlState.date)) return urlState.date;
    if (visibleDateKeys.has(todayKey)) return todayKey;
    return days[0] ? format(days[0], "yyyy-MM-dd") : todayKey;
  }, [days, focusedDateKey, todayKey, urlState.date, visibleDateKeys]);

  React.useEffect(() => {
    const pendingKey = pendingFocusDateKeyRef.current;
    if (!pendingKey) return;
    if (view === "agenda" || calendarQuery.isError) {
      pendingFocusDateKeyRef.current = null;
      return;
    }
    if (isCalendarLoading) return;
    if (activeFocusedKey !== pendingKey) return;
    const pendingDate = parseLocalDateKeyToCalendarDate(pendingKey);
    const matchesCurrentPeriod =
      view === "week"
        ? visibleDateKeys.has(pendingKey)
        : pendingDate.getFullYear() === cursor.getFullYear() && pendingDate.getMonth() === cursor.getMonth();
    if (!matchesCurrentPeriod) return;
    const target = dayCellRefs.current.get(pendingKey);
    if (target) {
      target.focus();
      pendingFocusDateKeyRef.current = null;
    }
  }, [activeFocusedKey, calendarQuery.isError, cursor, isCalendarLoading, view, visibleDateKeys]);

  const fullDateFormatter = React.useMemo(() => {
    const locale = lang === "tr" ? "tr-TR" : "en-US";
    return new Intl.DateTimeFormat(locale, {
      weekday: "long",
      month: "long",
      day: "numeric",
      year: "numeric",
    });
  }, [lang]);

  const handleDayKeyDown = (e: React.KeyboardEvent<HTMLDivElement>, day: Date) => {
    let nextDate: Date;
    switch (e.key) {
      case "ArrowRight":
        nextDate = addDays(day, 1);
        break;
      case "ArrowLeft":
        nextDate = addDays(day, -1);
        break;
      case "ArrowDown":
        nextDate = addDays(day, 7);
        break;
      case "ArrowUp":
        nextDate = addDays(day, -7);
        break;
      case "Home":
        nextDate = startOfWeek(day, { weekStartsOn: 1 });
        break;
      case "End":
        nextDate = endOfWeek(day, { weekStartsOn: 1 });
        break;
      case "PageUp":
        nextDate = view === "week" ? subWeeks(day, 1) : subMonths(day, 1);
        break;
      case "PageDown":
        nextDate = view === "week" ? addWeeks(day, 1) : addMonths(day, 1);
        break;
      default:
        return;
    }

    e.preventDefault();
    const nextKey = format(nextDate, "yyyy-MM-dd");
    const crossesPeriod =
      e.key === "PageUp" ||
      e.key === "PageDown" ||
      !visibleDateKeys.has(nextKey) ||
      (view === "month" && nextDate.getMonth() !== cursor.getMonth());

    if (nextKey === activeFocusedKey && !crossesPeriod) {
      return;
    }

    pendingFocusDateKeyRef.current = nextKey;
    setFocusedDateKey(nextKey);

    if (crossesPeriod) {
      setCursorDate(nextDate);
    } else if (nextKey === activeFocusedKey) {
      dayCellRefs.current.get(nextKey)?.focus();
      pendingFocusDateKeyRef.current = null;
    }
  };

  const weekdayHeaders = React.useMemo(() => {
    const locale = lang === "tr" ? "tr-TR" : "en-US";
    // Monday 2026-01-05 .. Sunday 2026-01-11
    return Array.from({ length: 7 }, (_, i) => {
      const sample = new Date(2026, 0, 5 + i, 12, 0, 0);
      return {
        long: new Intl.DateTimeFormat(locale, { weekday: "long" }).format(sample),
        short: new Intl.DateTimeFormat(locale, { weekday: "short" }).format(sample),
        narrow: new Intl.DateTimeFormat(locale, { weekday: "narrow" }).format(sample),
      };
    });
  }, [lang]);

  return (
    <div className="space-y-6">
      <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
        <div>
          <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("calendar:title")}</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">
            {t("calendar:subtitle", { timeZone: preferences.timeZone })}
          </p>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <Link to="/settings#calendar-feed" className={buttonVariants({ variant: "secondary", size: "sm" })}>
            {t("calendar:subscribeIcs")}
          </Link>
          {/* View switcher */}
          <div
            role="group"
            aria-label={t("calendar:a11y.viewMode")}
            className="inline-flex rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1"
          >
            {(["month", "week", "agenda"] as const).map((v) => (
              <button
                key={v}
                type="button"
                aria-pressed={view === v}
                onClick={() => updateUrlState((prev) => ({ ...prev, view: v }))}
                className={`rounded-lg px-3.5 py-1.5 text-xs font-semibold cursor-pointer focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                  view === v
                    ? "bg-violet-600 text-white"
                    : "text-[var(--text-muted)] hover:text-[var(--text-main)]"
                }`}
              >
                {v === "month"
                  ? t("calendar:viewMonth")
                  : v === "week"
                    ? t("calendar:viewWeek")
                    : t("calendar:viewAgenda")}
              </button>
            ))}
          </div>
        </div>
      </div>

      {/* Filters bar */}
      <section aria-label={t("calendar:a11y.filters")}>
        <Card className="flex flex-wrap items-center justify-between gap-3 p-4">
          <div className="flex flex-wrap items-center gap-2">
            <Select
              aria-label={t("calendar:filterCountry")}
              value={effectiveCountry}
              onChange={(e) => {
                const nextCountry = e.target.value;
                updateUrlState((prev) => ({ ...prev, country: nextCountry, platform: "" }));
              }}
            >
              {(regionsQuery.data ?? [{ code: effectiveCountry, name: effectiveCountry }]).map((r) => (
                <option key={r.code} value={r.code}>
                  {r.name} ({r.code})
                </option>
              ))}
            </Select>

            <Select
              aria-label={t("calendar:filterType")}
              value={showType}
              onChange={(e) => updateUrlState((prev) => ({ ...prev, type: e.target.value as "" | ShowType }))}
            >
              <option value="">{t("calendar:filterTypeAll")}</option>
              <option value="tv">{t("common:badges.tv")}</option>
              <option value="anime">{t("common:badges.anime")}</option>
            </Select>

            <Select
              aria-label={t("calendar:filterPlatform")}
              value={effectivePlatformId}
              onChange={(e) => updateUrlState((prev) => ({ ...prev, platform: e.target.value }))}
            >
              <option value="">{t("calendar:filterPlatformAll")}</option>
              {(platformsQuery.data ?? []).map((p) => (
                <option key={p.id} value={p.id}>
                  {p.name}
                </option>
              ))}
            </Select>

            <Select
              aria-label={t("calendar:filterStatus")}
              value={status}
              onChange={(e) =>
                updateUrlState((prev) => ({ ...prev, status: e.target.value as "" | ReleaseStatus }))
              }
            >
              <option value="">{t("calendar:filterStatusAll")}</option>
              {RELEASE_STATUSES.map((st) => (
                <option key={st} value={st}>
                  {t(`common:releaseStatus.${st}`)}
                </option>
              ))}
            </Select>

            <MyServicesFilterControl
              isActive={myServices}
              savedCount={savedServicesCount}
              isLoading={savedServicesQuery.isLoading}
              isError={savedServicesQuery.isError}
              onRetry={() => void savedServicesQuery.refetch()}
              onToggle={() => updateUrlState((prev) => ({ ...prev, myServices: !prev.myServices }))}
              toggleLabel={t("calendar:myServicesToggle", { count: savedServicesCount })}
              toggleAriaLabel={t("calendar:myServicesToggleAria", {
                count: savedServicesCount,
                country: effectiveCountryName,
              })}
              emptyCtaLabel={t("calendar:myServicesEmptyCta")}
              emptyCtaAriaLabel={t("calendar:myServicesEmptyCtaAria")}
              loadingLabel={t("calendar:myServicesLoading")}
              errorLabel={t("calendar:myServicesLoadError")}
              retryLabel={t("common:actions.retry")}
              testIdPrefix="calendar-my-services"
            />

            {hasActiveFilters && (
              <Button type="button" variant="ghost" size="sm" onClick={resetFilters} className="min-h-9">
                <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                <span>{t("calendar:resetFilters")}</span>
              </Button>
            )}
          </div>

          <div className="flex flex-wrap items-center gap-4 text-xs">
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <Switch
                checked={followedOnly}
                onCheckedChange={(checked) => updateUrlState((prev) => ({ ...prev, followedOnly: checked }))}
                aria-label={t("calendar:followedOnly")}
              />
              <span>{t("calendar:followedOnly")}</span>
            </label>
            <label className="inline-flex items-center gap-2 cursor-pointer">
              <Switch
                checked={includeOriginal}
                onCheckedChange={(checked) =>
                  updateUrlState((prev) => ({ ...prev, includeOriginal: checked }))
                }
                aria-label={t("calendar:includeOriginal")}
              />
              <span>{t("calendar:includeOriginal")}</span>
            </label>
          </div>
        </Card>
      </section>

      {/* Period navigation */}
      <div className="flex items-center justify-between">
        <h2
          id="calendar-period-heading"
          aria-live="polite"
          aria-atomic="true"
          className="text-lg font-bold capitalize"
        >
          {headerLabel}
        </h2>
        <div className="flex items-center gap-1.5">
          <Button variant="secondary" size="icon" aria-label={t("calendar:previous")} onClick={goPrev}>
            <ChevronLeft className="h-4 w-4" aria-hidden="true" />
          </Button>
          <Button variant="secondary" size="sm" onClick={goToday}>
            {t("calendar:today")}
          </Button>
          <Button variant="secondary" size="icon" aria-label={t("calendar:next")} onClick={goNext}>
            <ChevronRight className="h-4 w-4" aria-hidden="true" />
          </Button>
        </div>
      </div>

      {/* Calendar content */}
      {isCalendarLoading ? (
        <Skeleton className="h-96 w-full" />
      ) : calendarQuery.isError ? (
        <ErrorBlock onRetry={() => void calendarQuery.refetch()} />
      ) : view === "agenda" ? (
        groupedByDate.size === 0 ? (
          <EmptyBlock
            title={
              myServices
                ? savedServicesQuery.isSuccess && savedServicesCount === 0
                  ? t("calendar:emptyMyServicesNoSaved")
                  : t("calendar:emptyMyServicesRange", { country: effectiveCountryName })
                : t("calendar:noEventsRange")
            }
            action={
              hasActiveFilters ? (
                <div className="flex flex-wrap items-center justify-center gap-2">
                  {myServices && (
                    <Link
                      to="/settings#streaming-services"
                      className={buttonVariants({ variant: "default", size: "sm" })}
                    >
                      {t("calendar:manageMyServices")}
                    </Link>
                  )}
                  <Button
                    type="button"
                    variant="secondary"
                    size="sm"
                    onClick={resetFilters}
                    className="min-h-9"
                  >
                    <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                    <span>{t("calendar:resetFilters")}</span>
                  </Button>
                </div>
              ) : undefined
            }
          />
        ) : (
          <div className="space-y-6">
            {Array.from(groupedByDate.entries())
              .sort(([a], [b]) => a.localeCompare(b))
              .map(([dateKey, items]) => (
                <div key={dateKey} className="space-y-2.5">
                  <h3 className="text-sm font-bold text-violet-700 dark:text-violet-300">{dateKey}</h3>
                  <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                    {items.map((item) => (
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
                </div>
              ))}
          </div>
        )
      ) : (
        <div className="space-y-3">
          {myServices && (calendarQuery.data?.items.length ?? 0) === 0 && (
            <div
              role="status"
              data-testid="calendar-grid-my-services-empty"
              className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3.5 py-2.5 text-xs text-[var(--text-muted)]"
            >
              <span>
                {savedServicesQuery.isSuccess && savedServicesCount === 0
                  ? t("calendar:emptyMyServicesNoSaved")
                  : t("calendar:emptyMyServicesRange", { country: effectiveCountryName })}
              </span>
              <div className="flex flex-wrap items-center gap-2">
                <Link
                  to="/settings#streaming-services"
                  className="rounded font-medium text-violet-700 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
                >
                  {t("calendar:manageMyServices")}
                </Link>
                <Button type="button" variant="secondary" size="sm" onClick={resetFilters}>
                  <RotateCcw className="h-3.5 w-3.5" aria-hidden="true" />
                  <span>{t("calendar:resetFilters")}</span>
                </Button>
              </div>
            </div>
          )}
          <div
            role="grid"
            aria-labelledby="calendar-period-heading"
            aria-busy={calendarQuery.isFetching}
            className="space-y-2"
          >
            <div
              role="row"
              className="grid grid-cols-7 gap-1 lg:gap-2 px-0.5 text-center text-[11px] font-semibold uppercase tracking-wide text-[var(--text-muted)]"
            >
              {weekdayHeaders.map((w, idx) => (
                <div key={idx} role="columnheader" aria-label={w.long} className="py-1">
                  <span className="sm:hidden" aria-hidden="true">
                    {w.narrow}
                  </span>
                  <span className="hidden sm:inline" aria-hidden="true">
                    {w.short}
                  </span>
                </div>
              ))}
            </div>
            <div role="rowgroup" className="space-y-1 sm:space-y-2">
              {weeks.map((week, weekIdx) => (
                <div key={weekIdx} role="row" className="grid grid-cols-7 gap-1 lg:gap-2">
                  {week.map((day) => {
                    const key = format(day, "yyyy-MM-dd");
                    const items = groupedByDate.get(key) ?? [];
                    const isCurrentMonth = day.getMonth() === cursor.getMonth();
                    const isToday = key === todayKey;
                    const isEmpty = items.length === 0;
                    const fullDateLabel = fullDateFormatter.format(day);
                    const dayCellLabel = isEmpty
                      ? t("calendar:a11y.dayCellEmpty", { date: fullDateLabel })
                      : t("calendar:a11y.dayCell", { date: fullDateLabel, count: items.length });

                    return (
                      <Card
                        key={key}
                        ref={(el) => {
                          if (el) {
                            dayCellRefs.current.set(key, el);
                          } else {
                            dayCellRefs.current.delete(key);
                          }
                        }}
                        role="gridcell"
                        tabIndex={key === activeFocusedKey ? 0 : -1}
                        aria-current={isToday ? "date" : undefined}
                        aria-label={dayCellLabel}
                        onFocus={() => setFocusedDateKey(key)}
                        onKeyDown={(e) => handleDayKeyDown(e, day)}
                        data-date={key}
                        data-today={isToday ? "true" : undefined}
                        data-empty={isEmpty ? "true" : undefined}
                        data-outside-month={!isCurrentMonth && view === "month" ? "true" : undefined}
                        className={`flex min-w-0 flex-col p-1 sm:p-1.5 lg:p-2 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 ${
                          isEmpty ? "min-h-12 sm:min-h-24 lg:min-h-32" : "min-h-20 sm:min-h-28 lg:min-h-32"
                        } ${!isCurrentMonth && view === "month" ? "bg-[var(--bg-secondary)]" : ""} ${
                          isToday ? "border-violet-500 ring-1 ring-violet-500/60 bg-violet-500/5" : ""
                        }`}
                      >
                        <div className="flex items-center justify-between text-[11px] sm:text-xs font-semibold text-[var(--text-muted)]">
                          <span
                            className={
                              isToday
                                ? "inline-flex h-5 w-5 items-center justify-center rounded-full bg-violet-600 text-[11px] font-bold text-white"
                                : ""
                            }
                          >
                            {format(day, "d")}
                          </span>
                          {isToday && (
                            <span className="hidden lg:inline text-[10px] font-semibold uppercase text-violet-700 dark:text-violet-300">
                              {t("calendar:today")}
                            </span>
                          )}
                        </div>
                        <div className="mt-1 sm:mt-2 flex-1 space-y-1 sm:space-y-1.5">
                          {items.map((item) => {
                            const { timeLabel } = formatReleaseDateTime(
                              item.scheduledAtUtc,
                              item.isTimeKnown,
                              preferences.timeZone,
                              lang,
                              t("common:badges.timeUnknown"),
                            );
                            const code = formatEpisodeCode(item.seasonNumber, item.episodeNumber, lang);
                            const statusLabel = t(`common:releaseStatus.${item.status}`);
                            const chipAriaLabel = t(
                              item.isWatched
                                ? "calendar:a11y.episodeItemWatched"
                                : "calendar:a11y.episodeItem",
                              {
                                title: item.showTitle,
                                code,
                                time: timeLabel,
                                status: statusLabel,
                              },
                            );
                            return (
                              <Link
                                key={item.releaseId}
                                to={`/shows/${item.showId}`}
                                aria-label={chipAriaLabel}
                                data-watched={item.isWatched ? "true" : undefined}
                                className={
                                  item.isWatched
                                    ? "block min-w-0 rounded-md sm:rounded-lg border border-emerald-700! dark:border-emerald-500! bg-emerald-500/10 p-1 lg:p-1.5 text-[10px] sm:text-xs transition-colors hover:border-emerald-800! dark:hover:border-emerald-400! focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
                                    : "block min-w-0 rounded-md sm:rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] p-1 lg:p-1.5 text-[10px] sm:text-xs transition-colors hover:border-violet-500/50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
                                }
                              >
                                <div className="flex min-w-0 items-center justify-between gap-1">
                                  <span className="inline-flex min-w-0 items-center gap-1 font-semibold">
                                    {item.showType === "anime" ? (
                                      <Sparkles
                                        className="hidden lg:inline h-3 w-3 shrink-0 text-cyan-800 dark:text-cyan-400"
                                        aria-hidden="true"
                                      />
                                    ) : (
                                      <Tv
                                        className="hidden lg:inline h-3 w-3 shrink-0 text-violet-700 dark:text-violet-400"
                                        aria-hidden="true"
                                      />
                                    )}
                                    <span className="truncate">{item.showTitle}</span>
                                  </span>
                                  {item.isWatched && (
                                    <CheckCircle2
                                      data-testid="calendar-chip-watched-icon"
                                      className="h-3 w-3 shrink-0 text-emerald-700 dark:text-emerald-400"
                                      aria-hidden="true"
                                    />
                                  )}
                                </div>
                                <div className="mt-0.5 sm:mt-1 flex min-w-0 flex-wrap items-center justify-between gap-x-1 gap-y-0.5 text-[10px] sm:text-[11px] text-[var(--text-muted)]">
                                  <span
                                    className={`min-w-0 truncate font-mono ${
                                      item.isWatched
                                        ? "text-emerald-800 dark:text-emerald-300"
                                        : "text-violet-700 dark:text-violet-300"
                                    }`}
                                  >
                                    {code}
                                  </span>
                                  <span className="hidden min-w-0 max-w-full truncate sm:inline">
                                    {timeLabel}
                                  </span>
                                </div>
                                <div className="mt-1 hidden min-w-0 md:block">
                                  <ReleaseStatusBadge status={item.status} responsiveCompact />
                                </div>
                              </Link>
                            );
                          })}
                        </div>
                      </Card>
                    );
                  })}
                </div>
              ))}
            </div>
          </div>
        </div>
      )}
    </div>
  );
}

function buildDayRange(start: Date, end: Date): Date[] {
  const result: Date[] = [];
  let cur = start;
  while (cur <= end && result.length < 45) {
    result.push(cur);
    cur = addDays(cur, 1);
  }
  return result;
}

function chunkWeeks(days: Date[]): Date[][] {
  const weeks: Date[][] = [];
  for (let i = 0; i < days.length; i += 7) {
    weeks.push(days.slice(i, i + 7));
  }
  return weeks;
}
