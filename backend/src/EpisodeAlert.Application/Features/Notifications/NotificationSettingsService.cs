using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Notifications;

public sealed class NotificationSettingsService(
    IAppDbContext db,
    ICurrentUser currentUser,
    TimeProvider clock,
    ReminderScheduler scheduler,
    IPushConfiguration pushConfig,
    IEmailNotificationConfig? emailConfig = null)
{
    private const string NotificationPreferencesUniqueIndex = "ix_notification_preferences_user_id";
    private const string UserPreferencesPrimaryKey = "pk_user_preferences";
    private const string ReminderRuleUniqueIndex = "ix_reminder_rules_user_id_offset_minutes_notification_channel";
    private const string NotificationDeviceEndpointUniqueIndex = "ix_notification_devices_push_endpoint";
    private const string UserProfileLockScope = "user_profile";
    private const string ReminderRulesLockScope = "reminder_rules";

    private Guid UserId => currentUser.UserId;

    // ---------- preferences ----------
    public async Task<NotificationPreferencesDto> GetPreferencesAsync(CancellationToken ct)
    {
        var np = await db.NotificationPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == UserId, ct)
                 ?? new NotificationPreferences { UserId = UserId };
        var up = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == UserId, ct)
                 ?? new UserPreferences { UserId = UserId, UpdatedAt = clock.GetUtcNow() };
        return ToDto(np, up);
    }

    public async Task<NotificationPreferencesDto> UpdatePreferencesAsync(NotificationPreferencesDto dto, CancellationToken ct)
    {
        async Task<NotificationPreferencesDto> ApplyAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(UserProfileLockScope, UserId, ct);
            }

            var (np, up) = await LoadPreferencesLockedAsync(ct);
            try
            {
                var wasEmailPreferred = np.PreferredChannels.Contains(NotificationChannel.Email);
                var willEmailBePreferred = dto.Channels.Contains(NotificationChannel.Email);
                if (willEmailBePreferred && !wasEmailPreferred && emailConfig is { RequireVerifiedEmail: true })
                {
                    var emailConfirmed = await db.UserInfos.AsNoTracking()
                        .Where(u => u.Id == UserId)
                        .Select(u => (bool?)u.EmailConfirmed)
                        .FirstOrDefaultAsync(ct) ?? false;
                    if (!emailConfirmed)
                    {
                        throw new ConflictException(
                            "Verify your email address before enabling email notifications.",
                            "email_not_verified");
                    }
                }

                np.Enabled = dto.Enabled;
                np.PreferredChannels = dto.Channels.Append(NotificationChannel.InApp).Distinct().OrderBy(c => c).ToList();
                np.AiredNotificationsEnabled = dto.AiredNotificationsEnabled;
                np.ReleaseChangeNotificationsEnabled = dto.ReleaseChangeNotificationsEnabled;
                if (willEmailBePreferred != wasEmailPreferred)
                {
                    np.RecordEmailConsentUpdated(clock.GetUtcNow());
                }

                up.QuietHoursEnabled = dto.QuietHoursEnabled;
                up.QuietHoursStart = TimeOnly.ParseExact(dto.QuietHoursStart, "HH:mm");
                up.QuietHoursEnd = TimeOnly.ParseExact(dto.QuietHoursEnd, "HH:mm");
                up.UpdatedAt = clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
                return ToDto(np, up);
            }
            catch (DbUpdateException ex) when (IsPreferencesConflict(ex))
            {
                db.Detach(np);
                db.Detach(up);
                throw;
            }
        }

        NotificationPreferencesDto result;
        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    result = await ApplyAsync();
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsPreferencesConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
            }
            else
            {
                try
                {
                    result = await ApplyAsync();
                    break;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsPreferencesConflict(ex))
                {
                }
            }
        }

        try
        {
            await scheduler.ReconcileUserAsync(UserId, ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
        {
            db.ClearChangeTracker();
            throw new NotFoundException("User");
        }
        return result;
    }

    private bool IsPreferencesConflict(DbUpdateException ex) =>
        (ex is DbUpdateConcurrencyException concurrency &&
         concurrency.Entries.Count > 0 &&
         concurrency.Entries.All(e => e.Entity is NotificationPreferences or UserPreferences)) ||
        db.IsUniqueConstraintViolation(ex, NotificationPreferencesUniqueIndex, UserPreferencesPrimaryKey);

    private async Task<(NotificationPreferences, UserPreferences)> LoadPreferencesLockedAsync(CancellationToken ct)
    {
        NotificationPreferences? np;
        if (db.Database.IsRelational())
        {
            var lockedPrefsId = await db.EnsureAndLockNotificationPreferencesAsync(UserId, ct);
            np = lockedPrefsId is { } id
                ? await db.NotificationPreferences.SingleAsync(p => p.Id == id, ct)
                : await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == UserId, ct);
        }
        else
        {
            np = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == UserId, ct);
        }

        if (np is null) { np = new NotificationPreferences { UserId = UserId }; db.NotificationPreferences.Add(np); }
        var up = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == UserId, ct);
        if (up is null) { up = new UserPreferences { UserId = UserId, UpdatedAt = clock.GetUtcNow() }; db.UserPreferences.Add(up); }
        return (np, up);
    }

    private static NotificationPreferencesDto ToDto(NotificationPreferences np, UserPreferences up) => new(
        np.Enabled, np.PreferredChannels.Append(NotificationChannel.InApp).Distinct().OrderBy(c => c).ToList(),
        np.AiredNotificationsEnabled, np.ReleaseChangeNotificationsEnabled,
        up.QuietHoursEnabled, up.QuietHoursStart.ToHhMm(), up.QuietHoursEnd.ToHhMm());

    // ---------- reminder rules ----------
    public async Task<IReadOnlyList<ReminderRuleDto>> GetRulesAsync(CancellationToken ct) =>
        await db.ReminderRules.AsNoTracking().Where(r => r.UserId == UserId)
            .OrderByDescending(r => r.OffsetMinutes)
            .Select(r => new ReminderRuleDto(r.Id, r.OffsetMinutes, r.IsEnabled, r.NotificationChannel, r.CreatedAt))
            .ToListAsync(ct);

    public async Task<ReminderRuleDto> CreateRuleAsync(ReminderRuleRequest request, CancellationToken ct)
    {
        ReminderRule rule;
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                throw new NotFoundException("User");
            await db.AcquireUserTransactionLockAsync(ReminderRulesLockScope, UserId, ct);
            rule = await CreateRuleCoreAsync(request, tx, ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            rule = await CreateRuleCoreAsync(request, tx: null, ct);
        }

        try
        {
            await scheduler.ReconcileUserAsync(UserId, ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
        {
            db.ClearChangeTracker();
            throw new NotFoundException("User");
        }
        return new ReminderRuleDto(rule.Id, rule.OffsetMinutes, rule.IsEnabled, rule.NotificationChannel, rule.CreatedAt);
    }

    private async Task<ReminderRule> CreateRuleCoreAsync(
        ReminderRuleRequest request,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx,
        CancellationToken ct)
    {
        var count = await db.ReminderRules.CountAsync(r => r.UserId == UserId, ct);
        if (count >= ReminderRule.MaxRulesPerUser)
            throw new ConflictException($"At most {ReminderRule.MaxRulesPerUser} reminder rules are allowed.", "rule_limit_reached");
        if (request.Channel == NotificationChannel.Email && request.IsEnabled && emailConfig is { RequireVerifiedEmail: true })
        {
            var emailConfirmed = await db.UserInfos.AsNoTracking()
                .Where(u => u.Id == UserId)
                .Select(u => (bool?)u.EmailConfirmed)
                .FirstOrDefaultAsync(ct) ?? false;
            if (!emailConfirmed)
            {
                throw new ConflictException(
                    "Verify your email address before enabling email reminder rules.",
                    "email_not_verified");
            }
        }

        await EnsureUniqueAsync(request, null, ct);

        var now = clock.GetUtcNow();
        var rule = new ReminderRule
        {
            UserId = UserId,
            OffsetMinutes = request.OffsetMinutes,
            IsEnabled = request.IsEnabled,
            NotificationChannel = request.Channel,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ReminderRules.Add(rule);
        try
        {
            await db.SaveChangesAsync(ct);
            return rule;
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, ReminderRuleUniqueIndex))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            db.Detach(rule);
            throw new ConflictException("A reminder rule with this offset and channel already exists.", "duplicate_rule");
        }
    }

    public async Task<ReminderRuleDto> UpdateRuleAsync(Guid id, ReminderRuleRequest request, CancellationToken ct)
    {
        ReminderRule rule;
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                throw new NotFoundException("User");
            await db.AcquireUserTransactionLockAsync(ReminderRulesLockScope, UserId, ct);
            rule = await UpdateRuleCoreAsync(id, request, tx, ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            rule = await UpdateRuleCoreAsync(id, request, tx: null, ct);
        }

        try
        {
            await scheduler.ReconcileUserAsync(UserId, ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || db.IsForeignKeyViolation(ex))
        {
            db.ClearChangeTracker();
            throw new NotFoundException("User");
        }
        return new ReminderRuleDto(rule.Id, rule.OffsetMinutes, rule.IsEnabled, rule.NotificationChannel, rule.CreatedAt);
    }

    private async Task<ReminderRule> UpdateRuleCoreAsync(
        Guid id,
        ReminderRuleRequest request,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx,
        CancellationToken ct)
    {
        var rule = await db.ReminderRules.FirstOrDefaultAsync(r => r.Id == id && r.UserId == UserId, ct)
                   ?? throw new NotFoundException("Reminder rule", id);
        if (request.Channel == NotificationChannel.Email && request.IsEnabled && emailConfig is { RequireVerifiedEmail: true })
        {
            var emailConfirmed = await db.UserInfos.AsNoTracking()
                .Where(u => u.Id == UserId)
                .Select(u => (bool?)u.EmailConfirmed)
                .FirstOrDefaultAsync(ct) ?? false;
            if (!emailConfirmed)
            {
                throw new ConflictException(
                    "Verify your email address before enabling email reminder rules.",
                    "email_not_verified");
            }
        }

        await EnsureUniqueAsync(request, id, ct);
        var now = clock.GetUtcNow();
        var wasEnabled = rule.IsEnabled;
        var timingChanged = rule.OffsetMinutes != request.OffsetMinutes || rule.NotificationChannel != request.Channel;
        rule.OffsetMinutes = request.OffsetMinutes;
        rule.IsEnabled = request.IsEnabled;
        rule.NotificationChannel = request.Channel;
        rule.UpdatedAt = now;
        var reason = (!request.IsEnabled && wasEnabled)
            ? Domain.Services.ShowNotificationPolicy.ReasonRuleDisabled
            : timingChanged
                ? Domain.Services.ShowNotificationPolicy.ReasonRuleChanged
                : null;
        if (reason is not null)
        {
            await CancelPendingRuleNotificationsAsync(id, reason, now, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return rule;
        }
        catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, ReminderRuleUniqueIndex))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            db.Detach(rule);
            throw new ConflictException("A reminder rule with this offset and channel already exists.", "duplicate_rule");
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is ReminderRule))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            db.Detach(rule);
            throw new NotFoundException("Reminder rule", id);
        }
    }

    public async Task DeleteRuleAsync(Guid id, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                throw new NotFoundException("User");
            await db.AcquireUserTransactionLockAsync(ReminderRulesLockScope, UserId, ct);
            await DeleteRuleCoreAsync(id, tx, ct);
            await tx.CommitAsync(ct);
        }
        else
        {
            await DeleteRuleCoreAsync(id, tx: null, ct);
        }
    }

    private async Task DeleteRuleCoreAsync(
        Guid id,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx,
        CancellationToken ct)
    {
        var rule = await db.ReminderRules.FirstOrDefaultAsync(r => r.Id == id && r.UserId == UserId, ct)
                   ?? throw new NotFoundException("Reminder rule", id);
        await CancelPendingRuleNotificationsAsync(id, Domain.Services.ShowNotificationPolicy.ReasonRuleRemoved, clock.GetUtcNow(), ct);
        db.ReminderRules.Remove(rule);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is ReminderRule))
        {
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            db.Detach(rule);
            throw new NotFoundException("Reminder rule", id);
        }
    }

    private async Task CancelPendingRuleNotificationsAsync(Guid ruleId, string reason, DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            // Strict Tier 2 DAG: reminder_rules -> reminder_reconcile -> Tier 3 scheduled_notifications (ORDER BY id FOR UPDATE).
            await db.AcquireUserTransactionLockAsync(ReminderScheduler.ReconcileLockScope, UserId, ct);
        }

        var lockedIds = await db.LockPendingRuleNotificationIdsAsync(ruleId, ct);
        List<ScheduledNotification> pending;
        if (lockedIds is not null)
        {
            pending = lockedIds.Count == 0
                ? []
                : await db.ScheduledNotifications
                    .Where(s => lockedIds.Contains(s.Id) && s.Status == ScheduledNotificationStatus.Pending)
                    .OrderBy(s => s.Id)
                    .ToListAsync(ct);
        }
        else
        {
            pending = await db.ScheduledNotifications
                .Where(s => s.ReminderRuleId == ruleId && s.Status == ScheduledNotificationStatus.Pending)
                .OrderBy(s => s.Id)
                .ToListAsync(ct);
        }

        foreach (var p in pending)
        {
            p.Cancel(reason, now);
        }
    }

    private async Task EnsureUniqueAsync(ReminderRuleRequest request, Guid? excludeId, CancellationToken ct)
    {
        var duplicate = await db.ReminderRules.AnyAsync(r => r.UserId == UserId && r.OffsetMinutes == request.OffsetMinutes &&
                                                             r.NotificationChannel == request.Channel && r.Id != excludeId, ct);
        if (duplicate) throw new ConflictException("A reminder rule with this offset and channel already exists.", "duplicate_rule");
    }

    // ---------- devices ----------
    public async Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(CancellationToken ct) =>
        await db.NotificationDevices.AsNoTracking().Where(d => d.UserId == UserId).OrderByDescending(d => d.CreatedAt)
            .Select(d => new DeviceDto(d.Id, d.DeviceType, d.IsActive, d.CreatedAt, d.LastUsedAt, d.UserAgent)).ToListAsync(ct);

    public async Task<DeviceDto> RegisterDeviceAsync(RegisterDeviceRequest request, CancellationToken ct)
    {
        if (!await Validation.PushEndpointSecurity.IsSafeRegistrationDestinationAsync(request.Endpoint, ct))
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["endpoint"] = ["Push endpoint must be a public https URL that does not resolve to a private or reserved IP address."],
            });
        }

        async Task<DeviceDto> RegisterCoreAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(UserProfileLockScope, UserId, ct);
            }

            var now = clock.GetUtcNow();
            var device = await db.NotificationDevices.FirstOrDefaultAsync(d => d.PushEndpoint == request.Endpoint, ct);
            var isNewDevice = device is null;
            if (device is null || device.UserId != UserId)
            {
                var userDeviceCount = await db.NotificationDevices.CountAsync(d => d.UserId == UserId, ct);
                if (userDeviceCount >= NotificationDevice.MaxDevicesPerUser)
                {
                    throw new ConflictException(
                        $"At most {NotificationDevice.MaxDevicesPerUser} push devices are allowed.",
                        "device_limit_reached");
                }
            }

            if (device is null)
            {
                device = new NotificationDevice { CreatedAt = now, PushEndpoint = request.Endpoint };
                db.NotificationDevices.Add(device);
            }

            ApplyDeviceFields(device, UserId, request);

            var np = await db.NotificationPreferences.FirstOrDefaultAsync(p => p.UserId == UserId, ct);
            if (np is not null && !np.PreferredChannels.Contains(NotificationChannel.WebPush))
                np.PreferredChannels = [.. np.PreferredChannels, NotificationChannel.WebPush];

            var currentTx = db.Database.CurrentTransaction;
            var savepointName = currentTx is not null && db.Database.IsRelational()
                ? $"sp_reg_dev_{Guid.NewGuid():N}"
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
                return new DeviceDto(device.Id, device.DeviceType, device.IsActive, device.CreatedAt, device.LastUsedAt, device.UserAgent);
            }
            catch (DbUpdateException ex) when (isNewDevice && db.IsUniqueConstraintViolation(ex, NotificationDeviceEndpointUniqueIndex))
            {
                if (savepointName is not null)
                {
                    await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                }

                db.Detach(device);
                if (np is not null) db.Detach(np);
                throw;
            }
            catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0 && ex.Entries.All(e => e.Entity is NotificationDevice or NotificationPreferences))
            {
                if (savepointName is not null)
                {
                    await currentTx!.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                    await currentTx.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                }

                db.Detach(device);
                if (np is not null) db.Detach(np);
                throw;
            }
        }

        bool IsDeviceConflict(DbUpdateException ex) =>
            (ex is DbUpdateConcurrencyException concurrency &&
             concurrency.Entries.Count > 0 &&
             concurrency.Entries.All(e => e.Entity is NotificationDevice or NotificationPreferences)) ||
            db.IsUniqueConstraintViolation(ex, NotificationDeviceEndpointUniqueIndex);

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    var dto = await RegisterCoreAsync();
                    await tx.CommitAsync(ct);
                    return dto;
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsDeviceConflict(ex))
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }
            }
            else
            {
                try
                {
                    return await RegisterCoreAsync();
                }
                catch (DbUpdateException ex) when (attempt < maxAttempts && IsDeviceConflict(ex))
                {
                }
            }
        }
    }

    private static void ApplyDeviceFields(NotificationDevice device, Guid userId, RegisterDeviceRequest request)
    {
        // An endpoint belongs to one browser profile; re-registration moves it to the current user.
        device.UserId = userId;
        device.DeviceType = request.DeviceType;
        device.PublicKey = request.Keys.P256dh;
        device.AuthKey = request.Keys.Auth;
        device.UserAgent = request.UserAgent;
        device.IsActive = true;
        device.FailureCount = 0;
    }

    public async Task DeleteDeviceAsync(Guid id, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(UserId, exclusive: false, ct))
                throw new NotFoundException("User");
            await db.AcquireUserTransactionLockAsync(UserProfileLockScope, UserId, ct);
            var deleted = await db.NotificationDevices.Where(d => d.Id == id && d.UserId == UserId).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            if (deleted == 0)
            {
                throw new NotFoundException("Device", id);
            }
            return;
        }

        var device = await db.NotificationDevices.FirstOrDefaultAsync(d => d.Id == id && d.UserId == UserId, ct)
                     ?? throw new NotFoundException("Device", id);
        db.NotificationDevices.Remove(device);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Detach(device);
            throw new NotFoundException("Device", id);
        }
    }

    public async Task<PushConfigDto> GetPushConfigAsync(CancellationToken ct)
    {
        var key = await pushConfig.GetPublicKeyAsync(ct);
        return new PushConfigDto(key is not null, key);
    }

    // ---------- feed ----------
    public async Task<PagedResult<ScheduledNotificationDto>> GetUpcomingAsync(PageRequest page, CancellationToken ct)
    {
        var query = db.ScheduledNotifications.AsNoTracking()
            .Where(s => s.UserId == UserId && s.Status == ScheduledNotificationStatus.Pending);
        var total = await query.CountAsync(ct);
        if (total == 0 || page.SkipLong >= total)
        {
            return new PagedResult<ScheduledNotificationDto>([], page.SafePage, page.SafePageSize, total);
        }
        var items = await query.OrderBy(s => s.DueAtUtc).ThenBy(s => s.Id).Skip(page.Skip).Take(page.SafePageSize)
            .Select(s => new ScheduledNotificationDto(
                s.Id, s.NotificationType, s.Channel, s.DueAtUtc, s.Status,
                s.EpisodeRelease!.Episode!.ShowId, s.EpisodeRelease.Episode.Show!.Title,
                s.EpisodeRelease.Episode.SeasonNumber, s.EpisodeRelease.Episode.EpisodeNumber, s.EpisodeRelease.Episode.Name,
                s.EpisodeRelease.ScheduledAtUtc, s.EpisodeRelease.CountryCode, s.OffsetMinutes))
            .ToListAsync(ct);
        return new PagedResult<ScheduledNotificationDto>(items, page.SafePage, page.SafePageSize, total);
    }

    public Task<PagedResult<NotificationHistoryDto>> GetHistoryAsync(
        NotificationType? type,
        PageRequest page,
        bool unreadOnly,
        CancellationToken ct) =>
        GetHistoryAsync(type, page, unreadOnly, channel: null, ct);

    public async Task<PagedResult<NotificationHistoryDto>> GetHistoryAsync(
        NotificationType? type,
        PageRequest page,
        bool unreadOnly = false,
        NotificationChannel? channel = null,
        CancellationToken ct = default)
    {
        if (channel is not null && !Enum.IsDefined(channel.Value))
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["channel"] = ["Invalid notification channel."],
            });
        }
        if (unreadOnly && channel is not null && channel != NotificationChannel.InApp)
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["unreadOnly"] = ["Unread filtering is only supported for in_app notifications."],
            });
        }

        var query = db.NotificationHistory.AsNoTracking().Where(h => h.UserId == UserId);
        if (unreadOnly)
        {
            query = query.Where(h => h.Channel == NotificationChannel.InApp && h.ReadAt == null);
        }
        else if (channel is not null)
        {
            query = query.Where(h => h.Channel == channel.Value);
        }
        if (type is not null) query = query.Where(h => h.NotificationType == type);
        var total = await query.CountAsync(ct);
        if (total == 0 || page.SkipLong >= total)
        {
            return new PagedResult<NotificationHistoryDto>([], page.SafePage, page.SafePageSize, total);
        }
        var items = await query.OrderByDescending(h => h.SentAt).ThenByDescending(h => h.Id).Skip(page.Skip).Take(page.SafePageSize)
            .Select(h => new NotificationHistoryDto(h.Id, h.NotificationType, h.Channel, h.Title, h.Body, h.Url,
                h.ShowId, h.EpisodeReleaseId, h.SentAt, h.DeliveryStatus, h.ReadAt))
            .ToListAsync(ct);
        return new PagedResult<NotificationHistoryDto>(items, page.SafePage, page.SafePageSize, total);
    }

    public async Task<CountDto> GetUnreadCountAsync(CancellationToken ct) =>
        new(await db.NotificationHistory.CountAsync(h => h.UserId == UserId && h.Channel == NotificationChannel.InApp && h.ReadAt == null, ct));

    public async Task MarkReadAsync(Guid id, CancellationToken ct)
    {
        var entry = await db.NotificationHistory.FirstOrDefaultAsync(h => h.Id == id && h.UserId == UserId, ct)
                    ?? throw new NotFoundException("Notification", id);
        if (entry.Channel != NotificationChannel.InApp)
        {
            throw new AppValidationException(new Dictionary<string, string[]>
            {
                ["channel"] = ["Only in-app notifications can be marked as read."],
            });
        }
        entry.ReadAt ??= clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkAllReadAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (db.Database.IsRelational())
        {
            await db.NotificationHistory.Where(h => h.UserId == UserId && h.Channel == NotificationChannel.InApp && h.ReadAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.ReadAt, now), ct);
        }
        else
        {
            var unread = await db.NotificationHistory.Where(h => h.UserId == UserId && h.Channel == NotificationChannel.InApp && h.ReadAt == null).ToListAsync(ct);
            foreach (var h in unread) h.ReadAt = now;
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task SendTestAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var language = await db.UserPreferences.Where(p => p.UserId == UserId).Select(p => p.Language).FirstOrDefaultAsync(ct) ?? "en";
        var hasPush = await db.NotificationDevices.AnyAsync(d => d.UserId == UserId && d.IsActive, ct);
        db.NotificationOutbox.Add(DueNotificationProcessor.CreateTest(UserId, language,
            hasPush ? NotificationChannel.WebPush : NotificationChannel.InApp, now));
        await db.SaveChangesAsync(ct);
    }
}
