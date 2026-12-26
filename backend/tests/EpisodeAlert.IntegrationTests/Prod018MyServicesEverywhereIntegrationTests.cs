using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class Prod018MyServicesEverywhereIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task PlatformEndpoints_ExposeTmdbProviderId_AndExportRemainsSchemaV1()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        await RegisterAsync(client, $"prod018-dto-{Guid.NewGuid():N}@example.com", "US");

        var tmdbId = 800000 + Random.Shared.Next(1, 50000);
        Guid showId, platformId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var platform = new StreamingPlatform
            {
                Name = $"Prod018Plat-{Guid.NewGuid():N}",
                NormalizedName = $"prod018plat{Guid.NewGuid():N}",
                TmdbProviderId = tmdbId,
                WebsiteUrl = "https://example.com",
            };
            var show = new Show
            {
                Title = "Prod018 DTO Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.StreamingPlatforms.Add(platform);
            db.Shows.Add(show);
            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = show.Id,
                StreamingPlatformId = platform.Id,
                CountryCode = "US",
                AvailabilityType = AvailabilityType.Flatrate,
                LastCheckedAt = now,
            });
            await db.SaveChangesAsync();

            showId = show.Id;
            platformId = platform.Id;
        }

        var showAvailability = (await client.GetFromJsonAsync<AvailabilityResponse>($"/api/shows/{showId}/availability?country=US", Json))!;
        showAvailability.Platforms.Should().ContainSingle(p => p.Platform.Id == platformId && p.Platform.TmdbProviderId == tmdbId);

        var platformList = (await client.GetFromJsonAsync<List<PlatformDto>>("/api/platforms?country=US", Json))!;
        platformList.Should().Contain(p => p.Id == platformId && p.TmdbProviderId == tmdbId);

        var batchAvailability = (await client.GetFromJsonAsync<List<ShowAvailabilitySummaryDto>>(
            $"/api/platforms/availability?country=US&showIds={showId}", Json))!;
        batchAvailability.Should().ContainSingle(s => s.ShowId == showId);
        batchAvailability[0].Platforms.Should().ContainSingle(p => p.Platform.Id == platformId && p.Platform.TmdbProviderId == tmdbId);

        var export = (await client.GetFromJsonAsync<UserExportDto>("/api/users/me/export?format=json", Json))!;
        export.SchemaVersion.Should().Be(1);
    }

    [Fact]
    public async Task Watchlist_MyServices_FlatrateOnly_Equivalence_Pagination_Isolation_ZeroProviderCalls_AndValidation()
    {
        var providerCalls = 0;
        var countingTmdb = new CountingTmdbProvider(() => Interlocked.Increment(ref providerCalls));
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITmdbProvider>();
            services.AddSingleton<ITmdbProvider>(countingTmdb);
        }));
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userAId = await RegisterAsync(clientA, $"prod018-wl-a-{Guid.NewGuid():N}@example.com", "US");
        var userBId = await RegisterAsync(clientB, $"prod018-wl-b-{Guid.NewGuid():N}@example.com", "TR");

        Guid showA1Id, showA2Id, showRentId, showBuyId, showFreeId, showAdsId, showTrPrimeId, showBId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = baseFactory.Clock.GetUtcNow();

            var netflix = new StreamingPlatform
            {
                Name = $"Netflix-{Guid.NewGuid():N}",
                NormalizedName = $"netflix{Guid.NewGuid():N}",
                TmdbProviderId = 8,
            };
            var primeTr = new StreamingPlatform
            {
                Name = $"PrimeTR-{Guid.NewGuid():N}",
                NormalizedName = $"primetr{Guid.NewGuid():N}",
                TmdbProviderId = 119,
            };
            var existingNetflix = db.StreamingPlatforms.FirstOrDefault(p => p.TmdbProviderId == 8);
            if (existingNetflix is not null)
            {
                netflix = existingNetflix;
            }
            else
            {
                db.StreamingPlatforms.Add(netflix);
            }

            var existingPrimeTr = db.StreamingPlatforms.FirstOrDefault(p => p.TmdbProviderId == 119);
            if (existingPrimeTr is not null)
            {
                primeTr = existingPrimeTr;
            }
            else
            {
                db.StreamingPlatforms.Add(primeTr);
            }

            Show AddShow(string title)
            {
                var s = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
                db.Shows.Add(s);
                return s;
            }

            var showA1 = AddShow("Alpha Match 1");
            var showA2 = AddShow("Beta Match 2");
            var showRent = AddShow("Gamma Rent Only");
            var showBuy = AddShow("Delta Buy Only");
            var showFree = AddShow("Epsilon Free Only");
            var showAds = AddShow("Zeta Ads Only");
            var showTrPrime = AddShow("Eta TR Prime");
            var showB = AddShow("Theta User B");

            // Saved with StreamingPlatformId = null (matched by TmdbProviderId) and Amazon Prime tmdb:9 (matches tmdb:119).
            db.UserStreamingServices.AddRange(
                new UserStreamingService { UserId = userAId, PlatformKey = "tmdb:8", StreamingPlatformId = null, TmdbProviderId = 8, DisplayName = "Netflix", CreatedAt = now },
                new UserStreamingService { UserId = userAId, PlatformKey = "tmdb:9", StreamingPlatformId = null, TmdbProviderId = 9, DisplayName = "Prime Video", CreatedAt = now });

            db.PlatformAvailability.AddRange(
                // Duplicate across 2 subscribed platforms + buy -> must deduplicate to 1 row
                new PlatformAvailability { ShowId = showA1.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showA1.Id, StreamingPlatformId = primeTr.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showA1.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showA2.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showRent.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Rent, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showBuy.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showFree.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Free, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showAds.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Ads, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showTrPrime.Id, StreamingPlatformId = primeTr.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showB.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });

            foreach (var s in new[] { showA1, showA2, showRent, showBuy, showFree, showAds, showTrPrime })
            {
                db.UserShows.Add(new UserShow { UserId = userAId, ShowId = s.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            }
            db.UserShows.Add(new UserShow { UserId = userBId, ShowId = showB.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });

            await db.SaveChangesAsync();

            showA1Id = showA1.Id;
            showA2Id = showA2.Id;
            showRentId = showRent.Id;
            showBuyId = showBuy.Id;
            showFreeId = showFree.Id;
            showAdsId = showAds.Id;
            showTrPrimeId = showTrPrime.Id;
            showBId = showB.Id;
        }

        Interlocked.Exchange(ref providerCalls, 0);

        // Omitted / false returns all 7 shows for user A
        var allA = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows", Json))!;
        allA.TotalCount.Should().Be(7);

        var falseA = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?myServices=false", Json))!;
        falseA.TotalCount.Should().Be(7);

        // myServices=true defaults to US, returns 2 deduplicated flatrate shows across 2 pages of size 1
        var page1 = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?myServices=true&sort=title&page=1&pageSize=1", Json))!;
        page1.TotalCount.Should().Be(2);
        page1.TotalPages.Should().Be(2);
        page1.Items.Should().ContainSingle(i => i.Show.Id == showA1Id);

        var page2 = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?myServices=true&sort=title&page=2&pageSize=1", Json))!;
        page2.TotalCount.Should().Be(2);
        page2.TotalPages.Should().Be(2);
        page2.Items.Should().ContainSingle(i => i.Show.Id == showA2Id);
        page2.Items.Should().NotContain(i => i.Show.Id == showRentId || i.Show.Id == showBuyId || i.Show.Id == showFreeId || i.Show.Id == showAdsId || i.Show.Id == showBId);

        // Lowercase country=tr matches TR Prime Video (119) via saved tmdb:9 equivalence
        var trRes = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?myServices=true&country=tr", Json))!;
        trRes.TotalCount.Should().Be(1);
        trRes.Items.Should().ContainSingle(i => i.Show.Id == showTrPrimeId);

        // User B has 0 saved services -> empty result
        var userBRes = (await clientB.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?myServices=true&country=US", Json))!;
        userBRes.TotalCount.Should().Be(0);
        userBRes.Items.Should().BeEmpty();

        // Invalid myServices query param returns 400
        var badRes = await clientA.GetAsync("/api/users/me/shows?myServices=abc");
        badRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Zero external provider HTTP calls on read path
        Volatile.Read(ref providerCalls).Should().Be(0);
    }

    [Fact]
    public async Task Calendar_MyServices_ShowLevelFlatrate_PreservesReleaseMetadata_ComposesWithPlatform_AndAppliesBeforeGlobalCap()
    {
        var providerCalls = 0;
        var countingTmdb = new CountingTmdbProvider(() => Interlocked.Increment(ref providerCalls));
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITmdbProvider>();
            services.AddSingleton<ITmdbProvider>(countingTmdb);
        }));
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userAId = await RegisterAsync(clientA, $"prod018-cal-a-{Guid.NewGuid():N}@example.com", "TR");
        await RegisterAsync(clientB, $"prod018-cal-b-{Guid.NewGuid():N}@example.com", "TR");

        var now = baseFactory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        Guid targetRelNullId, targetRelDiffPlatId, excludedRentRelId, releasePlatformId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var netflix = db.StreamingPlatforms.FirstOrDefault(p => p.TmdbProviderId == 8)
                ?? new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix", TmdbProviderId = 8 };
            if (db.Entry(netflix).State == Microsoft.EntityFrameworkCore.EntityState.Detached) db.StreamingPlatforms.Add(netflix);

            var broadcast = new StreamingPlatform
            {
                Name = $"Broadcast-{Guid.NewGuid():N}",
                NormalizedName = $"broadcast{Guid.NewGuid():N}",
                TmdbProviderId = 990001 + Random.Shared.Next(1, 5000),
            };
            db.StreamingPlatforms.Add(broadcast);

            // User A saves Netflix (tmdb:8)
            db.UserStreamingServices.Add(new UserStreamingService
            {
                UserId = userAId,
                PlatformKey = "tmdb:8",
                StreamingPlatformId = netflix.Id,
                TmdbProviderId = 8,
                DisplayName = "Netflix",
                CreatedAt = now,
            });

            // 1. Show has TR Netflix Flatrate, release has Network="TRT" and Platform=null
            var show1 = new Show { Title = "Cal Flatrate TRT", ShowType = ShowType.Tv, OriginCountry = "TR", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            // 2. Show has TR Netflix Flatrate, release has Platform=broadcast
            var show2 = new Show { Title = "Cal Flatrate Broadcast", ShowType = ShowType.Tv, OriginCountry = "TR", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            // 3. Show has TR Netflix Rent only, even though release Platform=netflix -> must be excluded
            var show3 = new Show { Title = "Cal Rent Only", ShowType = ShowType.Tv, OriginCountry = "TR", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            db.Shows.AddRange(show1, show2, show3);

            EpisodeRelease AddSingleRelease(Show show, DateTimeOffset at, string? network, Guid? platId)
            {
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep1", AirDate = today };
                var rel = EpisodeRelease.Create(ep.Id, "TR", at, true, ProviderKind.Tvmaze, Confidence.High, now);
                rel.Network = network;
                rel.StreamingPlatformId = platId;
                db.Seasons.Add(season);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(rel);
                db.UserShows.Add(new UserShow { UserId = userAId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
                return rel;
            }

            // Place show1/show2 at the END of the day so if MaxGlobalReleaseRows ran first they would be starved.
            var rel1 = AddSingleRelease(show1, today.ToDateTime(new TimeOnly(22, 0), DateTimeKind.Utc), "TRT", null);
            var rel2 = AddSingleRelease(show2, today.ToDateTime(new TimeOnly(22, 30), DateTimeKind.Utc), "Broadcast", broadcast.Id);
            var rel3 = AddSingleRelease(show3, today.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc), "Netflix", netflix.Id);

            db.PlatformAvailability.AddRange(
                new PlatformAvailability { ShowId = show1.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = show2.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = show3.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Rent, LastCheckedAt = now });

            // Add 2550 earlier non-matching global releases (exceeds MaxGlobalReleaseRows = 2500) to prove SQL filter runs BEFORE Take(2500).
            var fillerShow = new Show { Title = "Filler Unsubscribed", ShowType = ShowType.Tv, OriginCountry = "TR", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var fillerSeason = new Season { ShowId = fillerShow.Id, SeasonNumber = 1, Name = "S1" };
            db.Shows.Add(fillerShow);
            db.Seasons.Add(fillerSeason);

            var fillerBase = today.ToDateTime(new TimeOnly(0, 1), DateTimeKind.Utc);
            for (var i = 1; i <= 2550; i++)
            {
                var ep = new Episode { ShowId = fillerShow.Id, SeasonId = fillerSeason.Id, SeasonNumber = 1, EpisodeNumber = i, Name = $"Filler {i}", AirDate = today };
                var rel = EpisodeRelease.Create(ep.Id, "TR", fillerBase.AddSeconds(i), true, ProviderKind.Tvmaze, Confidence.High, now);
                db.Episodes.Add(ep);
                db.EpisodeReleases.Add(rel);
            }

            await db.SaveChangesAsync();

            targetRelNullId = rel1.Id;
            targetRelDiffPlatId = rel2.Id;
            excludedRentRelId = rel3.Id;
            releasePlatformId = broadcast.Id;
        }

        Interlocked.Exchange(ref providerCalls, 0);

        var dateStr = today.ToString("yyyy-MM-dd");
        var baseline = (await clientA.GetFromJsonAsync<CalendarResponse>(
            $"/api/calendar?country=TR&from={dateStr}&to={dateStr}&timeZone=UTC&followedOnly=true", Json))!;
        baseline.Items.Should().HaveCount(3);

        // myServices=true with lowercase country=tr
        var filtered = (await clientA.GetFromJsonAsync<CalendarResponse>(
            $"/api/calendar?country=tr&from={dateStr}&to={dateStr}&timeZone=UTC&followedOnly=true&myServices=true", Json))!;
        filtered.Items.Select(i => i.ReleaseId).Should().BeEquivalentTo([targetRelNullId, targetRelDiffPlatId]);
        filtered.Items.Should().NotContain(i => i.ReleaseId == excludedRentRelId);

        // Release metadata and CalendarItemDto.platform remain identical to unfiltered response.
        var base1 = baseline.Items.Single(i => i.ReleaseId == targetRelNullId);
        var filt1 = filtered.Items.Single(i => i.ReleaseId == targetRelNullId);
        filt1.Should().BeEquivalentTo(base1);
        filt1.Platform.Should().BeNull();
        filt1.Network.Should().Be("TRT");

        var base2 = baseline.Items.Single(i => i.ReleaseId == targetRelDiffPlatId);
        var filt2 = filtered.Items.Single(i => i.ReleaseId == targetRelDiffPlatId);
        filt2.Should().BeEquivalentTo(base2);
        filt2.Platform!.Id.Should().Be(releasePlatformId);

        // Composable AND: myServices=true + platform=<broadcast.Id>
        var composed = (await clientA.GetFromJsonAsync<CalendarResponse>(
            $"/api/calendar?country=TR&from={dateStr}&to={dateStr}&timeZone=UTC&followedOnly=true&myServices=true&platform={releasePlatformId}", Json))!;
        composed.Items.Should().ContainSingle(i => i.ReleaseId == targetRelDiffPlatId);

        // Global calendar (followedOnly=false) with 2550 earlier filler releases still returns late flatrate items (filter runs BEFORE Take(2500)).
        var globalFiltered = (await clientA.GetFromJsonAsync<CalendarResponse>(
            $"/api/calendar?country=TR&from={dateStr}&to={dateStr}&timeZone=UTC&followedOnly=false&myServices=true", Json))!;
        globalFiltered.Items.Select(i => i.ReleaseId).Should().BeEquivalentTo([targetRelNullId, targetRelDiffPlatId]);

        // User B has 0 saved services -> empty calendar response
        var userBFiltered = (await clientB.GetFromJsonAsync<CalendarResponse>(
            $"/api/calendar?country=TR&from={dateStr}&to={dateStr}&timeZone=UTC&followedOnly=false&myServices=true", Json))!;
        userBFiltered.Items.Should().BeEmpty();

        // Invalid myServices returns 400
        var badRes = await clientA.GetAsync($"/api/calendar?country=TR&from={dateStr}&to={dateStr}&myServices=abc");
        badRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        Volatile.Read(ref providerCalls).Should().Be(0);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string country)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Prod018User", "en", "UTC", country),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private sealed class CountingTmdbProvider(Action onCall) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) { onCall(); return Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]); }
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) { onCall(); return Task.FromResult<ProviderShowDetails?>(null); }
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) { onCall(); return Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]); }
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) { onCall(); return Task.FromResult<IReadOnlyList<ProviderGenre>>([]); }
        public Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct) { onCall(); return Task.FromResult<IReadOnlyList<ProviderWatchProvider>>([]); }
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) { onCall(); return Task.FromResult<IReadOnlyList<ProviderAvailability>>([]); }
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) { onCall(); return Task.FromResult<string?>(null); }
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) { onCall(); return Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null); }
    }
}
