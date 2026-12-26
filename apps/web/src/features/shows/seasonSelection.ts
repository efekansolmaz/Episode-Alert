import type { SeasonDto } from "@episodealert/shared-types";

/**
 * Selects the default season tab when opening a show detail page:
 * 1. Empty seasons -> `undefined`
 * 2. Regular seasons (`seasonNumber > 0`) exist:
 *    - First regular season with known episodes (`episodeCount > 0`) and unwatched episodes (`watchedCount < episodeCount`)
 *    - Else if at least one regular season has known episodes (all completed) -> latest regular season
 *    - Else (all regular seasons have `episodeCount <= 0` / missing metadata) -> first regular season
 * 3. Specials-only show (`seasonNumber === 0` only) -> first specials entry
 */
export function selectInitialSeason(seasons: ReadonlyArray<SeasonDto>): number | undefined {
  if (seasons.length === 0) {
    return undefined;
  }

  const sorted = [...seasons].sort((a, b) => {
    const rankA = a.seasonNumber === 0 ? Number.MAX_SAFE_INTEGER : a.seasonNumber;
    const rankB = b.seasonNumber === 0 ? Number.MAX_SAFE_INTEGER : b.seasonNumber;
    return rankA - rankB;
  });

  const regular = sorted.filter((s) => s.seasonNumber > 0);
  if (regular.length > 0) {
    const firstIncomplete = regular.find(
      (s) => s.episodeCount > 0 && Math.max(0, s.watchedCount ?? 0) < s.episodeCount,
    );
    if (firstIncomplete) {
      return firstIncomplete.seasonNumber;
    }
    const anyHasEpisodes = regular.some((s) => s.episodeCount > 0);
    return anyHasEpisodes ? regular[regular.length - 1].seasonNumber : regular[0].seasonNumber;
  }

  return sorted[0].seasonNumber;
}
