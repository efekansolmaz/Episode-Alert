import * as React from "react";
import { useNavigate } from "react-router";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import type { ShowRecommendationItemDto } from "@episodealert/shared-types";
import { useQuickFollow } from "@/hooks/useQuickFollow";
import { api } from "@/lib/utils";
import { Badge } from "@/components/ui/primitives";
import { EmptyBlock, ErrorBlock, PosterGridSkeleton, ShowPosterCard } from "@/components/shared";

const MAX_RECOMMENDATIONS = 12;

export function ShowRecommendationsSection({ showId }: { showId: string }) {
  const { t } = useTranslation(["shows", "common"]);
  const navigate = useNavigate();
  const { toggleFollow, openShow, isFollowPending, isImportingShow } = useQuickFollow();

  const recommendationsQuery = useQuery({
    queryKey: ["shows", "recommendations", showId],
    queryFn: ({ signal }) => api.shows.recommendations(showId, signal),
    enabled: Boolean(showId),
    staleTime: 5 * 60_000,
  });

  const cappedItems = React.useMemo(
    () => (recommendationsQuery.data?.items ?? []).slice(0, MAX_RECOMMENDATIONS),
    [recommendationsQuery.data?.items],
  );

  const { relatedItems, similarItems } = React.useMemo(() => {
    const related: ShowRecommendationItemDto[] = [];
    const similar: ShowRecommendationItemDto[] = [];
    for (const item of cappedItems) {
      if (item.relationType === "similar") {
        similar.push(item);
      } else {
        related.push(item);
      }
    }
    return { relatedItems: related, similarItems: similar };
  }, [cappedItems]);

  const hasRelated = relatedItems.length > 0;
  const hasSimilar = similarItems.length > 0;
  const hasBothGroups = hasRelated && hasSimilar;

  const providers = recommendationsQuery.data?.providers ?? [];
  const allProvidersNotConfigured =
    providers.length > 0 && providers.every((p) => p.status === "not_configured");

  const sectionHeading = hasBothGroups
    ? t("shows:detail.recommendations.sectionTitle")
    : hasRelated
      ? t("shows:detail.recommendations.relatedTitle")
      : t("shows:detail.recommendations.similarTitle");

  const renderGrid = (items: ShowRecommendationItemDto[], cardTitleTag: "h3" | "h4") => (
    <ul className="grid grid-cols-2 gap-4 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
      {items.map((item) => (
        <li key={item.sourceKey} className="min-w-0">
          <ShowPosterCard
            show={item}
            titleAs={cardTitleTag}
            onSelect={(selected) => void openShow(selected, navigate)}
            isImporting={isImportingShow(item.sourceKey)}
            onToggleFollow={toggleFollow}
            isFollowPending={isFollowPending(item.sourceKey)}
            extraBadge={
              item.relationType !== "similar" ? (
                <Badge variant="cyan">
                  {t(`shows:detail.recommendations.relationLabels.${item.relationType}`)}
                </Badge>
              ) : undefined
            }
          />
        </li>
      ))}
    </ul>
  );

  return (
    <section aria-labelledby="show-recommendations-heading" className="space-y-4">
      <h2 id="show-recommendations-heading" className="text-lg font-bold tracking-tight">
        {sectionHeading}
      </h2>

      {recommendationsQuery.isLoading ? (
        <div role="status" aria-live="polite">
          <span className="sr-only">{t("shows:detail.recommendations.loading")}</span>
          <PosterGridSkeleton count={6} />
        </div>
      ) : recommendationsQuery.isError ? (
        <ErrorBlock
          message={t("shows:detail.recommendations.loadError")}
          onRetry={() => void recommendationsQuery.refetch()}
        />
      ) : cappedItems.length === 0 ? (
        <div role="status" aria-live="polite">
          <EmptyBlock
            title={
              allProvidersNotConfigured
                ? t("shows:detail.recommendations.notConfigured")
                : t("shows:detail.recommendations.empty")
            }
          />
        </div>
      ) : hasBothGroups ? (
        <div className="space-y-6">
          <div className="space-y-3">
            <h3 className="text-base font-semibold tracking-tight">
              {t("shows:detail.recommendations.relatedTitle")}
            </h3>
            {renderGrid(relatedItems, "h4")}
          </div>
          <div className="space-y-3">
            <h3 className="text-base font-semibold tracking-tight">
              {t("shows:detail.recommendations.similarTitle")}
            </h3>
            {renderGrid(similarItems, "h4")}
          </div>
        </div>
      ) : hasRelated ? (
        renderGrid(relatedItems, "h3")
      ) : (
        renderGrid(similarItems, "h3")
      )}
    </section>
  );
}
