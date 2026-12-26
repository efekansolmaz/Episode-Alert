using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features;

/// <summary>Incremental metadata/episode sync for followed shows.</summary>
public sealed class FollowedShowsSyncService(
    IAppDbContext db,
    ShowSyncService sync,
    TimeProvider clock,
    ILogger<FollowedShowsSyncService> logger,
    IServiceScopeFactory? scopeFactory = null)
{
    public async Task<int> SyncStaleAsync(TimeSpan staleAfter, int max, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - staleAfter;
        var ids = await db.Shows.AsNoTracking()
            .Where(s => s.DataOrigin == DataOrigin.Provider && db.UserShows.Any(us => us.ShowId == s.Id) &&
                        (s.LastSyncedAt == null || s.LastSyncedAt < cutoff))
            .OrderBy(s => s.LastSyncedAt).Select(s => s.Id).Take(max).ToListAsync(ct);
        var succeeded = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (scopeFactory is not null)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var scopedSync = scope.ServiceProvider.GetRequiredService<ShowSyncService>();
                    await scopedSync.SyncShowAsync(id, ct);
                }
                else
                {
                    db.ClearChangeTracker();
                    await sync.SyncShowAsync(id, ct);
                }
                succeeded++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (scopeFactory is null)
                {
                    // Safe fallback when constructed without DI scope factory: loop holds only Guid IDs.
                    db.ClearChangeTracker();
                }
                logger.LogWarning(ex, "Sync failed for show {ShowId}", id);
            }
        }
        return succeeded;
    }
}
