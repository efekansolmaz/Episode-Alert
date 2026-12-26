using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Users;

/// <summary>Manages a user's global personal list of streaming services.</summary>
public sealed class UserStreamingServicesService(
    IAppDbContext db,
    ICurrentUser currentUser,
    UserContextLoader contexts,
    PlatformService platforms,
    TimeProvider clock)
{
    private const string UserStreamingServicesLockScope = "user_streaming_services";
    private const string UserStreamingServicesUniqueIndex = "ix_user_streaming_services_user_id_platform_key";
    private const string UserStreamingServicesUserForeignKey = "fk_user_streaming_services_asp_net_users_user_id";
    private const string UserStreamingServicesPlatformForeignKey = "fk_user_streaming_services_streaming_platforms_streaming_platf";
    private const int MaxDisplayNameLength = 200;
    private const int MaxLogoPathLength = 1000;

    private sealed record ResolvedStreamingService(
        string PlatformKey,
        Guid? StreamingPlatformId,
        int? TmdbProviderId,
        string DisplayName,
        string? LogoPath);

    public async Task<UserStreamingServicesResponse> GetAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var rows = await db.UserStreamingServices.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => new UserStreamingServiceDto(
                x.PlatformKey,
                x.StreamingPlatformId,
                x.TmdbProviderId ?? (x.StreamingPlatform != null ? x.StreamingPlatform.TmdbProviderId : null),
                x.StreamingPlatform != null ? x.StreamingPlatform.Name : x.DisplayName,
                x.LogoPath ?? (x.StreamingPlatform != null ? x.StreamingPlatform.LogoPath : null),
                x.StreamingPlatform != null ? x.StreamingPlatform.WebsiteUrl : null,
                x.CreatedAt))
            .ToListAsync(ct);

        var items = rows
            .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.PlatformKey, StringComparer.Ordinal)
            .ToList();

        return new UserStreamingServicesResponse(items);
    }

    public async Task<UserStreamingServicesResponse> ReplaceAsync(
        UpdateUserStreamingServicesRequest request,
        CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var validationErrors = new Dictionary<string, string[]>();

        if (!DiscoveryInputValidation.TryParsePlatformKeyList(
                request.PlatformKeys,
                UserStreamingService.MaxPerUser,
                out var parsedKeys,
                out var keysError))
        {
            validationErrors["platformKeys"] = [keysError ?? "Invalid platformKeys."];
        }

        string? normalizedCountry = null;
        if (request.CountryCode is not null)
        {
            if (!Countries.TryNormalize(request.CountryCode, out var parsedCountry))
            {
                validationErrors["countryCode"] = ["Unsupported country."];
            }
            else
            {
                normalizedCountry = parsedCountry;
            }
        }

        if (validationErrors.Count > 0)
        {
            throw new AppValidationException(validationErrors);
        }

        // Resolve catalog metadata before opening any DB transaction so locks are never held across outbound HTTP calls.
        var resolved = await ResolveServicesAsync(userId, parsedKeys, normalizedCountry, ct);
        var resolvedByKey = resolved.ToDictionary(r => r.PlatformKey, StringComparer.Ordinal);

        async Task ApplyChangesAsync(bool recheckPlatformLinks)
        {
            if (db.Database.IsRelational())
            {
                // Tier 1 (users FOR SHARE) -> Tier 2 (user_streaming_services advisory lock) -> Tier 3 (child rows).
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(UserStreamingServicesLockScope, userId, ct);
            }

            if (resolved.Count > UserStreamingService.MaxPerUser)
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["platformKeys"] = [$"At most {UserStreamingService.MaxPerUser} streaming services may be saved."],
                });
            }

            HashSet<Guid>? livePlatformIds = null;
            if (recheckPlatformLinks)
            {
                var referencedIds = resolved
                    .Where(r => r.StreamingPlatformId.HasValue)
                    .Select(r => r.StreamingPlatformId!.Value)
                    .Distinct()
                    .ToList();
                livePlatformIds = referencedIds.Count > 0
                    ? (await db.StreamingPlatforms.AsNoTracking()
                        .Where(p => referencedIds.Contains(p.Id))
                        .Select(p => p.Id)
                        .ToListAsync(ct)).ToHashSet()
                    : [];
            }

            var current = await db.UserStreamingServices
                .Where(x => x.UserId == userId)
                .ToListAsync(ct);

            var toRemove = current.Where(x => !resolvedByKey.ContainsKey(x.PlatformKey)).ToList();
            var added = new List<UserStreamingService>();

            try
            {
                if (toRemove.Count > 0)
                {
                    db.UserStreamingServices.RemoveRange(toRemove);
                    // Flush removals inside the transaction before inserts so unique constraints stay satisfied.
                    await db.SaveChangesAsync(ct);
                }

                var currentByKey = current
                    .Where(x => resolvedByKey.ContainsKey(x.PlatformKey))
                    .ToDictionary(x => x.PlatformKey, StringComparer.Ordinal);

                var now = clock.GetUtcNow();
                foreach (var entry in resolved)
                {
                    var effectivePlatformId = entry.StreamingPlatformId is { } pid &&
                                              (livePlatformIds is null || livePlatformIds.Contains(pid))
                        ? pid
                        : (Guid?)null;

                    if (currentByKey.TryGetValue(entry.PlatformKey, out var existing))
                    {
                        existing.StreamingPlatformId = effectivePlatformId;
                        existing.TmdbProviderId = entry.TmdbProviderId;
                        existing.DisplayName = entry.DisplayName;
                        existing.LogoPath = entry.LogoPath;
                    }
                    else
                    {
                        var created = new UserStreamingService
                        {
                            UserId = userId,
                            PlatformKey = entry.PlatformKey,
                            StreamingPlatformId = effectivePlatformId,
                            TmdbProviderId = entry.TmdbProviderId,
                            DisplayName = entry.DisplayName,
                            LogoPath = entry.LogoPath,
                            CreatedAt = now,
                        };
                        db.UserStreamingServices.Add(created);
                        added.Add(created);
                    }
                }

                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsStreamingServiceConflict(ex))
            {
                foreach (var row in current) db.Detach(row);
                foreach (var row in added) db.Detach(row);
                throw;
            }
        }

        const int maxAttempts = 3;
        var recheckPlatformLinks = false;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    await ApplyChangesAsync(recheckPlatformLinks);
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsStreamingServiceConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsStreamingPlatformForeignKeyViolation(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                    recheckPlatformLinks = true;
                }
                catch (DbUpdateException ex) when (IsUserForeignKeyViolation(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                    throw new NotFoundException("User");
                }
            }
            else
            {
                try
                {
                    await ApplyChangesAsync(recheckPlatformLinks);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsStreamingServiceConflict(ex))
                {
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsStreamingPlatformForeignKeyViolation(ex))
                {
                    db.ClearChangeTracker();
                    recheckPlatformLinks = true;
                }
                catch (DbUpdateException ex) when (IsUserForeignKeyViolation(ex))
                {
                    db.ClearChangeTracker();
                    throw new NotFoundException("User");
                }
            }
        }

        return await GetAsync(ct);
    }

    private async Task<IReadOnlyList<ResolvedStreamingService>> ResolveServicesAsync(
        Guid userId,
        IReadOnlyList<DiscoverPlatformFilterKey> parsedKeys,
        string? normalizedCountry,
        CancellationToken ct)
    {
        if (parsedKeys.Count == 0)
        {
            return [];
        }

        var existingRows = await db.UserStreamingServices.AsNoTracking()
            .Where(x => x.UserId == userId)
            .ToListAsync(ct);
        var existingByKey = existingRows.ToDictionary(x => x.PlatformKey, StringComparer.Ordinal);

        var localIds = parsedKeys
            .Where(k => k.LocalPlatformId.HasValue)
            .Select(k => k.LocalPlatformId!.Value)
            .Distinct()
            .ToList();
        var tmdbIds = parsedKeys
            .Where(k => k.TmdbProviderId.HasValue)
            .Select(k => k.TmdbProviderId!.Value)
            .Distinct()
            .ToList();

        var localMatches = (localIds.Count > 0 || tmdbIds.Count > 0)
            ? await db.StreamingPlatforms.AsNoTracking()
                .Where(p => (localIds.Count > 0 && localIds.Contains(p.Id))
                            || (tmdbIds.Count > 0 && p.TmdbProviderId != null && tmdbIds.Contains(p.TmdbProviderId.Value)))
                .ToListAsync(ct)
            : [];

        var localById = new Dictionary<Guid, StreamingPlatform>();
        var localByTmdbId = new Dictionary<int, StreamingPlatform>();
        foreach (var local in localMatches)
        {
            localById.TryAdd(local.Id, local);
            if (local.TmdbProviderId is { } tid)
            {
                localByTmdbId.TryAdd(tid, local);
            }
        }

        var discoverByKey = new Dictionary<string, DiscoverPlatformDto>(StringComparer.Ordinal);
        if (tmdbIds.Count > 0)
        {
            var regionsToCheck = new List<string>();
            if (normalizedCountry is not null)
            {
                regionsToCheck.Add(normalizedCountry);
            }
            else
            {
                var ctx = await contexts.LoadAsync(userId, ct);
                if (!string.IsNullOrWhiteSpace(ctx.PrimaryCountry))
                {
                    regionsToCheck.Add(ctx.PrimaryCountry);
                }
                foreach (var additional in ctx.AdditionalCountries)
                {
                    if (!string.IsNullOrWhiteSpace(additional) &&
                        !regionsToCheck.Contains(additional, StringComparer.OrdinalIgnoreCase))
                    {
                        regionsToCheck.Add(additional);
                    }
                }
            }

            for (var i = 0; i < regionsToCheck.Count; i++)
            {
                var catalog = await platforms.GetDiscoverAsync(regionsToCheck[i], ct);
                foreach (var item in catalog.Items)
                {
                    discoverByKey.TryAdd(item.Key, item);
                }

                // After checking the first/primary region, stop early once all new TMDB keys have resolved.
                var hasUnresolvedNewTmdbKey = parsedKeys.Any(k =>
                    k.TmdbProviderId.HasValue &&
                    !discoverByKey.ContainsKey(k.CanonicalKey) &&
                    !localByTmdbId.ContainsKey(k.TmdbProviderId.Value) &&
                    !existingByKey.ContainsKey(k.CanonicalKey));
                if (!hasUnresolvedNewTmdbKey)
                {
                    break;
                }
            }
        }

        var resolved = new List<ResolvedStreamingService>(parsedKeys.Count);
        var unresolvedErrors = new List<string>();

        foreach (var key in parsedKeys)
        {
            existingByKey.TryGetValue(key.CanonicalKey, out var existing);

            if (key.LocalPlatformId is { } lid)
            {
                if (localById.TryGetValue(lid, out var local))
                {
                    resolved.Add(new ResolvedStreamingService(
                        key.CanonicalKey,
                        local.Id,
                        local.TmdbProviderId,
                        TruncateDisplayName(local.Name),
                        NormalizeLogo(local.LogoPath ?? existing?.LogoPath)));
                }
                else if (existing is not null)
                {
                    resolved.Add(new ResolvedStreamingService(
                        key.CanonicalKey,
                        null,
                        existing.TmdbProviderId,
                        TruncateDisplayName(existing.DisplayName),
                        NormalizeLogo(existing.LogoPath)));
                }
                else
                {
                    unresolvedErrors.Add($"Unknown streaming platform key '{key.CanonicalKey}'.");
                }
                continue;
            }

            var tmdbId = key.TmdbProviderId!.Value;
            if (discoverByKey.TryGetValue(key.CanonicalKey, out var discovered))
            {
                localByTmdbId.TryGetValue(tmdbId, out var local);
                resolved.Add(new ResolvedStreamingService(
                    key.CanonicalKey,
                    local?.Id ?? discovered.Id,
                    tmdbId,
                    TruncateDisplayName(discovered.Name),
                    NormalizeLogo(discovered.LogoUrl ?? local?.LogoPath ?? existing?.LogoPath)));
            }
            else if (localByTmdbId.TryGetValue(tmdbId, out var local))
            {
                resolved.Add(new ResolvedStreamingService(
                    key.CanonicalKey,
                    local.Id,
                    tmdbId,
                    TruncateDisplayName(local.Name),
                    NormalizeLogo(local.LogoPath ?? existing?.LogoPath)));
            }
            else if (existing is not null)
            {
                resolved.Add(new ResolvedStreamingService(
                    key.CanonicalKey,
                    existing.StreamingPlatformId,
                    existing.TmdbProviderId ?? tmdbId,
                    TruncateDisplayName(existing.DisplayName),
                    NormalizeLogo(existing.LogoPath)));
            }
            else
            {
                unresolvedErrors.Add($"Unknown streaming platform key '{key.CanonicalKey}'.");
            }
        }

        if (unresolvedErrors.Count > 0)
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["platformKeys"] = unresolvedErrors.ToArray(),
            });
        }

        return resolved;
    }

    private bool IsStreamingServiceConflict(DbUpdateException ex) =>
        (ex is DbUpdateConcurrencyException concurrency &&
         concurrency.Entries.Count > 0 &&
         concurrency.Entries.All(e => e.Entity is UserStreamingService)) ||
        db.IsUniqueConstraintViolation(ex, UserStreamingServicesUniqueIndex);

    private bool IsUserForeignKeyViolation(DbUpdateException ex) =>
        db.IsForeignKeyViolation(ex, UserStreamingServicesUserForeignKey);

    private bool IsStreamingPlatformForeignKeyViolation(DbUpdateException ex) =>
        db.IsForeignKeyViolation(ex, UserStreamingServicesPlatformForeignKey);

    private static string TruncateDisplayName(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= MaxDisplayNameLength ? trimmed : trimmed[..MaxDisplayNameLength];
    }

    private static string? NormalizeLogo(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= MaxLogoPathLength ? trimmed : null;
    }
}
