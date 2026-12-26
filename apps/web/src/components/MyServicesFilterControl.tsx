import { Link } from "react-router";
import { Check, Loader2, Tv } from "lucide-react";
import { Button } from "@/components/ui/primitives";

export interface MyServicesFilterControlProps {
  isActive: boolean;
  savedCount: number;
  isLoading: boolean;
  isError: boolean;
  onRetry: () => void;
  onToggle: () => void;
  toggleLabel: string;
  toggleAriaLabel: string;
  emptyCtaLabel: string;
  emptyCtaAriaLabel: string;
  loadingLabel: string;
  errorLabel: string;
  retryLabel: string;
  testIdPrefix: string;
}

/**
 * Shared accessible toggle control for filtering My Shows and Calendar by saved streaming services.
 * Uses total saved services count (N) and never relies on color alone to communicate active state.
 */
export function MyServicesFilterControl({
  isActive,
  savedCount,
  isLoading,
  isError,
  onRetry,
  onToggle,
  toggleLabel,
  toggleAriaLabel,
  emptyCtaLabel,
  emptyCtaAriaLabel,
  loadingLabel,
  errorLabel,
  retryLabel,
  testIdPrefix,
}: MyServicesFilterControlProps) {
  const activeClass =
    "inline-flex min-h-8 max-w-full items-center gap-1.5 rounded-xl border border-violet-600! bg-violet-600 px-3 py-1.5 text-xs font-semibold text-white transition-colors hover:bg-violet-700 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:border-violet-400! cursor-pointer";
  const inactiveClass =
    "inline-flex min-h-8 max-w-full items-center gap-1.5 rounded-xl border border-violet-700! bg-violet-500/10 px-3 py-1.5 text-xs font-semibold text-violet-800 transition-colors hover:bg-violet-500/20 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:border-violet-400! dark:text-violet-200 cursor-pointer";

  if (isLoading) {
    return (
      <div className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-2">
        {isActive ? (
          <button
            type="button"
            data-testid={`${testIdPrefix}-toggle`}
            aria-pressed="true"
            aria-label={toggleAriaLabel}
            onClick={onToggle}
            className={activeClass}
          >
            <Tv className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            <span className="truncate">{toggleLabel}</span>
            <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          </button>
        ) : (
          <button
            type="button"
            disabled
            aria-busy="true"
            data-testid={`${testIdPrefix}-loading`}
            className="inline-flex min-h-8 max-w-full items-center gap-1.5 rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-1.5 text-xs font-medium text-[var(--text-muted)] opacity-75 cursor-wait"
          >
            <Loader2 className="h-3.5 w-3.5 shrink-0 animate-spin" aria-hidden="true" />
            <span className="truncate">{loadingLabel}</span>
          </button>
        )}
      </div>
    );
  }

  if (isError) {
    return (
      <div className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-2">
        {isActive && (
          <button
            type="button"
            data-testid={`${testIdPrefix}-toggle`}
            aria-pressed="true"
            aria-label={toggleAriaLabel}
            onClick={onToggle}
            className={activeClass}
          >
            <Tv className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
            <span className="truncate">{toggleLabel}</span>
            <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
          </button>
        )}
        <div
          role="alert"
          data-testid={`${testIdPrefix}-error`}
          className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-2 rounded-xl border border-red-500/40 bg-red-500/10 px-2.5 py-1 text-xs text-red-800 dark:text-red-200"
        >
          <span>{errorLabel}</span>
          <Button type="button" variant="secondary" size="sm" onClick={onRetry} className="h-7 px-2 text-xs">
            {retryLabel}
          </Button>
        </div>
      </div>
    );
  }

  if (savedCount === 0 && !isActive) {
    return (
      <Link
        to="/settings#streaming-services"
        data-testid={`${testIdPrefix}-empty-cta`}
        aria-label={emptyCtaAriaLabel}
        className="inline-flex min-h-8 max-w-full items-center gap-1.5 rounded-xl border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-1.5 text-xs font-medium text-violet-700 transition-colors hover:border-violet-500/50 hover:bg-[var(--bg-surface-hover)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:text-violet-300"
      >
        <Tv className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
        <span className="truncate">{emptyCtaLabel}</span>
      </Link>
    );
  }

  return (
    <button
      type="button"
      data-testid={`${testIdPrefix}-toggle`}
      aria-pressed={isActive}
      aria-label={toggleAriaLabel}
      onClick={onToggle}
      className={isActive ? activeClass : inactiveClass}
    >
      <Tv className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
      <span className="truncate">{toggleLabel}</span>
      {isActive && <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />}
    </button>
  );
}
