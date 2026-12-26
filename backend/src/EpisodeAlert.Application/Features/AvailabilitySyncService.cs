using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features;

public enum AvailabilitySyncOutcome
{
    Ineligible = 0,
    SyncedWithProviders = 1,
    SyncedEmpty = 2,
}

public sealed record AvailabilitySyncResult(AvailabilitySyncOutcome Outcome, int RowCount);

/// <summary>Regional streaming availability (TMDB watch providers). Kept separate from release schedules.</summary>
public sealed class AvailabilitySyncService(
    IAppDbContext db,
    ProviderRegistry providers,
    TimeProvider clock,
    ILogger<AvailabilitySyncService> logger,
    IServiceScopeFactory? scopeFactory = null)
{
    public static readonly TimeSpan FreshnessWindow = TimeSpan.FromHours(20);
    internal const string AvailabilityLockScope = "availability_sync";

    public async Task<int> SyncFollowedAsync(CancellationToken ct)
    {
        if (!providers.Tmdb.IsConfigured) return 0;
        var cutoff = clock.GetUtcNow().Add(-FreshnessWindow);
        var showIds = await db.UserShows
            .Select(us => us.ShowId)
            .Distinct()
            .Where(id => db.Shows.Any(s => s.Id == id && s.DataOrigin != DataOrigin.DevSeed))
            .Where(id => db.ShowExternalIds.Any(e => e.ShowId == id && e.Provider == ProviderKind.Tmdb))
            .Where(id => !db.PlatformAvailability.Any(a => a.ShowId == id && a.LastCheckedAt > cutoff))
            .OrderBy(id => db.PlatformAvailability.Where(a => a.ShowId == id).Max(a => (DateTimeOffset?)a.LastCheckedAt) ?? DateTimeOffset.MinValue)
            .ThenBy(id => id)
            .Take(500)
            .ToListAsync(ct);

        var count = 0;
        foreach (var id in showIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (scopeFactory is not null)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var scoped = scope.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
                    count += await scoped.SyncShowAsync(id, ct);
                }
                else
                {
                    db.ClearChangeTracker();
                    count += await SyncShowAsync(id, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ProviderUnavailableException ex)
            {
                if (scopeFactory is null) db.ClearChangeTracker();
                logger.LogWarning(ex, "Availability sync failed for {ShowId}", id);
            }
            catch (Exception ex)
            {
                if (scopeFactory is null) db.ClearChangeTracker();
                logger.LogError(ex, "Unexpected availability sync failure for {ShowId}", id);
            }
        }
        return count;
    }

    public async Task<int> SyncShowAsync(Guid showId, CancellationToken ct) =>
        (await SyncShowDetailedAsync(showId, ct)).RowCount;

    public async Task<AvailabilitySyncResult> SyncShowDetailedAsync(Guid showId, CancellationToken ct)
    {
        if (!providers.Tmdb.IsConfigured)
        {
            return new AvailabilitySyncResult(AvailabilitySyncOutcome.Ineligible, 0);
        }

        var showInfo = await db.Shows.AsNoTracking()
            .Where(s => s.Id == showId)
            .Select(s => new
            {
                s.DataOrigin,
                TmdbId = s.ExternalIds
                    .Where(e => e.Provider == ProviderKind.Tmdb)
                    .Select(e => e.ExternalId)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);

        if (showInfo is null || showInfo.DataOrigin == DataOrigin.DevSeed || string.IsNullOrWhiteSpace(showInfo.TmdbId))
        {
            return new AvailabilitySyncResult(AvailabilitySyncOutcome.Ineligible, 0);
        }

        // External provider HTTP call executes strictly outside any database transaction or lock so
        // transient failures throw before touching existing PlatformAvailability rows.
        var rawItems = await providers.Tmdb.GetWatchProvidersAsync(showInfo.TmdbId, ct);
        var items = rawItems
            .Where(i => i.TmdbProviderId > 0 &&
                        !string.IsNullOrWhiteSpace(i.ProviderName) &&
                        !string.IsNullOrWhiteSpace(i.CountryCode) &&
                        i.CountryCode.Trim().Length == 2)
            .ToList();

        if (rawItems.Count > 0 && items.Count == 0)
        {
            logger.LogWarning(
                "TMDB returned {RawCount} malformed watch-provider entries for show {ShowId}; preserving existing availability",
                rawItems.Count,
                showId);
            throw new ProviderUnavailableException(ProviderKind.Tmdb, "TMDB returned only malformed watch-provider entries.");
        }

        var now = clock.GetUtcNow();

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.AcquireUserTransactionLockAsync(AvailabilityLockScope, showId, ct);
            var existing = await db.PlatformAvailability.Where(a => a.ShowId == showId).ToListAsync(ct);
            if (items.Count == 0 && existing.Count == 0)
            {
                return new AvailabilitySyncResult(AvailabilitySyncOutcome.SyncedEmpty, 0);
            }

            var platforms = await ResolvePlatformsAsync(items, ct, tx);
            if (existing.Count > 0)
            {
                db.PlatformAvailability.RemoveRange(existing);
                await db.SaveChangesAsync(ct);
            }

            var inserted = StageAvailabilityRows(showId, items, platforms, now);
            if (inserted > 0)
            {
                await db.SaveChangesAsync(ct);
            }

            await tx.CommitAsync(ct);
            return new AvailabilitySyncResult(
                inserted > 0 ? AvailabilitySyncOutcome.SyncedWithProviders : AvailabilitySyncOutcome.SyncedEmpty,
                inserted);
        }
        else
        {
            var existing = await db.PlatformAvailability.Where(a => a.ShowId == showId).ToListAsync(ct);
            if (items.Count == 0 && existing.Count == 0)
            {
                return new AvailabilitySyncResult(AvailabilitySyncOutcome.SyncedEmpty, 0);
            }

            var platforms = await ResolvePlatformsAsync(items, ct, tx: null);
            if (existing.Count > 0)
            {
                db.PlatformAvailability.RemoveRange(existing);
            }

            var inserted = StageAvailabilityRows(showId, items, platforms, now);
            await db.SaveChangesAsync(ct);
            return new AvailabilitySyncResult(
                inserted > 0 ? AvailabilitySyncOutcome.SyncedWithProviders : AvailabilitySyncOutcome.SyncedEmpty,
                inserted);
        }
    }

    private async Task<Dictionary<int, StreamingPlatform>> ResolvePlatformsAsync(
        IReadOnlyList<ProviderAvailability> items,
        CancellationToken ct,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx)
    {
        var distinctProviders = items.GroupBy(i => i.TmdbProviderId).Select(g => g.First()).ToList();
        if (distinctProviders.Count == 0) return new Dictionary<int, StreamingPlatform>();

        var tmdbIds = distinctProviders.Select(p => p.TmdbProviderId).Distinct().ToList();
        var normalizedNames = distinctProviders.Select(p => StreamingPlatform.Normalize(p.ProviderName)).Distinct().ToList();

        var loaded = await db.StreamingPlatforms
            .Where(p => (p.TmdbProviderId != null && tmdbIds.Contains(p.TmdbProviderId.Value))
                        || normalizedNames.Contains(p.NormalizedName))
            .ToListAsync(ct);

        var (resolved, newPlatforms, hasUniqueKeyMutations) = MapOrStagePlatforms(distinctProviders, loaded);
        if (newPlatforms.Count == 0 && !hasUniqueKeyMutations)
        {
            return resolved;
        }

        if (tx is not null)
        {
            var sp = $"sp_avail_platforms_{Guid.NewGuid():N}";
            await tx.CreateSavepointAsync(sp, ct);
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.ReleaseSavepointAsync(sp, ct);
                return resolved;
            }
            catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex))
            {
                await tx.RollbackToSavepointAsync(sp, CancellationToken.None);
                await tx.ReleaseSavepointAsync(sp, CancellationToken.None);
                foreach (var np in newPlatforms)
                {
                    db.Detach(np);
                }
                foreach (var lp in loaded)
                {
                    db.Detach(lp);
                }

                var reloaded = await db.StreamingPlatforms
                    .Where(p => (p.TmdbProviderId != null && tmdbIds.Contains(p.TmdbProviderId.Value))
                                || normalizedNames.Contains(p.NormalizedName))
                    .ToListAsync(ct);
                var (retriedResolved, retriedNew, retriedUniqueKeyMutations) = MapOrStagePlatforms(distinctProviders, reloaded);
                if (retriedNew.Count > 0 || retriedUniqueKeyMutations)
                {
                    await db.SaveChangesAsync(ct);
                }
                return retriedResolved;
            }
        }

        await db.SaveChangesAsync(ct);
        return resolved;
    }

    private (Dictionary<int, StreamingPlatform> Resolved, List<StreamingPlatform> Added, bool HasUniqueKeyMutations) MapOrStagePlatforms(
        IReadOnlyList<ProviderAvailability> distinctProviders,
        IReadOnlyList<StreamingPlatform> existing)
    {
        var byTmdbId = new Dictionary<int, StreamingPlatform>();
        var byNormalized = new Dictionary<string, StreamingPlatform>(StringComparer.Ordinal);
        foreach (var p in existing)
        {
            if (p.TmdbProviderId is { } tid) byTmdbId.TryAdd(tid, p);
            byNormalized.TryAdd(p.NormalizedName, p);
        }

        var resolved = new Dictionary<int, StreamingPlatform>();
        var added = new List<StreamingPlatform>();
        var hasUniqueKeyMutations = false;

        foreach (var first in distinctProviders)
        {
            var normalized = StreamingPlatform.Normalize(first.ProviderName);
            if (!byTmdbId.TryGetValue(first.TmdbProviderId, out var platform) &&
                !byNormalized.TryGetValue(normalized, out platform))
            {
                platform = new StreamingPlatform
                {
                    Name = first.ProviderName,
                    NormalizedName = normalized,
                    TmdbProviderId = first.TmdbProviderId,
                    LogoPath = first.LogoUrl,
                };
                db.StreamingPlatforms.Add(platform);
                added.Add(platform);
                byTmdbId[first.TmdbProviderId] = platform;
                byNormalized[normalized] = platform;
            }
            else
            {
                if (platform.TmdbProviderId is null)
                {
                    platform.TmdbProviderId = first.TmdbProviderId;
                    hasUniqueKeyMutations = true;
                }
                platform.LogoPath = first.LogoUrl ?? platform.LogoPath;
                byTmdbId.TryAdd(first.TmdbProviderId, platform);
                byNormalized.TryAdd(normalized, platform);
            }

            resolved[first.TmdbProviderId] = platform;
        }

        return (resolved, added, hasUniqueKeyMutations);
    }

    private int StageAvailabilityRows(
        Guid showId,
        IReadOnlyList<ProviderAvailability> items,
        IReadOnlyDictionary<int, StreamingPlatform> platforms,
        DateTimeOffset now)
    {
        var seen = new HashSet<(Guid PlatformId, string CountryCode, AvailabilityType Type)>();
        var count = 0;
        foreach (var item in items)
        {
            var platform = platforms[item.TmdbProviderId];
            var country = RegionCodes.Normalize(item.CountryCode);
            if (!seen.Add((platform.Id, country, item.Type))) continue;

            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = showId,
                StreamingPlatformId = platform.Id,
                CountryCode = country,
                AvailabilityType = item.Type,
                LastCheckedAt = now,
            });
            count++;
        }
        return count;
    }
}
