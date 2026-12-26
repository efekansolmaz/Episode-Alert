namespace EpisodeAlert.Application.Abstractions;

/// <summary>
/// Bounded, non-blocking queue used to request immediate background synchronization
/// of TMDB watch-provider availability for newly imported or followed shows.
/// </summary>
public interface IAvailabilitySyncQueue
{
    /// <summary>
    /// Returns true when <paramref name="showId"/> is currently queued, actively syncing,
    /// or inside its recent-success cooldown window.
    /// </summary>
    bool IsQueuedOrRecentlySynced(Guid showId);

    /// <summary>
    /// Attempts to enqueue <paramref name="showId"/> for immediate background synchronization.
    /// Returns false if the ID is invalid, already queued/in-flight, recently synced, or if the queue is full/closed.
    /// </summary>
    bool TryEnqueue(Guid showId);
}
