export function resolveSafeNotificationUrl(rawUrl: unknown, origin: string): string {
  const baseOrigin = origin.replace(/\/$/, "");
  const fallback = `${baseOrigin}/`;
  if (typeof rawUrl !== "string") {
    return fallback;
  }

  const trimmed = rawUrl.trim();
  if (!trimmed || trimmed.startsWith("//")) {
    return fallback;
  }

  try {
    const base = new URL(fallback);
    const resolved = new URL(trimmed, base);
    if (
      resolved.origin !== base.origin ||
      (resolved.protocol !== "http:" && resolved.protocol !== "https:")
    ) {
      return fallback;
    }
    return resolved.href;
  } catch {
    return fallback;
  }
}
