using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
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

public sealed class M51WatchlistPlatformFilterUnitTests
{
    [Fact]
    public async Task GetAsync_RejectsEmptyPlatformId()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);
        await db.SaveChangesAsync();

        var service = CreateWatchlistService(db, userId, new FakeTimeProvider(now));

        var act = () => service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: Guid.Empty),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<AppValidationException>();
        ex.Which.Errors.Should().ContainKey("platformId");
    }

    [Theory]
    [InlineData("ZZ")]
    [InlineData("   ")]
    [InlineData("")]
    public async Task GetAsync_RejectsInvalidCountry(string country)
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);
        await db.SaveChangesAsync();

        var service = CreateWatchlistService(db, userId, new FakeTimeProvider(now));

        var act = () => service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: Guid.NewGuid(), Country: country),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<AppValidationException>();
        ex.Which.Errors.Should().ContainKey("country");
    }

    [Fact]
    public async Task GetAsync_RejectsInvalidCountryEvenWithoutPlatformId()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);
        await db.SaveChangesAsync();

        var service = CreateWatchlistService(db, userId, new FakeTimeProvider(now));

        var act = () => service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), Country: "ZZ"),
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<AppValidationException>();
        ex.Which.Errors.Should().ContainKey("country");
    }

    [Fact]
    public async Task GetAsync_PreservesBackwardCompatibility_UsesPrimaryCountryDefault_NormalizesLowercase_AndDeduplicates()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);

        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix" };
        var showUs = new Show { Title = "Alpha US", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showTr = new Show { Title = "Beta TR", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showNone = new Show { Title = "Gamma None", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };

        db.StreamingPlatforms.Add(netflix);
        db.Shows.AddRange(showUs, showTr, showNone);
        db.PlatformAvailability.AddRange(
            new PlatformAvailability { ShowId = showUs.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showUs.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showTr.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });
        db.UserShows.AddRange(
            new UserShow { UserId = userId, ShowId = showUs.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
            new UserShow { UserId = userId, ShowId = showTr.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
            new UserShow { UserId = userId, ShowId = showNone.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();

        var service = CreateWatchlistService(db, userId, new FakeTimeProvider(now));

        // Omitted optional parameters return all shows (backward compatibility).
        var all = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20)),
            CancellationToken.None);
        all.TotalCount.Should().Be(3);

        // PlatformId without Country defaults to caller's PrimaryCountry ("US") and deduplicates multiple availability types.
        var usDefault = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: netflix.Id),
            CancellationToken.None);
        usDefault.TotalCount.Should().Be(1);
        usDefault.Items.Should().ContainSingle(i => i.Show.Id == showUs.Id);

        // Lowercase and padded country codes normalize to uppercase ("TR", "US").
        var trNormalized = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: netflix.Id, Country: " tr "),
            CancellationToken.None);
        trNormalized.TotalCount.Should().Be(1);
        trNormalized.Items.Should().ContainSingle(i => i.Show.Id == showTr.Id);

        var usNormalized = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: netflix.Id, Country: "us"),
            CancellationToken.None);
        usNormalized.TotalCount.Should().Be(1);
        usNormalized.Items.Should().ContainSingle(i => i.Show.Id == showUs.Id);
    }

    [Fact]
    public async Task ShowQueries_GetAvailabilityAsync_NormalizesLowercaseCountry_AndRejectsInvalidCountry()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);

        var platform = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix" };
        var show = new Show { Title = "Normalized Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        db.StreamingPlatforms.Add(platform);
        db.Shows.Add(show);
        db.PlatformAvailability.Add(new PlatformAvailability
        {
            ShowId = show.Id,
            StreamingPlatformId = platform.Id,
            CountryCode = "TR",
            AvailabilityType = AvailabilityType.Flatrate,
            LastCheckedAt = now,
        });
        await db.SaveChangesAsync();

        var queries = CreateShowQueries(db, userId, new FakeTimeProvider(now));

        var result = await queries.GetAvailabilityAsync(show.Id, " tr ", CancellationToken.None);
        result.CountryCode.Should().Be("TR");
        result.Status.Should().Be("ok");
        result.Platforms.Should().ContainSingle(p => p.Platform.Id == platform.Id && p.AvailabilityType == AvailabilityType.Flatrate);

        var invalidAct = () => queries.GetAvailabilityAsync(show.Id, "ZZ", CancellationToken.None);
        var ex = await invalidAct.Should().ThrowAsync<AppValidationException>();
        ex.Which.Errors.Should().ContainKey("country");
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"m51-plat-{Guid.NewGuid():N}").Options);

    private static void SeedUser(AppDbContext db, Guid userId, string primaryCountry, DateTimeOffset now)
    {
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
            TimeZone = "UTC",
            DefaultCountryCode = primaryCountry,
            UpdatedAt = now,
        });
        db.UserRegions.Add(new UserRegion
        {
            UserId = userId,
            CountryCode = primaryCountry,
            IsPrimary = true,
        });
    }

    private static WatchlistService CreateWatchlistService(IAppDbContext db, Guid userId, FakeTimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var releases = new ReleaseQueries(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var registry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(), new StubAniList());
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        return new WatchlistService(db, new TestCurrentUser(userId), contexts, releases, sync, reminders, clock, NullLogger<WatchlistService>.Instance);
    }

    private static ShowQueries CreateShowQueries(IAppDbContext db, Guid userId, FakeTimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var releases = new ReleaseQueries(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var registry = new ProviderRegistry(new StubTvMaze(), new StubTmdb(), new StubAniList());
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        return new ShowQueries(db, new TestCurrentUser(userId), contexts, releases, sync, null!, registry, clock, NullLogger<ShowQueries>.Instance);
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class StubTvMaze : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTmdb : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class StubAniList : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
