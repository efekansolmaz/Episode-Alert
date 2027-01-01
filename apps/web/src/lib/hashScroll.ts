export const DEFAULT_HASH_SCROLL_TIMEOUT_MS = 10_000;

function performHashScroll(element: HTMLElement): void {
  if (typeof element.scrollIntoView !== "function") return;
  const prefersReducedMotion =
    typeof window !== "undefined" &&
    typeof window.matchMedia === "function" &&
    window.matchMedia("(prefers-reduced-motion: reduce)").matches;
  element.scrollIntoView({
    behavior: prefersReducedMotion ? "auto" : "smooth",
    block: "start",
  });
}

/**
 * Scrolls to a DOM element by ID immediately when present, or once it mounts asynchronously
 * (e.g., lazy routes or async sections) using a MutationObserver with bounded lifetime and zero fixed sleeps.
 */
export function scrollToHashTarget(targetId: string, options?: { timeoutMs?: number }): () => void {
  if (typeof document === "undefined" || !targetId) {
    return () => {};
  }

  const existing = document.getElementById(targetId);
  if (existing) {
    performHashScroll(existing);
    return () => {};
  }

  const root = document.getElementById("main-content") ?? document.body;
  if (typeof MutationObserver === "undefined" || !root) {
    return () => {};
  }

  let disposed = false;
  let timeoutId: ReturnType<typeof setTimeout> | null = null;

  const cleanup = () => {
    if (disposed) return;
    disposed = true;
    if (timeoutId !== null) {
      clearTimeout(timeoutId);
      timeoutId = null;
    }
    observer.disconnect();
  };

  const observer = new MutationObserver(() => {
    if (disposed) return;
    const target = document.getElementById(targetId);
    if (!target) return;
    cleanup();
    performHashScroll(target);
  });

  observer.observe(root, { childList: true, subtree: true });

  const timeoutMs = options?.timeoutMs ?? DEFAULT_HASH_SCROLL_TIMEOUT_MS;
  timeoutId = setTimeout(cleanup, timeoutMs);

  return cleanup;
}
