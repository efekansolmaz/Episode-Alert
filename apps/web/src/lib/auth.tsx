import * as React from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import type {
  AuthResponse,
  Language,
  LoginRequest,
  PreferencesDto,
  RegisterRequest,
  UserDto,
  UserProfileDto,
} from "@episodealert/shared-types";
import { toast } from "sonner";
import { api, applyTheme, detectBrowserTimeZone } from "@/lib/utils";
import i18n, { setAppLanguage } from "@/lib/i18n";

type BootstrapPhase = "deferred" | "loading" | "ready";

interface AuthContextValue {
  user: UserDto | null;
  profile: UserProfileDto | null;
  preferences: PreferencesDto;
  primaryCountry: string;
  isLoading: boolean;
  isBootstrapDeferred: boolean;
  isAuthenticated: boolean;
  isSigningOut: boolean;
  login: (req: LoginRequest) => Promise<AuthResponse>;
  register: (req: RegisterRequest) => Promise<AuthResponse>;
  logout: () => Promise<void>;
  refreshProfile: () => Promise<void>;
  ensureAuthBootstrapped: () => void;
  getActiveUserId: () => string | null;
}

const defaultPreferences: PreferencesDto = {
  language: "en",
  timeZone: detectBrowserTimeZone(),
  defaultCountryCode: "US",
  theme: "dark",
  quietHoursEnabled: false,
  quietHoursStart: "22:00",
  quietHoursEnd: "08:00",
};

const AUTH_SCOPED_QUERY_PREFIXES = [
  ["me"],
  ["auth"],
  ["unread-count"],
  ["watchlist"],
  ["progress"],
  ["notifications"],
  ["users"],
  ["calendar"],
  ["shows"],
] as const;

const PASSWORD_RESET_PATH_PATTERN = /^\/+reset-password(?:\/|\?|$)/i;
const ANONYMOUS_TOKEN_ACTION_PATH_PATTERN = /^\/+(?:reset-password|verify-email|unsubscribe)(?:\/|\?|$)/i;

export function isPasswordResetPath(pathname: string): boolean {
  return PASSWORD_RESET_PATH_PATTERN.test(pathname);
}

export function isAnonymousTokenActionPath(pathname: string): boolean {
  return ANONYMOUS_TOKEN_ACTION_PATH_PATTERN.test(pathname);
}

function shouldSkipAuthBootstrap(): boolean {
  if (typeof window === "undefined") {
    return false;
  }
  return isAnonymousTokenActionPath(window.location.pathname);
}

const AuthContext = React.createContext<AuthContextValue | undefined>(undefined);

export function AuthProvider({ children }: { children: React.ReactNode }) {
  const queryClient = useQueryClient();
  const [user, setUser] = React.useState<UserDto | null>(null);
  const [bootstrapPhase, setBootstrapPhase] = React.useState<BootstrapPhase>(() =>
    shouldSkipAuthBootstrap() ? "deferred" : "loading",
  );
  const [isSigningOut, setIsSigningOut] = React.useState(false);
  const bootstrapPhaseRef = React.useRef<BootstrapPhase>(bootstrapPhase);
  const inFlightBootstrapRef = React.useRef(false);
  const isMountedRef = React.useRef(true);
  const isSigningOutRef = React.useRef(false);
  const isAuthenticatedRef = React.useRef(false);
  const currentUserIdRef = React.useRef<string | null>(null);
  const prevUserIdRef = React.useRef<string | null>(null);

  const purgeAuthScopedCaches = React.useCallback(
    (preserveUserId: string | null) => {
      if (preserveUserId === null) {
        for (const queryKey of AUTH_SCOPED_QUERY_PREFIXES) {
          void queryClient.cancelQueries({ queryKey: [...queryKey] });
          queryClient.removeQueries({ queryKey: [...queryKey] });
        }
        return;
      }

      for (const queryKey of AUTH_SCOPED_QUERY_PREFIXES) {
        if (queryKey[0] === "me") {
          const predicate = (q: { state: { data?: unknown } }) => {
            const data = q.state.data as { id?: string } | undefined;
            return data?.id !== preserveUserId;
          };
          void queryClient.cancelQueries({ queryKey: ["me"], predicate });
          queryClient.removeQueries({ queryKey: ["me"], predicate });
          continue;
        }
        if (queryKey[0] === "users") {
          const predicate = (q: { queryKey: readonly unknown[] }) =>
            !(
              q.queryKey[0] === "users" &&
              (q.queryKey[1] === "recommendations" || q.queryKey[1] === "streaming-services") &&
              q.queryKey[2] === preserveUserId
            );
          void queryClient.cancelQueries({ queryKey: [...queryKey], predicate });
          queryClient.removeQueries({ queryKey: [...queryKey], predicate });
          continue;
        }
        void queryClient.cancelQueries({ queryKey: [...queryKey] });
        queryClient.removeQueries({ queryKey: [...queryKey] });
      }
    },
    [queryClient],
  );

  const updateUser = React.useCallback((nextUser: UserDto | null) => {
    currentUserIdRef.current = nextUser?.id ?? null;
    isAuthenticatedRef.current = Boolean(nextUser);
    setUser(nextUser);
  }, []);

  const getActiveUserId = React.useCallback(() => currentUserIdRef.current, []);

  React.useEffect(() => {
    return api.subscribeSessionChange((session) => {
      if (session) {
        updateUser(session.user);
        return;
      }
      if (!isAuthenticatedRef.current) {
        return;
      }
      updateUser(null);
    });
  }, [updateUser]);

  const runBootstrap = React.useCallback(() => {
    if (bootstrapPhaseRef.current === "ready" || inFlightBootstrapRef.current) {
      return;
    }

    inFlightBootstrapRef.current = true;
    bootstrapPhaseRef.current = "loading";
    if (isMountedRef.current) {
      setBootstrapPhase("loading");
    }

    const finish = () => {
      inFlightBootstrapRef.current = false;
      bootstrapPhaseRef.current = "ready";
      if (isMountedRef.current) {
        setBootstrapPhase("ready");
      }
    };

    // If an access token was already injected in memory (e.g. during unit tests), load profile directly.
    if (api.getAccessToken()) {
      api.users
        .me()
        .then((me) => {
          if (!isMountedRef.current) return;
          updateUser({ id: me.id, email: me.email, displayName: me.displayName, createdAt: me.createdAt });
          queryClient.setQueryData(["me"], me);
        })
        .catch(() => {
          if (isMountedRef.current) updateUser(null);
        })
        .finally(finish);
      return;
    }

    api.auth
      .refresh()
      .then((session) => {
        if (!isMountedRef.current) return;
        updateUser(session?.user ?? null);
      })
      .catch(() => {
        if (isMountedRef.current) updateUser(null);
      })
      .finally(finish);
  }, [queryClient, updateUser]);

  const ensureAuthBootstrapped = React.useCallback(() => {
    if (bootstrapPhaseRef.current !== "deferred") {
      return;
    }
    if (isAuthenticatedRef.current) {
      bootstrapPhaseRef.current = "ready";
      if (isMountedRef.current) {
        setBootstrapPhase("ready");
      }
      return;
    }
    if (shouldSkipAuthBootstrap()) {
      return;
    }
    runBootstrap();
  }, [runBootstrap]);

  React.useEffect(() => {
    isMountedRef.current = true;
    // Defer auth bootstrap on anonymous token-action routes so no request fires before the URL is scrubbed.
    if (shouldSkipAuthBootstrap()) {
      if (bootstrapPhaseRef.current === "loading") {
        bootstrapPhaseRef.current = "deferred";
        setBootstrapPhase("deferred");
      }
    } else if (bootstrapPhaseRef.current === "loading") {
      runBootstrap();
    }

    return () => {
      isMountedRef.current = false;
    };
  }, [runBootstrap]);

  const profileQuery = useQuery({
    queryKey: ["me"],
    queryFn: () => api.users.me(),
    enabled: Boolean(user),
    staleTime: 60_000,
  });

  const activeUserId = user?.id ?? null;
  React.useEffect(() => {
    if (prevUserIdRef.current !== null && prevUserIdRef.current !== activeUserId) {
      purgeAuthScopedCaches(activeUserId);
    }
    prevUserIdRef.current = activeUserId;
  }, [activeUserId, purgeAuthScopedCaches]);

  React.useEffect(() => {
    if (profileQuery.data) {
      const prefs = profileQuery.data.preferences;
      applyTheme(prefs.theme);
      setAppLanguage(prefs.language as Language);
    }
  }, [profileQuery.data]);

  const activeTheme = profileQuery.data?.preferences.theme ?? defaultPreferences.theme;
  React.useEffect(() => {
    if (
      activeTheme !== "system" ||
      typeof window === "undefined" ||
      typeof window.matchMedia !== "function"
    ) {
      return;
    }
    const mq = window.matchMedia("(prefers-color-scheme: dark)");
    const onChange = () => applyTheme("system");
    if (typeof mq.addEventListener === "function") {
      mq.addEventListener("change", onChange);
      return () => mq.removeEventListener("change", onChange);
    }
    mq.addListener(onChange);
    return () => mq.removeListener(onChange);
  }, [activeTheme]);

  const login = React.useCallback(
    async (req: LoginRequest) => {
      const session = await api.auth.login(req);
      bootstrapPhaseRef.current = "ready";
      setBootstrapPhase("ready");
      updateUser(session.user);
      await queryClient.invalidateQueries({ queryKey: ["me"] });
      return session;
    },
    [queryClient, updateUser],
  );

  const register = React.useCallback(
    async (req: RegisterRequest) => {
      const session = await api.auth.register(req);
      bootstrapPhaseRef.current = "ready";
      setBootstrapPhase("ready");
      updateUser(session.user);
      await queryClient.invalidateQueries({ queryKey: ["me"] });
      return session;
    },
    [queryClient, updateUser],
  );

  const logout = React.useCallback(async () => {
    if (isSigningOutRef.current) return;
    isSigningOutRef.current = true;
    setIsSigningOut(true);
    try {
      await api.auth.logout();
    } catch {
      toast.warning(i18n.t("common:states.signOutOfflineNotice"));
    } finally {
      updateUser(null);
      isSigningOutRef.current = false;
      setIsSigningOut(false);
    }
  }, [updateUser]);

  const refreshProfile = React.useCallback(async () => {
    await queryClient.invalidateQueries({ queryKey: ["me"] });
  }, [queryClient]);

  const profile = profileQuery.data && user && profileQuery.data.id === user.id ? profileQuery.data : null;
  const preferences = profile?.preferences ?? defaultPreferences;
  const primaryCountry =
    profile?.regions.find((r) => r.isPrimary)?.countryCode ?? preferences.defaultCountryCode ?? "US";

  const value = React.useMemo<AuthContextValue>(
    () => ({
      user: profile
        ? {
            id: profile.id,
            email: profile.email,
            displayName: profile.displayName,
            createdAt: profile.createdAt,
          }
        : user,
      profile,
      preferences,
      primaryCountry,
      isLoading: bootstrapPhase === "loading" || (Boolean(user) && profileQuery.isLoading),
      isBootstrapDeferred: bootstrapPhase === "deferred",
      isAuthenticated: Boolean(user),
      isSigningOut,
      login,
      register,
      logout,
      refreshProfile,
      ensureAuthBootstrapped,
      getActiveUserId,
    }),
    [
      bootstrapPhase,
      ensureAuthBootstrapped,
      getActiveUserId,
      isSigningOut,
      login,
      logout,
      preferences,
      primaryCountry,
      profile,
      profileQuery.isLoading,
      refreshProfile,
      register,
      user,
    ],
  );

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useOptionalAuth(): AuthContextValue | undefined {
  return React.useContext(AuthContext);
}

export function useAuth(): AuthContextValue {
  const ctx = React.useContext(AuthContext);
  if (!ctx) throw new Error("useAuth must be used within AuthProvider");
  return ctx;
}
