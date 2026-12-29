using System.Text.RegularExpressions;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Domain.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace EpisodeAlert.Infrastructure.Persistence;

public class ApplicationUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class AppSecret
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options), IAppDbContext, IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<UserPreferences> UserPreferences => Set<UserPreferences>();
    public DbSet<UserRegion> UserRegions => Set<UserRegion>();
    public DbSet<Show> Shows => Set<Show>();
    public DbSet<ShowExternalId> ShowExternalIds => Set<ShowExternalId>();
    public DbSet<Season> Seasons => Set<Season>();
    public DbSet<Episode> Episodes => Set<Episode>();
    public DbSet<EpisodeSourceObservation> EpisodeSourceObservations => Set<EpisodeSourceObservation>();
    public DbSet<EpisodeRelease> EpisodeReleases => Set<EpisodeRelease>();
    public DbSet<StreamingPlatform> StreamingPlatforms => Set<StreamingPlatform>();
    public DbSet<PlatformAvailability> PlatformAvailability => Set<PlatformAvailability>();
    public DbSet<UserShow> UserShows => Set<UserShow>();
    public DbSet<UserEpisodeProgress> UserEpisodeProgress => Set<UserEpisodeProgress>();
    public DbSet<NotificationPreferences> NotificationPreferences => Set<NotificationPreferences>();
    public DbSet<ReminderRule> ReminderRules => Set<ReminderRule>();
    public DbSet<NotificationDevice> NotificationDevices => Set<NotificationDevice>();
    public DbSet<ScheduledNotification> ScheduledNotifications => Set<ScheduledNotification>();
    public DbSet<ReleaseEvent> ReleaseEvents => Set<ReleaseEvent>();
    public DbSet<NotificationOutboxMessage> NotificationOutbox => Set<NotificationOutboxMessage>();
    public DbSet<NotificationHistoryEntry> NotificationHistory => Set<NotificationHistoryEntry>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserCalendarFeed> UserCalendarFeeds => Set<UserCalendarFeed>();
    public DbSet<UserStreamingService> UserStreamingServices => Set<UserStreamingService>();
    public DbSet<SmtpCircuitBreakerState> SmtpCircuitBreakerStates => Set<SmtpCircuitBreakerState>();
    public DbSet<AppSecret> AppSecrets => Set<AppSecret>();

    public IQueryable<UserInfo> UserInfos =>
        Users.AsNoTracking().Select(u => new UserInfo
        {
            Id = u.Id,
            Email = u.Email!,
            DisplayName = u.DisplayName,
            CreatedAt = u.CreatedAt,
            EmailConfirmed = u.EmailConfirmed,
        });

    public void Detach(object entity) => Entry(entity).State = EntityState.Detached;

    public void DetachUnchanged<TEntity>() where TEntity : class
    {
        foreach (var entry in ChangeTracker.Entries<TEntity>().Where(e => e.State == EntityState.Unchanged).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    public void ClearChangeTracker() => ChangeTracker.Clear();

    public bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        FindUniqueConstraintViolation(exception) is not null;

    public bool IsUniqueConstraintViolation(
        DbUpdateException exception,
        string constraintName,
        params string[] additionalConstraintNames)
    {
        var pgEx = FindUniqueConstraintViolation(exception);
        if (pgEx is null || string.IsNullOrEmpty(pgEx.ConstraintName))
        {
            return false;
        }

        if (string.Equals(pgEx.ConstraintName, constraintName, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var additional in additionalConstraintNames)
        {
            if (string.Equals(pgEx.ConstraintName, additional, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsPermanentDataException(Exception exception)
    {
        for (Exception? ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is Npgsql.PostgresException pgEx)
            {
                if (pgEx.SqlState.StartsWith("22", StringComparison.Ordinal) ||
                    pgEx.SqlState is Npgsql.PostgresErrorCodes.NotNullViolation
                        or Npgsql.PostgresErrorCodes.ForeignKeyViolation
                        or Npgsql.PostgresErrorCodes.CheckViolation)
                {
                    return true;
                }
            }
            else if (ex is System.Text.Json.JsonException)
            {
                return true;
            }
        }
        return false;
    }

    public bool IsForeignKeyViolation(DbUpdateException exception) =>
        FindForeignKeyViolation(exception) is not null;

    public bool IsForeignKeyViolation(
        DbUpdateException exception,
        string constraintName,
        params string[] additionalConstraintNames)
    {
        var pgEx = FindForeignKeyViolation(exception);
        if (pgEx is null || string.IsNullOrEmpty(pgEx.ConstraintName))
        {
            return false;
        }

        if (string.Equals(pgEx.ConstraintName, constraintName, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var additional in additionalConstraintNames)
        {
            if (string.Equals(pgEx.ConstraintName, additional, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<bool> AcquireUserRowLockAsync(Guid userId, bool exclusive = false, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return true;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("AcquireUserRowLockAsync requires an active database transaction.");
        }

        var locked = exclusive
            ? await Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM users WHERE id = {userId} FOR UPDATE").ToListAsync(cancellationToken)
            : await Database.SqlQuery<int>($"SELECT 1 AS \"Value\" FROM users WHERE id = {userId} FOR SHARE").ToListAsync(cancellationToken);
        return locked.Count > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> AcquireUserRowLocksAsync(IReadOnlyCollection<Guid> userIds, bool exclusive = false, CancellationToken cancellationToken = default)
    {
        if (userIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        if (!Database.IsNpgsql())
        {
            return userIds.ToHashSet();
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("AcquireUserRowLocksAsync requires an active database transaction.");
        }

        var ordered = userIds.Distinct().OrderBy(id => id).ToArray();
        var live = exclusive
            ? await Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM users WHERE id = ANY({ordered}) ORDER BY id FOR UPDATE").ToListAsync(cancellationToken)
            : await Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM users WHERE id = ANY({ordered}) ORDER BY id FOR SHARE").ToListAsync(cancellationToken);
        return live.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockPendingUpcomingReminderIdsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockPendingUpcomingReminderIdsAsync requires an active database transaction.");
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM scheduled_notifications
                WHERE user_id = {userId}
                  AND notification_type = 'upcoming_reminder'
                  AND status = 'pending'
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockScheduledNotificationIdsByKeysAsync(IReadOnlyCollection<string> idempotencyKeys, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockScheduledNotificationIdsByKeysAsync requires an active database transaction.");
        }

        var ordered = idempotencyKeys.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0)
        {
            return [];
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM scheduled_notifications
                WHERE idempotency_key = ANY({ordered})
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockPendingShowNotificationIdsAsync(Guid userId, Guid showId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockPendingShowNotificationIdsAsync requires an active database transaction.");
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT s.id AS "Value"
                FROM scheduled_notifications s
                INNER JOIN episode_releases r ON r.id = s.episode_release_id
                INNER JOIN episodes e ON e.id = r.episode_id
                WHERE s.user_id = {userId}
                  AND s.status = 'pending'
                  AND e.show_id = {showId}
                ORDER BY s.id
                FOR UPDATE OF s
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockPendingShowOutboxIdsAsync(Guid userId, Guid showId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockPendingShowOutboxIdsAsync requires an active database transaction.");
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM notification_outbox
                WHERE user_id = {userId}
                  AND show_id = {showId}
                  AND status = 'pending'
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockShowPendingAndLinkedNotificationIdsAsync(
        Guid userId,
        Guid showId,
        IReadOnlyCollection<Guid> linkedScheduledNotificationIds,
        CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockShowPendingAndLinkedNotificationIdsAsync requires an active database transaction.");
        }

        var orderedLinked = linkedScheduledNotificationIds.Distinct().OrderBy(id => id).ToArray();
        if (orderedLinked.Length == 0)
        {
            return await Database.SqlQuery<Guid>(
                    $"""
                    SELECT s.id AS "Value"
                    FROM scheduled_notifications s
                    WHERE s.user_id = {userId}
                      AND s.status = 'pending'
                      AND EXISTS (
                          SELECT 1
                          FROM episode_releases r
                          INNER JOIN episodes e ON e.id = r.episode_id
                          WHERE r.id = s.episode_release_id
                            AND e.show_id = {showId}
                      )
                    ORDER BY s.id
                    FOR UPDATE OF s
                    """)
                .ToListAsync(cancellationToken);
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT s.id AS "Value"
                FROM scheduled_notifications s
                WHERE s.user_id = {userId}
                  AND (
                      (s.status = 'pending' AND EXISTS (
                          SELECT 1
                          FROM episode_releases r
                          INNER JOIN episodes e ON e.id = r.episode_id
                          WHERE r.id = s.episode_release_id
                            AND e.show_id = {showId}
                      ))
                      OR s.id = ANY({orderedLinked})
                  )
                ORDER BY s.id
                FOR UPDATE OF s
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Guid?> EnsureAndLockNotificationPreferencesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("EnsureAndLockNotificationPreferencesAsync requires an active database transaction.");
        }

        var newId = Guid.CreateVersion7();
        await Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO notification_preferences (
                id, user_id, enabled, preferred_channels, aired_notifications_enabled, release_change_notifications_enabled, email_failure_count
            )
            VALUES (
                {newId}, {userId}, TRUE, ARRAY['in_app']::text[], TRUE, TRUE, 0
            )
            ON CONFLICT (user_id) DO NOTHING
            """,
            cancellationToken);

        var lockedIds = await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM notification_preferences
                WHERE user_id = {userId}
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);

        return lockedIds.Count > 0 ? lockedIds[0] : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockScheduledNotificationIdsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockScheduledNotificationIdsByIdsAsync requires an active database transaction.");
        }

        var ordered = ids.Distinct().OrderBy(id => id).ToArray();
        if (ordered.Length == 0)
        {
            return [];
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM scheduled_notifications
                WHERE id = ANY({ordered})
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockOutboxIdsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockOutboxIdsByIdsAsync requires an active database transaction.");
        }

        var ordered = ids.Distinct().OrderBy(id => id).ToArray();
        if (ordered.Length == 0)
        {
            return [];
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM notification_outbox
                WHERE id = ANY({ordered})
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockScheduledNotificationIdsByReleaseIdsAsync(IReadOnlyCollection<Guid> releaseIds, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockScheduledNotificationIdsByReleaseIdsAsync requires an active database transaction.");
        }

        var ordered = releaseIds.Distinct().OrderBy(id => id).ToArray();
        if (ordered.Length == 0)
        {
            return [];
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM scheduled_notifications
                WHERE episode_release_id = ANY({ordered})
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>?> LockPendingRuleNotificationIdsAsync(Guid ruleId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return null;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("LockPendingRuleNotificationIdsAsync requires an active database transaction.");
        }

        return await Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value"
                FROM scheduled_notifications
                WHERE reminder_rule_id = {ruleId}
                  AND status = 'pending'
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
    }

    public async Task AcquireUserTransactionLockAsync(string scope, Guid userId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsNpgsql())
        {
            return;
        }

        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("AcquireUserTransactionLockAsync requires an active database transaction.");
        }

        var lockKey = $"{scope}:{userId:D}";
        await Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))",
            cancellationToken);
    }

    private static Npgsql.PostgresException? FindUniqueConstraintViolation(DbUpdateException exception)
    {
        for (var ex = exception.InnerException; ex is not null; ex = ex.InnerException)
        {
            if (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } pgEx)
            {
                return pgEx;
            }
        }
        return null;
    }

    private static Npgsql.PostgresException? FindForeignKeyViolation(DbUpdateException exception)
    {
        for (var ex = exception.InnerException; ex is not null; ex = ex.InnerException)
        {
            if (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation } pgEx)
            {
                return pgEx;
            }
        }
        return null;
    }

    public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm)
    {
        var raw = searchTerm.Trim();
        if (Database.IsRelational())
        {
            var pattern = $"%{raw.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            return query.Where(us =>
                EF.Functions.ILike(us.Show!.Title, pattern) ||
                (us.Show.OriginalTitle != null && EF.Functions.ILike(us.Show.OriginalTitle, pattern)));
        }

        var term = raw.ToLowerInvariant();
        return query.Where(us =>
            us.Show!.Title.ToLower().Contains(term) ||
            (us.Show.OriginalTitle != null && us.Show.OriginalTitle.ToLower().Contains(term)));
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasPostgresExtension("pg_trgm");
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        // Identity tables: friendly names.
        builder.Entity<ApplicationUser>(b =>
        {
            b.ToTable("users");
            b.Property(u => u.DisplayName).HasMaxLength(64).IsRequired();
            b.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
        });
        builder.Entity<DataProtectionKey>().ToTable("data_protection_keys");
        builder.Entity<IdentityRole<Guid>>().ToTable("roles");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims");
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        foreach (var enumType in typeof(Domain.Enums.ShowType).Assembly.GetTypes().Where(t => t.IsEnum && t.Namespace == "EpisodeAlert.Domain.Enums"))
        {
            var converterType = typeof(SnakeCaseEnumConverter<>).MakeGenericType(enumType);
            configurationBuilder.Properties(enumType).HaveConversion(converterType).HaveMaxLength(32);
        }
    }
}

/// <summary>Stores enums as snake_case strings (same representation as the public API).</summary>
public sealed partial class SnakeCaseEnumConverter<TEnum>() : ValueConverter<TEnum, string>(
    v => ToSnake(v.ToString()),
    v => Enum.Parse<TEnum>(v.Replace("_", ""), true))
    where TEnum : struct, Enum
{
    public static string ToSnake(string name) => Pattern().Replace(name, "$1_$2").ToLowerInvariant();

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex Pattern();
}
