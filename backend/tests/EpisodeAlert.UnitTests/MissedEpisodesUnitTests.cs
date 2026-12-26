using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class MissedEpisodesUnitTests
{
    [Fact]
    public async Task GetMissedAsync_AppliesWindowStatusesTrackingAndOrdering()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "US", "UTC");

        var activeShow = SeedShow(db, "Alpha Active", now);
        var pausedShow = SeedShow(db, "Beta Paused", now);
        var droppedShow = SeedShow(db, "Gamma Dropped", now);
        var unfollowedShow = SeedShow(db, "Delta Unfollowed", now);

        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = activeShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-20) },
            new UserShow { UserId = userId, ShowId = pausedShow.Id, TrackingStatus = TrackingStatus.Paused, AddedAt = now.AddDays(-20) },
            new UserShow { UserId = userId, ShowId = droppedShow.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now.AddDays(-20) });

        // Active show episodes:
        var epRecent = AddEpisodeWithRelease(db, activeShow, 1, 1, "Recent 2d", now.AddDays(-2), true, ReleaseStatus.AiredConfirmed, "US", now);
        var epMid = AddEpisodeWithRelease(db, activeShow, 1, 2, "Mid 10d", now.AddDays(-10), true, ReleaseStatus.Scheduled, "US", now);
        var epOld = AddEpisodeWithRelease(db, activeShow, 1, 3, "Old 16d", now.AddDays(-16), true, ReleaseStatus.AiredConfirmed, "US", now);
        var epFuture = AddEpisodeWithRelease(db, activeShow, 1, 4, "Future 1d", now.AddDays(1), true, ReleaseStatus.Scheduled, "US", now);
        var epWatched = AddEpisodeWithRelease(db, activeShow, 1, 5, "Watched 1d", now.AddDays(-1), true, ReleaseStatus.AiredConfirmed, "US", now);
        var epDelayed = AddEpisodeWithRelease(db, activeShow, 1, 6, "Delayed 1d", now.AddDays(-1), true, ReleaseStatus.Delayed, "US", now);
        var epUnknown = AddEpisodeWithRelease(db, activeShow, 1, 7, "Unknown 1d", now.AddDays(-1), true, ReleaseStatus.Unknown, "US", now);

        // Paused show (non-dropped) should be included:
        var epPaused = AddEpisodeWithRelease(db, pausedShow, 1, 1, "Paused 1d", now.AddDays(-1), true, ReleaseStatus.AiredConfirmed, "US", now);

        // Dropped & unfollowed shows should be excluded:
        _ = AddEpisodeWithRelease(db, droppedShow, 1, 1, "Dropped 1d", now.AddDays(-1), true, ReleaseStatus.AiredConfirmed, "US", now);
        _ = AddEpisodeWithRelease(db, unfollowedShow, 1, 1, "Unfollowed 1d", now.AddDays(-1), true, ReleaseStatus.AiredConfirmed, "US", now);

        db.UserEpisodeProgress.Add(new UserEpisodeProgress
        {
            UserId = userId,
            EpisodeId = epWatched.Id,
            IsWatched = true,
            WatchedAt = now.AddHours(-2),
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, userId, now);

        // 14-day window: epPaused (-1d), epRecent (-2d), epMid (-10d) in descending air-time order.
        var missed14 = await service.GetMissedAsync(14, 10, CancellationToken.None);
        missed14.Select(i => i.EpisodeId).Should().Equal(epPaused.Id, epRecent.Id, epMid.Id);
        missed14.Should().AllSatisfy(i =>
        {
            i.IsFollowed.Should().BeTrue();
            i.IsWatched.Should().BeFalse();
        });

        // 7-day window excludes epMid (-10d) and epOld (-16d).
        var missed7 = await service.GetMissedAsync(7, 10, CancellationToken.None);
        missed7.Select(i => i.EpisodeId).Should().Equal(epPaused.Id, epRecent.Id);

        // Limit & clamping: days=999 clamps to 30 (includes epOld -16d), limit=2 returns top 2.
        var clamped = await service.GetMissedAsync(999, 2, CancellationToken.None);
        clamped.Select(i => i.EpisodeId).Should().Equal(epPaused.Id, epRecent.Id);

        var clamped30 = await service.GetMissedAsync(999, 50, CancellationToken.None);
        clamped30.Select(i => i.EpisodeId).Should().Equal(epPaused.Id, epRecent.Id, epMid.Id, epOld.Id);

        // Negative/zero days & limit clamp to 1.
        var minClamped = await service.GetMissedAsync(0, 0, CancellationToken.None);
        minClamped.Should().HaveCount(1);
        minClamped[0].EpisodeId.Should().Be(epPaused.Id);

        // Ensure excluded IDs never appear.
        var allIds = clamped30.Select(i => i.EpisodeId).ToHashSet();
        allIds.Should().NotContain([epFuture.Id, epWatched.Id, epDelayed.Id, epUnknown.Id]);
    }

    [Fact]
    public async Task GetMissedAsync_DateOnlyReleases_ExcludesUnconfirmedTodayAndIncludesConfirmedTodayOrYesterday()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        var today = new DateOnly(2026, 12, 15);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "US", "UTC");

        var show = SeedShow(db, "DateOnly Show", now);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });

        var epTodayConfirmed = AddDateOnlyEpisode(db, show, 1, 1, "Today Confirmed", today, ReleaseStatus.AiredConfirmed, "US", now);
        var epTodayScheduled = AddDateOnlyEpisode(db, show, 1, 2, "Today Scheduled", today, ReleaseStatus.Scheduled, "US", now);
        var epYesterdayScheduled = AddDateOnlyEpisode(db, show, 1, 3, "Yesterday Scheduled", today.AddDays(-1), ReleaseStatus.Scheduled, "US", now);
        var epTomorrowConfirmed = AddDateOnlyEpisode(db, show, 1, 4, "Tomorrow Confirmed", today.AddDays(1), ReleaseStatus.AiredConfirmed, "US", now);
        await db.SaveChangesAsync();

        var service = CreateService(db, userId, now);
        var missed = await service.GetMissedAsync(14, 10, CancellationToken.None);

        missed.Select(i => i.EpisodeId).Should().Equal(epTodayConfirmed.Id, epYesterdayScheduled.Id);
        missed.Select(i => i.EpisodeId).Should().NotContain([epTodayScheduled.Id, epTomorrowConfirmed.Id]);
    }

    [Fact]
    public async Task GetMissedAsync_ResolvesPrimaryRegionOverOriginalAndDeduplicatesPerEpisode()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUserContext(db, userId, "TR", "Europe/Istanbul");

        var show = SeedShow(db, "Regional Show", now);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });

        var season = show.Seasons.First();
        var episode = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
        db.Episodes.Add(episode);

        // Original US release 4 days ago + TR regional release 2 days ago: TR should win.
        var usRelease = EpisodeRelease.Create(episode.Id, "US", now.AddDays(-4), true, ProviderKind.Tvmaze, Confidence.High, now);
        usRelease.ForceStatus(ReleaseStatus.AiredConfirmed);
        var trRelease = EpisodeRelease.Create(episode.Id, "TR", now.AddDays(-2), true, ProviderKind.Tmdb, Confidence.High, now);
        trRelease.ForceStatus(ReleaseStatus.AiredConfirmed);

        db.EpisodeReleases.AddRange(usRelease, trRelease);
        await db.SaveChangesAsync();

        var service = CreateService(db, userId, now);
        var missed = await service.GetMissedAsync(14, 10, CancellationToken.None);

        missed.Should().HaveCount(1);
        missed[0].CountryCode.Should().Be("TR");
        missed[0].IsRegionalMatch.Should().BeTrue();
    }

    private static AppDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"missed-unit-{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(options);
    }

    private static CalendarService CreateService(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        return new CalendarService(db, new TestCurrentUser(userId), new UserContextLoader(db), new ReleaseQueries(db), clock);
    }

    private static void SeedUserContext(AppDbContext db, Guid userId, string country, string timeZone)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = timeZone,
            DefaultCountryCode = country,
        });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = country, IsPrimary = true });
    }

    private static Show SeedShow(AppDbContext db, string title, DateTimeOffset now)
    {
        var show = new Show
        {
            Title = title,
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        show.Seasons.Add(season);
        db.Shows.Add(show);
        return show;
    }

    private static Episode AddEpisodeWithRelease(
        AppDbContext db,
        Show show,
        int seasonNumber,
        int episodeNumber,
        string name,
        DateTimeOffset scheduledAtUtc,
        bool isTimeKnown,
        ReleaseStatus status,
        string countryCode,
        DateTimeOffset now)
    {
        var season = show.Seasons.First(s => s.SeasonNumber == seasonNumber);
        var episode = new Episode
        {
            ShowId = show.Id,
            SeasonId = season.Id,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            Name = name,
        };
        db.Episodes.Add(episode);
        var release = EpisodeRelease.Create(episode.Id, countryCode, scheduledAtUtc, isTimeKnown, ProviderKind.Tvmaze, Confidence.High, now);
        release.ForceStatus(status);
        db.EpisodeReleases.Add(release);
        return episode;
    }

    private static Episode AddDateOnlyEpisode(
        AppDbContext db,
        Show show,
        int seasonNumber,
        int episodeNumber,
        string name,
        DateOnly releaseDate,
        ReleaseStatus status,
        string countryCode,
        DateTimeOffset now)
    {
        var season = show.Seasons.First(s => s.SeasonNumber == seasonNumber);
        var episode = new Episode
        {
            ShowId = show.Id,
            SeasonId = season.Id,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            Name = name,
        };
        db.Episodes.Add(episode);
        var release = EpisodeRelease.Create(
            episode.Id,
            countryCode,
            new DateTimeOffset(releaseDate.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            isTimeKnown: false,
            ProviderKind.Tmdb,
            Confidence.Medium,
            now);
        release.ForceStatus(status);
        db.EpisodeReleases.Add(release);
        return episode;
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }
}
