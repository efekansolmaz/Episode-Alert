using System.Collections.Concurrent;
using System.Threading.Channels;
using EpisodeAlert.Application.Abstractions;

namespace EpisodeAlert.Application.Features;

/// <summary>
/// Bounded in-process queue with in-flight deduplication and an O(1) bounded recent-success cooldown cache
/// so concurrent imports/follows trigger at most one immediate availability sync per show.
/// Failed or cancelled syncs do not record cooldown so they remain eligible for retry.
/// </summary>
public sealed class AvailabilitySyncQueue : IAvailabilitySyncQueue
{
    public const int DefaultCapacity = 512;
    public const int DefaultMaxTrackedEntries = 2048;
    public static readonly TimeSpan DefaultSuccessCooldown = TimeSpan.FromHours(6);

    private readonly record struct CooldownEntry(Guid ShowId, DateTimeOffset ExpiresAt);

    private readonly TimeProvider _clock;
    private readonly Channel<Guid> _channel;
    private readonly ConcurrentDictionary<Guid, byte> _pendingOrActive = new();
    private readonly object _cacheLock = new();
    private readonly Dictionary<Guid, LinkedListNode<CooldownEntry>> _cooldownIndex = new();
    private readonly LinkedList<CooldownEntry> _cooldownOrder = new();

    public AvailabilitySyncQueue(TimeProvider clock)
        : this(clock, DefaultCapacity)
    {
    }

    internal AvailabilitySyncQueue(TimeProvider clock, int capacity)
    {
        _clock = clock;
        var boundedCapacity = Math.Max(1, capacity);
        _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(boundedCapacity)
        {
            // Wait mode makes TryWrite non-blocking and return false when full so callers
            // can clean up _pendingOrActive and log the drop instead of silently leaking it.
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
        });
    }

    public TimeSpan SuccessCooldown { get; set; } = DefaultSuccessCooldown;
    public int MaxTrackedEntries { get; set; } = DefaultMaxTrackedEntries;

    public int PendingCount => _pendingOrActive.Count;

    public int CooldownCacheCount
    {
        get
        {
            lock (_cacheLock)
            {
                return _cooldownIndex.Count;
            }
        }
    }

    public bool IsQueuedOrRecentlySynced(Guid showId)
    {
        if (showId == Guid.Empty) return false;
        return _pendingOrActive.ContainsKey(showId) || IsRecentlySynced(showId);
    }

    public bool TryEnqueue(Guid showId)
    {
        if (showId == Guid.Empty || IsRecentlySynced(showId))
        {
            return false;
        }

        if (!_pendingOrActive.TryAdd(showId, 0))
        {
            return false;
        }

        // Re-check cooldown after claiming _pendingOrActive to close the race window
        // where CompleteShow(recordCooldown: true) finishes between the two checks.
        if (IsRecentlySynced(showId))
        {
            _pendingOrActive.TryRemove(showId, out _);
            return false;
        }

        if (!_channel.Writer.TryWrite(showId))
        {
            _pendingOrActive.TryRemove(showId, out _);
            return false;
        }

        return true;
    }

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) =>
        _channel.Reader.ReadAllAsync(ct);

    public void CompleteShow(Guid showId, bool recordCooldown)
    {
        if (recordCooldown)
        {
            RecordSuccess(showId);
        }
        _pendingOrActive.TryRemove(showId, out _);
    }

    public void CompleteWriter() => _channel.Writer.TryComplete();

    private bool IsRecentlySynced(Guid showId)
    {
        var now = _clock.GetUtcNow();
        lock (_cacheLock)
        {
            if (!_cooldownIndex.TryGetValue(showId, out var node)) return false;
            if (now < node.Value.ExpiresAt) return true;
            _cooldownOrder.Remove(node);
            _cooldownIndex.Remove(showId);
            return false;
        }
    }

    private void RecordSuccess(Guid showId)
    {
        var maxEntries = Math.Max(1, MaxTrackedEntries);
        var now = _clock.GetUtcNow();
        var expiresAt = now.Add(SuccessCooldown);

        lock (_cacheLock)
        {
            if (_cooldownIndex.TryGetValue(showId, out var existing))
            {
                _cooldownOrder.Remove(existing);
                _cooldownIndex.Remove(showId);
            }

            while (_cooldownOrder.First is { } head && now >= head.Value.ExpiresAt)
            {
                _cooldownOrder.RemoveFirst();
                _cooldownIndex.Remove(head.Value.ShowId);
            }

            while (_cooldownIndex.Count >= maxEntries && _cooldownOrder.First is { } oldest)
            {
                _cooldownOrder.RemoveFirst();
                _cooldownIndex.Remove(oldest.Value.ShowId);
            }

            var node = _cooldownOrder.AddLast(new CooldownEntry(showId, expiresAt));
            _cooldownIndex[showId] = node;
        }
    }
}
