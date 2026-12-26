import * as React from "react";
import { useTranslation } from "react-i18next";
import { useMutation, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { toast } from "sonner";
import type {
  EpisodeProgressDto,
  Language,
  Paged,
  ShowDetailDto,
  TrackingStatus,
  UserShowDto,
} from "@episodealert/shared-types";
import { api, formatEpisodeCode } from "@/lib/utils";
import { markPersonalizedRecommendationsStale } from "@/features/shows/recommendationCache";

export interface TrackingStatusTransitionMetadata {
  previousTrackingStatus?: TrackingStatus | null;
  currentTrackingStatus?: TrackingStatus | null;
  trackingStatusChanged?: boolean;
}

type TranslateFn = (key: string, options?: Record<string, unknown>) => string;

export function formatTrackingStatusTransitionMessage(
  t: TranslateFn,
  showTitle: string,
  result: TrackingStatusTransitionMetadata | undefined,
  options?: { nsPrefix?: "common:" | "" },
): string | null {
  if (!result?.trackingStatusChanged || !result.currentTrackingStatus) {
    return null;
  }

  const nsPrefix = options?.nsPrefix ?? "common:";
  const prev = result.previousTrackingStatus ?? null;
  const current = result.currentTrackingStatus;

  if (prev === "plan_to_watch" && current === "watching") {
    return t(`${nsPrefix}progress.statusTransitionToWatching`, { show: showTitle });
  }
  if (prev === "paused" && current === "watching") {
    return t(`${nsPrefix}progress.statusTransitionResumedWatching`, { show: showTitle });
  }
  if (current === "completed") {
    return t(`${nsPrefix}progress.statusTransitionToCompleted`, { show: showTitle });
  }

  return t(`${nsPrefix}progress.statusTransitionGeneric`, {
    show: showTitle,
    status: t(`${nsPrefix}trackingStatus.${current}`),
  });
}

export function notifyTrackingStatusTransition(
  t: TranslateFn,
  showTitle: string,
  result: TrackingStatusTransitionMetadata | undefined,
  options?: { nsPrefix?: "common:" | "" },
): void {
  const message = formatTrackingStatusTransitionMessage(t, showTitle, result, options);
  if (message) {
    toast.info(message);
  }
}

export function applyAuthoritativeTrackingStatus(
  queryClient: QueryClient,
  showId: string,
  currentStatus: TrackingStatus,
): void {
  queryClient.setQueriesData<Paged<UserShowDto>>({ queryKey: ["watchlist"] }, (old) => {
    if (!old) return old;
    let changed = false;
    const items = old.items.map((item) => {
      if (item.show.id !== showId || item.trackingStatus === currentStatus) return item;
      changed = true;
      return { ...item, trackingStatus: currentStatus };
    });
    return changed ? { ...old, items } : old;
  });

  queryClient.setQueryData<ShowDetailDto>(["shows", "detail", showId], (old) => {
    if (!old || !old.tracking || old.tracking.trackingStatus === currentStatus) return old;
    return {
      ...old,
      tracking: {
        ...old.tracking,
        trackingStatus: currentStatus,
      },
    };
  });
}

export type WatchToggleEpisode = {
  episodeId: string;
  showId: string;
  showTitle: string;
  seasonNumber: number;
  episodeNumber: number;
  isWatched?: boolean;
};

type WatchMutationVariables = {
  item: WatchToggleEpisode;
  nextWatched: boolean;
};

export function useEpisodeWatchToggle() {
  const { t, i18n } = useTranslation("common");
  const queryClient = useQueryClient();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  const [pendingEpisodeIds, setPendingEpisodeIds] = React.useState<Set<string>>(() => new Set());
  const pendingEpisodeIdsRef = React.useRef<Set<string>>(new Set());

  const watchMutation = useMutation({
    mutationFn: async ({
      item,
      nextWatched,
    }: WatchMutationVariables): Promise<EpisodeProgressDto | undefined> => {
      if (nextWatched) {
        return await api.progress.markWatched(item.episodeId);
      }
      await api.progress.unmarkWatched(item.episodeId);
      return undefined;
    },
    onSuccess: async (result, { item, nextWatched }) => {
      const code = formatEpisodeCode(item.seasonNumber, item.episodeNumber, lang);
      toast.success(
        t(nextWatched ? "progress.markedWatched" : "progress.unmarkedWatched", {
          show: item.showTitle,
          code,
        }),
      );
      if (nextWatched && result?.trackingStatusChanged && result.currentTrackingStatus) {
        applyAuthoritativeTrackingStatus(queryClient, item.showId, result.currentTrackingStatus);
        notifyTrackingStatusTransition(t, item.showTitle, result, { nsPrefix: "" });
      }
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "detail", item.showId] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "episodes", item.showId] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "releases", item.showId] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        markPersonalizedRecommendationsStale(queryClient),
      ]);
    },
    onError: () => {
      toast.error(t("progress.updateFailed"));
    },
    onSettled: (_, __, { item }) => {
      pendingEpisodeIdsRef.current.delete(item.episodeId);
      setPendingEpisodeIds((prev) => {
        const next = new Set(prev);
        next.delete(item.episodeId);
        return next;
      });
    },
  });

  const runMutation = React.useCallback(
    (item: WatchToggleEpisode, nextWatched: boolean) => {
      if (pendingEpisodeIdsRef.current.has(item.episodeId)) return;
      pendingEpisodeIdsRef.current.add(item.episodeId);
      setPendingEpisodeIds((prev) => {
        const next = new Set(prev);
        next.add(item.episodeId);
        return next;
      });
      watchMutation.mutate({ item, nextWatched });
    },
    [watchMutation],
  );

  const toggleWatched = React.useCallback(
    (item: WatchToggleEpisode) => {
      runMutation(item, !item.isWatched);
    },
    [runMutation],
  );

  const markWatched = React.useCallback(
    (item: WatchToggleEpisode) => {
      runMutation(item, true);
    },
    [runMutation],
  );

  const isEpisodePending = React.useCallback(
    (episodeId: string) => pendingEpisodeIds.has(episodeId),
    [pendingEpisodeIds],
  );

  return {
    toggleWatched,
    markWatched,
    isEpisodePending,
  };
}
