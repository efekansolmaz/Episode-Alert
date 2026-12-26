import * as React from "react";
import { useTranslation } from "react-i18next";
import { useMutation, useQueryClient, type InfiniteData } from "@tanstack/react-query";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import type {
  PopularShowsResponse,
  ShowDetailDto,
  ShowRecommendationsResponse,
  ShowSearchResponse,
  ShowSummaryDto,
  UserProfileDto,
} from "@episodealert/shared-types";
import {
  hasEmptyWatchlistPersonalizedCache,
  patchShowInPersonalizedRecommendations,
  patchShowSummary,
  personalizedRecommendationsQueryKey,
} from "@/features/shows/recommendationCache";
import { useOptionalAuth } from "@/lib/auth";
import { api } from "@/lib/utils";

export interface UseQuickFollowOptions {
  onFollowSuccess?: (show: ShowSummaryDto, resolvedShowId: string) => void;
  onUnfollowSuccess?: (show: ShowSummaryDto, resolvedShowId: string) => void;
}

type QuickFollowVariables = {
  show: ShowSummaryDto;
  nextFollowed: boolean;
  cachedShowId?: string;
  initiatingUserId: string | null;
};

type QuickFollowResult = {
  show: ShowSummaryDto;
  resolvedId: string;
  nextFollowed: boolean;
  wasAlreadyFollowed: boolean;
  initiatingUserId: string | null;
  abortedByAuthChange?: boolean;
};

export function useQuickFollow(options: UseQuickFollowOptions = {}) {
  const { t } = useTranslation("common");
  const queryClient = useQueryClient();
  const auth = useOptionalAuth();
  const getActiveUserId = React.useCallback((): string | null => {
    if (auth) {
      return auth.getActiveUserId();
    }
    return queryClient.getQueryData<UserProfileDto>(["me"])?.id ?? null;
  }, [auth, queryClient]);
  const optionsRef = React.useRef(options);
  optionsRef.current = options;

  const [pendingKeys, setPendingKeys] = React.useState<Set<string>>(() => new Set());
  const pendingKeysRef = React.useRef<Set<string>>(new Set());
  const [importingKeys, setImportingKeys] = React.useState<Set<string>>(() => new Set());
  const importingKeysRef = React.useRef<Set<string>>(new Set());
  const importedIdsRef = React.useRef<Map<string, string>>(new Map());
  const mountedRef = React.useRef(true);

  React.useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const syncShowInCaches = React.useCallback(
    (sourceKey: string, resolvedId: string, nextFollowed?: boolean, targetUserId?: string | null) => {
      queryClient.setQueriesData<ShowSearchResponse>({ queryKey: ["shows", "search"] }, (old) => {
        if (!old) return old;
        let changed = false;
        const items = old.items.map((item) => {
          const updated = patchShowSummary(item, sourceKey, resolvedId, nextFollowed);
          if (updated !== item) changed = true;
          return updated;
        });
        return changed ? { ...old, items } : old;
      });

      queryClient.setQueriesData<InfiniteData<PopularShowsResponse> | PopularShowsResponse>(
        { queryKey: ["shows", "popular"] },
        (old) => {
          if (!old) return old;
          if ("pages" in old && Array.isArray(old.pages)) {
            let anyChanged = false;
            const pages = old.pages.map((page) => {
              let pageChanged = false;
              const items = page.items.map((item) => {
                const updated = patchShowSummary(item, sourceKey, resolvedId, nextFollowed);
                if (updated !== item) {
                  pageChanged = true;
                  anyChanged = true;
                }
                return updated;
              });
              return pageChanged ? { ...page, items } : page;
            });
            return anyChanged ? { ...old, pages } : old;
          }
          if ("items" in old && Array.isArray(old.items)) {
            let changed = false;
            const items = old.items.map((item) => {
              const updated = patchShowSummary(item, sourceKey, resolvedId, nextFollowed);
              if (updated !== item) changed = true;
              return updated;
            });
            return changed ? { ...old, items } : old;
          }
          return old;
        },
      );

      queryClient.setQueriesData<ShowRecommendationsResponse>(
        { queryKey: ["shows", "recommendations"] },
        (old) => {
          if (!old) return old;
          let changed = false;
          const items = old.items.map((item) => {
            const updated = patchShowSummary(item, sourceKey, resolvedId, nextFollowed);
            if (updated !== item) changed = true;
            return updated;
          });
          return changed ? { ...old, items } : old;
        },
      );

      if (targetUserId) {
        patchShowInPersonalizedRecommendations(
          queryClient,
          sourceKey,
          resolvedId,
          nextFollowed,
          targetUserId,
        );
      }

      if (nextFollowed !== undefined) {
        queryClient.setQueryData<ShowDetailDto>(["shows", "detail", resolvedId], (old) =>
          old ? { ...old, isFollowed: nextFollowed } : old,
        );
      }
    },
    [queryClient],
  );

  const mutation = useMutation({
    mutationFn: async ({
      show,
      nextFollowed,
      cachedShowId,
      initiatingUserId,
    }: QuickFollowVariables): Promise<QuickFollowResult> => {
      let resolvedId = show.id ?? cachedShowId ?? importedIdsRef.current.get(show.sourceKey) ?? null;

      if (!nextFollowed) {
        if (!resolvedId) {
          throw new Error("Cannot unfollow a show without an ID.");
        }
        await api.shows.unfollow(resolvedId);
        return { show, resolvedId, nextFollowed: false, wasAlreadyFollowed: false, initiatingUserId };
      }

      const wasAlreadyFollowed = show.isFollowed;
      if (!resolvedId) {
        const imported = await api.shows.import(show.sourceKey);
        resolvedId = imported.id;
        importedIdsRef.current.set(show.sourceKey, resolvedId);
        const activeUserId = getActiveUserId();
        if (activeUserId !== initiatingUserId) {
          return {
            show,
            resolvedId,
            nextFollowed: true,
            wasAlreadyFollowed,
            initiatingUserId,
            abortedByAuthChange: true,
          };
        }
        // Preserve resolved ID immediately in caches so follow retries avoid duplicate imports.
        syncShowInCaches(show.sourceKey, resolvedId, undefined, initiatingUserId);
      }

      await api.shows.follow(resolvedId);
      return { show, resolvedId, nextFollowed: true, wasAlreadyFollowed, initiatingUserId };
    },
    onSuccess: async ({
      show,
      resolvedId,
      nextFollowed,
      wasAlreadyFollowed,
      initiatingUserId,
      abortedByAuthChange,
    }) => {
      const activeUserId = getActiveUserId();
      if (abortedByAuthChange || activeUserId !== initiatingUserId) {
        return;
      }
      const isSameUser = initiatingUserId !== null && activeUserId === initiatingUserId;

      syncShowInCaches(show.sourceKey, resolvedId, nextFollowed, isSameUser ? initiatingUserId : null);

      if (nextFollowed) {
        toast.success(
          wasAlreadyFollowed
            ? t("actions.alreadyFollowingShow", { title: show.title })
            : t("actions.followedShow", { title: show.title }),
        );
        optionsRef.current.onFollowSuccess?.(show, resolvedId);
      } else {
        toast.success(t("actions.unfollowedShow", { title: show.title }));
        optionsRef.current.onUnfollowSuccess?.(show, resolvedId);
      }

      const invalidations: Promise<unknown>[] = [
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["users", "stats"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "detail", resolvedId] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "search"] }),
        queryClient.invalidateQueries({ queryKey: ["shows", "popular"] }),
      ];

      if (isSameUser && initiatingUserId) {
        const shouldRefreshFromEmptyWatchlist =
          nextFollowed && hasEmptyWatchlistPersonalizedCache(queryClient, initiatingUserId);
        invalidations.push(
          queryClient.invalidateQueries({
            queryKey: personalizedRecommendationsQueryKey(initiatingUserId),
            refetchType: shouldRefreshFromEmptyWatchlist ? "active" : "none",
          }),
        );
      }

      await Promise.all(invalidations);
    },
    onError: (err, { nextFollowed, initiatingUserId }) => {
      if (getActiveUserId() !== initiatingUserId) {
        return;
      }
      if (err instanceof ApiError && err.status === 429) {
        toast.error(t("actions.rateLimited"));
        return;
      }
      const serverMsg = err instanceof ApiError ? (err.detail ?? err.title) : undefined;
      if (serverMsg) {
        toast.error(serverMsg);
        return;
      }
      toast.error(t(nextFollowed ? "actions.followFailed" : "actions.unfollowFailed"));
    },
    onSettled: (_, __, { show }) => {
      pendingKeysRef.current.delete(show.sourceKey);
      if (mountedRef.current) {
        setPendingKeys((prev) => {
          if (!prev.has(show.sourceKey)) return prev;
          const next = new Set(prev);
          next.delete(show.sourceKey);
          return next;
        });
      }
    },
  });

  const toggleFollow = React.useCallback(
    (show: ShowSummaryDto) => {
      const key = show.sourceKey;
      if (pendingKeysRef.current.has(key) || importingKeysRef.current.has(key)) {
        return;
      }
      const nextFollowed = !show.isFollowed;
      const cachedShowId = show.id ?? importedIdsRef.current.get(key);
      if (!nextFollowed && !cachedShowId) {
        return;
      }

      pendingKeysRef.current.add(key);
      if (mountedRef.current) {
        setPendingKeys((prev) => {
          if (prev.has(key)) return prev;
          const next = new Set(prev);
          next.add(key);
          return next;
        });
      }

      const initiatingUserId = getActiveUserId();
      mutation.mutate({ show, nextFollowed, cachedShowId: cachedShowId ?? undefined, initiatingUserId });
    },
    [getActiveUserId, mutation],
  );

  const openShow = React.useCallback(
    async (show: ShowSummaryDto, onNavigate: (path: string) => void, onError?: (message: string) => void) => {
      const key = show.sourceKey;
      if (pendingKeysRef.current.has(key) || importingKeysRef.current.has(key)) {
        return;
      }

      const knownId = show.id ?? importedIdsRef.current.get(key) ?? null;
      if (knownId) {
        if (mountedRef.current) {
          onNavigate(`/shows/${knownId}`);
        }
        return;
      }

      importingKeysRef.current.add(key);
      if (mountedRef.current) {
        setImportingKeys((prev) => {
          if (prev.has(key)) return prev;
          const next = new Set(prev);
          next.add(key);
          return next;
        });
      }

      const initiatingUserId = getActiveUserId();
      try {
        const res = await api.shows.import(key);
        importedIdsRef.current.set(key, res.id);
        const activeUserId = getActiveUserId();
        if (activeUserId !== initiatingUserId) {
          return;
        }
        const isSameUser = initiatingUserId !== null && activeUserId === initiatingUserId;
        syncShowInCaches(key, res.id, undefined, isSameUser ? initiatingUserId : null);
        if (mountedRef.current) {
          onNavigate(`/shows/${res.id}`);
        }
      } catch (err) {
        if (getActiveUserId() !== initiatingUserId) {
          return;
        }
        let message = t("states.errorTitle");
        if (err instanceof ApiError) {
          message = err.status === 429 ? t("actions.rateLimited") : (err.detail ?? err.title ?? message);
        }
        if (mountedRef.current) {
          onError?.(message);
        }
        toast.error(message);
      } finally {
        importingKeysRef.current.delete(key);
        if (mountedRef.current) {
          setImportingKeys((prev) => {
            if (!prev.has(key)) return prev;
            const next = new Set(prev);
            next.delete(key);
            return next;
          });
        }
      }
    },
    [getActiveUserId, syncShowInCaches, t],
  );

  const isFollowPending = React.useCallback((sourceKey: string) => pendingKeys.has(sourceKey), [pendingKeys]);

  const isImportingShow = React.useCallback(
    (sourceKey: string) => importingKeys.has(sourceKey),
    [importingKeys],
  );

  const getResolvedShowId = React.useCallback(
    (show: ShowSummaryDto) => show.id ?? importedIdsRef.current.get(show.sourceKey) ?? null,
    [],
  );

  return {
    toggleFollow,
    openShow,
    isFollowPending,
    isImportingShow,
    getResolvedShowId,
  };
}
