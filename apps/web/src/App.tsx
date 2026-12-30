import * as React from "react";
import { BrowserRouter, Navigate, Route, Routes, useLocation } from "react-router";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { Loader2 } from "lucide-react";
import { Toaster } from "sonner";
import { AuthProvider, isAnonymousTokenActionPath, useAuth, useOptionalAuth } from "@/lib/auth";
import { ChunkErrorBoundary, lazyWithRetry } from "@/lib/lazy";
import { AppShell } from "@/components/layout";

const LoginPage = lazyWithRetry(
  () => import("@/features/auth/AuthPages").then((m) => ({ default: m.LoginPage })),
  "auth-login",
);
const RegisterPage = lazyWithRetry(
  () => import("@/features/auth/AuthPages").then((m) => ({ default: m.RegisterPage })),
  "auth-register",
);
const ForgotPasswordPage = lazyWithRetry(
  () => import("@/features/auth/AuthPages").then((m) => ({ default: m.ForgotPasswordPage })),
  "auth-forgot",
);
const ResetPasswordPage = lazyWithRetry(
  () => import("@/features/auth/AuthPages").then((m) => ({ default: m.ResetPasswordPage })),
  "auth-reset",
);
const VerifyEmailPage = lazyWithRetry(
  () => import("@/features/auth/EmailActionPages").then((m) => ({ default: m.VerifyEmailPage })),
  "email-verify",
);
const UnsubscribeEmailPage = lazyWithRetry(
  () => import("@/features/auth/EmailActionPages").then((m) => ({ default: m.UnsubscribeEmailPage })),
  "email-unsubscribe",
);
const LandingPage = lazyWithRetry(
  () => import("@/features/dashboard/DashboardPages").then((m) => ({ default: m.LandingPage })),
  "landing",
);
const DashboardPage = lazyWithRetry(
  () => import("@/features/dashboard/DashboardPages").then((m) => ({ default: m.DashboardPage })),
  "dashboard",
);
const DiscoverPage = lazyWithRetry(
  () => import("@/features/discover/DiscoverPage").then((m) => ({ default: m.DiscoverPage })),
  "discover",
);
const ShowDetailPage = lazyWithRetry(
  () => import("@/features/shows/ShowDetailPage").then((m) => ({ default: m.ShowDetailPage })),
  "show-detail",
);
const MyShowsPage = lazyWithRetry(
  () => import("@/features/shows/MyShowsPage").then((m) => ({ default: m.MyShowsPage })),
  "my-shows",
);
const CalendarPage = lazyWithRetry(
  () => import("@/features/calendar/CalendarPage").then((m) => ({ default: m.CalendarPage })),
  "calendar",
);
const NotificationsPage = lazyWithRetry(
  () => import("@/features/notifications/NotificationsPage").then((m) => ({ default: m.NotificationsPage })),
  "notifications",
);
const SettingsPage = lazyWithRetry(
  () => import("@/features/settings/SettingsPage").then((m) => ({ default: m.SettingsPage })),
  "settings",
);
const StatsPage = lazyWithRetry(
  () => import("@/features/stats/StatsPage").then((m) => ({ default: m.StatsPage })),
  "stats",
);

function PageLoader() {
  return (
    <div className="flex min-h-[50vh] items-center justify-center bg-[var(--bg-primary)]">
      <Loader2 className="h-8 w-8 animate-spin text-violet-700 dark:text-violet-400" />
    </div>
  );
}

function DeferredAuthBootstrap() {
  const location = useLocation();
  const auth = useOptionalAuth();
  const ensureAuthBootstrapped = auth?.ensureAuthBootstrapped;
  const isBootstrapDeferred = auth?.isBootstrapDeferred ?? false;

  React.useEffect(() => {
    if (!isBootstrapDeferred || !ensureAuthBootstrapped) {
      return;
    }
    if (isAnonymousTokenActionPath(location.pathname)) {
      return;
    }
    if (typeof window !== "undefined" && isAnonymousTokenActionPath(window.location.pathname)) {
      return;
    }
    ensureAuthBootstrapped();
  }, [ensureAuthBootstrapped, isBootstrapDeferred, location.pathname]);

  return null;
}

function ProtectedLayout() {
  const { isAuthenticated, isLoading, isBootstrapDeferred } = useAuth();
  if (isLoading || isBootstrapDeferred) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-[var(--bg-primary)]">
        <Loader2 className="h-8 w-8 animate-spin text-violet-700 dark:text-violet-400" />
      </div>
    );
  }
  if (!isAuthenticated) {
    return <Navigate to="/login" replace />;
  }
  return <AppShell />;
}

function HomeOrLanding() {
  const { isAuthenticated, isLoading, isBootstrapDeferred } = useAuth();
  if (isLoading || isBootstrapDeferred) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-[var(--bg-primary)]">
        <Loader2 className="h-8 w-8 animate-spin text-violet-700 dark:text-violet-400" />
      </div>
    );
  }
  if (!isAuthenticated) {
    return <LandingPage />;
  }
  return <AppShell />;
}

export function AppRoutes() {
  return (
    <ChunkErrorBoundary>
      <DeferredAuthBootstrap />
      <React.Suspense fallback={<PageLoader />}>
        <Routes>
          <Route path="/login" element={<LoginPage />} />
          <Route path="/register" element={<RegisterPage />} />
          <Route path="/forgot-password" element={<ForgotPasswordPage />} />
          <Route path="/reset-password" element={<ResetPasswordPage />} />
          <Route path="/verify-email" element={<VerifyEmailPage />} />
          <Route path="/unsubscribe" element={<UnsubscribeEmailPage />} />

          <Route element={<HomeOrLanding />}>
            <Route index element={<DashboardPage />} />
          </Route>

          <Route element={<ProtectedLayout />}>
            <Route path="/discover" element={<DiscoverPage />} />
            <Route path="/shows/:id" element={<ShowDetailPage />} />
            <Route path="/my-shows" element={<MyShowsPage />} />
            <Route path="/calendar" element={<CalendarPage />} />
            <Route path="/stats" element={<StatsPage />} />
            <Route path="/notifications" element={<NotificationsPage />} />
            <Route path="/settings" element={<SettingsPage />} />
          </Route>

          <Route path="*" element={<Navigate to="/" replace />} />
        </Routes>
      </React.Suspense>
    </ChunkErrorBoundary>
  );
}

const defaultQueryClient = new QueryClient({
  defaultOptions: {
    queries: {
      retry: 1,
      refetchOnWindowFocus: false,
    },
  },
});

export function App({ queryClient = defaultQueryClient }: { queryClient?: QueryClient }) {
  return (
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <BrowserRouter>
          <AppRoutes />
        </BrowserRouter>
        <Toaster position="bottom-right" richColors closeButton />
      </AuthProvider>
    </QueryClientProvider>
  );
}
