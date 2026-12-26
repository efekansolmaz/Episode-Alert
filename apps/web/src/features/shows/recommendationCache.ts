import type { QueryClient } from "@tanstack/react-query";
import type {
  PersonalizedRecommendationsResponse,
  ShowRecommendationsResponse,
  ShowSummaryDto,
} from "@episodealert/shared-types";

export const PERSONALIZED_RECOMMENDATIONS_QUERY_PREFIX = ["users", "recommendations"] as const;

export function personalizedRecommendationsQueryKey(userId: string | null | undefined) {
  return [...PERSONALIZED_RECOMMENDATIONS_QUERY_PREFIX, userId ?? null] as const;
}

export function patchShowSummary<T extends ShowSummaryDto>(
  item: T,
  sourceKey: string,
  resolvedId: string,
  nextFollowed?: boolean,
): T {
  if (item.sourceKey !== sourceKey && item.id !== resolvedId) {
    return item;
  }

  return {
    ...item,
    id: item.id ?? resolvedId,
    isFollowed: nextFollowed ?? item.isFollowed,
  };
}

function resolvePersonalizedQueryKey(userId?: string | null) {
  return userId ? personalizedRecommendationsQueryKey(userId) : PERSONALIZED_RECOMMENDATIONS_QUERY_PREFIX;
}

export function patchShowInPersonalizedRecommendations(
  queryClient: QueryClient,
  sourceKey: string,
  resolvedId: string,
  nextFollowed?: boolean,
  userId?: string | null,
): void {
  queryClient.setQueriesData<PersonalizedRecommendationsResponse>(
    { queryKey: resolvePersonalizedQueryKey(userId) },
    (old) => {
      if (!old) return old;
      let changed = false;
      const items = old.items.map((item) => {
        const updated = patchShowSummary(item, sourceKey, resolvedId, nextFollowed);
        if (updated !== item) {
          changed = true;
        }
        return updated;
      });
      return changed ? { ...old, items } : old;
    },
  );
}

export function markPersonalizedRecommendationsStale(
  queryClient: QueryClient,
  userId?: string | null,
): Promise<void> {
  return queryClient.invalidateQueries({
    queryKey: resolvePersonalizedQueryKey(userId),
    refetchType: "none",
  });
}

export function hasEmptyWatchlistPersonalizedCache(
  queryClient: QueryClient,
  userId?: string | null,
): boolean {
  const entries = queryClient.getQueriesData<PersonalizedRecommendationsResponse>({
    queryKey: resolvePersonalizedQueryKey(userId),
  });
  return entries.some(([, data]) => data?.mode === "empty_watchlist");
}

export function patchShowFollowInRecommendations(
  queryClient: QueryClient,
  targetShowId: string,
  nextFollowed: boolean,
  userId?: string | null,
): void {
  queryClient.setQueriesData<ShowRecommendationsResponse>(
    { queryKey: ["shows", "recommendations"] },
    (old) => {
      if (!old) return old;
      let changed = false;
      const items = old.items.map((item) => {
        if (item.id !== targetShowId || item.isFollowed === nextFollowed) {
          return item;
        }
        changed = true;
        return { ...item, isFollowed: nextFollowed };
      });
      return changed ? { ...old, items } : old;
    },
  );

  queryClient.setQueriesData<PersonalizedRecommendationsResponse>(
    { queryKey: resolvePersonalizedQueryKey(userId) },
    (old) => {
      if (!old) return old;
      let changed = false;
      const items = old.items.map((item) => {
        if (item.id !== targetShowId || item.isFollowed === nextFollowed) {
          return item;
        }
        changed = true;
        return { ...item, isFollowed: nextFollowed };
      });
      return changed ? { ...old, items } : old;
    },
  );

  void markPersonalizedRecommendationsStale(queryClient, userId);
}
