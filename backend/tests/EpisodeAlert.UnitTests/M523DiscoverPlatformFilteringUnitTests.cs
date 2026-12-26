using System.Net;
using System.Text;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class M523DiscoverPlatformFilteringUnitTests
{
    [Fact]
    public void TryParseDiscoverPlatforms_ValidatesNormalizesDeduplicatesAndSorts()
    {
        var guidA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var guidB = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

        DiscoveryInputValidation.TryParseDiscoverPlatforms(null, out var none, out var err).Should().BeTrue();
        none.Should().BeEmpty();
        err.Should().BeNull();

        DiscoveryInputValidation.TryParseDiscoverPlatforms($"TMDB:337, local:{guidB.ToString().ToUpperInvariant()}, tmdb:8, LOCAL:{guidA:D}", out var parsed, out err)
            .Should().BeTrue();
        err.Should().BeNull();
        parsed.Select(p => p.CanonicalKey).Should().Equal($"local:{guidA:D}", $"local:{guidB:D}", "tmdb:337", "tmdb:8");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tmdb:0")]
    [InlineData("tmdb:-5")]
    [InlineData("tmdb:08")]
    [InlineData("tmdb:+8")]
    [InlineData("tmdb:99999999999")]
    [InlineData("tmdb:abc")]
    [InlineData("tmdb:8,")]
    [InlineData(",tmdb:8")]
    [InlineData("tmdb:8,,tmdb:337")]
    [InlineData("tmdb:8,TMDB:8")]
    [InlineData("local:00000000-0000-0000-0000-000000000000")]
    [InlineData("local:not-a-guid")]
    [InlineData("local:11111111-1111-1111-1111-111111111111,LOCAL:11111111-1111-1111-1111-111111111111")]
    [InlineData("netflix:8")]
    [InlineData("tmdb:8:extra")]
    [InlineData("tmdb:1,tmdb:2,tmdb:3,tmdb:4,tmdb:5,tmdb:6,tmdb:7,tmdb:8,tmdb:9,tmdb:10,tmdb:11")]
    public void TryParseDiscoverPlatforms_RejectsMalformedDuplicateAndExcessiveValues(string raw)
    {
        DiscoveryInputValidation.TryParseDiscoverPlatforms(raw, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void TryParseDiscoverPlatforms_RejectsOversizedQueryString()
    {
        var raw = new string('a', DiscoveryInputValidation.MaxDiscoverPlatformsQueryLength + 1);
        DiscoveryInputValidation.TryParseDiscoverPlatforms(raw, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void TryParseDiscoverAvailability_NormalizesAndSortsCanonically()
    {
        DiscoveryInputValidation.TryParseDiscoverAvailability(null, out var none, out var err).Should().BeTrue();
        none.Should().BeEmpty();
        err.Should().BeNull();

        DiscoveryInputValidation.TryParseDiscoverAvailability("BUY, free, Flatrate, ads, rent", out var parsed, out err)
            .Should().BeTrue();
        err.Should().BeNull();
        parsed.Should().Equal(
            AvailabilityType.Flatrate,
            AvailabilityType.Free,
            AvailabilityType.Ads,
            AvailabilityType.Rent,
            AvailabilityType.Buy);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("subscription")]
    [InlineData("flatrate,FLATRATE")]
    [InlineData("flatrate,")]
    [InlineData("flatrate,,rent")]
    [InlineData("flatrate,free,ads,rent,buy,flatrate")]
    public void TryParseDiscoverAvailability_RejectsInvalidNumericDuplicateAndExcessiveValues(string raw)
    {
        DiscoveryInputValidation.TryParseDiscoverAvailability(raw, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeEmpty();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task TmdbProvider_GetAvailableWatchProviders_OrdersCapsCaches24hAndSetsBoundedSize()
    {
        var requestedUrls = new List<string>();
        var itemsJson = new StringBuilder();
        itemsJson.Append("{\"results\":[");
        for (var i = 1; i <= 60; i++)
        {
            if (i > 1) itemsJson.Append(',');
            var priority = 100 - i;
            itemsJson.Append($"{{\"provider_id\":{i},\"provider_name\":\"Provider {i:D2}\",\"logo_path\":\"/p{i}.png\",\"display_priority\":{priority},\"display_priorities\":{{\"TR\":{priority}}}}}");
        }
        // Duplicate provider id with higher priority (should be dropped in favor of lower priority) and malformed item.
        itemsJson.Append(",{\"provider_id\":60,\"provider_name\":\"Provider 60 Dup\",\"logo_path\":\"/dup.png\",\"display_priority\":999}");
        itemsJson.Append(",{\"provider_id\":0,\"provider_name\":\"Invalid\"}");
        itemsJson.Append("]}");

        var handler = new StubHttpMessageHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.PathAndQuery);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(itemsJson.ToString(), Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        using var innerCache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var cache = new RecordingMemoryCache(innerCache);
        var options = Options.Create(new TmdbOptions { ApiReadAccessToken = "test-token", Language = "en-US" });
        var provider = new TmdbProvider(http, cache, options, NullLogger<TmdbProvider>.Instance);

        var first = await provider.GetAvailableWatchProvidersAsync(" tr ", CancellationToken.None);
        var second = await provider.GetAvailableWatchProvidersAsync("TR", CancellationToken.None);

        first.Should().HaveCount(PlatformService.MaxDiscoverPlatforms);
        first[0].TmdbProviderId.Should().Be(60);
        first[0].DisplayPriority.Should().Be(40);
        first[0].LogoUrl.Should().Be("https://image.tmdb.org/t/p/w92/p60.png");
        first[^1].TmdbProviderId.Should().Be(11);
        second.Should().BeEquivalentTo(first, o => o.WithStrictOrdering());

        requestedUrls.Should().ContainSingle();
        requestedUrls[0].Should().StartWith("/3/watch/providers/tv?watch_region=TR");
        innerCache.Count.Should().Be(1);
        cache.LastOptions.Should().NotBeNull();
        cache.LastOptions!.AbsoluteExpirationRelativeToNow.Should().Be(TimeSpan.FromHours(24));
        cache.LastOptions.Priority.Should().Be(CacheItemPriority.High);
        cache.LastOptions.Size.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task TmdbProvider_DiscoverAsync_NeverUsesTrendingWithWatchFilters_CanonicalizesCacheKey_AndMakesSingleDiscoverCall()
    {
        var requestedUrls = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            var pq = req.RequestUri!.PathAndQuery;
            requestedUrls.Add(pq);
            if (pq.Contains("genre/tv/list", StringComparison.Ordinal))
            {
                return JsonOk("{\"genres\":[{\"id\":18,\"name\":\"Drama\"}]}");
            }
            return JsonOk("{\"results\":[{\"id\":100,\"name\":\"Stream Show\",\"genre_ids\":[18],\"origin_country\":[\"US\"],\"popularity\":50.0}]}");
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var options = Options.Create(new TmdbOptions { ApiReadAccessToken = "test-token", Language = "en-US" });
        var provider = new TmdbProvider(http, cache, options, NullLogger<TmdbProvider>.Instance);

        // Even with sort=trending and null genre/country, active watch filters MUST route to discover/tv.
        var queryA = new DiscoverQuery(
            ShowType.Tv,
            Sort: "trending",
            Genre: null,
            Country: null,
            Page: 1,
            WatchRegion: "tr",
            TmdbWatchProviderIds: [337, 8, 8],
            AvailabilityTypes: [AvailabilityType.Rent, AvailabilityType.Flatrate, AvailabilityType.Flatrate]);

        var queryB = new DiscoverQuery(
            ShowType.Tv,
            Sort: "trending",
            Genre: null,
            Country: null,
            Page: 1,
            WatchRegion: "TR",
            TmdbWatchProviderIds: [8, 337],
            AvailabilityTypes: [AvailabilityType.Flatrate, AvailabilityType.Rent]);

        var resultA = await provider.DiscoverAsync(queryA, CancellationToken.None);
        var resultB = await provider.DiscoverAsync(queryB, CancellationToken.None);

        resultA.Should().ContainSingle(x => x.ExternalId == "100");
        resultB.Should().ContainSingle(x => x.ExternalId == "100");

        // Exactly 1 discover/tv call + 1 cached genre/tv/list call; zero trending calls; zero watch/providers calls.
        requestedUrls.Should().HaveCount(2);
        var discoverUrl = requestedUrls.Single(u => u.Contains("discover/tv", StringComparison.Ordinal));
        discoverUrl.Should().NotContain("trending/tv/week");
        discoverUrl.Should().Contain("watch_region=TR");
        discoverUrl.Should().Contain("with_watch_providers=8%7C337");
        discoverUrl.Should().Contain("with_watch_monetization_types=flatrate%7Crent");
        discoverUrl.Should().Contain("first_air_date.gte=");
        requestedUrls.Should().NotContain(u => u.Contains("watch/providers", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TmdbProvider_GetAvailableWatchProviders_Rejects404AndMalformedPayload()
    {
        var handler = new StubHttpMessageHandler(req =>
            req.RequestUri!.PathAndQuery.Contains("watch_region=GB", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonOk("{\"results\":[{\"provider_id\":0,\"provider_name\":\"\"}]}"));

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var provider = new TmdbProvider(http, cache, Options.Create(new TmdbOptions { ApiReadAccessToken = "token" }), NullLogger<TmdbProvider>.Instance);

        await FluentActions.Awaiting(() => provider.GetAvailableWatchProvidersAsync("GB", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();
        await FluentActions.Awaiting(() => provider.GetAvailableWatchProvidersAsync("TR", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();
    }

    [Fact]
    public async Task TmdbProvider_GetAvailableWatchProviders_HandlesResultsNullEmptyAndNegativePriority()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var pq = req.RequestUri!.PathAndQuery;
            if (pq.Contains("watch_region=FR", StringComparison.Ordinal))
                return JsonOk("{\"results\":null}");
            if (pq.Contains("watch_region=DE", StringComparison.Ordinal))
                return JsonOk("{\"results\":[]}");
            return JsonOk("{\"results\":[{\"provider_id\":8,\"provider_name\":\"NegPri\",\"display_priority\":-5,\"display_priorities\":{\"ES\":-1}}]}");
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var provider = new TmdbProvider(http, cache, Options.Create(new TmdbOptions { ApiReadAccessToken = "token" }), NullLogger<TmdbProvider>.Instance);

        await FluentActions.Awaiting(() => provider.GetAvailableWatchProvidersAsync("FR", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();

        (await provider.GetAvailableWatchProvidersAsync("DE", CancellationToken.None)).Should().BeEmpty();

        var neg = await provider.GetAvailableWatchProvidersAsync("ES", CancellationToken.None);
        neg.Should().ContainSingle(p => p.TmdbProviderId == 8 && p.DisplayPriority == int.MaxValue);
    }

    [Fact]
    public async Task ShowCatalogService_ResolvesLocalKeysToTmdb_MixedFallbackOrSemantics_RowCorrelation_AndUnknownTmdbEmpty()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "TR", now);

        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
        var localOnly = new StreamingPlatform { Name = "LocalOnly", NormalizedName = "localonly", TmdbProviderId = null };
        var beta = new StreamingPlatform { Name = "Beta", NormalizedName = "beta", TmdbProviderId = 55 };

        var showOnNetflixFlat = new Show { Title = "Netflix Flat", ShowType = ShowType.Tv, OriginCountry = "US", Genres = ["Drama"], DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showOnLocalOnlyFlat = new Show { Title = "LocalOnly Flat", ShowType = ShowType.Tv, OriginCountry = "TR", Genres = ["Drama"], DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var showRentBuyMismatch = new Show { Title = "Mismatch Rent Buy", ShowType = ShowType.Tv, OriginCountry = "US", Genres = ["Drama"], DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var animeAlias = new Show { Title = "SciFi Fantasy Anime", ShowType = ShowType.Anime, OriginCountry = "JP", Genres = ["Sci-Fi & Fantasy"], DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };

        db.StreamingPlatforms.AddRange(netflix, localOnly, beta);
        db.Shows.AddRange(showOnNetflixFlat, showOnLocalOnlyFlat, showRentBuyMismatch, animeAlias);
        db.PlatformAvailability.AddRange(
            new PlatformAvailability { ShowId = showOnNetflixFlat.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showOnLocalOnlyFlat.Id, StreamingPlatformId = localOnly.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showRentBuyMismatch.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Rent, LastCheckedAt = now },
            new PlatformAvailability { ShowId = showRentBuyMismatch.Id, StreamingPlatformId = beta.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
            new PlatformAvailability { ShowId = animeAlias.Id, StreamingPlatformId = localOnly.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });
        await db.SaveChangesAsync();

        var tmdb = new StubTmdbProvider(isConfigured: true);
        var aniList = new StubAniList();
        var svc = new ShowCatalogService(db, new TestCurrentUser(userId), new ProviderRegistry(new StubTvMaze(), tmdb, aniList), NullLogger<ShowCatalogService>.Instance, new UserContextLoader(db));

        // 1. local:<guid> linked to TmdbProviderId routes to TMDB with resolved ID.
        var linkedRes = await svc.GetPopularAsync(
            ShowType.Tv, "popular", null, null, 1, "TR",
            [new DiscoverPlatformFilterKey($"local:{netflix.Id:D}", null, netflix.Id)],
            [AvailabilityType.Flatrate], CancellationToken.None);
        linkedRes.Source.Should().Be("tmdb");
        tmdb.LastDiscoverQuery!.TmdbWatchProviderIds.Should().Equal(8);

        // 2. Mixed tmdb:8 + local:<localOnly> falls back with OR semantics across both and excludes Rent/Buy row-correlation mismatch.
        var mixedRes = await svc.GetPopularAsync(
            ShowType.Tv, "popular", null, null, 1, "TR",
            [new DiscoverPlatformFilterKey($"local:{localOnly.Id:D}", null, localOnly.Id), new DiscoverPlatformFilterKey("tmdb:8", 8, null)],
            [AvailabilityType.Flatrate], CancellationToken.None);
        mixedRes.Source.Should().Be("catalog");
        mixedRes.Items.Select(i => i.Id).Should().BeEquivalentTo([showOnNetflixFlat.Id, showOnLocalOnlyFlat.Id]);
        mixedRes.Items.Should().NotContain(i => i.Id == showRentBuyMismatch.Id);

        // 3. Unknown tmdb:<id> when TMDB is unavailable returns [] (never unfiltered catalog).
        var unconfSvc = new ShowCatalogService(db, new TestCurrentUser(userId), new ProviderRegistry(new StubTvMaze(), new StubTmdbProvider(isConfigured: false), aniList), NullLogger<ShowCatalogService>.Instance, new UserContextLoader(db));
        var unknownRes = await unconfSvc.GetPopularAsync(
            ShowType.Tv, "popular", null, null, 1, "TR",
            [new DiscoverPlatformFilterKey("tmdb:77777", 77777, null)],
            [AvailabilityType.Flatrate], CancellationToken.None);
        unknownRes.Source.Should().Be("catalog");
        unknownRes.Items.Should().BeEmpty();

        // 4. Local-only anime genre alias ("Sci-Fi" matches stored "Sci-Fi & Fantasy") and consistent AniList limitation message.
        var animeAliasRes = await svc.GetPopularAsync(
            ShowType.Anime, "popular", "Sci-Fi", null, 1, "TR",
            [new DiscoverPlatformFilterKey($"local:{localOnly.Id:D}", null, localOnly.Id)],
            [AvailabilityType.Flatrate], CancellationToken.None);
        animeAliasRes.Source.Should().Be("catalog");
        animeAliasRes.Items.Should().ContainSingle(i => i.Id == animeAlias.Id);
        animeAliasRes.Providers.Should().ContainSingle(p => p.Message!.Contains("AniList", StringComparison.Ordinal));
        aniList.BrowseCallCount.Should().Be(0);
    }

    [Fact]
    public async Task PlatformService_GetDiscoverAsync_EnrichesLocalPlatformsWithoutWrites_AndFallsBackWhenUnavailableOrUnconfigured()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "TR", now);

        var netflix = new StreamingPlatform { Name = "Netflix", NormalizedName = StreamingPlatform.Normalize("Netflix"), TmdbProviderId = 8, WebsiteUrl = "https://www.netflix.com" };
        var conflicting = new StreamingPlatform { Name = "Disney+", NormalizedName = StreamingPlatform.Normalize("Disney+"), TmdbProviderId = 999, WebsiteUrl = "https://wrong.example" };
        var blutv = new StreamingPlatform { Name = "BluTV", NormalizedName = StreamingPlatform.Normalize("BluTV"), TmdbProviderId = 341, WebsiteUrl = "https://www.blutv.com" };
        var show1 = new Show { Title = "Show 1", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var show2 = new Show { Title = "Show 2", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        db.StreamingPlatforms.AddRange(netflix, conflicting, blutv);
        db.Shows.AddRange(show1, show2);
        db.PlatformAvailability.AddRange(
            new PlatformAvailability { ShowId = show1.Id, StreamingPlatformId = blutv.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = show2.Id, StreamingPlatformId = blutv.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
            new PlatformAvailability { ShowId = show1.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });
        await db.SaveChangesAsync();

        var platformCountBefore = await db.StreamingPlatforms.CountAsync();
        var availCountBefore = await db.PlatformAvailability.CountAsync();

        var tmdbConfigured = new StubTmdbProvider(
            isConfigured: true,
            availableProviders: [new(8, "Netflix", "https://img/netflix.png", 1), new(337, "Disney+", "https://img/disney.png", 2), new(99, "New Regional", null, 3)]);
        var service = new PlatformService(db, new TestCurrentUser(userId), new UserContextLoader(db), new ProviderRegistry(new StubTvMaze(), tmdbConfigured, new StubAniList()), NullLogger<PlatformService>.Instance);

        var tmdbResult = await service.GetDiscoverAsync(null, CancellationToken.None);
        tmdbResult.CountryCode.Should().Be("TR");
        tmdbResult.Source.Should().Be("tmdb");
        tmdbResult.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        tmdbResult.Items.Should().HaveCount(3);
        tmdbResult.Items[0].Should().BeEquivalentTo(new { Key = "tmdb:8", Id = netflix.Id, TmdbProviderId = 8, WebsiteUrl = "https://www.netflix.com", DisplayPriority = 1 });
        // Must NOT match conflicting local row with a different non-null TmdbProviderId.
        tmdbResult.Items[1].Id.Should().BeNull();
        tmdbResult.Items[1].WebsiteUrl.Should().BeNull();
        tmdbResult.Items[2].Id.Should().BeNull();

        // Strictly read-only.
        (await db.StreamingPlatforms.CountAsync()).Should().Be(platformCountBefore);
        (await db.PlatformAvailability.CountAsync()).Should().Be(availCountBefore);

        // Unavailable fallback -> local catalog ordered by distinct show count desc.
        var failingService = new PlatformService(db, new TestCurrentUser(userId), new UserContextLoader(db), new ProviderRegistry(new StubTvMaze(), new StubTmdbProvider(isConfigured: true, fail: true), new StubAniList()), NullLogger<PlatformService>.Instance);
        var unavailableResult = await failingService.GetDiscoverAsync("tr", CancellationToken.None);
        unavailableResult.Source.Should().Be("catalog");
        unavailableResult.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "unavailable");
        unavailableResult.Items.Select(i => i.Key).Should().Equal("tmdb:341", "tmdb:8");

        // Unconfigured fallback -> honest not_configured status.
        var unconfService = new PlatformService(db, new TestCurrentUser(userId), new UserContextLoader(db), new ProviderRegistry(new StubTvMaze(), new StubTmdbProvider(isConfigured: false), new StubAniList()), NullLogger<PlatformService>.Instance);
        var unconfResult = await unconfService.GetDiscoverAsync("TR", CancellationToken.None);
        unconfResult.Source.Should().Be("catalog");
        unconfResult.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "not_configured");
    }

    [Fact]
    public async Task ShowCatalogService_AnimePlatformFiltering_NeverCallsAniList_MapsGenres_AndFallsBackForUnsupportedGenre()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        await using var db = CreateDb();
        SeedUser(db, userId, "TR", now);

        var crunchy = new StreamingPlatform { Name = "Crunchyroll", NormalizedName = "crunchyroll", TmdbProviderId = 283 };
        var anime = new Show { Title = "Slice Life Local", ShowType = ShowType.Anime, OriginCountry = "JP", Genres = ["Slice of Life"], DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        db.StreamingPlatforms.Add(crunchy);
        db.Shows.Add(anime);
        db.PlatformAvailability.Add(new PlatformAvailability { ShowId = anime.Id, StreamingPlatformId = crunchy.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });
        await db.SaveChangesAsync();

        var aniList = new StubAniList();
        var tmdb = new StubTmdbProvider(isConfigured: true);
        var svc = new ShowCatalogService(db, new TestCurrentUser(userId), new ProviderRegistry(new StubTvMaze(), tmdb, aniList), NullLogger<ShowCatalogService>.Instance, new UserContextLoader(db));

        // 1. Unfiltered anime continues to use AniList.
        var unfiltered = await svc.GetPopularAsync(ShowType.Anime, "popular", null, null, 1, CancellationToken.None);
        unfiltered.Source.Should().Be("anilist");
        aniList.BrowseCallCount.Should().Be(1);

        // 2. Filtered anime with mappable genre uses TMDB with 16,<mapped> and JP default origin, NEVER AniList.
        var mapped = await svc.GetPopularAsync(
            ShowType.Anime,
            "popular",
            "Sci-Fi",
            country: null,
            page: 1,
            watchRegion: "TR",
            platforms: [new DiscoverPlatformFilterKey("tmdb:283", 283, null)],
            availability: [AvailabilityType.Flatrate],
            CancellationToken.None);
        mapped.Source.Should().Be("tmdb");
        aniList.BrowseCallCount.Should().Be(1);
        tmdb.LastDiscoverQuery.Should().NotBeNull();
        tmdb.LastDiscoverQuery!.Genre.Should().Be("16,10765");
        tmdb.LastDiscoverQuery.Country.Should().Be("JP");
        tmdb.LastDiscoverQuery.WatchRegion.Should().Be("TR");
        mapped.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok" && p.Message!.Contains("AniList", StringComparison.Ordinal));

        // 3. Explicit originCountry must remain distinct from watchRegion.
        await svc.GetPopularAsync(
            ShowType.Tv,
            "popular",
            "18",
            country: "US",
            page: 1,
            watchRegion: "TR",
            platforms: [new DiscoverPlatformFilterKey("tmdb:8", 8, null)],
            availability: [AvailabilityType.Flatrate],
            CancellationToken.None);
        tmdb.LastDiscoverQuery!.Country.Should().Be("US");
        tmdb.LastDiscoverQuery.WatchRegion.Should().Be("TR");

        // 4. AniList-only genre falls back to local catalog honestly and does NOT call AniList.
        var tmdbCallsBefore = tmdb.DiscoverCallCount;
        var unsupported = await svc.GetPopularAsync(
            ShowType.Anime,
            "popular",
            "Slice of Life",
            country: null,
            page: 1,
            watchRegion: "TR",
            platforms: [new DiscoverPlatformFilterKey("tmdb:283", 283, null)],
            availability: [AvailabilityType.Flatrate],
            CancellationToken.None);
        unsupported.Source.Should().Be("catalog");
        unsupported.Items.Should().ContainSingle(i => i.Id == anime.Id);
        unsupported.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "unavailable" && p.Message!.Contains("Slice of Life", StringComparison.Ordinal));
        aniList.BrowseCallCount.Should().Be(1);
        tmdb.DiscoverCallCount.Should().Be(tmdbCallsBefore);
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"m523-unit-{Guid.NewGuid():N}").Options);

    private static void SeedUser(AppDbContext db, Guid userId, string primaryCountry, DateTimeOffset now)
    {
        db.UserPreferences.Add(new UserPreferences { UserId = userId, Language = "en", TimeZone = "UTC", DefaultCountryCode = primaryCountry, UpdatedAt = now });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = primaryCountry, IsPrimary = true });
    }

    private sealed class TestCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class RecordingMemoryCache(IMemoryCache inner) : IMemoryCache
    {
        public MemoryCacheEntryOptions? LastOptions { get; private set; }
        public ICacheEntry CreateEntry(object key) => new RecordingCacheEntry(inner.CreateEntry(key), o => LastOptions = o);
        public void Dispose() { }
        public void Remove(object key) => inner.Remove(key);
        public bool TryGetValue(object key, out object? value) => inner.TryGetValue(key, out value);

        private sealed class RecordingCacheEntry(ICacheEntry inner, Action<MemoryCacheEntryOptions> onCommit) : ICacheEntry
        {
            public object Key => inner.Key;
            public object? Value { get => inner.Value; set => inner.Value = value; }
            public DateTimeOffset? AbsoluteExpiration { get => inner.AbsoluteExpiration; set => inner.AbsoluteExpiration = value; }
            public TimeSpan? AbsoluteExpirationRelativeToNow { get => inner.AbsoluteExpirationRelativeToNow; set => inner.AbsoluteExpirationRelativeToNow = value; }
            public TimeSpan? SlidingExpiration { get => inner.SlidingExpiration; set => inner.SlidingExpiration = value; }
            public IList<Microsoft.Extensions.Primitives.IChangeToken> ExpirationTokens => inner.ExpirationTokens;
            public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => inner.PostEvictionCallbacks;
            public CacheItemPriority Priority { get => inner.Priority; set => inner.Priority = value; }
            public long? Size { get => inner.Size; set => inner.Size = value; }
            public void Dispose()
            {
                onCommit(new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = AbsoluteExpirationRelativeToNow,
                    Priority = Priority,
                    Size = Size,
                });
                inner.Dispose();
            }
        }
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
        IReadOnlyList<ProviderWatchProvider>? availableProviders = null) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => isConfigured;
        public DiscoverQuery? LastDiscoverQuery { get; private set; }
        public int DiscoverCallCount { get; private set; }

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct)
        {
            DiscoverCallCount++;
            LastDiscoverQuery = query;
            if (fail) throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated failure");
            return Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        }
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct)
        {
            if (fail) throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated failure");
            return Task.FromResult(availableProviders ?? []);
        }
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
    }

    private sealed class StubAniList : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => true;
        public int BrowseCallCount { get; private set; }
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct)
        {
            BrowseCallCount++;
            return Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        }
    }
}
