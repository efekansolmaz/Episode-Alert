using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class UserStreamingServicesUnitTests
{
    [Fact]
    public void TryParsePlatformKeyList_ValidatesNormalizesAndSortsCanonically()
    {
        var guid = Guid.Parse("AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA");
        DiscoveryInputValidation.TryParsePlatformKeyList(
            ["TMDB:337", $"LOCAL:{guid}", "tmdb:8"],
            UserStreamingService.MaxPerUser,
            out var parsed,
            out var error).Should().BeTrue();

        error.Should().BeNull();
        parsed.Select(k => k.CanonicalKey).Should().Equal($"local:{guid:D}", "tmdb:337", "tmdb:8");
    }

    [Fact]
    public void TryParsePlatformKeyList_AllowsEmptyList_AndAllowsExactly30Items()
    {
        DiscoveryInputValidation.TryParsePlatformKeyList([], UserStreamingService.MaxPerUser, out var empty, out var emptyErr)
            .Should().BeTrue();
        empty.Should().BeEmpty();
        emptyErr.Should().BeNull();

        var thirty = Enumerable.Range(1, UserStreamingService.MaxPerUser).Select(i => $"tmdb:{i}").ToList();
        DiscoveryInputValidation.TryParsePlatformKeyList(thirty, UserStreamingService.MaxPerUser, out var parsed, out var err)
            .Should().BeTrue();
        parsed.Should().HaveCount(30);
        err.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tmdb:0")]
    [InlineData("tmdb:-1")]
    [InlineData("tmdb:08")]
    [InlineData("tmdb:+8")]
    [InlineData("tmdb:abc")]
    [InlineData("tmdb:99999999999")]
    [InlineData("local:00000000-0000-0000-0000-000000000000")]
    [InlineData("local:not-a-guid")]
    [InlineData("netflix:8")]
    [InlineData("tmdb:8:extra")]
    public void TryParsePlatformKey_RejectsMalformedValues(string raw)
    {
        DiscoveryInputValidation.TryParsePlatformKey(raw, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Validator_RejectsNullDuplicatesExcessiveKeysAndUnsupportedCountry()
    {
        var validator = new UpdateUserStreamingServicesRequestValidator();

        validator.Validate(new UpdateUserStreamingServicesRequest(null)).IsValid.Should().BeFalse();
        validator.Validate(new UpdateUserStreamingServicesRequest(["tmdb:8", "TMDB:8"])).IsValid.Should().BeFalse();
        validator.Validate(new UpdateUserStreamingServicesRequest(["local:11111111-1111-1111-1111-111111111111", "LOCAL:11111111-1111-1111-1111-111111111111"])).IsValid.Should().BeFalse();
        validator.Validate(new UpdateUserStreamingServicesRequest(Enumerable.Range(1, 31).Select(i => $"tmdb:{i}").ToList())).IsValid.Should().BeFalse();
        validator.Validate(new UpdateUserStreamingServicesRequest(["tmdb:8"], "ZZ")).IsValid.Should().BeFalse();
        validator.Validate(new UpdateUserStreamingServicesRequest([new string('a', DiscoveryInputValidation.MaxPlatformKeyLength + 1)])).IsValid.Should().BeFalse();
        validator.Validate(new UpdateUserStreamingServicesRequest(["tmdb:8"], "tr")).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task GetAsync_ReadsLocalDbOnly_ZeroProviderCalls_AndSortsDeterministically()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var localZ = new StreamingPlatform { Name = "zeta stream", NormalizedName = "zetastream", TmdbProviderId = 50, WebsiteUrl = "https://zeta.example" };
        db.StreamingPlatforms.Add(localZ);
        db.UserStreamingServices.AddRange(
            new UserStreamingService { UserId = userId, PlatformKey = "tmdb:8", TmdbProviderId = 8, DisplayName = "Netflix", LogoPath = "/n.png", CreatedAt = now },
            new UserStreamingService { UserId = userId, PlatformKey = "tmdb:337", TmdbProviderId = 337, DisplayName = "alpha", LogoPath = "/a2.png", CreatedAt = now },
            new UserStreamingService { UserId = userId, PlatformKey = "tmdb:2", TmdbProviderId = 2, DisplayName = "Alpha", LogoPath = "/a1.png", CreatedAt = now },
            new UserStreamingService { UserId = userId, PlatformKey = $"local:{localZ.Id:D}", StreamingPlatformId = localZ.Id, TmdbProviderId = 50, DisplayName = "Old Snapshot", LogoPath = "/old.png", CreatedAt = now });
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider(isConfigured: true, fail: true);
        var sut = CreateService(db, userId, tmdb, new FakeTimeProvider(now));

        var result = await sut.GetAsync(CancellationToken.None);

        tmdb.CatalogCallCount.Should().Be(0);
        result.Items.Select(i => i.PlatformKey).Should().Equal(
            "tmdb:2",
            "tmdb:337",
            "tmdb:8",
            $"local:{localZ.Id:D}");
        result.Items.Last().DisplayName.Should().Be("zeta stream");
        result.Items.Last().WebsiteUrl.Should().Be("https://zeta.example");
    }

    [Fact]
    public async Task ReplaceAsync_ResolvesMetadataServerSide_PreservesCreatedAt_AndReplacesIdempotently()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);

        var localNetflix = new StreamingPlatform
        {
            Name = "Netflix Local",
            NormalizedName = "netflixlocal",
            TmdbProviderId = 8,
            LogoPath = "/local-netflix.png",
            WebsiteUrl = "https://www.netflix.com",
        };
        var localOnly = new StreamingPlatform
        {
            Name = "Local Indie",
            NormalizedName = "localindie",
            TmdbProviderId = null,
            LogoPath = "/indie.png",
        };
        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "TR", UpdatedAt = t0 });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "TR", IsPrimary = true });
        db.StreamingPlatforms.AddRange(localNetflix, localOnly);
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider(
            isConfigured: true,
            byRegion: new Dictionary<string, IReadOnlyList<ProviderWatchProvider>>(StringComparer.OrdinalIgnoreCase)
            {
                ["TR"] =
                [
                    new(8, "Netflix", "https://image.tmdb.org/t/p/w92/netflix.png", 1),
                    new(341, "BluTV", "https://image.tmdb.org/t/p/w92/blutv.png", 2),
                ],
            });
        var sut = CreateService(db, userId, tmdb, clock);

        var first = await sut.ReplaceAsync(
            new UpdateUserStreamingServicesRequest(["TMDB:341", "tmdb:8", $"LOCAL:{localOnly.Id:D}"]),
            CancellationToken.None);

        first.Items.Should().HaveCount(3);
        var netflix = first.Items.Single(i => i.PlatformKey == "tmdb:8");
        netflix.StreamingPlatformId.Should().Be(localNetflix.Id);
        netflix.TmdbProviderId.Should().Be(8);
        netflix.DisplayName.Should().Be("Netflix Local");
        netflix.LogoPath.Should().Be("https://image.tmdb.org/t/p/w92/netflix.png");
        netflix.CreatedAt.Should().Be(t0);

        var blutv = first.Items.Single(i => i.PlatformKey == "tmdb:341");
        blutv.StreamingPlatformId.Should().BeNull();
        blutv.TmdbProviderId.Should().Be(341);
        blutv.DisplayName.Should().Be("BluTV");
        blutv.LogoPath.Should().Be("https://image.tmdb.org/t/p/w92/blutv.png");

        // Advance clock and replace: keep BluTV, drop Netflix & localOnly, add Disney+ via AdditionalCountries/country hint.
        var t1 = t0.AddHours(2);
        clock.SetUtcNow(t1);
        tmdb.ByRegion["US"] = [new(337, "Disney+", "https://image.tmdb.org/t/p/w92/disney.png", 1)];

        var second = await sut.ReplaceAsync(
            new UpdateUserStreamingServicesRequest(["tmdb:341", "tmdb:337"], CountryCode: "US"),
            CancellationToken.None);

        second.Items.Select(i => i.PlatformKey).Should().Equal("tmdb:341", "tmdb:337");
        second.Items.Single(i => i.PlatformKey == "tmdb:341").CreatedAt.Should().Be(t0);
        second.Items.Single(i => i.PlatformKey == "tmdb:337").CreatedAt.Should().Be(t1);
    }

    [Fact]
    public async Task ReplaceAsync_RetainsAndRemovesStaleEntries_WhenTmdbUnavailableOrUnconfigured()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var local = new StreamingPlatform { Name = "Local Backup", NormalizedName = "localbackup", TmdbProviderId = 99 };
        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "TR", UpdatedAt = now });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "TR", IsPrimary = true });
        db.StreamingPlatforms.Add(local);
        db.UserStreamingServices.AddRange(
            new UserStreamingService
            {
                UserId = userId,
                PlatformKey = "tmdb:341",
                TmdbProviderId = 341,
                DisplayName = "BluTV Snapshot",
                LogoPath = "/blutv.png",
                CreatedAt = now,
            },
            new UserStreamingService
            {
                UserId = userId,
                PlatformKey = $"local:{Guid.NewGuid():D}",
                StreamingPlatformId = null,
                DisplayName = "Deleted Local Service",
                LogoPath = null,
                CreatedAt = now,
            });
        await db.SaveChangesAsync();

        var staleLocalKey = (await db.UserStreamingServices.FirstAsync(x => x.DisplayName == "Deleted Local Service")).PlatformKey;

        // TMDB unavailable: retain stale TMDB + deleted local keys, and add an existing local catalog platform.
        var failingTmdb = new StubTmdbProvider(isConfigured: true, fail: true);
        var sutUnavailable = CreateService(db, userId, failingTmdb, new FakeTimeProvider(now));

        var retained = await sutUnavailable.ReplaceAsync(
            new UpdateUserStreamingServicesRequest(["tmdb:341", staleLocalKey, "tmdb:99"]),
            CancellationToken.None);

        retained.Items.Select(i => i.PlatformKey).Should().Contain(["tmdb:341", staleLocalKey, "tmdb:99"]);
        retained.Items.Single(i => i.PlatformKey == "tmdb:341").DisplayName.Should().Be("BluTV Snapshot");
        retained.Items.Single(i => i.PlatformKey == staleLocalKey).DisplayName.Should().Be("Deleted Local Service");

        // TMDB unconfigured: rejecting unknown new tmdb key, allowing removal of stale entries.
        var unconfiguredTmdb = new StubTmdbProvider(isConfigured: false);
        var sutUnconfigured = CreateService(db, userId, unconfiguredTmdb, new FakeTimeProvider(now));

        var actUnknown = () => sutUnconfigured.ReplaceAsync(
            new UpdateUserStreamingServicesRequest(["tmdb:341", "tmdb:999999"]),
            CancellationToken.None);
        var ex = await actUnknown.Should().ThrowAsync<AppValidationException>();
        ex.Which.Code.Should().Be("validation_failed");
        ex.Which.Errors.Should().ContainKey("platformKeys");

        // Remove stale entries and clear all.
        var cleared = await sutUnconfigured.ReplaceAsync(new UpdateUserStreamingServicesRequest([]), CancellationToken.None);
        cleared.Items.Should().BeEmpty();
        (await db.UserStreamingServices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ReplaceAsync_ChecksAdditionalCountriesForNewTmdbKeys_AndRejectsUnknownLocalGuid()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "TR", UpdatedAt = now });
        db.UserRegions.AddRange(
            new UserRegion { UserId = userId, CountryCode = "TR", IsPrimary = true },
            new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = false });
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider(
            isConfigured: true,
            byRegion: new Dictionary<string, IReadOnlyList<ProviderWatchProvider>>(StringComparer.OrdinalIgnoreCase)
            {
                ["TR"] = [new(8, "Netflix", "/n.png", 1)],
                ["US"] = [new(15, "Hulu", "/h.png", 1)],
            });
        var sut = CreateService(db, userId, tmdb, new FakeTimeProvider(now));

        var saved = await sut.ReplaceAsync(new UpdateUserStreamingServicesRequest(["tmdb:15"]), CancellationToken.None);
        saved.Items.Should().ContainSingle(i => i.PlatformKey == "tmdb:15" && i.DisplayName == "Hulu");

        var unknownLocal = $"local:{Guid.NewGuid():D}";
        var act = () => sut.ReplaceAsync(new UpdateUserStreamingServicesRequest([unknownLocal]), CancellationToken.None);
        var ex = await act.Should().ThrowAsync<AppValidationException>();
        ex.Which.Code.Should().Be("validation_failed");
        ex.Which.Errors.Should().ContainKey("platformKeys");
    }

    [Fact]
    public async Task ReplaceAsync_UserForeignKeyViolation_ThrowsNotFoundUser()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var local = new StreamingPlatform { Name = "UserFkLocal", NormalizedName = "userfklocal" };
        db.StreamingPlatforms.Add(local);
        await db.SaveChangesAsync();

        var wrapper = new SimulatedFkDbContext(
            db,
            onFirstSave: () => Task.FromResult<string?>("fk_user_streaming_services_asp_net_users_user_id"));
        var sut = CreateService(wrapper, userId, new StubTmdbProvider(isConfigured: false), new FakeTimeProvider(now));

        var act = () => sut.ReplaceAsync(new UpdateUserStreamingServicesRequest([$"local:{local.Id:D}"]), CancellationToken.None);
        await act.Should().ThrowAsync<NotFoundException>().WithMessage("*User*");
    }

    [Fact]
    public async Task ReplaceAsync_UnrelatedForeignKeyViolation_PropagatesWithoutMisclassifyingAsNotFound()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var local = new StreamingPlatform { Name = "OtherFkLocal", NormalizedName = "otherfklocal" };
        db.StreamingPlatforms.Add(local);
        await db.SaveChangesAsync();

        var wrapper = new SimulatedFkDbContext(
            db,
            onFirstSave: () => Task.FromResult<string?>("fk_unrelated_table_column"));
        var sut = CreateService(wrapper, userId, new StubTmdbProvider(isConfigured: false), new FakeTimeProvider(now));

        var act = () => sut.ReplaceAsync(new UpdateUserStreamingServicesRequest([$"local:{local.Id:D}"]), CancellationToken.None);
        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task ReplaceAsync_PlatformForeignKeyViolation_RetriesWithNullPlatformIdAndPreservesSnapshot()
    {
        await using var db = CreateDbContext();
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var deletedPlatform = new StreamingPlatform
        {
            Name = "Race Deleted",
            NormalizedName = "racedeleted",
            TmdbProviderId = 777,
            LogoPath = "/race.png",
        };
        var livePlatform = new StreamingPlatform
        {
            Name = "Still Live",
            NormalizedName = "stilllive",
            TmdbProviderId = null,
            LogoPath = "/live.png",
        };
        db.UserPreferences.Add(new UserPreferences { UserId = userId, DefaultCountryCode = "TR", UpdatedAt = now });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "TR", IsPrimary = true });
        db.StreamingPlatforms.AddRange(deletedPlatform, livePlatform);
        await db.SaveChangesAsync();

        var wrapper = new SimulatedFkDbContext(
            db,
            onFirstSave: async () =>
            {
                db.StreamingPlatforms.Remove(deletedPlatform);
                await db.SaveChangesAsync();
                return "fk_user_streaming_services_streaming_platforms_streaming_platf";
            });
        var sut = CreateService(wrapper, userId, new StubTmdbProvider(isConfigured: false), new FakeTimeProvider(now));

        var result = await sut.ReplaceAsync(
            new UpdateUserStreamingServicesRequest(["tmdb:777", $"local:{livePlatform.Id:D}"]),
            CancellationToken.None);

        result.Items.Should().HaveCount(2);
        var deletedSaved = result.Items.Single(i => i.PlatformKey == "tmdb:777");
        deletedSaved.StreamingPlatformId.Should().BeNull();
        deletedSaved.TmdbProviderId.Should().Be(777);
        deletedSaved.DisplayName.Should().Be("Race Deleted");
        deletedSaved.LogoPath.Should().Be("/race.png");

        var liveSaved = result.Items.Single(i => i.PlatformKey == $"local:{livePlatform.Id:D}");
        liveSaved.StreamingPlatformId.Should().Be(livePlatform.Id);
        liveSaved.DisplayName.Should().Be("Still Live");
    }

    private static AppDbContext CreateDbContext()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"uss_unit_{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static UserStreamingServicesService CreateService(
        IAppDbContext db,
        Guid userId,
        StubTmdbProvider tmdb,
        TimeProvider clock)
    {
        var currentUser = new FixedUser(userId);
        var contexts = new UserContextLoader(db);
        var registry = new ProviderRegistry(new StubTvMaze(), tmdb, new StubAniList());
        var platforms = new PlatformService(db, currentUser, contexts, registry, NullLogger<PlatformService>.Instance);
        return new UserStreamingServicesService(db, currentUser, contexts, platforms, clock);
    }

    private sealed class SimulatedFkDbContext(
        AppDbContext inner,
        Func<Task<string?>> onFirstSave) : IAppDbContext
    {
        private bool _triggered;
        private readonly Dictionary<Exception, string> _constraintByException = new(ReferenceEqualityComparer.Instance);

        public DbSet<UserPreferences> UserPreferences => inner.UserPreferences;
        public DbSet<UserRegion> UserRegions => inner.UserRegions;
        public DbSet<Show> Shows => inner.Shows;
        public DbSet<ShowExternalId> ShowExternalIds => inner.ShowExternalIds;
        public DbSet<Season> Seasons => inner.Seasons;
        public DbSet<Episode> Episodes => inner.Episodes;
        public DbSet<EpisodeSourceObservation> EpisodeSourceObservations => inner.EpisodeSourceObservations;
        public DbSet<EpisodeRelease> EpisodeReleases => inner.EpisodeReleases;
        public DbSet<StreamingPlatform> StreamingPlatforms => inner.StreamingPlatforms;
        public DbSet<PlatformAvailability> PlatformAvailability => inner.PlatformAvailability;
        public DbSet<UserShow> UserShows => inner.UserShows;
        public DbSet<UserEpisodeProgress> UserEpisodeProgress => inner.UserEpisodeProgress;
        public DbSet<NotificationPreferences> NotificationPreferences => inner.NotificationPreferences;
        public DbSet<ReminderRule> ReminderRules => inner.ReminderRules;
        public DbSet<NotificationDevice> NotificationDevices => inner.NotificationDevices;
        public DbSet<ScheduledNotification> ScheduledNotifications => inner.ScheduledNotifications;
        public DbSet<NotificationOutboxMessage> NotificationOutbox => inner.NotificationOutbox;
        public DbSet<NotificationHistoryEntry> NotificationHistory => inner.NotificationHistory;
        public DbSet<RefreshToken> RefreshTokens => inner.RefreshTokens;
        public DbSet<UserCalendarFeed> UserCalendarFeeds => inner.UserCalendarFeeds;
        public DbSet<UserStreamingService> UserStreamingServices => inner.UserStreamingServices;
        public DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!_triggered)
            {
                _triggered = true;
                var constraint = await onFirstSave();
                if (constraint is not null)
                {
                    var ex = new DbUpdateException($"Simulated FK violation on {constraint}");
                    _constraintByException[ex] = constraint;
                    throw ex;
                }
            }
            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public bool IsForeignKeyViolation(DbUpdateException exception) =>
            _constraintByException.ContainsKey(exception) || inner.IsForeignKeyViolation(exception);
        public bool IsForeignKeyViolation(DbUpdateException exception, string constraintName, params string[] additionalConstraintNames)
        {
            if (_constraintByException.TryGetValue(exception, out var actual))
            {
                return string.Equals(actual, constraintName, StringComparison.Ordinal) ||
                       additionalConstraintNames.Any(n => string.Equals(actual, n, StringComparison.Ordinal));
            }
            return inner.IsForeignKeyViolation(exception, constraintName, additionalConstraintNames);
        }
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }

    private sealed class FixedUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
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

    private sealed class StubTmdbProvider(
        bool isConfigured,
        bool fail = false,
        Dictionary<string, IReadOnlyList<ProviderWatchProvider>>? byRegion = null) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => isConfigured;
        public int CatalogCallCount { get; private set; }
        public Dictionary<string, IReadOnlyList<ProviderWatchProvider>> ByRegion { get; } =
            byRegion ?? new Dictionary<string, IReadOnlyList<ProviderWatchProvider>>(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct)
        {
            CatalogCallCount++;
            if (fail) throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated TMDB outage.");
            return Task.FromResult<IReadOnlyList<ProviderWatchProvider>>(
                ByRegion.TryGetValue(countryCode, out var list) ? list : []);
        }
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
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
