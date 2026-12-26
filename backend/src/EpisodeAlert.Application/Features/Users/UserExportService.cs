using System.Globalization;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.Application.Features.Users;

/// <summary>
/// Exports authenticated user data (watchlist, watched episodes, preferences, regions, reminder rules)
/// in JSON or streamed RFC 4180 CSV format. Never exports credentials, tokens, push keys, or secrets.
/// </summary>
public sealed class UserExportService(
    IAppDbContext db,
    ICurrentUser currentUser,
    TimeProvider clock)
{
    public const int CurrentSchemaVersion = 1;

    public async Task<UserExportDto> ExportJsonAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId;
        var now = clock.GetUtcNow();

        var prefs = await db.UserPreferences.AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId, ct) ?? new UserPreferences { UserId = userId };

        var regions = await db.UserRegions.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.IsPrimary)
            .ThenBy(r => r.CountryCode)
            .Select(r => new UserRegionDto(r.CountryCode, r.IsPrimary))
            .ToListAsync(ct);

        var userShows = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId)
            .Include(us => us.Show!).ThenInclude(s => s.ExternalIds)
            .OrderBy(us => us.Show!.Title)
            .ToListAsync(ct);

        var watchlist = userShows.Select(us => new ExportShowItemDto(
            us.ShowId,
            us.Show!.Title,
            us.Show.OriginalTitle,
            us.Show.ShowType,
            us.Show.Status,
            us.Show.FirstAirDate,
            us.TrackingStatus,
            us.IsFavorite,
            us.NotificationsMuted,
            us.AddedAt,
            us.Show.ExternalIds
                .OrderBy(e => e.Provider)
                .ThenBy(e => e.ExternalId)
                .Select(e => new ExternalIdDto(ToSnake(e.Provider), e.ExternalId, null))
                .ToList())).ToList();

        var watchedEpisodes = await db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && p.IsWatched)
            .OrderByDescending(p => p.WatchedAt)
            .ThenBy(p => p.Episode!.Show!.Title)
            .ThenBy(p => p.Episode!.SeasonNumber)
            .ThenBy(p => p.Episode!.EpisodeNumber)
            .Select(p => new ExportWatchedEpisodeDto(
                p.EpisodeId,
                p.Episode!.ShowId,
                p.Episode.Show!.Title,
                p.Episode.SeasonNumber,
                p.Episode.EpisodeNumber,
                p.Episode.Name,
                p.Episode.Runtime,
                p.WatchedAt))
            .ToListAsync(ct);

        var reminderRules = await db.ReminderRules.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderBy(r => r.OffsetMinutes)
            .ThenBy(r => r.NotificationChannel)
            .Select(r => new ExportReminderRuleDto(r.OffsetMinutes, r.NotificationChannel, r.IsEnabled))
            .ToListAsync(ct);

        return new UserExportDto(
            SchemaVersion: CurrentSchemaVersion,
            ExportedAtUtc: now,
            Preferences: new PreferencesDto(
                prefs.Language,
                prefs.TimeZone,
                prefs.DefaultCountryCode,
                prefs.Theme,
                prefs.QuietHoursEnabled,
                prefs.QuietHoursStart.ToString("HH:mm", CultureInfo.InvariantCulture),
                prefs.QuietHoursEnd.ToString("HH:mm", CultureInfo.InvariantCulture)),
            Regions: regions,
            Watchlist: watchlist,
            WatchedEpisodes: watchedEpisodes,
            ReminderRules: reminderRules);
    }

    public async Task WriteCsvAsync(Stream output, CancellationToken ct)
    {
        var userId = currentUser.UserId;
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16 * 1024, leaveOpen: true);
        writer.NewLine = CsvExportFormatter.CrLf;

        var header = CsvExportFormatter.FormatRow(
            "record_type",
            "show_title",
            "show_type",
            "tracking_status",
            "is_favorite",
            "notifications_muted",
            "season_number",
            "episode_number",
            "episode_title",
            "runtime_minutes",
            "timestamp_utc",
            "external_ids");
        await writer.WriteLineAsync(header.AsMemory(), ct);

        var userShows = await db.UserShows.AsNoTracking()
            .Where(us => us.UserId == userId)
            .Include(us => us.Show!).ThenInclude(s => s.ExternalIds)
            .OrderBy(us => us.Show!.Title)
            .ToListAsync(ct);

        foreach (var us in userShows)
        {
            ct.ThrowIfCancellationRequested();
            var extIds = string.Join(";", us.Show!.ExternalIds
                .OrderBy(e => e.Provider)
                .ThenBy(e => e.ExternalId)
                .Select(e => $"{ToSnake(e.Provider)}:{e.ExternalId}"));

            var row = CsvExportFormatter.FormatRow(
                "show",
                us.Show.Title,
                ToSnake(us.Show.ShowType),
                ToSnake(us.TrackingStatus),
                us.IsFavorite ? "true" : "false",
                us.NotificationsMuted ? "true" : "false",
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                us.AddedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                extIds);
            await writer.WriteLineAsync(row.AsMemory(), ct);
        }

        // Stream watched episodes without buffering the full history in memory.
        var watchedStream = db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && p.IsWatched)
            .OrderByDescending(p => p.WatchedAt)
            .ThenBy(p => p.Episode!.Show!.Title)
            .ThenBy(p => p.Episode!.SeasonNumber)
            .ThenBy(p => p.Episode!.EpisodeNumber)
            .Select(p => new
            {
                ShowTitle = p.Episode!.Show!.Title,
                ShowType = p.Episode.Show.ShowType,
                p.Episode.SeasonNumber,
                p.Episode.EpisodeNumber,
                EpisodeTitle = p.Episode.Name,
                p.Episode.Runtime,
                p.WatchedAt,
            })
            .AsAsyncEnumerable();

        await foreach (var ep in watchedStream.WithCancellation(ct))
        {
            var row = CsvExportFormatter.FormatRow(
                "watched_episode",
                ep.ShowTitle,
                ToSnake(ep.ShowType),
                string.Empty,
                string.Empty,
                string.Empty,
                ep.SeasonNumber.ToString(CultureInfo.InvariantCulture),
                ep.EpisodeNumber.ToString(CultureInfo.InvariantCulture),
                ep.EpisodeTitle ?? string.Empty,
                ep.Runtime?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ep.WatchedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                string.Empty);
            await writer.WriteLineAsync(row.AsMemory(), ct);
        }

        await writer.FlushAsync(ct);
    }

    private static string ToSnake<TEnum>(TEnum value) where TEnum : struct, Enum =>
        value switch
        {
            TrackingStatus.PlanToWatch => "plan_to_watch",
            _ => value.ToString().ToLowerInvariant(),
        };
}
