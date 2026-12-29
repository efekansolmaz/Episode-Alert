using EpisodeAlert.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EpisodeAlert.Application.Abstractions;

/// <summary>Unit-of-work abstraction over the EF Core context (see docs/ARCHITECTURE.md).</summary>
public interface IAppDbContext
{
    DbSet<UserPreferences> UserPreferences { get; }
    DbSet<UserRegion> UserRegions { get; }
    DbSet<Show> Shows { get; }
    DbSet<ShowExternalId> ShowExternalIds { get; }
    DbSet<Season> Seasons { get; }
    DbSet<Episode> Episodes { get; }
    DbSet<EpisodeSourceObservation> EpisodeSourceObservations { get; }
    DbSet<EpisodeRelease> EpisodeReleases { get; }
    DbSet<StreamingPlatform> StreamingPlatforms { get; }
    DbSet<PlatformAvailability> PlatformAvailability { get; }
    DbSet<UserShow> UserShows { get; }
    DbSet<UserEpisodeProgress> UserEpisodeProgress { get; }
    DbSet<NotificationPreferences> NotificationPreferences { get; }
    DbSet<ReminderRule> ReminderRules { get; }
    DbSet<NotificationDevice> NotificationDevices { get; }
    DbSet<ScheduledNotification> ScheduledNotifications { get; }
    DbSet<NotificationOutboxMessage> NotificationOutbox { get; }
    DbSet<NotificationHistoryEntry> NotificationHistory { get; }
    DbSet<RefreshToken> RefreshTokens { get; }
    DbSet<UserCalendarFeed> UserCalendarFeeds { get; }

    DbSet<UserStreamingService> UserStreamingServices =>
        throw new NotSupportedException("UserStreamingServices is not implemented on this IAppDbContext test double.");

    DbSet<SmtpCircuitBreakerState> SmtpCircuitBreakerStates =>
        throw new NotSupportedException("SmtpCircuitBreakerStates is not implemented on this IAppDbContext test double.");

    DatabaseFacade Database { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Detaches a single tracked entity without affecting any other tracked changes.</summary>
    void Detach(object entity);

    /// <summary>
    /// Clears all tracked entities from the context change tracker. Use only at clean batch boundaries
    /// when no previously loaded entity references will be reused.
    /// </summary>
    void ClearChangeTracker();

    /// <summary>Returns true only when <paramref name="exception"/> represents a unique-constraint violation.</summary>
    bool IsUniqueConstraintViolation(DbUpdateException exception);

    /// <summary>Returns true only when <paramref name="exception"/> represents a unique-constraint violation matching one of the specified constraint/index names.</summary>
    bool IsUniqueConstraintViolation(
        DbUpdateException exception,
        string constraintName,
        params string[] additionalConstraintNames) =>
        IsUniqueConstraintViolation(exception);

    /// <summary>
    /// Returns true when <paramref name="exception"/> indicates a non-transient data, encoding, or integrity error
    /// that cannot succeed on blind retry.
    /// </summary>
    bool IsPermanentDataException(Exception exception) => false;

    /// <summary>
    /// Returns true when <paramref name="exception"/> represents a foreign-key constraint violation (PostgreSQL SQLSTATE 23503),
    /// such as a concurrent parent <c>users</c> row deletion racing a post-commit follow-up write.
    /// </summary>
    bool IsForeignKeyViolation(DbUpdateException exception) => false;

    /// <summary>
    /// Returns true only when <paramref name="exception"/> represents a foreign-key constraint violation (PostgreSQL SQLSTATE 23503)
    /// matching one of the specified constraint names.
    /// </summary>
    bool IsForeignKeyViolation(
        DbUpdateException exception,
        string constraintName,
        params string[] additionalConstraintNames) =>
        false;

    /// <summary>
    /// Canonical Tier 1 per-user PostgreSQL row lock on <c>users(id)</c>.
    /// Hierarchy: Tier 1 (<c>users FOR UPDATE</c> for user lifecycle/Identity writes, <c>FOR SHARE</c> for child-table/session writes)
    /// -> Tier 2 (<see cref="AcquireUserTransactionLockAsync"/> scoped advisory locks with strict DAG order:
    ///    {<c>reminder_rules</c>, <c>watchlist</c>, <c>user_profile</c>, <c>user_streaming_services</c>, <c>calendar_feed</c>, <c>refresh_family</c>} -&gt; <c>reminder_reconcile</c>)
    /// -> Tier 3 (child-table row locks in deterministic ascending <c>id</c> / entity key order).
    /// Must be called inside an active database transaction before any child-table write.
    /// Returns <see langword="false"/> if the user row no longer exists; no-op returning <see langword="true"/> on non-relational/in-memory providers.
    /// </summary>
    Task<bool> AcquireUserRowLockAsync(Guid userId, bool exclusive = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    /// <summary>
    /// Batch Tier 1 per-user PostgreSQL row locks on <c>users(id)</c> acquired in ascending <see cref="Guid"/> order
    /// inside an active database transaction. Returns the subset of <paramref name="userIds"/> that currently exist.
    /// No-op returning all distinct IDs on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlySet<Guid>> AcquireUserRowLocksAsync(IReadOnlyCollection<Guid> userIds, bool exclusive = false, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<Guid>>(userIds.ToHashSet());

    /// <summary>
    /// Tier 2 transaction-scoped per-user/per-family advisory lock on relational providers that support it (PostgreSQL).
    /// Must be called inside an active database transaction after Tier 1 (<see cref="AcquireUserRowLockAsync"/>) when touching user-owned rows.
    /// No-op on non-relational/in-memory providers.
    /// </summary>
    Task AcquireUserTransactionLockAsync(string scope, Guid userId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on pending upcoming reminders for a user.
    /// Returns <see langword="null"/> on non-relational/in-memory providers (caller falls back to normal LINQ query).
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockPendingUpcomingReminderIdsAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on scheduled notifications matching <paramref name="idempotencyKeys"/>.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockScheduledNotificationIdsByKeysAsync(IReadOnlyCollection<string> idempotencyKeys, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY s.id FOR UPDATE OF s</c>) on pending scheduled notifications for a user and show.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockPendingShowNotificationIdsAsync(Guid userId, Guid showId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on pending scheduled notifications for a reminder rule.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockPendingRuleNotificationIdsAsync(Guid ruleId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on pending outbox messages for a user and show.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockPendingShowOutboxIdsAsync(Guid userId, Guid showId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY s.id FOR UPDATE OF s</c>) on all pending scheduled notifications
    /// for a user/show plus any explicitly linked scheduled notification IDs in a single ascending pass.
    /// Uses an <c>EXISTS</c> predicate instead of <c>LEFT JOIN</c>.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockShowPendingAndLinkedNotificationIdsAsync(
        Guid userId,
        Guid showId,
        IReadOnlyCollection<Guid> linkedScheduledNotificationIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3c PostgreSQL row lock (<c>FOR UPDATE</c>) on the user's <c>notification_preferences</c> row,
    /// idempotently inserting a default row first via <c>ON CONFLICT (user_id) DO NOTHING</c> so concurrent
    /// finalizations serialize safely even when the row does not initially exist.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<Guid?> EnsureAndLockNotificationPreferencesAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on scheduled notifications by primary key.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockScheduledNotificationIdsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on notification outbox messages by primary key.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockOutboxIdsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>
    /// Tier 3 PostgreSQL row lock (<c>ORDER BY id FOR UPDATE</c>) on scheduled notifications matching <paramref name="releaseIds"/>.
    /// Returns <see langword="null"/> on non-relational/in-memory providers.
    /// </summary>
    Task<IReadOnlyList<Guid>?> LockScheduledNotificationIdsByReleaseIdsAsync(IReadOnlyCollection<Guid> releaseIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Guid>?>(null);

    /// <summary>Detaches unchanged tracked entities of <typeparamref name="TEntity"/> so fresh queries reload committed state.</summary>
    void DetachUnchanged<TEntity>() where TEntity : class { }

    /// <summary>Lightweight projection of users (Identity table) for notification texts.</summary>
    IQueryable<UserInfo> UserInfos { get; }

    /// <summary>Applies a provider-optimal case-insensitive title/original-title substring filter (PostgreSQL ILIKE + pg_trgm).</summary>
    IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm);
}

public sealed record UserInfo
{
    public UserInfo() { }

    public UserInfo(Guid id, string email, string displayName, DateTimeOffset createdAt, bool emailConfirmed = false)
    {
        Id = id;
        Email = email;
        DisplayName = displayName;
        CreatedAt = createdAt;
        EmailConfirmed = emailConfirmed;
    }

    public Guid Id { get; init; }
    public string Email { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public bool EmailConfirmed { get; init; }
}

public interface ICurrentUser
{
    Guid? UserIdOrNull { get; }
    Guid UserId { get; }
    bool IsAuthenticated { get; }
}
