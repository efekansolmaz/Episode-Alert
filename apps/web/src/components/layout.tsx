import { Link, NavLink, Outlet } from "react-router";
import { useTranslation } from "react-i18next";
import { useQuery } from "@tanstack/react-query";
import { BarChart3, Bell, Bookmark, Calendar, Compass, Home, LogOut, Radio, Settings } from "lucide-react";
import { useAuth } from "@/lib/auth";
import { api, cn } from "@/lib/utils";
import { Button } from "@/components/ui/primitives";

export function AppShell() {
  const { t } = useTranslation("common");
  const { user, primaryCountry, logout, isAuthenticated, isSigningOut } = useAuth();

  const unreadQuery = useQuery({
    queryKey: ["unread-count"],
    queryFn: () => api.notifications.unreadCount(),
    enabled: isAuthenticated,
    refetchInterval: 60_000,
  });

  const unreadCount = unreadQuery.data?.count ?? 0;

  const navItems = [
    { to: "/", label: t("nav.home"), icon: Home, end: true },
    { to: "/discover", label: t("nav.discover"), icon: Compass },
    { to: "/my-shows", label: t("nav.myShows"), icon: Bookmark },
    { to: "/calendar", label: t("nav.calendar"), icon: Calendar },
    { to: "/stats", label: t("nav.stats"), icon: BarChart3 },
    { to: "/notifications", label: t("nav.notifications"), icon: Bell, badge: unreadCount },
    { to: "/settings", label: t("nav.settings"), icon: Settings },
  ];

  const mobileBottomNavItems = [
    { to: "/", label: t("nav.home"), icon: Home, end: true },
    { to: "/discover", label: t("nav.discover"), icon: Compass },
    { to: "/my-shows", label: t("nav.myShows"), icon: Bookmark },
    { to: "/calendar", label: t("nav.calendar"), icon: Calendar },
    { to: "/notifications", label: t("nav.notifications"), icon: Bell, badge: unreadCount },
  ];

  return (
    <div className="flex min-h-screen flex-col md:flex-row bg-[var(--bg-primary)] text-[var(--text-main)]">
      <a
        href="#main-content"
        className="sr-only focus:not-sr-only focus:fixed focus:top-3 focus:left-3 focus:z-50 focus:rounded-lg focus:bg-violet-600 focus:px-4 focus:py-2 focus:text-sm focus:font-semibold focus:text-white focus:shadow-lg focus:outline-none focus:ring-2 focus:ring-violet-300"
      >
        {t("a11y.skipToContent")}
      </a>

      {/* Desktop sidebar */}
      <aside className="hidden md:flex md:w-64 md:shrink-0 md:flex-col border-r border-[var(--border-subtle)] bg-[var(--bg-secondary)]">
        <div className="flex h-16 items-center gap-2.5 px-6 border-b border-[var(--border-subtle)]">
          <div className="flex h-9 w-9 items-center justify-center rounded-xl bg-gradient-to-br from-violet-600 to-cyan-500 text-white shadow">
            <Radio className="h-5 w-5" aria-hidden="true" />
          </div>
          <div>
            <span className="text-base font-bold tracking-tight">{t("appName")}</span>
            <span className="ml-2 rounded-md bg-violet-500/15 px-1.5 py-0.5 text-[10px] font-semibold text-violet-700 dark:text-violet-300">
              {primaryCountry}
            </span>
          </div>
        </div>

        <nav className="flex-1 space-y-1 p-3" aria-label={t("a11y.mainNavigation")}>
          {navItems.map((item) => {
            const Icon = item.icon;
            return (
              <NavLink
                key={item.to}
                to={item.to}
                end={item.end}
                className={({ isActive }) =>
                  cn(
                    "flex items-center justify-between rounded-xl px-3.5 py-2.5 text-sm font-medium transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500",
                    isActive
                      ? "bg-violet-600/20 text-violet-700 dark:text-violet-300 border border-violet-500/30"
                      : "text-[var(--text-muted)] hover:bg-[var(--bg-surface)] hover:text-[var(--text-main)]",
                  )
                }
              >
                <span className="flex items-center gap-3">
                  <Icon className="h-4 w-4" aria-hidden="true" />
                  <span>{item.label}</span>
                </span>
                {item.badge ? (
                  <span
                    data-testid="unread-badge"
                    className="rounded-full bg-violet-600 px-2 py-0.5 text-xs font-semibold text-white"
                  >
                    <span aria-hidden="true">{item.badge}</span>
                    <span className="sr-only">{t("a11y.unreadCount", { count: item.badge })}</span>
                  </span>
                ) : null}
              </NavLink>
            );
          })}
        </nav>

        {user && (
          <div className="border-t border-[var(--border-subtle)] p-4">
            <div className="flex items-center justify-between gap-2">
              <div className="min-w-0">
                <p className="truncate text-sm font-semibold">{user.displayName}</p>
                <p className="truncate text-xs text-[var(--text-muted)]">{user.email}</p>
              </div>
              <Button
                variant="ghost"
                size="icon"
                disabled={isSigningOut}
                title={t("nav.signOut")}
                aria-label={t("nav.signOut")}
                onClick={() => void logout()}
              >
                <LogOut className="h-4 w-4" aria-hidden="true" />
              </Button>
            </div>
          </div>
        )}
      </aside>

      {/* Mobile top header */}
      <header className="flex h-14 items-center justify-between border-b border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-4 md:hidden">
        <Link
          to="/"
          className="flex items-center gap-2 rounded-lg focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
        >
          <div className="flex h-8 w-8 items-center justify-center rounded-lg bg-gradient-to-br from-violet-600 to-cyan-500 text-white">
            <Radio className="h-4 w-4" aria-hidden="true" />
          </div>
          <span className="text-sm font-bold">{t("appName")}</span>
        </Link>
        <div className="flex items-center gap-2">
          <span className="rounded-md bg-violet-500/15 px-2 py-0.5 text-xs font-semibold text-violet-700 dark:text-violet-300">
            {primaryCountry}
          </span>
          <Link
            to="/stats"
            className="inline-flex h-10 w-10 items-center justify-center rounded-lg text-[var(--text-muted)] hover:bg-[var(--bg-surface)] hover:text-[var(--text-main)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
            aria-label={t("nav.stats")}
          >
            <BarChart3 className="h-5 w-5" aria-hidden="true" />
          </Link>
          <Link
            to="/settings"
            className="inline-flex h-10 w-10 items-center justify-center rounded-lg text-[var(--text-muted)] hover:bg-[var(--bg-surface)] hover:text-[var(--text-main)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500"
            aria-label={t("nav.settings")}
          >
            <Settings className="h-5 w-5" aria-hidden="true" />
          </Link>
        </div>
      </header>

      {/* Main content */}
      <div className="flex flex-1 flex-col min-w-0">
        <main
          id="main-content"
          tabIndex={-1}
          className="flex-1 px-4 py-6 sm:px-6 lg:px-8 max-w-7xl w-full mx-auto pb-[calc(6rem+env(safe-area-inset-bottom))] md:pb-10 focus:outline-none"
        >
          <Outlet />
        </main>

        <footer className="border-t border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-4 py-5 text-xs text-[var(--text-muted)] pb-[calc(5rem+env(safe-area-inset-bottom))] md:pb-5">
          <div className="mx-auto max-w-7xl space-y-1">
            <p>
              {t("footer.tmdb")} {t("footer.justWatch")}
            </p>
            <p>
              {t("footer.tvmaze")} {t("footer.anilist")}
            </p>
            <p>{t("footer.license")}</p>
          </div>
        </footer>
      </div>

      {/* Mobile bottom nav */}
      <nav
        aria-label={t("a11y.mobileNavigation")}
        className="fixed inset-x-0 bottom-0 z-40 flex min-h-16 items-center justify-around border-t border-[var(--border-subtle)] bg-[var(--bg-secondary)]/95 pt-1 pb-[max(0.5rem,env(safe-area-inset-bottom))] backdrop-blur md:hidden"
      >
        {mobileBottomNavItems.map((item) => {
          const Icon = item.icon;
          return (
            <NavLink
              key={item.to}
              to={item.to}
              end={item.end}
              className={({ isActive }) =>
                cn(
                  "relative flex flex-col items-center justify-center gap-0.5 rounded-lg px-2 py-1 text-[11px] font-medium focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500",
                  isActive ? "text-violet-700 dark:text-violet-400" : "text-[var(--text-muted)]",
                )
              }
            >
              <Icon className="h-4 w-4" aria-hidden="true" />
              <span>{item.label}</span>
              {item.badge ? (
                <span className="absolute top-0.5 right-1 rounded-full bg-violet-600 px-1.5 text-[10px] font-bold text-white">
                  <span aria-hidden="true">{item.badge}</span>
                  <span className="sr-only">{t("a11y.unreadCount", { count: item.badge })}</span>
                </span>
              ) : null}
            </NavLink>
          );
        })}
      </nav>
    </div>
  );
}
