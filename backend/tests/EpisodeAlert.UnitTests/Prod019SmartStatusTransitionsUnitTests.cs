using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class Prod019SmartStatusTransitionsUnitTests
{
    [Theory]
    // 1. PlanToWatch + first regular watched episode -> Watching
    [InlineData(TrackingStatus.PlanToWatch, EpisodeProgressAction.MarkWatched, true, "running", true, 3, 1, TrackingStatus.Watching, true)]
    // 2. Paused + explicit regular watched episode -> Watching
    [InlineData(TrackingStatus.Paused, EpisodeProgressAction.MarkWatched, true, "running", true, 3, 2, TrackingStatus.Watching, true)]
    // 3. Watching + all regular episodes watched + ended + complete sync -> Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "ended", true, 3, 3, TrackingStatus.Completed, true)]
    // 4. Watching + all regular episodes watched + canceled + complete sync -> Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "canceled", true, 3, 3, TrackingStatus.Completed, true)]
    // Case-insensitive terminal status safety
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "ENDED", true, 2, 2, TrackingStatus.Completed, true)]
    // PlanToWatch / Paused jumping straight to Completed when all regular episodes of ended show are watched
    [InlineData(TrackingStatus.PlanToWatch, EpisodeProgressAction.MarkWatched, true, "ended", true, 2, 2, TrackingStatus.Completed, true)]
    [InlineData(TrackingStatus.Paused, EpisodeProgressAction.MarkWatched, true, "canceled", true, 2, 2, TrackingStatus.Completed, true)]
    // 5. Watching + running show -> never Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "running", true, 3, 3, TrackingStatus.Watching, false)]
    // 6. Watching + upcoming show -> never Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "upcoming", true, 3, 3, TrackingStatus.Watching, false)]
    // 7. Watching + in_production / unknown / null status -> never Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "in_production", true, 3, 3, TrackingStatus.Watching, false)]
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "unknown", true, 3, 3, TrackingStatus.Watching, false)]
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, null, true, 3, 3, TrackingStatus.Watching, false)]
    // 8-9. Incomplete / missing season sync -> never Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "ended", false, 3, 3, TrackingStatus.Watching, false)]
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "ended", true, 0, 0, TrackingStatus.Watching, false)]
    // 10. One regular episode unwatched -> never Completed
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, true, "ended", true, 3, 2, TrackingStatus.Watching, false)]
    // 11. Completed + unwatch regular episode -> Watching
    [InlineData(TrackingStatus.Completed, EpisodeProgressAction.UnmarkWatched, true, "ended", true, 3, 2, TrackingStatus.Watching, true)]
    [InlineData(TrackingStatus.Completed, EpisodeProgressAction.UnmarkWatched, true, "running", true, 3, 2, TrackingStatus.Watching, true)]
    // 12. Completed + unwatch Season 0 special -> remains Completed
    [InlineData(TrackingStatus.Completed, EpisodeProgressAction.UnmarkWatched, false, "ended", true, 3, 3, TrackingStatus.Completed, false)]
    // 13-14. Dropped never transitions
    [InlineData(TrackingStatus.Dropped, EpisodeProgressAction.MarkWatched, true, "ended", true, 3, 3, TrackingStatus.Dropped, false)]
    [InlineData(TrackingStatus.Dropped, EpisodeProgressAction.UnmarkWatched, true, "ended", true, 3, 2, TrackingStatus.Dropped, false)]
    // 16. Season 0 alone never transitions PlanToWatch/Paused/Watching
    [InlineData(TrackingStatus.PlanToWatch, EpisodeProgressAction.MarkWatched, false, "ended", true, 3, 3, TrackingStatus.PlanToWatch, false)]
    [InlineData(TrackingStatus.Paused, EpisodeProgressAction.MarkWatched, false, "ended", true, 3, 3, TrackingStatus.Paused, false)]
    [InlineData(TrackingStatus.Watching, EpisodeProgressAction.MarkWatched, false, "ended", true, 3, 3, TrackingStatus.Watching, false)]
    // Unwatch on PlanToWatch / Paused never auto-resumes
    [InlineData(TrackingStatus.PlanToWatch, EpisodeProgressAction.UnmarkWatched, true, "running", true, 3, 0, TrackingStatus.PlanToWatch, false)]
    [InlineData(TrackingStatus.Paused, EpisodeProgressAction.UnmarkWatched, true, "running", true, 3, 1, TrackingStatus.Paused, false)]
    // Already completed + mark another regular episode -> remains Completed (no duplicate transition)
    [InlineData(TrackingStatus.Completed, EpisodeProgressAction.MarkWatched, true, "ended", true, 3, 3, TrackingStatus.Completed, false)]
    public void Policy_EvaluatesAllApprovedTransitionRules(
        TrackingStatus current,
        EpisodeProgressAction action,
        bool affectsRegularEpisode,
        string? showStatus,
        bool hasCompleteSync,
        int totalRegular,
        int watchedRegular,
        TrackingStatus expectedNext,
        bool expectedChanged)
    {
        var decision = TrackingStatusTransitionPolicy.Evaluate(new TrackingStatusTransitionContext(
            current, action, affectsRegularEpisode, showStatus, hasCompleteSync, totalRegular, watchedRegular));

        decision.PreviousStatus.Should().Be(current);
        decision.NextStatus.Should().Be(expectedNext);
        decision.Changed.Should().Be(expectedChanged);
    }

    [Fact]
    public async Task ProgressService_TransitionsStatus_GuardsSyncCompleteness_Season0_Dropped_Unfollowed_AndIdempotency()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 16, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUserContext(db, userId, now);

        // 1. Ended show with complete regular season + unwatched Season 0 special.
        var endedShow = SeedShow(db, "Ended Complete", "ended", now.AddDays(-1), DataOrigin.Provider, [0, 1]);
        var endedS0E1 = AddEpisode(db, endedShow, 0, 1, "Special 1");
        var endedS1E1 = AddEpisode(db, endedShow, 1, 1, "Ep 1");
        var endedS1E2 = AddEpisode(db, endedShow, 1, 2, "Ep 2");

        // 2. Ended show with incomplete season sync (Season 2 has 0 episodes).
        var incompleteShow = SeedShow(db, "Ended Incomplete Season", "ended", now.AddDays(-1), DataOrigin.Provider, [1, 2]);
        var incS1E1 = AddEpisode(db, incompleteShow, 1, 1, "Ep 1");

        // 3. Ended show with LastSyncedAt == null (unsynced stub).
        var unsyncedShow = SeedShow(db, "Ended Unsynced Stub", "ended", null, DataOrigin.Provider, [1]);
        var unsS1E1 = AddEpisode(db, unsyncedShow, 1, 1, "Ep 1");

        // 4. Unfollowed show.
        var unfollowedShow = SeedShow(db, "Unfollowed Show", "ended", now.AddDays(-1), DataOrigin.Provider, [1]);
        var unfS1E1 = AddEpisode(db, unfollowedShow, 1, 1, "Ep 1");

        // 5. Dropped show.
        var droppedShow = SeedShow(db, "Dropped Show", "ended", now.AddDays(-1), DataOrigin.Provider, [1]);
        var dropS1E1 = AddEpisode(db, droppedShow, 1, 1, "Ep 1");

        // 6. Season-0-only show.
        var specialsOnlyShow = SeedShow(db, "Specials Only", "ended", now.AddDays(-1), DataOrigin.Provider, [0]);
        var spOnlyE1 = AddEpisode(db, specialsOnlyShow, 0, 1, "OVA 1");

        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = endedShow.Id, TrackingStatus = TrackingStatus.PlanToWatch, AddedAt = now.AddDays(-5) },
            new UserShow { UserId = userId, ShowId = incompleteShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
            new UserShow { UserId = userId, ShowId = unsyncedShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
            new UserShow { UserId = userId, ShowId = droppedShow.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now.AddDays(-5) },
            new UserShow { UserId = userId, ShowId = specialsOnlyShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) });
        await db.SaveChangesAsync();

        var service = CreateProgressService(db, userId, now);

        // Season 0 on PlanToWatch does NOT transition status.
        var spRes = await service.MarkWatchedAsync(endedS0E1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        spRes.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        spRes.CurrentTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        spRes.TrackingStatusChanged.Should().BeFalse();

        // First regular episode moves PlanToWatch -> Watching.
        var e1Res = await service.MarkWatchedAsync(endedS1E1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        e1Res.PreviousTrackingStatus.Should().Be(TrackingStatus.PlanToWatch);
        e1Res.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        e1Res.TrackingStatusChanged.Should().BeTrue();

        // Idempotent repeat of already-watched episode produces no transition.
        var e1Repeat = await service.MarkWatchedAsync(endedS1E1.Id, new UpdateProgressRequest(now.AddHours(-1)), CancellationToken.None);
        e1Repeat.PreviousTrackingStatus.Should().Be(TrackingStatus.Watching);
        e1Repeat.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        e1Repeat.TrackingStatusChanged.Should().BeFalse();

        // Last regular episode completes ended show (even if Season 0 is unmarked later).
        var e2Res = await service.MarkWatchedAsync(endedS1E2.Id, new UpdateProgressRequest(null), CancellationToken.None);
        e2Res.PreviousTrackingStatus.Should().Be(TrackingStatus.Watching);
        e2Res.CurrentTrackingStatus.Should().Be(TrackingStatus.Completed);
        e2Res.TrackingStatusChanged.Should().BeTrue();

        // Unmarking Season 0 leaves Completed untouched.
        await service.UnmarkAsync(endedS0E1.Id, CancellationToken.None);
        (await db.UserShows.AsNoTracking().SingleAsync(us => us.UserId == userId && us.ShowId == endedShow.Id))
            .TrackingStatus.Should().Be(TrackingStatus.Completed);

        // Unmarking regular episode reopens Completed -> Watching.
        await service.UnmarkAsync(endedS1E2.Id, CancellationToken.None);
        (await db.UserShows.AsNoTracking().SingleAsync(us => us.UserId == userId && us.ShowId == endedShow.Id))
            .TrackingStatus.Should().Be(TrackingStatus.Watching);

        // Incomplete season sync & unsynced stub never auto-complete.
        var incRes = await service.MarkWatchedAsync(incS1E1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        incRes.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        incRes.TrackingStatusChanged.Should().BeFalse();

        var unsRes = await service.MarkWatchedAsync(unsS1E1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        unsRes.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        unsRes.TrackingStatusChanged.Should().BeFalse();

        // Unfollowed show never creates a UserShow row.
        var unfRes = await service.MarkWatchedAsync(unfS1E1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        unfRes.PreviousTrackingStatus.Should().BeNull();
        unfRes.CurrentTrackingStatus.Should().BeNull();
        unfRes.TrackingStatusChanged.Should().BeFalse();
        (await db.UserShows.AnyAsync(us => us.UserId == userId && us.ShowId == unfollowedShow.Id)).Should().BeFalse();

        // Dropped show never transitions on mark or unmark.
        var dropMark = await service.MarkWatchedAsync(dropS1E1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        dropMark.CurrentTrackingStatus.Should().Be(TrackingStatus.Dropped);
        dropMark.TrackingStatusChanged.Should().BeFalse();
        await service.UnmarkAsync(dropS1E1.Id, CancellationToken.None);
        (await db.UserShows.AsNoTracking().SingleAsync(us => us.UserId == userId && us.ShowId == droppedShow.Id))
            .TrackingStatus.Should().Be(TrackingStatus.Dropped);

        // Season 0 alone on an ended show never auto-completes.
        var spOnlyRes = await service.MarkWatchedAsync(spOnlyE1.Id, new UpdateProgressRequest(null), CancellationToken.None);
        spOnlyRes.CurrentTrackingStatus.Should().Be(TrackingStatus.Watching);
        spOnlyRes.TrackingStatusChanged.Should().BeFalse();
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"prod019-t2-{Guid.NewGuid():N}").Options);

    private static void SeedUserContext(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = "UTC",
            DefaultCountryCode = "US",
            UpdatedAt = now,
        });
        db.UserRegions.Add(new UserRegion
        {
            UserId = userId,
            CountryCode = "US",
            IsPrimary = true,
        });
    }

    private static Show SeedShow(
        AppDbContext db,
        string title,
        string? status,
        DateTimeOffset? lastSyncedAt,
        DataOrigin origin,
        int[] seasonNumbers)
    {
        var show = new Show
        {
            Title = title,
            ShowType = ShowType.Tv,
            Status = status,
            OriginCountry = "US",
            DataOrigin = origin,
            LastSyncedAt = lastSyncedAt,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        foreach (var sn in seasonNumbers)
        {
            show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = sn, Name = $"Season {sn}" });
        }
        db.Shows.Add(show);
        return show;
    }

    private static Episode AddEpisode(AppDbContext db, Show show, int seasonNumber, int episodeNumber, string name)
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
        return episode;
    }

    private static ProgressService CreateProgressService(AppDbContext db, Guid userId, DateTimeOffset now) =>
        new(db, new TestCurrentUser(userId), new UserContextLoader(db), new FakeTimeProvider(now));

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }
}
