using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Application.Providers;

/// <summary>Flows an async-local signal telling HTTP provider caches to bypass cached reads and refresh upstream.</summary>
public static class ProviderCacheControl
{
    private static readonly AsyncLocal<int> BypassDepth = new();

    public static bool ShouldBypassRead => BypassDepth.Value > 0;

    public static IDisposable BypassReads()
    {
        BypassDepth.Value++;
        return new ResetScope();
    }

    private sealed class ResetScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && BypassDepth.Value > 0)
            {
                BypassDepth.Value--;
            }
        }
    }
}

/// <summary>Common capabilities of every content provider adapter.</summary>
public interface IShowProvider
{
    ProviderKind Kind { get; }
    bool IsConfigured { get; }
    Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct);
    Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct);
}

/// <summary>TVmaze: TV metadata, episodes with exact airstamps, regional + web channel schedules.</summary>
public interface ITvMazeProvider : IShowProvider
{
    Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct);
    Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct);
    Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct);
}

/// <summary>TMDB: metadata, artwork, popular/trending, regional watch providers.</summary>
public interface ITmdbProvider : IShowProvider
{
    /// <summary>Maximum number of most-recent seasons fetched eagerly by <see cref="IShowProvider.GetShowDetailsAsync"/>.</summary>
    const int MaxSeasonsPerDetailsSync = 5;

    Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct);
    Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct);
    Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct);
    Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderWatchProvider>>([]);
    Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct);
    Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
        string tmdbId,
        int seasonNumber,
        string? originCountry,
        string? network,
        string? showStatus,
        CancellationToken ct);
    Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderRecommendation>>([]);
}

/// <summary>AniList: anime metadata, popularity/trending and airing schedules.</summary>
public interface IAniListProvider : IShowProvider
{
    Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct);
    IReadOnlyList<ProviderGenre> Genres { get; }
    Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string externalId, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ProviderRecommendation>>([]);
}
