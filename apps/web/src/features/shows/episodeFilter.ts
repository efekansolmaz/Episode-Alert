import type { EpisodeDto, Language } from "@episodealert/shared-types";
import { formatEpisodeCode } from "@/lib/utils";

export type EpisodeWatchFilter = "all" | "unwatched" | "watched";

export function filterEpisodes(
  episodes: readonly EpisodeDto[],
  query: string,
  watchFilter: EpisodeWatchFilter,
  lang: Language,
): EpisodeDto[] {
  const locale = lang === "tr" ? "tr-TR" : "en-US";
  const normalizedQuery = query.trim().toLocaleLowerCase(locale);

  return episodes.filter((ep) => {
    if (watchFilter === "watched" && !ep.isWatched) {
      return false;
    }
    if (watchFilter === "unwatched" && ep.isWatched) {
      return false;
    }

    if (!normalizedQuery) {
      return true;
    }

    const enCode = formatEpisodeCode(ep.seasonNumber, ep.episodeNumber, "en").toLocaleLowerCase(locale);
    const trCode = formatEpisodeCode(ep.seasonNumber, ep.episodeNumber, "tr").toLocaleLowerCase(locale);
    const epNum = String(ep.episodeNumber);
    const epNumPadded = epNum.padStart(2, "0");
    const name = (ep.name ?? "").toLocaleLowerCase(locale);
    const overview = (ep.overview ?? "").toLocaleLowerCase(locale);

    return (
      name.includes(normalizedQuery) ||
      overview.includes(normalizedQuery) ||
      enCode.includes(normalizedQuery) ||
      trCode.includes(normalizedQuery) ||
      epNum.includes(normalizedQuery) ||
      epNumPadded.includes(normalizedQuery)
    );
  });
}
