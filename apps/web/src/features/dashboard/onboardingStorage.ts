export type OnboardingStorageStatus = "dismissed" | "completed";

// In-memory session fallback when browser storage is restricted or exceeds quota.
const memoryFallbackStatus = new Map<string, OnboardingStorageStatus>();

function getStorageKey(userId: string): string {
  return `ea_onboarding_${userId}`;
}

export function getOnboardingStatus(userId?: string | null): OnboardingStorageStatus | null {
  if (!userId) return null;
  const key = getStorageKey(userId);
  try {
    const raw = localStorage.getItem(key);
    if (raw === "dismissed" || raw === "completed") {
      return raw;
    }
    return memoryFallbackStatus.get(key) ?? null;
  } catch {
    return memoryFallbackStatus.get(key) ?? null;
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

export function resetOnboardingMemoryFallback(): void {
  memoryFallbackStatus.clear();
}
