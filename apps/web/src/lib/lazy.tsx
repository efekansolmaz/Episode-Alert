import * as React from "react";
import { AlertTriangle, RefreshCw } from "lucide-react";
import { Button, Card } from "@/components/ui/primitives";

const RETRY_PREFIX = "ea_chunk_retry:";
const APP_CACHE_PREFIXES = ["workbox-precache", "episodealert-"];
const inMemoryRetriedKeys = new Set<string>();

export interface LazyRetryOptions {
  storage?: Pick<Storage, "getItem" | "setItem" | "removeItem"> | null;
  reload?: () => void;
  clearAppCaches?: () => Promise<void>;
}

function getStorage(override?: Pick<Storage, "getItem" | "setItem" | "removeItem"> | null) {
  if (override !== undefined) return override;
  try {
    return typeof window !== "undefined" ? window.sessionStorage : null;
  } catch {
    return null;
  }
}

function hasRetried(key: string, storage: Pick<Storage, "getItem"> | null): boolean {
  if (inMemoryRetriedKeys.has(key)) return true;
  if (!storage) return false;
  try {
    return storage.getItem(key) === "1";
  } catch {
    return false;
  }
}

function markRetried(key: string, storage: Pick<Storage, "setItem"> | null): void {
  inMemoryRetriedKeys.add(key);
  if (!storage) return;
  try {
    storage.setItem(key, "1");
  } catch {
    // Ignore storage quota or SecurityError in restricted browsing modes.
  }
}

function clearRetried(key: string, storage: Pick<Storage, "removeItem"> | null): void {
  inMemoryRetriedKeys.delete(key);
  if (!storage) return;
  try {
    storage.removeItem(key);
  } catch {
    // Ignore unavailable storage.
  }
}

export async function clearAppOwnedCaches(): Promise<void> {
  if (typeof caches === "undefined") return;
  try {
    const names = await caches.keys();
    await Promise.all(
      names
        .filter((name) => APP_CACHE_PREFIXES.some((prefix) => name.startsWith(prefix)))
        .map((name) => caches.delete(name)),
    );
  } catch {
    // Ignore cache API errors in restricted contexts.
  }
}

export function isChunkLoadError(error: unknown): boolean {
  if (!(error instanceof Error)) return false;
  const msg = `${error.name} ${error.message}`.toLowerCase();
  return (
    msg.includes("chunkloaderror") ||
    msg.includes("loading chunk") ||
    msg.includes("failed to fetch dynamically imported module") ||
    msg.includes("importing a module script failed") ||
    msg.includes("error loading dynamically imported module")
  );
}

/**
 * Wraps React.lazy with single-shot recovery for stale Service Worker / post-deploy chunk errors.
 * Clears only application-owned caches and guards against infinite reload loops even when sessionStorage is unavailable.
 */
export function lazyWithRetry<T extends React.ComponentType<unknown>>(
  factory: () => Promise<{ default: T }>,
  chunkKey: string,
  options?: LazyRetryOptions,
): React.LazyExoticComponent<T> {
  const storageKey = `${RETRY_PREFIX}${chunkKey}`;
  return React.lazy(async () => {
    const storage = getStorage(options?.storage);
    try {
      const mod = await factory();
      clearRetried(storageKey, storage);
      return mod;
    } catch (error) {
      if (isChunkLoadError(error) && !hasRetried(storageKey, storage)) {
        markRetried(storageKey, storage);
        await (options?.clearAppCaches ? options.clearAppCaches() : clearAppOwnedCaches());
        if (options?.reload) {
          options.reload();
        } else if (typeof window !== "undefined") {
          window.location.reload();
        }
        // Keep Suspense fallback mounted while the page reloads.
        return new Promise<{ default: T }>(() => {});
      }
      throw error;
    }
  });
}

export function resetLazyRetryStateForTesting(): void {
  inMemoryRetriedKeys.clear();
}

interface ChunkErrorBoundaryProps {
  children: React.ReactNode;
  onRetry?: () => void;
}

interface ChunkErrorBoundaryState {
  hasError: boolean;
}

export class ChunkErrorBoundary extends React.Component<ChunkErrorBoundaryProps, ChunkErrorBoundaryState> {
  state: ChunkErrorBoundaryState = { hasError: false };

  static getDerivedStateFromError(): ChunkErrorBoundaryState {
    return { hasError: true };
  }

  private handleReload = () => {
    if (this.props.onRetry) {
      this.setState({ hasError: false });
      this.props.onRetry();
      return;
    }
    void clearAppOwnedCaches().finally(() => {
      if (typeof window !== "undefined") {
        window.location.reload();
      }
    });
  };

  render() {
    if (this.state.hasError) {
      return (
        <div className="flex min-h-[60vh] items-center justify-center p-6">
          <Card className="max-w-md p-6 text-center space-y-4" role="alert">
            <AlertTriangle className="mx-auto h-10 w-10 text-amber-800 dark:text-amber-400" />
            <div className="space-y-1">
              <h2 className="text-base font-bold">Page failed to load</h2>
              <p className="text-xs text-[var(--text-muted)]">
                A newer version of EpisodeAlert may be available. Reload to fetch the latest bundle.
              </p>
            </div>
            <Button size="sm" onClick={this.handleReload}>
              <RefreshCw className="h-4 w-4" />
              Reload page
            </Button>
          </Card>
        </div>
      );
    }
    return this.props.children;
  }
}
