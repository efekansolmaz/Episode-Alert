using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace EpisodeAlert.Infrastructure.Auth;

public sealed class JwtOptions
{
    public const string Section = "Jwt";
    public string Issuer { get; set; } = "episodealert";
    public string Audience { get; set; } = "episodealert";
    public string SigningKey { get; set; } = string.Empty;
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 30;

    private static readonly string[] DisallowedProductionKeyMarkers =
    [
        "dev-only-",
        "dev-compose-",
        "e2e-deterministic-",
        "change-me",
        "changeme",
        "placeholder",
        "replace-me",
        "replace-with",
        "your-signing-key",
    ];

    public SymmetricSecurityKey GetKey()
    {
        if (string.IsNullOrWhiteSpace(SigningKey) || SigningKey.Length < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be configured with at least 32 characters.");
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
    }

    public void ValidateForProduction()
    {
        _ = GetKey();
        if (DisallowedProductionKeyMarkers.Any(m => SigningKey.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Jwt:SigningKey must not use a development or placeholder key in Production.");
        }
    }
}

public sealed class AppOptions
{
    public const string Section = "App";
    public string PublicUrl { get; set; } = "http://localhost:8080";
}

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct);
}

public sealed class AuthService(
    UserManager<ApplicationUser> users,
    AppDbContext db,
    IOptions<JwtOptions> jwtOptions,
    IOptions<AppOptions> appOptions,
    IEmailSender email,
    TimeProvider clock,
    ILogger<AuthService> logger) : IAuthService
{
    public const string SecurityStampClaim = "sstamp";
    public const string FamilyIdClaim = "fid";
    private const string UsersEmailUniqueIndex = "EmailIndex";
    private const string UsersUserNameUniqueIndex = "UserNameIndex";
    private const string RefreshFamilyLockScope = "refresh_family";

    private JwtOptions Jwt => jwtOptions.Value;

    public async Task<(AuthResponse, string, DateTimeOffset)> RegisterAsync(RegisterRequest request, ClientInfo client, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(),
            Email = request.Email.Trim(),
            UserName = request.Email.Trim(),
            DisplayName = request.DisplayName.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        IdentityResult result;
        try
        {
            result = await users.CreateAsync(user, request.Password);
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, UsersEmailUniqueIndex, UsersUserNameUniqueIndex))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            db.Detach(user);
            throw new ConflictException("An account with this email already exists.", "email_taken");
        }

        if (!result.Succeeded)
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            if (result.Errors.Any(e => e.Code is "DuplicateEmail" or "DuplicateUserName"))
                throw new ConflictException("An account with this email already exists.", "email_taken");
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["password"] = result.Errors.Select(e => e.Description).ToArray(),
            });
        }

        UserProfileService.CreateDefaults(db, user.Id, request.Language ?? "en", request.TimeZone ?? "UTC", request.CountryCode ?? "US", now);
        await db.SaveChangesAsync(ct);
        var issued = await IssueAsync(user, Guid.CreateVersion7(), client, ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        logger.LogInformation("User {UserId} registered", user.Id);
        return issued;
    }

    public async Task<(AuthResponse, string, DateTimeOffset)> LoginAsync(LoginRequest request, ClientInfo client, CancellationToken ct)
    {
        var emailTrimmed = request.Email.Trim();
        var candidate = await users.FindByEmailAsync(emailTrimmed);
        if (candidate is null || await users.IsLockedOutAsync(candidate))
            throw new UnauthorizedException("Invalid email or password.", "invalid_credentials");

        var initialPasswordOk = await users.CheckPasswordAsync(candidate, request.Password);
        if (!db.Database.IsRelational())
        {
            if (!initialPasswordOk)
            {
                await users.AccessFailedAsync(candidate);
                throw new UnauthorizedException("Invalid email or password.", "invalid_credentials");
            }
            await users.ResetAccessFailedCountAsync(candidate);
            return await IssueAsync(candidate, Guid.CreateVersion7(), client, ct);
        }

        // Relational: acquire Tier 1 lock on users(id) so login token issuance and failed-attempt counters
        // never race with concurrent account deletion or Identity updates. Never upgrade FOR SHARE to FOR UPDATE in-place.
        var initialHash = candidate.PasswordHash;
        for (var exclusive = !initialPasswordOk || candidate.AccessFailedCount > 0; ; exclusive = true)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(candidate.Id, exclusive, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw new UnauthorizedException("Invalid email or password.", "invalid_credentials");
            }

            DetachTrackedUsers();
            var user = await users.FindByIdAsync(candidate.Id.ToString());
            if (user is null || await users.IsLockedOutAsync(user))
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw new UnauthorizedException("Invalid email or password.", "invalid_credentials");
            }

            var passwordOk = string.Equals(initialHash, user.PasswordHash, StringComparison.Ordinal)
                ? initialPasswordOk
                : await users.CheckPasswordAsync(user, request.Password);

            var requiresUserRowWrite = !passwordOk || user.AccessFailedCount > 0;
            if (!exclusive && requiresUserRowWrite)
            {
                await tx.RollbackAsync(CancellationToken.None);
                continue;
            }

            if (!passwordOk)
            {
                var failedResult = await users.AccessFailedAsync(user);
                if (!failedResult.Succeeded && failedResult.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                {
                    throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
                }
                await tx.CommitAsync(ct);
                throw new UnauthorizedException("Invalid email or password.", "invalid_credentials");
            }

            if (user.AccessFailedCount > 0)
            {
                var resetResult = await users.ResetAccessFailedCountAsync(user);
                if (!resetResult.Succeeded && resetResult.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                {
                    throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
                }
            }

            var issued = await IssueAsync(user, Guid.CreateVersion7(), client, ct);
            await tx.CommitAsync(ct);
            return issued;
        }
    }

    public async Task<(AuthResponse, string, DateTimeOffset)> RefreshAsync(string refreshToken, ClientInfo client, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hash = Hash(refreshToken);

        if (!db.Database.IsRelational())
        {
            var inMemoryToken = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct)
                                ?? throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");

            if (inMemoryToken.RevokedAt is not null)
            {
                // Reuse of a rotated token: assume theft and revoke the whole family.
                await RevokeFamilyAsync(inMemoryToken.FamilyId, now, ct);
                logger.LogWarning("Refresh token reuse detected for user {UserId}; family revoked", inMemoryToken.UserId);
                throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
            }

            if (inMemoryToken.ExpiresAt <= now)
                throw new UnauthorizedException("Refresh token expired.", "invalid_refresh_token");

            var inMemoryUser = await users.FindByIdAsync(inMemoryToken.UserId.ToString())
                               ?? throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");

            if (!SecurityStampsMatch(inMemoryToken.SecurityStamp, inMemoryUser.SecurityStamp))
            {
                await RevokeFamilyAsync(inMemoryToken.FamilyId, now, ct);
                logger.LogWarning("Refresh token rejected due to security stamp mismatch for user {UserId}; family revoked", inMemoryToken.UserId);
                throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
            }

            return await IssueAsync(inMemoryUser, inMemoryToken.FamilyId, client, ct, previous: inMemoryToken);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var token = await db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.TokenHash == hash, ct)
                    ?? throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");

        if (token.RevokedAt is not null)
        {
            // Acquire Tier 1 + Tier 2 before mutating family so concurrent Logout/RevokeSession/DeleteAccount cannot deadlock.
            if (await db.AcquireUserRowLockAsync(token.UserId, exclusive: false, ct))
            {
                await db.AcquireUserTransactionLockAsync(RefreshFamilyLockScope, token.FamilyId, ct);
                await RevokeFamilyAsync(token.FamilyId, now, ct);
                await tx.CommitAsync(ct);
            }
            else
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            logger.LogWarning("Refresh token reuse detected for user {UserId}; family revoked", token.UserId);
            throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
        }

        if (token.ExpiresAt <= now)
            throw new UnauthorizedException("Refresh token expired.", "invalid_refresh_token");

        // Tier 1: Acquire PostgreSQL FOR SHARE lock on the user row so RefreshAsync serializes with
        // concurrent DeleteAccountAsync / LogoutAllAsync / ResetPasswordAsync / ChangePasswordAsync (which acquire FOR UPDATE).
        if (!await db.AcquireUserRowLockAsync(token.UserId, exclusive: false, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
        }

        // Tier 2: Serialize same-family rotation, single-session revocation, and logout.
        await db.AcquireUserTransactionLockAsync(RefreshFamilyLockScope, token.FamilyId, ct);

        // Re-read committed user & token state after acquiring the row lock to avoid stale snapshots or tracked entities.
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == token.UserId, ct)
                   ?? throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");

        var lockedToken = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.Id == token.Id)
            .Select(t => new { t.RevokedAt, t.ExpiresAt, t.SecurityStamp })
            .FirstOrDefaultAsync(ct);
        if (lockedToken is null || lockedToken.ExpiresAt <= now)
            throw new UnauthorizedException("Refresh token expired.", "invalid_refresh_token");

        if (lockedToken.RevokedAt is not null)
        {
            await RevokeFamilyAsync(token.FamilyId, now, ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Refresh token invalidated while awaiting user lock for user {UserId}; family revoked", token.UserId);
            throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
        }

        if (!SecurityStampsMatch(lockedToken.SecurityStamp, user.SecurityStamp))
        {
            await RevokeFamilyAsync(token.FamilyId, now, ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Refresh token rejected due to security stamp mismatch for user {UserId}; family revoked", token.UserId);
            throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
        }

        var (response, raw, refresh) = CreateIssuedSession(user, token.FamilyId, client, now);
        var updated = await db.RefreshTokens
            .Where(t => t.Id == token.Id && t.RevokedAt == null && t.ExpiresAt > now && t.SecurityStamp == user.SecurityStamp)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAt, now)
                .SetProperty(t => t.ReplacedByTokenId, refresh.Id), ct);

        if (updated == 0)
        {
            await RevokeFamilyAsync(token.FamilyId, now, ct);
            await tx.CommitAsync(ct);
            logger.LogWarning("Refresh token reuse detected during concurrent rotation for user {UserId}; family revoked", token.UserId);
            throw new UnauthorizedException("Invalid refresh token.", "invalid_refresh_token");
        }

        db.RefreshTokens.Add(refresh);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (response, raw, refresh.ExpiresAt);
    }

    public async Task LogoutAsync(string? refreshToken, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(refreshToken)) return;
        var hash = Hash(refreshToken);
        var now = clock.GetUtcNow();

        if (!db.Database.IsRelational())
        {
            var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
            if (token is null) return;
            await RevokeFamilyAsync(token.FamilyId, now, ct);
            return;
        }

        var tokenMeta = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.TokenHash == hash)
            .Select(t => new { t.UserId, t.FamilyId })
            .FirstOrDefaultAsync(ct);
        if (tokenMeta is null) return;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(tokenMeta.UserId, exclusive: false, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            return;
        }

        await db.AcquireUserTransactionLockAsync(RefreshFamilyLockScope, tokenMeta.FamilyId, ct);
        await RevokeFamilyAsync(tokenMeta.FamilyId, now, ct);
        await tx.CommitAsync(ct);
    }

    public async Task ForgotPasswordAsync(ForgotPasswordRequest request, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(request.Email.Trim());
        if (user is null) return; // no account enumeration
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var link = $"{appOptions.Value.PublicUrl.TrimEnd('/')}/reset-password?email={Uri.EscapeDataString(user.Email!)}&token={Uri.EscapeDataString(token)}";
        await email.SendAsync(user.Email!, "Reset your EpisodeAlert password",
            $"<p>Hi {System.Net.WebUtility.HtmlEncode(user.DisplayName)},</p><p>Reset your password: <a href=\"{link}\">{link}</a></p><p>If you did not request this, ignore this email.</p>", ct);
    }

    public async Task ResetPasswordAsync(ResetPasswordRequest request, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var inMemUser = await users.FindByEmailAsync(request.Email.Trim())
                            ?? throw new BadRequestException("Invalid or expired reset token.", "invalid_token");
            var inMemResult = await users.ResetPasswordAsync(inMemUser, request.Token, request.NewPassword);
            if (!inMemResult.Succeeded) throw new BadRequestException("Invalid or expired reset token.", "invalid_token");
            await RevokeAllAsync(inMemUser.Id, ct);
            return;
        }

        var normalizedEmail = users.NormalizeEmail(request.Email.Trim());
        var userId = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedEmail == normalizedEmail)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw new BadRequestException("Invalid or expired reset token.", "invalid_token");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: true, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new BadRequestException("Invalid or expired reset token.", "invalid_token");
        }

        DetachTrackedUsers();
        var user = await users.FindByIdAsync(userId.ToString())
                   ?? throw new BadRequestException("Invalid or expired reset token.", "invalid_token");

        var result = await users.ResetPasswordAsync(user, request.Token, request.NewPassword);
        if (!result.Succeeded) throw new BadRequestException("Invalid or expired reset token.", "invalid_token");
        await RevokeAllAsync(user.Id, ct);

        await tx.CommitAsync(ct);
    }

    public async Task ConfirmEmailAsync(VerifyEmailRequest request, CancellationToken ct)
    {
        static BadRequestException InvalidToken() =>
            new("Invalid or expired verification token.", "invalid_token");

        if (request.UserId == Guid.Empty || string.IsNullOrWhiteSpace(request.Token))
        {
            throw InvalidToken();
        }

        if (!db.Database.IsRelational())
        {
            var inMemUser = await users.FindByIdAsync(request.UserId.ToString()) ?? throw InvalidToken();
            var validInMem = await users.VerifyUserTokenAsync(
                inMemUser,
                Notifications.EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName,
                UserManager<ApplicationUser>.ConfirmEmailTokenPurpose,
                request.Token);
            if (!validInMem || inMemUser.EmailConfirmed)
            {
                throw InvalidToken();
            }

            var inMemResult = await users.ConfirmEmailAsync(inMemUser, request.Token);
            if (!inMemResult.Succeeded)
            {
                throw InvalidToken();
            }

            inMemUser.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
            logger.LogInformation("User {UserId} verified email address", inMemUser.Id);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(request.UserId, exclusive: true, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw InvalidToken();
        }

        DetachTrackedUsers();
        var user = await users.FindByIdAsync(request.UserId.ToString());
        if (user is null)
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw InvalidToken();
        }

        var tokenValid = await users.VerifyUserTokenAsync(
            user,
            Notifications.EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName,
            UserManager<ApplicationUser>.ConfirmEmailTokenPurpose,
            request.Token);
        // Q2: reject replay once EmailConfirmed is true without rotating SecurityStamp or revoking sessions.
        if (!tokenValid || user.EmailConfirmed)
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw InvalidToken();
        }

        var result = await users.ConfirmEmailAsync(user, request.Token);
        if (!result.Succeeded)
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw InvalidToken();
        }

        user.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        logger.LogInformation("User {UserId} verified email address", user.Id);
    }

    public async Task<(string RefreshToken, DateTimeOffset RefreshExpiresAt)> ChangePasswordAsync(Guid userId, ChangePasswordRequest request, ClientInfo client, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var inMemUser = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");
            var inMemResult = await users.ChangePasswordAsync(inMemUser, request.CurrentPassword, request.NewPassword);
            if (!inMemResult.Succeeded)
            {
                if (inMemResult.Errors.Any(e => e.Code == "PasswordMismatch"))
                    throw new AppValidationException(new Dictionary<string, string[]> { ["currentPassword"] = ["Current password is incorrect."] });
                throw new AppValidationException(new Dictionary<string, string[]> { ["newPassword"] = inMemResult.Errors.Select(e => e.Description).ToArray() });
            }

            await RevokeAllAsync(inMemUser.Id, ct);
            var (_, inMemRefresh, inMemExp) = await IssueAsync(inMemUser, Guid.CreateVersion7(), client, ct);
            logger.LogInformation("User {UserId} changed password; prior refresh sessions revoked", inMemUser.Id);
            return (inMemRefresh, inMemExp);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: true, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new NotFoundException("User");
        }

        DetachTrackedUsers();
        var user = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");

        var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(e => e.Code == "PasswordMismatch"))
                throw new AppValidationException(new Dictionary<string, string[]> { ["currentPassword"] = ["Current password is incorrect."] });
            if (result.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
            throw new AppValidationException(new Dictionary<string, string[]> { ["newPassword"] = result.Errors.Select(e => e.Description).ToArray() });
        }

        await RevokeAllAsync(user.Id, ct);
        var (_, refreshToken, refreshExpiresAt) = await IssueAsync(user, Guid.CreateVersion7(), client, ct);

        await tx.CommitAsync(ct);

        logger.LogInformation("User {UserId} changed password; prior refresh sessions revoked", user.Id);
        return (refreshToken, refreshExpiresAt);
    }

    public async Task<UserDto> UpdateDisplayNameAsync(Guid userId, string displayName, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var inMemUser = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");
            inMemUser.DisplayName = displayName.Trim();
            inMemUser.UpdatedAt = clock.GetUtcNow();
            var inMemResult = await users.UpdateAsync(inMemUser);
            if (!inMemResult.Succeeded)
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["displayName"] = inMemResult.Errors.Select(e => e.Description).DefaultIfEmpty("Unable to update display name.").ToArray(),
                });
            }
            return new UserDto(inMemUser.Id, inMemUser.Email!, inMemUser.DisplayName, inMemUser.CreatedAt, inMemUser.EmailConfirmed);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: true, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new NotFoundException("User");
        }

        DetachTrackedUsers();
        var user = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");
        user.DisplayName = displayName.Trim();
        user.UpdatedAt = clock.GetUtcNow();
        var result = await users.UpdateAsync(user);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["displayName"] = result.Errors.Select(e => e.Description).DefaultIfEmpty("Unable to update display name.").ToArray(),
            });
        }
        await tx.CommitAsync(ct);
        return new UserDto(user.Id, user.Email!, user.DisplayName, user.CreatedAt, user.EmailConfirmed);
    }

    public async Task<IReadOnlyList<SessionDto>> GetActiveSessionsAsync(Guid userId, string? currentRefreshToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var currentHash = string.IsNullOrWhiteSpace(currentRefreshToken) ? null : Hash(currentRefreshToken);

        var active = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.UserId == userId && t.RevokedAt == null && t.ExpiresAt > now)
            .ToListAsync(ct);

        return active
            .GroupBy(t => t.FamilyId)
            .Select(group =>
            {
                var latest = group.OrderByDescending(t => t.CreatedAt).First();
                var createdAt = group.Min(t => t.CreatedAt);
                var isCurrent = currentHash is not null && group.Any(t => t.TokenHash == currentHash);
                return new SessionDto(group.Key, createdAt, latest.ExpiresAt, latest.CreatedByIp, latest.UserAgent, isCurrent);
            })
            .OrderByDescending(s => s.IsCurrent)
            .ThenByDescending(s => s.CreatedAt)
            .ToList();
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid familyId, string? currentRefreshToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var currentHash = string.IsNullOrWhiteSpace(currentRefreshToken) ? null : Hash(currentRefreshToken);

        if (!db.Database.IsRelational())
        {
            var active = await db.RefreshTokens.AsNoTracking()
                .Where(t => t.UserId == userId && t.FamilyId == familyId && t.RevokedAt == null && t.ExpiresAt > now)
                .ToListAsync(ct);

            if (active.Count == 0)
                throw new NotFoundException("Session", familyId);

            var revokingCurrent = currentHash is not null && active.Any(t => t.TokenHash == currentHash);

            await RevokeFamilyForUserAsync(userId, familyId, now, ct);
            logger.LogInformation("User {UserId} revoked session family {FamilyId}", userId, familyId);
            return revokingCurrent;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new NotFoundException("User");
        }

        await db.AcquireUserTransactionLockAsync(RefreshFamilyLockScope, familyId, ct);

        var activeRows = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.UserId == userId && t.FamilyId == familyId && t.RevokedAt == null && t.ExpiresAt > now)
            .Select(t => t.TokenHash)
            .ToListAsync(ct);

        if (activeRows.Count == 0)
            throw new NotFoundException("Session", familyId);

        var isCurrent = currentHash is not null && activeRows.Contains(currentHash, StringComparer.Ordinal);
        await RevokeFamilyForUserAsync(userId, familyId, now, ct);
        await tx.CommitAsync(ct);

        logger.LogInformation("User {UserId} revoked session family {FamilyId}", userId, familyId);
        return isCurrent;
    }

    public async Task LogoutAllAsync(Guid userId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var inMemUser = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");
            var inMemStamp = await users.UpdateSecurityStampAsync(inMemUser);
            if (!inMemStamp.Succeeded)
            {
                if (inMemStamp.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                    throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
                throw new InvalidOperationException("Failed to rotate user security stamp during logout-all.");
            }
            await RevokeAllAsync(userId, ct);
            logger.LogInformation("User {UserId} logged out of all sessions and rotated security stamp", userId);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: true, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw new NotFoundException("User");
        }

        DetachTrackedUsers();
        var user = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");

        var stampResult = await users.UpdateSecurityStampAsync(user);
        if (!stampResult.Succeeded)
        {
            if (stampResult.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
            throw new InvalidOperationException("Failed to rotate user security stamp during logout-all.");
        }

        await RevokeAllAsync(userId, ct);
        await tx.CommitAsync(ct);

        logger.LogInformation("User {UserId} logged out of all sessions and rotated security stamp", userId);
    }

    public async Task DeleteAccountAsync(Guid userId, string currentPassword, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var inMemUser = await users.FindByIdAsync(userId.ToString()) ?? throw new NotFoundException("User");
            if (!await users.CheckPasswordAsync(inMemUser, currentPassword))
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["currentPassword"] = ["Current password is incorrect."],
                });
            }

            await RevokeAllAsync(inMemUser.Id, ct);
            var inMemDelete = await users.DeleteAsync(inMemUser);
            if (!inMemDelete.Succeeded)
            {
                throw new InvalidOperationException("Failed to delete user account.");
            }

            logger.LogInformation("User {UserId} permanently deleted their account", inMemUser.Id);
            return;
        }

        // Fast-fail wrong password without holding an exclusive user lock during PBKDF2 hashing;
        // re-verified inside the transaction below if PasswordHash changed while waiting for FOR UPDATE.
        var preUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        var prePasswordVerified = false;
        if (preUser is not null)
        {
            if (!await users.CheckPasswordAsync(preUser, currentPassword))
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["currentPassword"] = ["Current password is incorrect."],
                });
            }
            prePasswordVerified = true;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Tier 1: Acquire FOR UPDATE on the user row before any child-table writes or cascade DELETE.
        // Because all user-scoped child transactions acquire FOR SHARE on users(id) FIRST (Tier 1) and
        // same-scope advisory locks SECOND (Tier 2), delete vs child write serializes cleanly with zero 40P01 deadlocks.
        if (!await db.AcquireUserRowLockAsync(userId, exclusive: true, ct))
        {
            await tx.RollbackAsync(CancellationToken.None);
            logger.LogInformation("Concurrent DeleteAccountAsync observed user {UserId} already deleted", userId);
            return;
        }

        DetachTrackedUsers();
        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            await tx.RollbackAsync(CancellationToken.None);
            logger.LogInformation("Concurrent DeleteAccountAsync observed user {UserId} already deleted", userId);
            return;
        }

        if (!prePasswordVerified || !string.Equals(preUser!.PasswordHash, user.PasswordHash, StringComparison.Ordinal))
        {
            if (!await users.CheckPasswordAsync(user, currentPassword))
            {
                throw new AppValidationException(new Dictionary<string, string[]>
                {
                    ["currentPassword"] = ["Current password is incorrect."],
                });
            }
        }

        await RevokeAllAsync(user.Id, ct);
        var result = await users.DeleteAsync(user);
        if (!result.Succeeded)
        {
            if (result.Errors.Any(e => e.Code == "ConcurrencyFailure"))
                throw new ConflictException("The account was modified concurrently. Please retry.", "concurrency_conflict");
            throw new InvalidOperationException("Failed to delete user account.");
        }

        await tx.CommitAsync(ct);

        logger.LogInformation("User {UserId} permanently deleted their account", user.Id);
    }

    private void DetachTrackedUsers()
    {
        foreach (var entry in db.ChangeTracker.Entries<ApplicationUser>().ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private async Task RevokeFamilyAsync(Guid familyId, DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.RefreshTokens.Where(t => t.FamilyId == familyId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        }
        else
        {
            var tokens = await db.RefreshTokens.Where(t => t.FamilyId == familyId && t.RevokedAt == null).ToListAsync(ct);
            foreach (var t in tokens) t.RevokedAt = now;
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task RevokeFamilyForUserAsync(Guid userId, Guid familyId, DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.RefreshTokens.Where(t => t.UserId == userId && t.FamilyId == familyId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        }
        else
        {
            var tokens = await db.RefreshTokens
                .Where(t => t.UserId == userId && t.FamilyId == familyId && t.RevokedAt == null)
                .ToListAsync(ct);
            foreach (var t in tokens) t.RevokedAt = now;
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task RevokeAllAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (db.Database.IsRelational())
        {
            await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        }
        else
        {
            var tokens = await db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null).ToListAsync(ct);
            foreach (var t in tokens) t.RevokedAt = now;
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<(AuthResponse, string, DateTimeOffset)> IssueAsync(ApplicationUser user, Guid familyId, ClientInfo client,
        CancellationToken ct, RefreshToken? previous = null)
    {
        var now = clock.GetUtcNow();
        var (response, raw, refresh) = CreateIssuedSession(user, familyId, client, now);
        db.RefreshTokens.Add(refresh);
        if (previous is not null)
        {
            previous.RevokedAt = now;
            previous.ReplacedByTokenId = refresh.Id;
        }
        await db.SaveChangesAsync(ct);

        return (response, raw, refresh.ExpiresAt);
    }

    private (AuthResponse Response, string RawRefreshToken, RefreshToken Entity) CreateIssuedSession(
        ApplicationUser user,
        Guid familyId,
        ClientInfo client,
        DateTimeOffset now)
    {
        var stamp = user.SecurityStamp ?? string.Empty;
        var expires = now.AddMinutes(Jwt.AccessTokenMinutes);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email!),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("name", user.DisplayName),
            new(FamilyIdClaim, familyId.ToString()),
            new(SecurityStampClaim, stamp),
        };
        var token = new JwtSecurityToken(Jwt.Issuer, Jwt.Audience, claims, now.UtcDateTime, expires.UtcDateTime,
            new SigningCredentials(Jwt.GetKey(), SecurityAlgorithms.HmacSha256));
        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var refresh = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = Hash(raw),
            FamilyId = familyId,
            SecurityStamp = string.IsNullOrEmpty(stamp) ? null : stamp,
            CreatedAt = now,
            ExpiresAt = now.AddDays(Jwt.RefreshTokenDays),
            CreatedByIp = client.IpAddress,
            UserAgent = client.UserAgent is { Length: > 512 } ua ? ua[..512] : client.UserAgent,
        };
        var response = new AuthResponse(accessToken, expires, new UserDto(user.Id, user.Email!, user.DisplayName, user.CreatedAt, user.EmailConfirmed));
        return (response, raw, refresh);
    }

    private static bool SecurityStampsMatch(string? tokenStamp, string? userStamp) =>
        !string.IsNullOrEmpty(tokenStamp) &&
        !string.IsNullOrEmpty(userStamp) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tokenStamp), Encoding.UTF8.GetBytes(userStamp));

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
