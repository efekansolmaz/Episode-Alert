using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features;

/// <summary>Pulls TVmaze regional and web-channel schedules for active regions.</summary>
public sealed class ScheduleSyncService(IAppDbContext db, ProviderRegistry providers, ShowSyncService sync, TimeProvider clock, ILogger<ScheduleSyncService> logger)
{
    public async Task<int> SyncAsync(int days, IReadOnlyCollection<string> defaultCountries, CancellationToken ct)
    {
        var countries = (await db.UserRegions.Select(r => r.CountryCode).Distinct().ToListAsync(ct))
            .Concat(defaultCountries).Where(Countries.IsSupported).Distinct().Take(30).ToList();
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var total = 0;
        for (var d = 0; d < days; d++)
        {
            ct.ThrowIfCancellationRequested();
            var date = today.AddDays(d);
            try
            {
                total += await sync.ApplyScheduleEntriesAsync(await providers.TvMaze.GetWebScheduleAsync(date, null, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ProviderUnavailableException ex)
            {
                logger.LogWarning(ex, "Web schedule sync failed for {Date}", date);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unexpected failure during web schedule sync for {Date}", date);
            }

            foreach (var country in countries)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    total += await sync.ApplyScheduleEntriesAsync(await providers.TvMaze.GetScheduleAsync(country, date, ct), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ProviderUnavailableException ex)
                {
                    logger.LogWarning(ex, "Schedule sync failed for {Country} {Date}", country, date);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Unexpected failure during schedule sync for {Country} {Date}", country, date);
                }
            }
        }
        logger.LogInformation("Schedule sync processed {Count} entries for {Countries} countries", total, countries.Count);
        return total;
    }
}
