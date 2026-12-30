using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Notifications;

/// <summary>
/// Application service backing authenticated email configuration/verification/test/consent endpoints
/// and anonymous token-scoped unsubscribe endpoints.
/// Preserves Tier 1 (users) -> Tier 2 (user_profile advisory) -> Tier 3c (notification_preferences) locking.
/// </summary>
public sealed class EmailNotificationApiService(
    IAppDbContext db,
    ICurrentUser currentUser,
    TimeProvider clock,
    ReminderScheduler scheduler,
    IEmailNotificationConfig emailConfig,
    IEmailDeliveryAvailabilityService availabilityService,
    IEmailVerificationSender verificationSender,
    IEmailUnsubscribeTokenService unsubscribeTokens,
    IEmailConfigDiagnosticsProvider? diagnosticsProvider = null)
{
    private const string UserProfileLockScope = "user_profile";
    private const string NotificationPreferencesUniqueIndex = "ix_notification_preferences_user_id";

    private Guid UserId => currentUser.UserId;

    public async Task<EmailConfigDto> GetConfigAsync(CancellationToken ct)
    {
        var availability = await availabilityService.GetAvailabilityAsync(ct);
        var emailConfirmed = await db.UserInfos.AsNoTracking()
            .Where(u => u.Id == UserId)
            .Select(u => (bool?)u.EmailConfirmed)
            .FirstOrDefaultAsync(ct) ?? false;

        var prefs = await db.NotificationPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == UserId, ct);

        return BuildDto(availability, emailConfirmed, prefs);
    }

    public async Task<EmailVerificationSendResponseDto> SendVerificationEmailAsync(CancellationToken ct)
    {
        var locale = await db.UserPreferences.AsNoTracking()
            .Where(p => p.UserId == UserId)
            .Select(p => p.Language)
            .FirstOrDefaultAsync(ct) ?? "en";

        var result = await verificationSender.SendVerificationEmailAsync(UserId, locale, ct);
        return result.Status switch
        {
            EmailVerificationSendStatus.Sent => new EmailVerificationSendResponseDto("sent"),
            EmailVerificationSendStatus.AlreadyVerified => new EmailVerificationSendResponseDto("already_verified"),
            EmailVerificationSendStatus.UserNotFound => throw new NotFoundException("User"),
            EmailVerificationSendStatus.Unavailable or
            EmailVerificationSendStatus.TransientFailure or
            EmailVerificationSendStatus.PermanentFailure =>
                throw new ServiceUnavailableException("Verification email delivery is currently unavailable.", "email_unavailable"),
            _ => throw new ServiceUnavailableException("Verification email delivery is currently unavailable.", "email_unavailable"),
        };
    }

    public async Task SendTestEmailAsync(CancellationToken ct)
    {
        var availability = await availabilityService.GetAvailabilityAsync(ct);
        if (!availability.CanDeliver)
        {
            throw new ServiceUnavailableException("Email notification delivery is currently unavailable.", "email_unavailable");
        }

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Tier 1: users FOR SHARE prevents concurrent account deletion from causing FK violation 23503 on outbox insert.
            if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw new NotFoundException("User");
            }

            await EnqueueTestEmailCoreAsync(ct);
            await tx.CommitAsync(ct);
            return;
        }

        await EnqueueTestEmailCoreAsync(ct);
    }

    private async Task EnqueueTestEmailCoreAsync(CancellationToken ct)
    {
        var user = await db.UserInfos.AsNoTracking()
            .Where(u => u.Id == UserId)
            .Select(u => new { u.EmailConfirmed })
            .FirstOrDefaultAsync(ct) ?? throw new NotFoundException("User");

        if (emailConfig.RequireVerifiedEmail && !user.EmailConfirmed)
        {
            throw new ConflictException("Verify your email address before sending test emails.", "email_not_verified");
        }

        var prefs = await db.NotificationPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == UserId, ct);

        if (prefs?.EmailUnsubscribedAt is not null)
        {
            throw new ConflictException("Email notifications are currently unsubscribed.", "email_unsubscribed");
        }

        if (prefs?.EmailDeliverySuppressedAt is not null)
        {
            throw new ConflictException("Email delivery is suppressed due to repeated permanent bounces.", "email_delivery_suppressed");
        }

        var language = await db.UserPreferences.AsNoTracking()
            .Where(p => p.UserId == UserId)
            .Select(p => p.Language)
            .FirstOrDefaultAsync(ct) ?? "en";

        var now = clock.GetUtcNow();
        db.NotificationOutbox.Add(DueNotificationProcessor.CreateTest(UserId, language, NotificationChannel.Email, now));
        await db.SaveChangesAsync(ct);
    }

    public async Task<EmailUnsubscribeResultDto> UnsubscribeByTokenAsync(string token, CancellationToken ct)
    {
        if (!unsubscribeTokens.TryValidateToken(token, out var payload) || payload is null)
        {
            throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
        }

        var now = clock.GetUtcNow();
        bool alreadyUnsubscribed;

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(payload.UserId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
            }

            await db.AcquireUserTransactionLockAsync(UserProfileLockScope, payload.UserId, ct);
            var prefs = await LoadOrCreateLockedPreferencesAsync(payload.UserId, ct);

            if (prefs.EmailUnsubscribedAt is not null)
            {
                alreadyUnsubscribed = true;
            }
            else if (prefs.EmailConsentUpdatedAt is { } consentAt && payload.IssuedAtUtc < consentAt)
            {
                // Token was minted before a subsequent explicit resubscribe/opt-in action.
                await tx.RollbackAsync(CancellationToken.None);
                throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
            }
            else
            {
                prefs.MarkEmailUnsubscribed(now);
                await db.SaveChangesAsync(ct);
                alreadyUnsubscribed = false;
            }

            await tx.CommitAsync(ct);
        }
        else
        {
            var userExists = await db.UserInfos.AsNoTracking().AnyAsync(u => u.Id == payload.UserId, ct);
            if (!userExists)
            {
                throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
            }

            var prefs = await LoadOrCreateLockedPreferencesAsync(payload.UserId, ct);
            if (prefs.EmailUnsubscribedAt is not null)
            {
                alreadyUnsubscribed = true;
            }
            else if (prefs.EmailConsentUpdatedAt is { } consentAt && payload.IssuedAtUtc < consentAt)
            {
                throw new BadRequestException("Invalid or expired unsubscribe token.", "invalid_token");
            }
            else
            {
                prefs.MarkEmailUnsubscribed(now);
                await db.SaveChangesAsync(ct);
                alreadyUnsubscribed = false;
            }
        }

        if (!alreadyUnsubscribed)
        {
            try
            {
                await scheduler.ReconcileUserAsync(payload.UserId, ct);
            }
            catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
            {
                db.ClearChangeTracker();
            }
        }

        return new EmailUnsubscribeResultDto(Unsubscribed: true, AlreadyUnsubscribed: alreadyUnsubscribed);
    }

    public async Task<EmailConfigDto> ResubscribeAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await MutateLockedPreferencesAsync(prefs => prefs.ResubscribeEmail(now), ct);
        await ReconcileAfterMutationAsync(ct);
        return await GetConfigAsync(ct);
    }

    public async Task<EmailConfigDto> ClearDeliverySuppressionAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await MutateLockedPreferencesAsync(prefs => prefs.ClearEmailDeliverySuppression(now), ct);
        await ReconcileAfterMutationAsync(ct);
        return await GetConfigAsync(ct);
    }

    private async Task MutateLockedPreferencesAsync(Action<NotificationPreferences> mutate, CancellationToken ct)
    {
        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                    {
                        throw new NotFoundException("User");
                    }

                    await db.AcquireUserTransactionLockAsync(UserProfileLockScope, UserId, ct);
                    var prefs = await LoadOrCreateLockedPreferencesAsync(UserId, ct);
                    mutate(prefs);
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsPreferencesConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    db.ClearChangeTracker();
                }
            }
            else
            {
                try
                {
                    var prefs = await LoadOrCreateLockedPreferencesAsync(UserId, ct);
                    mutate(prefs);
                    await db.SaveChangesAsync(ct);
                    return;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsPreferencesConflict(ex))
                {
                    db.ClearChangeTracker();
                }
            }
        }
    }

    private async Task<NotificationPreferences> LoadOrCreateLockedPreferencesAsync(Guid userId, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            var lockedId = await db.EnsureAndLockNotificationPreferencesAsync(userId, ct);
            if (lockedId is { } id)
            {
                return await db.NotificationPreferences.SingleAsync(p => p.Id == id, ct);
            }
        }

        var existing = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (existing is not null)
        {
            return existing;
        }

        var created = new NotificationPreferences { UserId = userId };
        db.NotificationPreferences.Add(created);
        return created;
    }

    private async Task ReconcileAfterMutationAsync(CancellationToken ct)
    {
        try
        {
            await scheduler.ReconcileUserAsync(UserId, ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
        {
            db.ClearChangeTracker();
            throw new NotFoundException("User");
        }
    }

    private bool IsPreferencesConflict(DbUpdateException ex) =>
        (ex is DbUpdateConcurrencyException concurrency &&
         concurrency.Entries.Count > 0 &&
         concurrency.Entries.All(e => e.Entity is NotificationPreferences)) ||
        db.IsUniqueConstraintViolation(ex, NotificationPreferencesUniqueIndex);

    private EmailConfigDto BuildDto(EmailDeliveryAvailability availability, bool emailConfirmed, NotificationPreferences? prefs)
    {
        var diagnostics = diagnosticsProvider?.GetDiagnostics(EmailConfigDiagnosticValues.Services.Api);
        return new EmailConfigDto(
            availability.Enabled,
            availability.IsConfigured,
            availability.ConfigurationStatus,
            availability.CanDeliver,
            availability.Reason,
            availability.CooldownUntil,
            emailConfig.RequireVerifiedEmail,
            emailConfirmed,
            prefs?.EmailUnsubscribedAt,
            prefs?.EmailDeliverySuppressedAt,
            prefs?.EmailDeliverySuppressionReason,
            prefs?.EmailFailureCount ?? 0,
            prefs?.EmailLastDeliveredAt,
            diagnostics?.ConfigFingerprint,
            diagnostics?.ConfigSource,
            diagnostics?.EffectiveSecurityMode,
            diagnostics?.CredentialMode,
            diagnostics?.InvalidSettingKey);
    }
}
