using Hangfire.Common;
using Hangfire.Server;
using Hangfire.Storage;

namespace EpisodeAlert.Worker;

/// <summary>
/// Non-blocking distributed execution guard for Hangfire server jobs.
/// When another worker already holds the distributed lock for <see cref="Resource"/>,
/// this filter immediately marks the duplicate invocation as canceled instead of blocking
/// a scarce worker thread waiting for lock release.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class SkipConcurrentExecutionAttribute : JobFilterAttribute, IServerFilter
{
    private const string LockItemKey = "EpisodeAlert:DistributedLock";

    public SkipConcurrentExecutionAttribute(string resource, int acquireTimeoutSeconds = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resource);
        Resource = resource;
        AcquireTimeoutSeconds = Math.Clamp(acquireTimeoutSeconds, 0, 60);
    }

    public string Resource { get; }

    public int AcquireTimeoutSeconds { get; }

    public void OnPerforming(PerformingContext filterContext)
    {
        ArgumentNullException.ThrowIfNull(filterContext);

        try
        {
            var distributedLock = filterContext.Connection.AcquireDistributedLock(
                Resource,
                TimeSpan.FromSeconds(AcquireTimeoutSeconds));
            filterContext.Items[LockItemKey] = distributedLock;
        }
        catch (DistributedLockTimeoutException)
        {
            filterContext.Canceled = true;
        }
    }

    public void OnPerformed(PerformedContext filterContext)
    {
        ArgumentNullException.ThrowIfNull(filterContext);

        if (!filterContext.Items.TryGetValue(LockItemKey, out var value) || value is not IDisposable distributedLock)
        {
            return;
        }

        filterContext.Items.Remove(LockItemKey);
        distributedLock.Dispose();
    }
}
