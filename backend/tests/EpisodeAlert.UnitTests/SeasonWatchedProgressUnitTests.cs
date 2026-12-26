using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class SeasonWatchedProgressUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"season-progress-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    [Fact]
    public async Task GetSeasonsAsync_And_GetDetailAsync_ReturnZeroWatchedCountWhenAnonymous_AndGroupedCountsWhenAuthenticated()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var show = new Show
        {
            Title = "Unit Season Show",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var s2 = new Season { ShowId = show.Id, SeasonNumber = 2, Name = "Season 2" };
        show.Seasons.AddRange(s1, s2);
        var e1 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
        var e2 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "E2" };
        var e3 = new Episode { ShowId = show.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = 1, Name = "E3" };
        show.Episodes.AddRange(e1, e2, e3);
        db.Shows.Add(show);
        db.UserPreferences.Add(new UserPreferences { UserId = userId });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = true });
        db.UserEpisodeProgress.AddRange(
            new UserEpisodeProgress { UserId = userId, EpisodeId = e1.Id, IsWatched = true, WatchedAt = now },
            new UserEpisodeProgress { UserId = userId, EpisodeId = e2.Id, IsWatched = true, WatchedAt = now },
            new UserEpisodeProgress { UserId = userId, EpisodeId = e3.Id, IsWatched = false, WatchedAt = now });
        await db.SaveChangesAsync();

        var providers = new ProviderRegistry(new DummyTvMaze(), new DummyTmdb(), new DummyAniList());
        var sync = new ShowSyncService(
            db,
            providers,
            new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance),
            new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance),
            clock,
            NullLogger<ShowSyncService>.Instance);
        var releases = new ReleaseQueries(db);

        // Anonymous caller: UserIdOrNull == null -> WatchedCount == 0 for every season.
        var anonQueries = new ShowQueries(
            db,
            new TestCurrentUser(null),
            new UserContextLoader(db),
            releases,
            sync,
            null!,
            providers,
            clock,
            NullLogger<ShowQueries>.Instance);
        var anonSeasons = await anonQueries.GetSeasonsAsync(show.Id, CancellationToken.None);
        anonSeasons.Select(s => (s.SeasonNumber, s.EpisodeCount, s.WatchedCount)).Should().Equal(
            (1, 2, 0),
            (2, 1, 0));

        // Authenticated caller: grouped WatchedCount matches watched episodes per season.
        var authedQueries = new ShowQueries(
            db,
            new TestCurrentUser(userId),
            new UserContextLoader(db),
            releases,
            sync,
            null!,
            providers,
            clock,
            NullLogger<ShowQueries>.Instance);
        var detail = await authedQueries.GetDetailAsync(show.Id, CancellationToken.None);
        detail.Seasons.Select(s => (s.SeasonNumber, s.EpisodeCount, s.WatchedCount)).Should().Equal(
            (1, 2, 2),
            (2, 1, 0));
    }

    private sealed class TestCurrentUser(Guid? userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId ?? Guid.Empty;
        public bool IsAuthenticated => userId.HasValue;
    }

    private sealed class DummyTvMaze : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class DummyTmdb : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(
            string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class DummyAniList : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
