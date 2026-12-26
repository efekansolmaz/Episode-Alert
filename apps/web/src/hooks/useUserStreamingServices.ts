import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type {
  UpdateUserStreamingServicesRequest,
  UserStreamingServicesResponse,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { api } from "@/lib/utils";

export const USER_STREAMING_SERVICES_QUERY_PREFIX = ["users", "streaming-services"] as const;

export function userStreamingServicesQueryKey(userId: string | null | undefined) {
  return [...USER_STREAMING_SERVICES_QUERY_PREFIX, userId ?? null] as const;
}

function normalizeUserStreamingServicesResponse(
  response: UserStreamingServicesResponse | null | undefined,
): UserStreamingServicesResponse {
  return {
    items: Array.isArray(response?.items) ? response.items : [],
  };
}

export function useUserStreamingServices(options?: { enabled?: boolean }) {
  const { user, isAuthenticated } = useAuth();
  const userId = user?.id ?? null;

  return useQuery({
    queryKey: userStreamingServicesQueryKey(userId),
    queryFn: async ({ signal }) =>
      normalizeUserStreamingServicesResponse(await api.users.streamingServices(signal)),
    enabled: isAuthenticated && Boolean(userId) && (options?.enabled ?? true),
    staleTime: 5 * 60_000,
  });
}

export function useUpdateUserStreamingServices() {
  const { user, getActiveUserId } = useAuth();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (request: UpdateUserStreamingServicesRequest) => {
      const targetUserId = getActiveUserId() ?? user?.id ?? null;
      const updated = normalizeUserStreamingServicesResponse(
        await api.users.updateStreamingServices(request),
      );
      return { updated, targetUserId };
    },
    onSuccess: ({ updated, targetUserId }) => {
      if (!targetUserId || getActiveUserId() !== targetUserId) {
        return;
      }
      const key = userStreamingServicesQueryKey(targetUserId);
      queryClient.setQueryData(key, updated);
      void queryClient.invalidateQueries({ queryKey: key });
      void queryClient.invalidateQueries({ queryKey: ["watchlist"] });
      void queryClient.invalidateQueries({ queryKey: ["calendar", "range"] });
    },
  });
}
