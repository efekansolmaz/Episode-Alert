using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.Application.Features.Shows;

/// <summary>
/// Coordinates on-demand TMDB season fetches so concurrent requests for the same (show, season)
/// share a single outbound sync, and successfully synchronized empty seasons are cached with a bounded TTL
/// and a strict O(1) size cap while provider failures remain uncached so they can be retried.
/// </summary>
public sealed class TmdbSeasonSyncCoordinator(TimeProvider clock)
{
    public static readonly TimeSpan DefaultEmptySeasonTtl = TimeSpan.FromHours(6);
    public const int DefaultMaxTrackedEmptyEntries = 1024;

    private readonly record struct EmptySeasonEntry((Guid ShowId, int SeasonNumber) Key, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<(Guid ShowId, int SeasonNumber), Lazy<Task>> _inFlight = new();
    private readonly object _cacheLock = new();
    private readonly Dictionary<(Guid ShowId, int SeasonNumber), LinkedListNode<EmptySeasonEntry>> _emptyIndex = new();
    private readonly LinkedList<EmptySeasonEntry> _emptyOrder = new();

    public TimeSpan EmptySeasonTtl { get; set; } = DefaultEmptySeasonTtl;
    public int MaxTrackedEmptyEntries { get; set; } = DefaultMaxTrackedEmptyEntries;

    public int EmptyCacheCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _emptyIndex.Count;
            }
        }
    }

    public bool IsEmptyCached(Guid showId, int seasonNumber)
    {
        var key = (showId, seasonNumber);
        var now = clock.GetUtcNow();
        lock (_cacheLock)
        {
            if (!_emptyIndex.TryGetValue(key, out var node)) return false;
            if (now < node.Value.ExpiresAt) return true;
            _emptyOrder.Remove(node);
            _emptyIndex.Remove(key);
            return false;
        }
    }

    public async Task ExecuteSingleFlightAsync(
        Guid showId,
        int seasonNumber,
        Func<CancellationToken, Task<int>> syncAction,
        CancellationToken ct)
    {
        var key = (showId, seasonNumber);
        if (IsEmptyCached(showId, seasonNumber)) return;

        var lazy = _inFlight.GetOrAdd(key, _ => new Lazy<Task>(() => RunAndTrackAsync(key, syncAction)));
        await lazy.Value.WaitAsync(ct);
    }

    private async Task RunAndTrackAsync((Guid ShowId, int SeasonNumber) key, Func<CancellationToken, Task<int>> syncAction)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var syncedCount = await syncAction(cts.Token);
            if (syncedCount == 0)
            {
                RecordEmptySeason(key);
            }
            else
            {
                RemoveEmptySeason(key);
            }
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private void RecordEmptySeason((Guid ShowId, int SeasonNumber) key)
    {
        var maxEntries = Math.Max(1, MaxTrackedEmptyEntries);
        var now = clock.GetUtcNow();
        var expiresAt = now.Add(EmptySeasonTtl);

        lock (_cacheLock)
        {
            if (_emptyIndex.TryGetValue(key, out var existing))
            {
                _emptyOrder.Remove(existing);
                _emptyIndex.Remove(key);
            }

            // O(1) amortized eviction of expired entries from the head (oldest first).
            while (_emptyOrder.First is { } head && now >= head.Value.ExpiresAt)
            {
                _emptyOrder.RemoveFirst();
                _emptyIndex.Remove(head.Value.Key);
            }

            // O(1) strict cap enforcement: evict oldest entries if at capacity.
            while (_emptyIndex.Count >= maxEntries && _emptyOrder.First is { } oldest)
            {
                _emptyOrder.RemoveFirst();
                _emptyIndex.Remove(oldest.Value.Key);
            }

            var node = _emptyOrder.AddLast(new EmptySeasonEntry(key, expiresAt));
            _emptyIndex[key] = node;
        }
    }

    private void RemoveEmptySeason((Guid ShowId, int SeasonNumber) key)
    {
        lock (_cacheLock)
        {
            if (!_emptyIndex.TryGetValue(key, out var node)) return;
            _emptyOrder.Remove(node);
            _emptyIndex.Remove(key);
        }
    }
}

/// <summary>
/// Executes on-demand TMDB season synchronization inside an independent DI scope so the shared
/// single-flight work never depends on the initiating HTTP request's scoped DbContext lifetime.
/// </summary>
public sealed class TmdbSeasonSyncService(
    TmdbSeasonSyncCoordinator coordinator,
    IServiceScopeFactory scopeFactory)
{
    public Task SyncSeasonAsync(Guid showId, int seasonNumber, CancellationToken ct)
    {
        if (seasonNumber <= 0) return Task.CompletedTask;

        return coordinator.ExecuteSingleFlightAsync(showId, seasonNumber, async syncCt =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var sync = scope.ServiceProvider.GetRequiredService<ShowSyncService>();
            return await sync.SyncTmdbSeasonCoreAsync(showId, seasonNumber, syncCt);
        }, ct);
    }
}
