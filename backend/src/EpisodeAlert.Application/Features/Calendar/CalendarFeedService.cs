using System.Security.Cryptography;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Calendar;

/// <summary>
/// Manages private revocable iCalendar (.ics) subscription tokens and renders RFC 5545 feeds.
/// Only the SHA-256 hash of each token is persisted in the database.
/// </summary>
public sealed class CalendarFeedService(
    IAppDbContext db,
    ICurrentUser currentUser,
    UserContextLoader contexts,
    ReleaseQueries releases,
    TimeProvider clock,
    EpisodeAlertMetrics? metrics = null)
{
    public const int PastWindowDays = 30;
    public const int FutureWindowDays = 180;
    private const string CalendarFeedUserUniqueIndex = "ix_user_calendar_feeds_user_id";
    private const string CalendarFeedLockScope = "calendar_feed";
    private static readonly TimeSpan LastAccessedThrottle = TimeSpan.FromMinutes(5);

    public async Task<CalendarFeedStatusDto> GetStatusAsync(CancellationToken ct)
    {
        var feed = await db.UserCalendarFeeds.AsNoTracking()
            .FirstOrDefaultAsync(f => f.UserId == currentUser.UserId, ct);

        return feed is null
            ? new CalendarFeedStatusDto(false, null, null)
            : new CalendarFeedStatusDto(true, feed.CreatedAt, feed.LastAccessedAt);
    }

    public async Task<CalendarFeedRotatedDto> RotateTokenAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();
        var rawToken = GenerateToken();
        var hash = HashToken(rawToken);

        async Task UpsertAsync()
        {
            if (db.Database.IsRelational())
            {
                if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
                    throw new NotFoundException("User");
                await db.AcquireUserTransactionLockAsync(CalendarFeedLockScope, userId, ct);
            }

            var existing = await db.UserCalendarFeeds.FirstOrDefaultAsync(f => f.UserId == userId, ct);
            if (existing is null)
            {
                var created = new UserCalendarFeed
                {
                    UserId = userId,
                    TokenHash = hash,
                    CreatedAt = now,
                    LastAccessedAt = null,
                };
                db.UserCalendarFeeds.Add(created);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (db.IsUniqueConstraintViolation(ex, CalendarFeedUserUniqueIndex))
                {
                    db.Detach(created);
                    var concurrent = await db.UserCalendarFeeds.FirstOrDefaultAsync(f => f.UserId == userId, ct);
                    if (concurrent is null)
                    {
                        throw;
                    }
                    concurrent.TokenHash = hash;
                    concurrent.CreatedAt = now;
                    concurrent.LastAccessedAt = null;
                    await db.SaveChangesAsync(ct);
                }
            }
            else
            {
                existing.TokenHash = hash;
                existing.CreatedAt = now;
                existing.LastAccessedAt = null;
                await db.SaveChangesAsync(ct);
            }
        }

        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await UpsertAsync();
            await tx.CommitAsync(ct);
        }
        else
        {
            await UpsertAsync();
        }

        return new CalendarFeedRotatedDto($"/api/calendar/feed/{rawToken}.ics", now);
    }

    public async Task RevokeAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(userId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                return;
            }
            await db.AcquireUserTransactionLockAsync(CalendarFeedLockScope, userId, ct);
            await db.UserCalendarFeeds.Where(f => f.UserId == userId).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            return;
        }

        var existing = await db.UserCalendarFeeds.FirstOrDefaultAsync(f => f.UserId == userId, ct);
        if (existing is null) return;

        db.UserCalendarFeeds.Remove(existing);
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> RenderFeedByTokenAsync(string rawToken, CancellationToken ct)
    {
        if (!IsValidTokenFormat(rawToken))
        {
            metrics?.RecordCalendarFeedRequest("not_found");
            return null;
        }

        var hash = HashToken(rawToken);
        var initialFeed = await db.UserCalendarFeeds.AsNoTracking()
            .Where(f => f.TokenHash == hash)
            .Select(f => new { f.Id, f.UserId, f.LastAccessedAt })
            .FirstOrDefaultAsync(ct);
        if (initialFeed is null)
        {
            metrics?.RecordCalendarFeedRequest("not_found");
            return null;
        }

        var now = clock.GetUtcNow();
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (!await db.AcquireUserRowLockAsync(initialFeed.UserId, exclusive: false, ct))
            {
                await tx.RollbackAsync(CancellationToken.None);
                metrics?.RecordCalendarFeedRequest("not_found");
                return null;
            }
            await db.AcquireUserTransactionLockAsync(CalendarFeedLockScope, initialFeed.UserId, ct);

            var current = await db.UserCalendarFeeds.AsNoTracking()
                .Where(f => f.Id == initialFeed.Id && f.TokenHash == hash)
                .Select(f => new { f.LastAccessedAt })
                .FirstOrDefaultAsync(ct);
            if (current is null)
            {
                await tx.RollbackAsync(CancellationToken.None);
                metrics?.RecordCalendarFeedRequest("not_found");
                return null;
            }

            if (current.LastAccessedAt is null || now - current.LastAccessedAt.Value >= LastAccessedThrottle)
            {
                var updated = await db.UserCalendarFeeds
                    .Where(f => f.Id == initialFeed.Id && f.TokenHash == hash)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.LastAccessedAt, now), ct);
                if (updated == 0)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    metrics?.RecordCalendarFeedRequest("not_found");
                    return null;
                }
            }

            await tx.CommitAsync(ct);
        }
        else if (initialFeed.LastAccessedAt is null || now - initialFeed.LastAccessedAt.Value >= LastAccessedThrottle)
        {
            var tracked = await db.UserCalendarFeeds
                .FirstOrDefaultAsync(f => f.Id == initialFeed.Id && f.TokenHash == hash, ct);
            if (tracked is null)
            {
                metrics?.RecordCalendarFeedRequest("not_found");
                return null;
            }

            tracked.LastAccessedAt = now;
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Detach(tracked);
                metrics?.RecordCalendarFeedRequest("not_found");
                return null;
            }
        }

        var ctx = await contexts.LoadAsync(initialFeed.UserId, ct);
        var eligibleShows = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == initialFeed.UserId)
            .Select(us => new { us.ShowId, us.TrackingStatus, us.NotificationsMuted })
            .ToListAsync(ct);

        var eligibleShowIds = eligibleShows
            .Where(us => ShowNotificationPolicy.ShouldNotify(us.TrackingStatus, us.NotificationsMuted))
            .Select(us => us.ShowId)
            .ToHashSet();

        IEnumerable<ICalendarEvent> events;
        if (eligibleShowIds.Count == 0)
        {
            events = [];
        }
        else
        {
            var fromUtc = now.AddDays(-PastWindowDays);
            var toUtc = now.AddDays(FutureWindowDays);
            var rows = await releases.LoadAsync(
                db.EpisodeReleases.Where(r =>
                    eligibleShowIds.Contains(r.Episode!.ShowId) &&
                    r.ScheduledAtUtc >= fromUtc &&
                    r.ScheduledAtUtc <= toUtc),
                ct);

            events = ReleaseQueries.ResolvePerEpisode(rows, ctx.PrimaryCountry, ctx.AdditionalCountries, includeOriginal: true)
                .OrderBy(r => r.ScheduledAtUtc)
                .ThenBy(r => r.ShowTitle, StringComparer.Ordinal)
                .ThenBy(r => r.SeasonNumber)
                .ThenBy(r => r.EpisodeNumber)
                .Select(r => new ICalendarEvent(
                    r.EpisodeId,
                    r.ShowTitle,
                    r.ShowType,
                    r.SeasonNumber,
                    r.EpisodeNumber,
                    r.EpisodeName,
                    r.EpisodeRuntime,
                    r.ScheduledAtUtc,
                    r.ReleaseDateUtc,
                    r.IsTimeKnown,
                    r.Status,
                    r.CountryCode,
                    r.PlatformName));
        }

        var stillActive = await db.UserCalendarFeeds.AsNoTracking()
            .AnyAsync(f => f.Id == initialFeed.Id && f.TokenHash == hash, ct);
        if (!stillActive)
        {
            metrics?.RecordCalendarFeedRequest("not_found");
            return null;
        }

        metrics?.RecordCalendarFeedRequest("ok");
        return ICalendarFormatter.Render(events, now);
    }

    public static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static string HashToken(string rawToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))).ToLowerInvariant();

    private static bool IsValidTokenFormat(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 16 || token.Length > 128)
        {
            return false;
        }
        foreach (var ch in token)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_')
            {
                return false;
            }
        }
        return true;
    }
}
