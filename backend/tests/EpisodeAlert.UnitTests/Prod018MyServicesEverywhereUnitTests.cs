using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class Prod018MyServicesEverywhereUnitTests
{
    [Fact]
    public async Task Matcher_ResolvesDirectId_LocalKey_NullLinkTmdbId_AndPrimeEquivalence_WithoutDisplayNameOrCrossUserLeakage()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userA, "US", now);
        SeedUser(db, userB, "US", now);

        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
        var primeTr = new StreamingPlatform { Name = "Amazon Prime Video TR", NormalizedName = "amazonprimevideotr", TmdbProviderId = 119 };
        var primeUs = new StreamingPlatform { Name = "Amazon Prime Video US", NormalizedName = "amazonprimevideous", TmdbProviderId = 9 };
        var localOnly = new StreamingPlatform { Name = "Local Stream", NormalizedName = "localstream", TmdbProviderId = null };
        var sameNameDifferentId = new StreamingPlatform { Name = "Fake Service", NormalizedName = "fakeservice", TmdbProviderId = 777 };
        var userBOnly = new StreamingPlatform { Name = "Hulu", NormalizedName = "hulu", TmdbProviderId = 15 };

        db.StreamingPlatforms.AddRange(netflix, primeTr, primeUs, localOnly, sameNameDifferentId, userBOnly);
        db.UserStreamingServices.AddRange(
            // Linked by StreamingPlatformId only (tmdb id null on snapshot)
            new UserStreamingService
            {
                UserId = userA,
                PlatformKey = $"tmdb:{netflix.TmdbProviderId}",
                StreamingPlatformId = netflix.Id,
                TmdbProviderId = null,
                DisplayName = "Netflix",
                CreatedAt = now,
            },
            // Unlinked (StreamingPlatformId null) saved with tmdb:9 -> must resolve both tmdb:9 and equivalent tmdb:119
            new UserStreamingService
            {
                UserId = userA,
                PlatformKey = "tmdb:9",
                StreamingPlatformId = null,
                TmdbProviderId = 9,
                DisplayName = "Prime Video",
                CreatedAt = now,
            },
            // local:<guid> key with null FK
            new UserStreamingService
            {
                UserId = userA,
                PlatformKey = $"local:{localOnly.Id:D}",
                StreamingPlatformId = null,
                TmdbProviderId = null,
                DisplayName = "Local Stream",
                CreatedAt = now,
            },
            // Matching DisplayName to sameNameDifferentId but non-matching key/id -> must NOT match
            new UserStreamingService
            {
                UserId = userA,
                PlatformKey = "tmdb:888",
                StreamingPlatformId = null,
                TmdbProviderId = 888,
                DisplayName = "Fake Service",
                CreatedAt = now,
            },
            // Other user's service -> must NOT leak
            new UserStreamingService
            {
                UserId = userB,
                PlatformKey = "tmdb:15",
                StreamingPlatformId = userBOnly.Id,
                TmdbProviderId = 15,
                DisplayName = "Hulu",
                CreatedAt = now,
            });
        await db.SaveChangesAsync();

        var matcher = new UserStreamingPlatformMatcher(db);
        var resolvedA = await matcher.ResolveSubscribedLocalPlatformIdsAsync(userA, CancellationToken.None);
        var resolvedB = await matcher.ResolveSubscribedLocalPlatformIdsAsync(userB, CancellationToken.None);
        var resolvedEmpty = await matcher.ResolveSubscribedLocalPlatformIdsAsync(Guid.NewGuid(), CancellationToken.None);

        resolvedA.Should().BeEquivalentTo([netflix.Id, primeUs.Id, primeTr.Id, localOnly.Id]);
        resolvedA.Should().NotContain([sameNameDifferentId.Id, userBOnly.Id]);
        resolvedB.Should().BeEquivalentTo([userBOnly.Id]);
        resolvedEmpty.Should().BeEmpty();
    }

    [Fact]
    public void ExpandEquivalentTmdbProviderIds_WorksBidirectionallyForPrimeVideo_AndIgnoresNonPositive()
    {
        UserStreamingPlatformMatcher.ExpandEquivalentTmdbProviderIds([9]).Should().BeEquivalentTo([9, 119]);
        UserStreamingPlatformMatcher.ExpandEquivalentTmdbProviderIds([119]).Should().BeEquivalentTo([9, 119]);
        UserStreamingPlatformMatcher.ExpandEquivalentTmdbProviderIds([8, 0, -5]).Should().BeEquivalentTo([8]);
    }

    [Fact]
    public async Task Watchlist_MyServices_MatchesFlatrateOnly_Deduplicates_HonorsCountry_AndPreservesDefault()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);

        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
        var primeTr = new StreamingPlatform { Name = "Prime Video TR", NormalizedName = "primevideotr", TmdbProviderId = 119 };
        var hulu = new StreamingPlatform { Name = "Hulu", NormalizedName = "hulu", TmdbProviderId = 15 };

        var showFlatrateMulti = new Show { Title = "Alpha Flatrate Multi", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showFreeOnly = new Show { Title = "Beta Free Only", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showAdsOnly = new Show { Title = "Gamma Ads Only", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showRentOnly = new Show { Title = "Delta Rent Only", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showBuyOnly = new Show { Title = "Epsilon Buy Only", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showOtherPlatform = new Show { Title = "Zeta Hulu Flatrate", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showPrimeTrOnly = new Show { Title = "Eta Prime TR", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };

        db.StreamingPlatforms.AddRange(netflix, primeTr, hulu);
        db.Shows.AddRange(showFlatrateMulti, showFreeOnly, showAdsOnly, showRentOnly, showBuyOnly, showOtherPlatform, showPrimeTrOnly);
        db.UserStreamingServices.AddRange(
            new UserStreamingService { UserId = userId, PlatformKey = "tmdb:8", StreamingPlatformId = netflix.Id, TmdbProviderId = 8, DisplayName = "Netflix", CreatedAt = now },
            new UserStreamingService { UserId = userId, PlatformKey = "tmdb:9", StreamingPlatformId = null, TmdbProviderId = 9, DisplayName = "Prime Video", CreatedAt = now });

        db.PlatformAvailability.AddRange(
            // Two flatrate rows + buy row on same show -> must still return exactly once
            new PlatformAvailability { ShowId = showFlatrateMulti.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showFlatrateMulti.Id, StreamingPlatformId = primeTr.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showFlatrateMulti.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
            // Strictly excluded monetization types
            new PlatformAvailability { ShowId = showFreeOnly.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Free, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showAdsOnly.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Ads, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showRentOnly.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Rent, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showBuyOnly.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
            // Unsubscribed platform
            new PlatformAvailability { ShowId = showOtherPlatform.Id, StreamingPlatformId = hulu.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            // TR Prime Video (provider 119) matched via saved US Prime Video (tmdb:9)
            new PlatformAvailability { ShowId = showPrimeTrOnly.Id, StreamingPlatformId = primeTr.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });

        foreach (var show in new[] { showFlatrateMulti, showFreeOnly, showAdsOnly, showRentOnly, showBuyOnly, showOtherPlatform, showPrimeTrOnly })
        {
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        }
        await db.SaveChangesAsync();

        var service = CreateWatchlistService(db, userId, new FakeTimeProvider(now));

        // Omitted / false preserves all 7 shows
        var all = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20)),
            CancellationToken.None);
        all.TotalCount.Should().Be(7);

        // myServices=true defaults to primary country US -> only Flatrate show returned once
        var usMyServices = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), MyServices: true),
            CancellationToken.None);
        usMyServices.TotalCount.Should().Be(1);
        usMyServices.Items.Should().ContainSingle(i => i.Show.Id == showFlatrateMulti.Id);

        // Country override (" tr ") matches tmdb:119 via saved tmdb:9 equivalence
        var trMyServices = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), Country: " tr ", MyServices: true),
            CancellationToken.None);
        trMyServices.TotalCount.Should().Be(1);
        trMyServices.Items.Should().ContainSingle(i => i.Show.Id == showPrimeTrOnly.Id);

        // Combining platformId + myServices uses AND semantics
        var combinedEmpty = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: hulu.Id, MyServices: true),
            CancellationToken.None);
        combinedEmpty.TotalCount.Should().Be(0);

        var combinedMatch = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), PlatformId: netflix.Id, MyServices: true),
            CancellationToken.None);
        combinedMatch.TotalCount.Should().Be(1);
        combinedMatch.Items.Should().ContainSingle(i => i.Show.Id == showFlatrateMulti.Id);
    }

    [Fact]
    public async Task Watchlist_MyServices_ZeroSavedServices_ReturnsEmpty_AndStillValidatesCountry()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);

        var show = new Show { Title = "Alpha", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();

        var service = CreateWatchlistService(db, userId, new FakeTimeProvider(now));

        var empty = await service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), MyServices: true),
            CancellationToken.None);
        empty.TotalCount.Should().Be(0);
        empty.Items.Should().BeEmpty();

        var act = () => service.GetAsync(
            new WatchlistQuery(null, null, null, "title", new PageRequest(1, 20), Country: "ZZ", MyServices: true),
            CancellationToken.None);
        var ex = await act.Should().ThrowAsync<AppValidationException>();
        ex.Which.Errors.Should().ContainKey("country");
    }

    [Fact]
    public async Task Calendar_MyServices_FiltersByShowAvailabilityNotReleaseNetwork_PreservesItemFields_AndComposesWithPlatform()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var releaseAt = now.AddHours(4);
        await using var db = CreateDb();
        SeedUser(db, userId, "TR", now);

        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8, WebsiteUrl = "https://www.netflix.com" };
        var releaseNet = new StreamingPlatform { Name = "Broadcast Net", NormalizedName = "broadcastnet", TmdbProviderId = 500 };

        // Show 1: TR Netflix Flatrate at show level, but episode release has Network="TRT" and StreamingPlatformId=null.
        var showFlatrateNullRelease = new Show { Title = "Show Flatrate Null Rel", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        // Show 2: TR Netflix Flatrate at show level, episode release tied to Broadcast Net (different platform).
        var showFlatrateDiffRelease = new Show { Title = "Show Flatrate Diff Rel", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        // Show 3: TR Netflix Rent-only at show level, even though episode release claims Netflix -> must be EXCLUDED!
        var showRentReleaseClaimsNetflix = new Show { Title = "Show Rent Only", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        // Show 4: TR Netflix Buy/Free/Ads only -> must be EXCLUDED!
        var showFreeOnly = new Show { Title = "Show Free Only", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };

        db.StreamingPlatforms.AddRange(netflix, releaseNet);
        db.Shows.AddRange(showFlatrateNullRelease, showFlatrateDiffRelease, showRentReleaseClaimsNetflix, showFreeOnly);
        db.UserStreamingServices.Add(new UserStreamingService
        {
            UserId = userId,
            PlatformKey = "tmdb:8",
            StreamingPlatformId = netflix.Id,
            TmdbProviderId = 8,
            DisplayName = "Netflix",
            CreatedAt = now,
        });

        EpisodeRelease AddEp(Show s, string network, Guid? relPlatformId, int offsetMinutes)
        {
            var season = new Season { ShowId = s.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = s.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot", AirDate = today };
            var rel = EpisodeRelease.Create(ep.Id, "TR", releaseAt.AddMinutes(offsetMinutes), true, ProviderKind.Tvmaze, Confidence.High, now);
            rel.Network = network;
            rel.StreamingPlatformId = relPlatformId;
            db.Seasons.Add(season);
            db.Episodes.Add(ep);
            db.EpisodeReleases.Add(rel);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = s.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            return rel;
        }

        var rel1 = AddEp(showFlatrateNullRelease, "TRT", null, 0);
        var rel2 = AddEp(showFlatrateDiffRelease, "Broadcast Net", releaseNet.Id, 10);
        AddEp(showRentReleaseClaimsNetflix, "Netflix", netflix.Id, 20);
        AddEp(showFreeOnly, "Netflix", netflix.Id, 30);

        db.PlatformAvailability.AddRange(
            new PlatformAvailability { ShowId = showFlatrateNullRelease.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showFlatrateDiffRelease.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showRentReleaseClaimsNetflix.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Rent, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showFreeOnly.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Free, LastCheckedAt = now });
        await db.SaveChangesAsync();

        var calendar = new CalendarService(db, new TestCurrentUser(userId), new UserContextLoader(db), new ReleaseQueries(db), new FakeTimeProvider(now));

        var baseline = await calendar.GetAsync(
            new CalendarQuery("TR", today, today, "UTC", null, null, null, FollowedOnly: true, IncludeOriginal: true, MyServices: false),
            CancellationToken.None);
        baseline.Items.Should().HaveCount(4);

        // Lowercase country="tr" with myServices=true returns only Flatrate shows (rel1 & rel2) and preserves item fields identically.
        var filtered = await calendar.GetAsync(
            new CalendarQuery("tr", today, today, "UTC", null, null, null, FollowedOnly: true, IncludeOriginal: true, MyServices: true),
            CancellationToken.None);
        filtered.Items.Select(i => i.ReleaseId).Should().BeEquivalentTo([rel1.Id, rel2.Id]);

        var baseItem1 = baseline.Items.Single(i => i.ReleaseId == rel1.Id);
        var filtItem1 = filtered.Items.Single(i => i.ReleaseId == rel1.Id);
        filtItem1.Should().BeEquivalentTo(baseItem1);
        filtItem1.Platform.Should().BeNull();
        filtItem1.Network.Should().Be("TRT");

        var baseItem2 = baseline.Items.Single(i => i.ReleaseId == rel2.Id);
        var filtItem2 = filtered.Items.Single(i => i.ReleaseId == rel2.Id);
        filtItem2.Should().BeEquivalentTo(baseItem2);
        filtItem2.Platform!.Id.Should().Be(releaseNet.Id);
        filtItem2.Platform.TmdbProviderId.Should().BeNull();

        // Composable AND semantics: myServices=true + platform=releaseNet.Id returns only rel2.
        var composed = await calendar.GetAsync(
            new CalendarQuery("TR", today, today, "UTC", null, releaseNet.Id, null, FollowedOnly: true, IncludeOriginal: true, MyServices: true),
            CancellationToken.None);
        composed.Items.Should().ContainSingle(i => i.ReleaseId == rel2.Id);

        // platform=netflix.Id + myServices=true excludes showRentReleaseClaimsNetflix (Rent only).
        var composedNone = await calendar.GetAsync(
            new CalendarQuery("TR", today, today, "UTC", null, netflix.Id, null, FollowedOnly: true, IncludeOriginal: true, MyServices: true),
            CancellationToken.None);
        composedNone.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Calendar_MyServices_ZeroSavedServices_ReturnsEmpty_AndStillValidatesDateRange()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var db = CreateDb();
        SeedUser(db, userId, "US", now);
        await db.SaveChangesAsync();

        var calendar = new CalendarService(db, new TestCurrentUser(userId), new UserContextLoader(db), new ReleaseQueries(db), new FakeTimeProvider(now));

        var empty = await calendar.GetAsync(
            new CalendarQuery("US", today, today, "UTC", null, null, null, MyServices: true),
            CancellationToken.None);
        empty.Items.Should().BeEmpty();

        var act = () => calendar.GetAsync(
            new CalendarQuery("US", today, today.AddDays(-1), "UTC", null, null, null, MyServices: true),
            CancellationToken.None);
        await act.Should().ThrowAsync<BadRequestException>();
    }

    private static AppDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prod018_unit_{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(options);
    }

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
        return new WatchlistService(db, new TestCurrentUser(userId), contexts, releases, sync, reminders, clock, NullLogger<WatchlistService>.Instance, new UserStreamingPlatformMatcher(db));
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
