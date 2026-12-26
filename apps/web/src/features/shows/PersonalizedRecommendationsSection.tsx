import * as React from "react";
import { useNavigate } from "react-router";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import { Info, RefreshCw, Sparkles } from "lucide-react";
import { ApiError } from "@episodealert/api-client";
import type { PersonalizedRecommendationReasonDto, ProviderStatusDto } from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { useQuickFollow } from "@/hooks/useQuickFollow";
import { personalizedRecommendationsQueryKey } from "@/features/shows/recommendationCache";
import { api } from "@/lib/utils";
import { Badge, Button, Card } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock, PosterGridSkeleton, ShowPosterCard } from "@/components/shared";

const DEFAULT_MAX_RECOMMENDATIONS = 12;
const RECOMMENDATIONS_STALE_TIME_MS = 5 * 60_000;

export interface PersonalizedRecommendationsSectionProps {
  enabled?: boolean;
  maxItems?: number;
  onSelectStart?: () => void;
  onImportError?: (message: string) => void;
  headingId?: string;
  headerAction?: React.ReactNode;
}

function renderReasonBadge(
  reason: PersonalizedRecommendationReasonDto,
  t: (key: string, opts?: Record<string, unknown>) => string,
): React.ReactNode {
  switch (reason.type) {
    case "because_you_follow": {
      const title = reason.sourceShowTitle?.trim();
      if (!title) return undefined;
      const label = t("discover:recommended.reason.becauseYouFollow", { title });
      return (
        <Badge variant="muted" className="max-w-full" title={label}>
          <span className="truncate">{label}</span>
        </Badge>
      );
    }
    case "related_to_followed": {
      const title = reason.sourceShowTitle?.trim();
      if (!reason.relationType || !title) return undefined;
      const relation = t(`discover:recommended.relationLabels.${reason.relationType}`);
      const label = t("discover:recommended.reason.relatedWithTitle", { relation, title });
      return (
        <Badge variant="cyan" className="max-w-full" title={label}>
          <span className="truncate">{label}</span>
        </Badge>
      );
    }
    case "genre_match": {
      const genre = reason.genre?.trim();
      if (!genre) return undefined;
      const label = t("discover:recommended.reason.genreMatch", { genre });
      return (
        <Badge variant="default" className="max-w-full" title={label}>
          <span className="truncate">{label}</span>
        </Badge>
      );
    }
    case "catalog_popular": {
      const label = t("discover:recommended.reason.catalogPopular");
      return (
        <Badge variant="muted" className="max-w-full" title={label}>
          <span className="truncate">{label}</span>
        </Badge>
      );
    }
    default:
      return undefined;
  }
}

export function PersonalizedRecommendationsSection({
  enabled = true,
  maxItems = DEFAULT_MAX_RECOMMENDATIONS,
  onSelectStart,
  onImportError,
  headingId = "discover-recommended-heading",
  headerAction,
}: PersonalizedRecommendationsSectionProps) {
  const { t } = useTranslation(["discover", "common"]);
  const { user, isAuthenticated } = useAuth();
  const navigate = useNavigate();
  const { toggleFollow, openShow, isFollowPending, isImportingShow } = useQuickFollow();

  const userId = user?.id ?? null;
  const canFetch = enabled && isAuthenticated && Boolean(userId);
  const safeMaxItems = Math.max(1, Math.min(maxItems, DEFAULT_MAX_RECOMMENDATIONS));

  const recommendationsQuery = useQuery({
    queryKey: personalizedRecommendationsQueryKey(userId),
    queryFn: ({ signal }) => api.users.recommendations({ limit: DEFAULT_MAX_RECOMMENDATIONS }, signal),
    enabled: canFetch,
    staleTime: RECOMMENDATIONS_STALE_TIME_MS,
    retry: false,
    refetchOnWindowFocus: false,
  });

  const cappedItems = React.useMemo(
    () => (recommendationsQuery.data?.items ?? []).slice(0, safeMaxItems),
    [recommendationsQuery.data?.items, safeMaxItems],
  );

  const degradedProviders = React.useMemo(() => {
    const list: ProviderStatusDto[] = [];
    for (const p of recommendationsQuery.data?.providers ?? []) {
      if (p.status !== "ok" && !list.some((x) => x.provider === p.provider && x.status === p.status)) {
        list.push(p);
      }
    }
    return list;
  }, [recommendationsQuery.data?.providers]);

  if (!canFetch) {
    return null;
  }

  const data = recommendationsQuery.data;
  const isFallbackCatalog = data?.mode === "fallback_catalog";
  const isEmptyWatchlist = data?.mode === "empty_watchlist" && cappedItems.length === 0;
  const providers = data?.providers ?? [];
  const allProvidersNotConfigured =
    providers.length > 0 && providers.every((p) => p.status === "not_configured");
  const errorMessage =
    recommendationsQuery.error instanceof ApiError && recommendationsQuery.error.status === 429
      ? t("common:actions.rateLimited")
      : t("discover:recommended.loadError");

  return (
    <section aria-labelledby={headingId} className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 id={headingId} className="text-lg font-bold tracking-tight">
          {isFallbackCatalog ? t("discover:recommended.fallbackTitle") : t("discover:recommended.title")}
        </h2>
        {(!recommendationsQuery.isLoading || headerAction) && (
          <div className="flex items-center gap-2">
            {!recommendationsQuery.isLoading && (
              <Button
                type="button"
                variant="ghost"
                size="sm"
                disabled={recommendationsQuery.isFetching}
                aria-label={
                  recommendationsQuery.isFetching
                    ? t("discover:recommended.refreshing")
                    : t("discover:recommended.refreshAria")
                }
                onClick={() => void recommendationsQuery.refetch()}
              >
                <RefreshCw
                  className={`h-3.5 w-3.5 ${recommendationsQuery.isFetching ? "animate-spin" : ""}`}
                  aria-hidden="true"
                />
                <span>
                  {recommendationsQuery.isFetching
                    ? t("discover:recommended.refreshing")
                    : t("discover:recommended.refresh")}
                </span>
              </Button>
            )}
            {headerAction}
          </div>
        )}
      </div>

      {recommendationsQuery.isLoading ? (
        <div role="status" aria-live="polite">
          <span className="sr-only">{t("discover:recommended.loading")}</span>
          <PosterGridSkeleton count={6} />
        </div>
      ) : recommendationsQuery.isError && !data ? (
        <ErrorBlock message={errorMessage} onRetry={() => void recommendationsQuery.refetch()} />
      ) : (
        <div className="space-y-3">
          {recommendationsQuery.isError && (
            <div
              role="alert"
              className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-3.5 py-2 text-xs text-red-800 dark:text-red-200"
            >
              <span>{errorMessage}</span>
              <Button
                type="button"
                variant="secondary"
                size="sm"
                disabled={recommendationsQuery.isFetching}
                onClick={() => void recommendationsQuery.refetch()}
              >
                {t("common:actions.retry")}
              </Button>
            </div>
          )}

          {isEmptyWatchlist ? (
            <Card
              role="status"
              aria-live="polite"
              className="flex items-center gap-3 px-4 py-3 text-sm text-[var(--text-muted)]"
            >
              <Sparkles
                className="h-4 w-4 shrink-0 text-violet-700 dark:text-violet-400"
                aria-hidden="true"
              />
              <span>{t("discover:recommended.emptyWatchlist")}</span>
            </Card>
          ) : cappedItems.length === 0 ? (
            <div role="status" aria-live="polite">
              <EmptyBlock
                title={
                  allProvidersNotConfigured
                    ? t("discover:recommended.notConfigured")
                    : t("discover:recommended.empty")
                }
              />
            </div>
          ) : (
            <>
              {isFallbackCatalog ? (
                <div
                  role="note"
                  className="flex items-center gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2 text-xs text-amber-900 dark:text-amber-200"
                >
                  <Info className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400" aria-hidden="true" />
                  <span>{t("discover:recommended.fallbackCatalogNotice")}</span>
                </div>
              ) : (
                degradedProviders.length > 0 && (
                  <div className="space-y-1.5">
                    {degradedProviders.map((p) => (
                      <div
                        key={`${p.provider}-${p.status}`}
                        role="note"
                        className="flex items-center gap-2 rounded-xl border border-amber-500/30 bg-amber-500/10 px-3.5 py-2 text-xs text-amber-900 dark:text-amber-200"
                      >
                        <Info
                          className="h-4 w-4 shrink-0 text-amber-800 dark:text-amber-400"
                          aria-hidden="true"
                        />
                        <span>
                          {p.status === "not_configured"
                            ? t("discover:providerNoticeNotConfigured", {
                                provider: p.provider.toUpperCase(),
                              })
                            : t("discover:providerNoticeUnavailable", {
                                provider: p.provider.toUpperCase(),
                              })}
                        </span>
                      </div>
                    ))}
                  </div>
                )
              )}

              <ul className="grid grid-cols-2 gap-4 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
                {cappedItems.map((item) => (
                  <li key={item.sourceKey} className="min-w-0">
                    <ShowPosterCard
                      show={item}
                      titleAs="h3"
                      onSelect={(selected) => {
                        onSelectStart?.();
                        void openShow(selected, (path) => void navigate(path), onImportError);
                      }}
                      isImporting={isImportingShow(item.sourceKey)}
                      onToggleFollow={toggleFollow}
                      isFollowPending={isFollowPending(item.sourceKey)}
                      extraBadge={renderReasonBadge(item.reason, t)}
                    />
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}
    </section>
  );
}
