export type OnboardingStorageStatus = "dismissed" | "completed";
type MemoryOnboardingState = OnboardingStorageStatus | "cleared";

// In-memory session fallback when browser storage is restricted, exceeds quota, or partially fails.
const memoryFallbackStatus = new Map<string, MemoryOnboardingState>();

function getStorageKey(userId: string): string {
  return `ea_onboarding_${userId}`;
}

export function getOnboardingStatus(userId?: string | null): OnboardingStorageStatus | null {
  if (!userId) return null;
  const key = getStorageKey(userId);
  const mem = memoryFallbackStatus.get(key);
  if (mem === "cleared") {
    return null;
  }
  try {
    const raw = localStorage.getItem(key);
    if (raw === "dismissed" || raw === "completed") {
      return mem ?? raw;
    }
    return mem ?? null;
  } catch {
    return mem ?? null;
  }
}

export function setOnboardingStatus(
  userId: string | undefined | null,
  status: OnboardingStorageStatus,
): void {
  if (!userId) return;
  const key = getStorageKey(userId);
  try {
    localStorage.setItem(key, status);
    memoryFallbackStatus.delete(key);
  } catch {
    memoryFallbackStatus.set(key, status);
  }
}

export function clearOnboardingStatus(userId: string | undefined | null): void {
  if (!userId) return;
  const key = getStorageKey(userId);
  try {
    localStorage.removeItem(key);
    memoryFallbackStatus.delete(key);
  } catch {
    memoryFallbackStatus.set(key, "cleared");
  }
}

export function resetOnboardingMemoryFallback(): void {
  memoryFallbackStatus.clear();
}
