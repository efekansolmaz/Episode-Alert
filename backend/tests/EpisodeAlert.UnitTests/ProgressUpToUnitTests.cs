using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class ProgressUpToUnitTests
{
    [Fact]
    public async Task MarkWatchedUpTo_MarksMultiSeasonEpisodes_ExcludesSeason0_AndPreservesOriginalTimestamps()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var earlier = now.AddDays(-5);
        await using var db = CreateDb();
        var (show, episodes) = SeedShowWithSeasons(db, now);

        // Pre-mark S01E01 as watched earlier and S01E02 as explicitly unwatched.
        db.UserEpisodeProgress.Add(new UserEpisodeProgress
        {
            UserId = userId,
            EpisodeId = episodes[(1, 1)].Id,
            IsWatched = true,
            WatchedAt = earlier,
        });
        db.UserEpisodeProgress.Add(new UserEpisodeProgress
        {
            UserId = userId,
            EpisodeId = episodes[(1, 2)].Id,
            IsWatched = false,
            WatchedAt = earlier,
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, userId, now);
        var target = episodes[(2, 2)];

        var result = await service.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(target.Id), CancellationToken.None);

        result.ShowId.Should().Be(show.Id);
        result.UpToEpisodeId.Should().Be(target.Id);
        result.SeasonNumber.Should().Be(2);
        result.EpisodeNumber.Should().Be(2);
        // S01E01 already watched; S01E02 (flipped from false), S02E01, S02E02 newly marked => 3 affected.
        result.AffectedCount.Should().Be(3);
        result.WatchedCount.Should().Be(4);
        result.TotalCount.Should().Be(episodes.Count);

        var progressRows = await db.UserEpisodeProgress
            .Where(p => p.UserId == userId)
            .ToDictionaryAsync(p => p.EpisodeId);

        progressRows[episodes[(1, 1)].Id].WatchedAt.Should().Be(earlier);
        progressRows[episodes[(1, 2)].Id].IsWatched.Should().BeTrue();
        progressRows[episodes[(1, 2)].Id].WatchedAt.Should().Be(now);
        progressRows.Should().ContainKey(episodes[(2, 1)].Id);
        progressRows.Should().ContainKey(episodes[(2, 2)].Id);

        // Later episodes and Season 0 specials must NOT be marked watched.
        progressRows.Should().NotContainKey(episodes[(2, 3)].Id);
        progressRows.Should().NotContainKey(episodes[(3, 1)].Id);
        progressRows.Should().NotContainKey(episodes[(0, 1)].Id);
        progressRows.Should().NotContainKey(episodes[(0, 2)].Id);

        // Repeat call is idempotent.
        var repeat = await service.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(target.Id), CancellationToken.None);
        repeat.AffectedCount.Should().Be(0);
        repeat.WatchedCount.Should().Be(4);
    }

    [Fact]
    public async Task MarkWatchedUpTo_Season0Target_OnlyMarksSpecialsUpToTarget()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var (show, episodes) = SeedShowWithSeasons(db, now);
        var service = CreateService(db, userId, now);

        var target = episodes[(0, 2)];
        var result = await service.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(target.Id), CancellationToken.None);

        result.SeasonNumber.Should().Be(0);
        result.EpisodeNumber.Should().Be(2);
        result.AffectedCount.Should().Be(2);
        result.WatchedCount.Should().Be(2);

        var watchedIds = await db.UserEpisodeProgress
            .Where(p => p.UserId == userId && p.IsWatched)
            .Select(p => p.EpisodeId)
            .ToListAsync();

        watchedIds.Should().BeEquivalentTo([episodes[(0, 1)].Id, episodes[(0, 2)].Id]);
    }

    [Fact]
    public async Task MarkWatchedUpTo_ClampsFutureWatchedAt_AndHonorsPastWatchedAt()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var (show, episodes) = SeedShowWithSeasons(db, now);
        var service = CreateService(db, userId, now);

        var ep1Id = episodes[(1, 1)].Id;
        await service.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(ep1Id, now.AddHours(6)), CancellationToken.None);
        var row1 = await db.UserEpisodeProgress.FirstAsync(p => p.UserId == userId && p.EpisodeId == ep1Id);
        row1.WatchedAt.Should().Be(now);

        var past = now.AddDays(-2);
        var ep2Id = episodes[(1, 2)].Id;
        await service.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(ep2Id, past), CancellationToken.None);
        var row2 = await db.UserEpisodeProgress.FirstAsync(p => p.UserId == userId && p.EpisodeId == ep2Id);
        row2.WatchedAt.Should().Be(past);
    }

    [Fact]
    public async Task MarkWatchedUpTo_ValidatesInput_AndRejectsMissingOrCrossShowEpisodes()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        var (showA, episodesA) = SeedShowWithSeasons(db, now);
        var (showB, episodesB) = SeedShowWithSeasons(db, now);
        var service = CreateService(db, userId, now);

        await FluentActions.Awaiting(() => service.MarkWatchedUpToAsync(showA.Id, null, CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();

        await FluentActions.Awaiting(() => service.MarkWatchedUpToAsync(showA.Id, new MarkWatchedUpToRequest(Guid.Empty), CancellationToken.None))
            .Should().ThrowAsync<AppValidationException>();

        await FluentActions.Awaiting(() => service.MarkWatchedUpToAsync(Guid.NewGuid(), new MarkWatchedUpToRequest(episodesA[(1, 1)].Id), CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();

        await FluentActions.Awaiting(() => service.MarkWatchedUpToAsync(showA.Id, new MarkWatchedUpToRequest(Guid.NewGuid()), CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();

        // Episode belonging to showB cannot be used against showA.
        await FluentActions.Awaiting(() => service.MarkWatchedUpToAsync(showA.Id, new MarkWatchedUpToRequest(episodesB[(1, 1)].Id), CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
    }

    private static AppDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"progress-up-to-{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(opts);
    }

    private static ProgressService CreateService(AppDbContext db, Guid userId, DateTimeOffset now)
    {
        var clock = new FakeTimeProvider(now);
        return new ProgressService(db, new TestCurrentUser(userId), new UserContextLoader(db), clock);
    }

    private static (Show Show, Dictionary<(int Season, int Episode), Episode> Episodes) SeedShowWithSeasons(AppDbContext db, DateTimeOffset now)
    {
        var show = new Show
        {
            Title = "Catchup Show",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var spec = new[]
        {
            (Season: 0, Count: 2),
            (Season: 1, Count: 2),
            (Season: 2, Count: 3),
            (Season: 3, Count: 1),
        };

        var map = new Dictionary<(int, int), Episode>();
        foreach (var (seasonNum, count) in spec)
        {
            var season = new Season { ShowId = show.Id, SeasonNumber = seasonNum, Name = $"Season {seasonNum}" };
            show.Seasons.Add(season);
            for (var epNum = 1; epNum <= count; epNum++)
            {
                var ep = new Episode
                {
                    ShowId = show.Id,
                    SeasonId = season.Id,
                    SeasonNumber = seasonNum,
                    EpisodeNumber = epNum,
                    Name = $"S{seasonNum:D2}E{epNum:D2}",
                };
                show.Episodes.Add(ep);
                map[(seasonNum, epNum)] = ep;
            }
        }

        db.Shows.Add(show);
        db.SaveChanges();
        return (show, map);
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }
}
