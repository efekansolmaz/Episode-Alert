using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Users;

/// <summary>Authentication use cases; implemented in Infrastructure on top of ASP.NET Core Identity.</summary>
public interface IAuthService
{
    Task<(AuthResponse Response, string RefreshToken, DateTimeOffset RefreshExpiresAt)> RegisterAsync(RegisterRequest request, ClientInfo client, CancellationToken ct);
    Task<(AuthResponse Response, string RefreshToken, DateTimeOffset RefreshExpiresAt)> LoginAsync(LoginRequest request, ClientInfo client, CancellationToken ct);
    Task<(AuthResponse Response, string RefreshToken, DateTimeOffset RefreshExpiresAt)> RefreshAsync(string refreshToken, ClientInfo client, CancellationToken ct);
    Task LogoutAsync(string? refreshToken, CancellationToken ct);
    Task ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct);
    Task ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct);
    Task ConfirmEmailAsync(VerifyEmailRequest request, CancellationToken ct);
    Task<(string RefreshToken, DateTimeOffset RefreshExpiresAt)> ChangePasswordAsync(Guid userId, ChangePasswordRequest request, ClientInfo client, CancellationToken ct);
    Task<UserDto> UpdateDisplayNameAsync(Guid userId, string displayName, CancellationToken ct);
    Task<IReadOnlyList<SessionDto>> GetActiveSessionsAsync(Guid userId, string? currentRefreshToken, CancellationToken ct);
    Task<bool> RevokeSessionAsync(Guid userId, Guid familyId, string? currentRefreshToken, CancellationToken ct);
    Task LogoutAllAsync(Guid userId, CancellationToken ct);
    Task DeleteAccountAsync(Guid userId, string currentPassword, CancellationToken ct);
}

public sealed record ClientInfo(string? IpAddress, string? UserAgent);

public sealed class UserProfileService(IAppDbContext db, ICurrentUser currentUser, TimeProvider clock, ReminderScheduler scheduler)
{
    private const string UserPreferencesPrimaryKey = "pk_user_preferences";
    private const string UserRegionsPrimaryUniqueIndex = "ix_user_regions_user_id_primary";
    private const string UserRegionsCountryUniqueIndex = "ix_user_regions_user_id_country_code";
    private const string UserProfileLockScope = "user_profile";
    public async Task<UserProfileDto> GetAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var user = await db.UserInfos.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new NotFoundException("User");
        var prefs = await EnsurePreferencesAsync(userId, ct);
        var regions = await db.UserRegions.AsNoTracking().Where(r => r.UserId == userId)
            .OrderByDescending(r => r.IsPrimary).ThenBy(r => r.CountryCode)
            .Select(r => new UserRegionDto(r.CountryCode, r.IsPrimary)).ToListAsync(ct);
        return new UserProfileDto(user.Id, user.Email, user.DisplayName, user.CreatedAt, ToDto(prefs), regions, user.EmailConfirmed);
    }

    public async Task<UserProfileDto> UpdatePreferencesAsync(PreferencesDto dto, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var normalizedCountry = dto.DefaultCountryCode.Trim().ToUpperInvariant();
        var tzOrRegionChanged = false;

        async Task ApplyAsync()
        {
            if (db.Database.IsRelational())
            {
                // Tier 1 (users FOR SHARE) -> Tier 2 (user_profile advisory lock) -> Tier 3 (child rows).
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(UserProfileLockScope, userId, ct);
            }

            var prefs = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId, ct);
            if (prefs is null)
            {
                prefs = new UserPreferences { UserId = userId };
                db.UserPreferences.Add(prefs);
            }

            var countryChanged = !string.Equals(prefs.DefaultCountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase);
            tzOrRegionChanged = prefs.TimeZone != dto.TimeZone ||
                                prefs.QuietHoursEnabled != dto.QuietHoursEnabled ||
                                prefs.QuietHoursStart.ToHhMm() != dto.QuietHoursStart ||
                                prefs.QuietHoursEnd.ToHhMm() != dto.QuietHoursEnd ||
                                countryChanged;

            prefs.Language = dto.Language;
            prefs.TimeZone = dto.TimeZone;
            prefs.DefaultCountryCode = normalizedCountry;
            prefs.Theme = dto.Theme;
            prefs.QuietHoursEnabled = dto.QuietHoursEnabled;
            prefs.QuietHoursStart = TimeOnly.ParseExact(dto.QuietHoursStart, "HH:mm");
            prefs.QuietHoursEnd = TimeOnly.ParseExact(dto.QuietHoursEnd, "HH:mm");
            prefs.UpdatedAt = clock.GetUtcNow();

            var regions = await db.UserRegions.Where(r => r.UserId == userId).ToListAsync(ct);
            UserRegion? addedRegion = null;
            try
            {
                var target = regions.FirstOrDefault(r => string.Equals(r.CountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase));
                var existingPrimary = regions.FirstOrDefault(r => r.IsPrimary);
                if (existingPrimary is null || !string.Equals(existingPrimary.CountryCode, normalizedCountry, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var r in regions.Where(r => r.IsPrimary))
                    {
                        r.IsPrimary = false;
                    }
                    // Flush demotion inside transaction before promoting/adding primary so ix_user_regions_user_id_primary stays satisfied.
                    await db.SaveChangesAsync(ct);

                    if (target is not null)
                    {
                        target.IsPrimary = true;
                    }
                    else
                    {
                        addedRegion = new UserRegion { UserId = userId, CountryCode = normalizedCountry, IsPrimary = true };
                        db.UserRegions.Add(addedRegion);
                    }
                }

                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsProfileConflict(ex))
            {
                db.Detach(prefs);
                if (addedRegion is not null) db.Detach(addedRegion);
                foreach (var r in regions) db.Detach(r);
                throw;
            }
        }

        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    await ApplyAsync();
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsProfileConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
            }
            else
            {
                try
                {
                    await ApplyAsync();
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsProfileConflict(ex))
                {
                }
            }
        }

        if (tzOrRegionChanged)
        {
            try
            {
                await scheduler.ReconcileUserAsync(userId, ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
            {
                db.ClearChangeTracker();
                throw new NotFoundException("User");
            }
        }
        return await GetAsync(ct);
    }

    public async Task<IReadOnlyList<UserRegionDto>> GetRegionsAsync(CancellationToken ct) =>
        await db.UserRegions.AsNoTracking().Where(r => r.UserId == currentUser.UserId)
            .OrderByDescending(r => r.IsPrimary).ThenBy(r => r.CountryCode)
            .Select(r => new UserRegionDto(r.CountryCode, r.IsPrimary)).ToListAsync(ct);

    public async Task<IReadOnlyList<UserRegionDto>> UpdateRegionsAsync(UpdateRegionsRequest request, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var primary = request.Primary.Trim().ToUpperInvariant();
        var additionalCodes = (request.Additional ?? [])
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c => !string.IsNullOrEmpty(c) && c != primary)
            .Distinct()
            .ToList();

        async Task ApplyChangesAsync()
        {
            if (db.Database.IsRelational())
            {
                // Tier 1 (users FOR SHARE) -> Tier 2 (user_profile advisory lock) -> Tier 3 (child rows).
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(UserProfileLockScope, userId, ct);
            }

            var existing = await db.UserRegions.Where(r => r.UserId == userId).ToListAsync(ct);
            var addedRegions = new List<UserRegion>();
            UserPreferences? prefs = null;
            try
            {
                if (existing.Count > 0)
                {
                    db.UserRegions.RemoveRange(existing);
                    await db.SaveChangesAsync(ct); // flush deletes first inside the transaction so the partial unique index never sees two primaries
                }

                var primaryRegion = new UserRegion { UserId = userId, CountryCode = primary, IsPrimary = true };
                db.UserRegions.Add(primaryRegion);
                addedRegions.Add(primaryRegion);
                foreach (var code in additionalCodes)
                {
                    var extra = new UserRegion { UserId = userId, CountryCode = code, IsPrimary = false };
                    db.UserRegions.Add(extra);
                    addedRegions.Add(extra);
                }

                prefs = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId, ct);
                if (prefs is null)
                {
                    prefs = new UserPreferences { UserId = userId, DefaultCountryCode = primary, UpdatedAt = clock.GetUtcNow() };
                    db.UserPreferences.Add(prefs);
                }
                else if (!string.Equals(prefs.DefaultCountryCode, primary, StringComparison.OrdinalIgnoreCase))
                {
                    prefs.DefaultCountryCode = primary;
                    prefs.UpdatedAt = clock.GetUtcNow();
                }

                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsProfileConflict(ex))
            {
                foreach (var r in existing) db.Detach(r);
                foreach (var r in addedRegions) db.Detach(r);
                if (prefs is not null) db.Detach(prefs);
                throw;
            }
        }

        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    await ApplyChangesAsync();
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsProfileConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
            }
            else
            {
                try
                {
                    await ApplyChangesAsync();
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsProfileConflict(ex))
                {
                }
            }
        }

        try
        {
            await scheduler.ReconcileUserAsync(userId, ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
        {
            db.ClearChangeTracker();
            throw new NotFoundException("User");
        }
        return await GetRegionsAsync(ct);
    }

    private async Task<UserPreferences> EnsurePreferencesAsync(Guid userId, CancellationToken ct)
    {
        var prefs = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (prefs is not null) return prefs;
        prefs = new UserPreferences { UserId = userId, UpdatedAt = clock.GetUtcNow() };
        db.UserPreferences.Add(prefs);

        var currentTx = db.Database.CurrentTransaction;
        var savepointName = currentTx is not null && db.Database.IsRelational()
            ? $"sp_ensure_prefs_{Guid.NewGuid():N}"
            : null;
        if (savepointName is not null)
        {
            await currentTx!.CreateSavepointAsync(savepointName, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            if (savepointName is not null)
            {
                await currentTx!.ReleaseSavepointAsync(savepointName, ct);
            }
            return prefs;
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, UserPreferencesPrimaryKey))
        {
            if (savepointName is not null)
            {
                await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
            }

            db.Detach(prefs);
            return await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct)
                   ?? throw new NotFoundException("User");
        }
        catch (DbUpdateException ex) when (db.IsForeignKeyViolation(ex))
        {
            if (savepointName is not null)
            {
                await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
            }

            db.Detach(prefs);
            throw new NotFoundException("User");
        }
    }

    private bool IsProfileConflict(DbUpdateException ex) =>
        (ex is DbUpdateConcurrencyException concurrency &&
         concurrency.Entries.Count > 0 &&
         concurrency.Entries.All(e => e.Entity is UserPreferences or UserRegion)) ||
        db.IsUniqueConstraintViolation(
            ex,
            UserPreferencesPrimaryKey,
            UserRegionsPrimaryUniqueIndex,
            UserRegionsCountryUniqueIndex);

    public static PreferencesDto ToDto(UserPreferences p) => new(p.Language, p.TimeZone, p.DefaultCountryCode, p.Theme,
        p.QuietHoursEnabled, p.QuietHoursStart.ToHhMm(), p.QuietHoursEnd.ToHhMm());

    /// <summary>Creates default preferences, regions, notification preferences and reminder rules for a new user.</summary>
    public static void CreateDefaults(IAppDbContext db, Guid userId, string language, string timeZone, string country, DateTimeOffset now)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = language,
            TimeZone = timeZone,
            DefaultCountryCode = country,
            UpdatedAt = now,
        });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = country, IsPrimary = true });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId });
        db.ReminderRules.Add(new ReminderRule { UserId = userId, OffsetMinutes = 60, CreatedAt = now, UpdatedAt = now });
    }
}
