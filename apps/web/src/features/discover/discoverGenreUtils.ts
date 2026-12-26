import type { GenreDto, ShowType } from "@episodealert/shared-types";

const ANIME_GENRE_SYNONYMS: Record<string, string> = {
  "science-fiction": "Sci-Fi",
  "science fiction": "Sci-Fi",
  "sci-fi": "Sci-Fi",
  "action & adventure": "Action",
  "sci-fi & fantasy": "Sci-Fi",
};

export function resolveAnimeGenreForDiscover(
  selectedGenreId: string,
  typeTab: "all" | ShowType,
  tvGenres: readonly GenreDto[],
  animeGenres: readonly GenreDto[],
): string | null | undefined {
  if (!selectedGenreId) return undefined;
  if (typeTab === "anime") return selectedGenreId;

  const selected = tvGenres.find((g) => g.id === selectedGenreId);
  const rawLabel = selected?.name ?? selectedGenreId;
  const normalizedFull = rawLabel.trim().toLowerCase();
  const candidates: string[] = [rawLabel.trim()];
  if (ANIME_GENRE_SYNONYMS[normalizedFull]) {
    candidates.push(ANIME_GENRE_SYNONYMS[normalizedFull]);
  }
  for (const part of rawLabel.split(/[&/]/)) {
    const trimmed = part.trim();
    if (!trimmed) continue;
    const mapped = ANIME_GENRE_SYNONYMS[trimmed.toLowerCase()] ?? trimmed;
    candidates.push(mapped);
    candidates.push(trimmed);
  }

  if (animeGenres.length > 0) {
    for (const candidate of candidates) {
      const target = candidate.toLowerCase();
      const match = animeGenres.find((g) => g.id.toLowerCase() === target || g.name.toLowerCase() === target);
      if (match) return match.id;
    }
    return null;
  }

  for (const candidate of candidates) {
    if (candidate && !/^\d+$/.test(candidate)) {
      return candidate;
    }
  }
  return null;
}
