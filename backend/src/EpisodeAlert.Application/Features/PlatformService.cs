using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EpisodeAlert.Application.Features;

public sealed class PlatformService(
    IAppDbContext db,
    ICurrentUser currentUser,
    UserContextLoader contexts,
    ProviderRegistry providers,
    ILogger<PlatformService> logger)
{
    public const int MaxDiscoverPlatforms = 50;

    public async Task<IReadOnlyList<PlatformDto>> GetAsync(string? country, CancellationToken ct)
    {
        var normalizedCountry = NormalizeAndValidateCountry(country);
        var query = db.StreamingPlatforms.AsNoTracking();
        query = normalizedCountry is not null
            ? query.Where(p => db.PlatformAvailability.Any(a => a.StreamingPlatformId == p.Id && a.CountryCode == normalizedCountry))
            : query.Where(p => db.PlatformAvailability.Any(a => a.StreamingPlatformId == p.Id));
        var list = await query.OrderBy(p => p.Name).Take(300).ToListAsync(ct);
        return list.Select(p => p.ToDto()!).ToList();
    }

    public async Task<DiscoverPlatformsResponse> GetDiscoverAsync(string? country, CancellationToken ct)
    {
        var normalizedCountry = NormalizeAndValidateCountry(country);
        var effectiveCountry = normalizedCountry ?? (await contexts.LoadAsync(currentUser.UserId, ct)).PrimaryCountry;

        ProviderStatusDto tmdbStatus;
        if (providers.Tmdb.IsConfigured)
        {
            try
            {
                var remote = await providers.Tmdb.GetAvailableWatchProvidersAsync(effectiveCountry, ct);
                var bounded = remote
                    .Where(p => p.TmdbProviderId > 0 && !string.IsNullOrWhiteSpace(p.Name))
                    .GroupBy(p => p.TmdbProviderId)
                    .Select(g => g.OrderBy(x => x.DisplayPriority).First())
                    .OrderBy(p => p.DisplayPriority)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.TmdbProviderId)
                    .Take(MaxDiscoverPlatforms)
                    .ToList();

                var items = await EnrichWithLocalPlatformsAsync(bounded, ct);
                return new DiscoverPlatformsResponse(
                    effectiveCountry,
                    "tmdb",
                    items,
                    [new ProviderStatusDto("tmdb", "ok", null)]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "TMDB regional watch-provider catalog failed for {Country}", effectiveCountry);
                tmdbStatus = new ProviderStatusDto("tmdb", "unavailable", "TMDB streaming platform catalog is temporarily unavailable; showing local catalog platforms.");
            }
        }
        else
        {
            tmdbStatus = new ProviderStatusDto("tmdb", "not_configured", "TMDB is not configured on this server; showing local catalog platforms.");
        }

        var localRows = await (
            from c in db.PlatformAvailability.AsNoTracking()
                .Where(a => a.CountryCode == effectiveCountry)
                .Select(a => new { a.StreamingPlatformId, a.ShowId })
                .Distinct()
                .GroupBy(a => a.StreamingPlatformId)
                .Select(g => new { PlatformId = g.Key, ShowCount = g.Count() })
            join p in db.StreamingPlatforms.AsNoTracking() on c.PlatformId equals p.Id
            orderby c.ShowCount descending, p.Name, p.Id
            select p)
            .Take(MaxDiscoverPlatforms)
            .ToListAsync(ct);

        var fallbackItems = localRows
            .Select((p, idx) => new DiscoverPlatformDto(
                p.TmdbProviderId.HasValue ? $"tmdb:{p.TmdbProviderId.Value}" : $"local:{p.Id:D}",
                p.Id,
                p.TmdbProviderId,
                p.Name,
                p.LogoPath,
                p.WebsiteUrl,
                idx + 1))
            .ToList();

        return new DiscoverPlatformsResponse(
            effectiveCountry,
            "catalog",
            fallbackItems,
            [tmdbStatus]);
    }

    private async Task<IReadOnlyList<DiscoverPlatformDto>> EnrichWithLocalPlatformsAsync(
        IReadOnlyList<ProviderWatchProvider> remote,
        CancellationToken ct)
    {
        if (remote.Count == 0)
        {
            return [];
        }

        var tmdbIds = remote.Select(r => r.TmdbProviderId).Distinct().ToList();

        var localMatches = await db.StreamingPlatforms.AsNoTracking()
            .Where(p => p.TmdbProviderId != null && tmdbIds.Contains(p.TmdbProviderId.Value))
            .ToListAsync(ct);

        var byTmdbId = new Dictionary<int, StreamingPlatform>();
        foreach (var local in localMatches)
        {
            if (local.TmdbProviderId is { } tid)
            {
                byTmdbId.TryAdd(tid, local);
            }
        }

        var items = new List<DiscoverPlatformDto>(remote.Count);
        foreach (var entry in remote)
        {
            byTmdbId.TryGetValue(entry.TmdbProviderId, out var matched);

            items.Add(new DiscoverPlatformDto(
                $"tmdb:{entry.TmdbProviderId}",
                matched?.Id,
                entry.TmdbProviderId,
                entry.Name,
                entry.LogoUrl ?? matched?.LogoPath,
                matched?.WebsiteUrl,
                entry.DisplayPriority));
        }

        return items;
    }

    public async Task<IReadOnlyList<ShowAvailabilitySummaryDto>> GetAvailabilityAsync(string? country, IReadOnlyList<Guid>? showIds, CancellationToken ct)
    {
        var normalizedCountry = NormalizeAndValidateCountry(country);
        var ctx = await contexts.LoadAsync(currentUser.UserId, ct);
        var effectiveCountry = normalizedCountry ?? ctx.PrimaryCountry;
        var ids = showIds is { Count: > 0 }
            ? showIds.Take(200).ToList()
            : await db.UserShows.Where(us => us.UserId == ctx.UserId).Select(us => us.ShowId).ToListAsync(ct);
        var rows = await db.PlatformAvailability.AsNoTracking().Include(a => a.StreamingPlatform)
            .Where(a => ids.Contains(a.ShowId) && a.CountryCode == effectiveCountry).ToListAsync(ct);
        return ids.Select(id => new ShowAvailabilitySummaryDto(id, rows.Where(r => r.ShowId == id)
            .OrderBy(r => r.AvailabilityType).Select(r => new AvailabilityPlatformDto(r.StreamingPlatform.ToDto()!, r.AvailabilityType, r.LastCheckedAt)).ToList()))
            .ToList();
    }

    private static string? NormalizeAndValidateCountry(string? country)
    {
        if (country is null) return null;
        if (!Countries.TryNormalize(country, out var normalized))
            throw new AppValidationException(new Dictionary<string, string[]> { ["country"] = ["Unsupported country."] });
        return normalized;
    }
}
