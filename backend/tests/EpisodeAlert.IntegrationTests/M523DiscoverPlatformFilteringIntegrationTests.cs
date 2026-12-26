using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class M523DiscoverPlatformFilteringIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static int _nextTestTmdbId = 800_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for M5.2-3 integration tests.");
    }

    [Fact]
    public async Task PlatformsDiscover_RequiresAuth_ValidatesCountry_UsesPrimaryDefault_AndIsReadOnly()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);

        using var unauthClient = factory.CreateClient();
        (await unauthClient.GetAsync("/api/platforms/discover")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m523-disc-{Guid.NewGuid():N}@example.com", "TR");

        int platformsBefore;
        int availBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.HasPendingModelChanges().Should().BeFalse();
            platformsBefore = await db.StreamingPlatforms.CountAsync();
            availBefore = await db.PlatformAvailability.CountAsync();
        }

        // Invalid country returns 400 validation_failed.
        var bad = await client.GetAsync("/api/platforms/discover?country=ZZ");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await bad.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"validation_failed\"");

        // Omitted country defaults to caller's primary country (TR).
        var resp = await client.GetAsync("/api/platforms/discover");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        resp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var payload = (await resp.Content.ReadFromJsonAsync<DiscoverPlatformsResponse>(Json))!;
        payload.CountryCode.Should().Be("TR");
        payload.Source.Should().Be("tmdb");
        payload.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        payload.Items.Should().Contain(p => p.Key == "tmdb:8" && p.Id != null);
        payload.Items.Should().Contain(p => p.Key == "tmdb:341" && p.Name == "BluTV");

        // Read-only assertion: no rows inserted or removed.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.StreamingPlatforms.CountAsync()).Should().Be(platformsBefore);
            (await db.PlatformAvailability.CountAsync()).Should().Be(availBefore);
        }
    }

    [Fact]
    public async Task PopularShows_ValidatesNewQueryParams_AndPreservesUnfilteredBackwardCompatibility()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m523-val-{Guid.NewGuid():N}@example.com", "TR");

        // Unfiltered TV & Anime behavior preserved.
        var tv = await (await client.GetAsync("/api/shows/popular?type=tv&page=1"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        tv!.Source.Should().Be("tmdb");
        tv.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:800001");

        var anime = await (await client.GetAsync("/api/shows/popular?type=anime&page=1"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        anime!.Source.Should().Be("anilist");
        anime.Items.Should().ContainSingle(i => i.SourceKey == "anilist:700001");

        // Filtered fixture TV (Netflix OR Disney+ in TR, flatrate).
        var filtered = await (await client.GetAsync("/api/shows/popular?type=tv&watchRegion=tr&platforms=tmdb:337,tmdb:8&availability=flatrate"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        filtered!.Source.Should().Be("tmdb");
        filtered.Items.Select(i => i.SourceKey).Should().Contain(["tmdb:800001", "tmdb:800002"]);
        filtered.Items.Should().NotContain(i => i.SourceKey == "tmdb:800003");

        // Availability-only (no platforms) with watchRegion omitted defaults to caller's primary country (TR).
        var availOnly = await (await client.GetAsync("/api/shows/popular?type=tv&availability=rent"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        availOnly!.Source.Should().Be("tmdb");
        availOnly.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:800003");

        // Filtered anime end-to-end routes to TMDB (not AniList) with explicit limitation message.
        var filteredAnime = await (await client.GetAsync("/api/shows/popular?type=anime&watchRegion=TR&platforms=tmdb:283&availability=flatrate"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        filteredAnime!.Source.Should().Be("tmdb");
        filteredAnime.Items.Should().ContainSingle(i => i.SourceKey == "tmdb:800004");
        filteredAnime.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok" && p.Message!.Contains("AniList", StringComparison.Ordinal));

        // Validation errors.
        foreach (var badQs in new[]
                 {
                     "type=tv&watchRegion=TR",
                     "type=tv&watchRegion=ZZ",
                     "type=tv&platforms=tmdb:8,TMDB:8",
                     "type=tv&platforms=bad:1",
                     "type=tv&platforms=tmdb:1,tmdb:2,tmdb:3,tmdb:4,tmdb:5,tmdb:6,tmdb:7,tmdb:8,tmdb:9,tmdb:10,tmdb:11",
                     "type=tv&availability=0",
                     "type=tv&availability=flatrate,FLATRATE",
                     "type=tv&availability=unknown",
                 })
        {
            var errResp = await client.GetAsync($"/api/shows/popular?{badQs}");
            errResp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"expected 400 for '{badQs}'");
            (await errResp.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"validation_failed\"");
        }
    }

    [Fact]
    public async Task PlatformsDiscover_EnforcesShowsPopularRateLimit_Returns429WithRetryAfter()
    {
        RequireRealPostgres();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, cfg) =>
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RateLimiting:ShowsPopularPermitPerMinute"] = "1",
                })));

        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m523-rl-{Guid.NewGuid():N}@example.com", "TR");

        (await client.GetAsync("/api/platforms/discover?country=TR")).StatusCode.Should().Be(HttpStatusCode.OK);
        var limited = await client.GetAsync("/api/platforms/discover?country=TR");
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task UnconfiguredTmdb_FallsBackToLocalCatalog_ForPlatformsAndFilteredPopularShows_WithOrSemanticsAvailabilityOriginGenreAndPagination()
    {
        RequireRealPostgres();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ITmdbProvider>();
            s.AddSingleton<ITmdbProvider>(new UnconfiguredTmdbProvider());
        }));

        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m523-cat-{Guid.NewGuid():N}@example.com", "TR");

        var tag = $"M523_{Guid.NewGuid():N}";
        StreamingPlatform pAlpha;
        StreamingPlatform pBeta;
        StreamingPlatform pLocalOnly;
        var pagedShowIds = new List<Guid>();
        Guid showUsRentId;
        Guid showAnimeTrId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = baseFactory.Clock.GetUtcNow();

            var alphaTmdbId = Interlocked.Increment(ref _nextTestTmdbId);
            var betaTmdbId = Interlocked.Increment(ref _nextTestTmdbId);
            pAlpha = new StreamingPlatform { Name = $"AlphaStream {tag}", NormalizedName = StreamingPlatform.Normalize($"AlphaStream {tag}"), TmdbProviderId = alphaTmdbId };
            pBeta = new StreamingPlatform { Name = $"BetaStream {tag}", NormalizedName = StreamingPlatform.Normalize($"BetaStream {tag}"), TmdbProviderId = betaTmdbId };
            pLocalOnly = new StreamingPlatform { Name = $"LocalOnly {tag}", NormalizedName = StreamingPlatform.Normalize($"LocalOnly {tag}"), TmdbProviderId = null };
            db.StreamingPlatforms.AddRange(pAlpha, pBeta, pLocalOnly);

            // Seed 22 TV shows in TR with genre "Drama" and origin "US" across pAlpha / pBeta (Flatrate) to test OR semantics + SQL pagination.
            for (var i = 1; i <= 22; i++)
            {
                var s = new Show
                {
                    Title = $"{tag} Series {i:D2}",
                    ShowType = ShowType.Tv,
                    OriginCountry = "US",
                    Genres = ["Drama"],
                    Popularity = 1000 - i,
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.Shows.Add(s);
                pagedShowIds.Add(s.Id);

                var platform = i % 2 == 0 ? pAlpha : pBeta;
                db.PlatformAvailability.Add(new PlatformAvailability
                {
                    ShowId = s.Id,
                    StreamingPlatformId = platform.Id,
                    CountryCode = "TR",
                    AvailabilityType = AvailabilityType.Flatrate,
                    LastCheckedAt = now,
                });
                // Add a duplicate availability type for the same show+platform to ensure EXISTS deduplicates rows.
                if (i == 2)
                {
                    db.PlatformAvailability.Add(new PlatformAvailability
                    {
                        ShowId = s.Id,
                        StreamingPlatformId = pAlpha.Id,
                        CountryCode = "TR",
                        AvailabilityType = AvailabilityType.Buy,
                        LastCheckedAt = now,
                    });
                }
            }

            // Show available on pAlpha in TR for Rent only (origin GB -> must NOT match origin=US or availability=flatrate).
            var showRent = new Show
            {
                Title = $"{tag} RentOnly GB",
                ShowType = ShowType.Tv,
                OriginCountry = "GB",
                Genres = ["Drama"],
                Popularity = 2000,
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Shows.Add(showRent);
            showUsRentId = showRent.Id;
            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = showRent.Id,
                StreamingPlatformId = pAlpha.Id,
                CountryCode = "TR",
                AvailabilityType = AvailabilityType.Rent,
                LastCheckedAt = now,
            });

            // Anime available on pLocalOnly in TR.
            var animeShow = new Show
            {
                Title = $"{tag} Local Anime",
                ShowType = ShowType.Anime,
                OriginCountry = "JP",
                Genres = ["Fantasy"],
                Popularity = 1500,
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Shows.Add(animeShow);
            showAnimeTrId = animeShow.Id;
            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = animeShow.Id,
                StreamingPlatformId = pLocalOnly.Id,
                CountryCode = "TR",
                AvailabilityType = AvailabilityType.Flatrate,
                LastCheckedAt = now,
            });

            await db.SaveChangesAsync();
        }

        // 1. /api/platforms/discover returns honest catalog fallback with not_configured status.
        var discoverPlatforms = await (await client.GetAsync("/api/platforms/discover?country=TR"))
            .Content.ReadFromJsonAsync<DiscoverPlatformsResponse>(Json);
        discoverPlatforms!.Source.Should().Be("catalog");
        discoverPlatforms.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "not_configured");
        discoverPlatforms.Items.Should().Contain(p => p.Key == $"tmdb:{pAlpha.TmdbProviderId}" && p.Id == pAlpha.Id);
        discoverPlatforms.Items.Should().Contain(p => p.Key == $"local:{pLocalOnly.Id:D}" && p.TmdbProviderId == null);

        // 2. OR semantics across pAlpha and pBeta + flatrate + origin=US + genre=18 (Drama) + SQL pagination (page 1 = 20, page 2 = 2).
        var qs = $"type=tv&watchRegion=TR&country=US&genre=18&platforms=tmdb:{pAlpha.TmdbProviderId},tmdb:{pBeta.TmdbProviderId}&availability=flatrate";
        var page1 = await (await client.GetAsync($"/api/shows/popular?{qs}&page=1"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        var page2 = await (await client.GetAsync($"/api/shows/popular?{qs}&page=2"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);

        page1!.Source.Should().Be("catalog");
        page1.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "not_configured");
        page1.Items.Should().HaveCount(20);
        page2!.Items.Should().HaveCount(2);

        var combinedIds = page1.Items.Concat(page2.Items).Select(i => i.Id!.Value).ToList();
        combinedIds.Should().OnlyHaveUniqueItems();
        combinedIds.Should().BeEquivalentTo(pagedShowIds);
        combinedIds.Should().NotContain(showUsRentId);

        // 3. Rent filter with origin=GB returns only the RentOnly show (watchRegion=TR vs origin country=GB).
        var rentOnly = await (await client.GetAsync($"/api/shows/popular?type=tv&watchRegion=TR&country=GB&platforms=tmdb:{pAlpha.TmdbProviderId}&availability=rent"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        rentOnly!.Source.Should().Be("catalog");
        rentOnly.Items.Should().ContainSingle(i => i.Id == showUsRentId);

        // 4. Local-only anime platform filter returns catalog fallback with honest AniList limitation notice.
        var animeFiltered = await (await client.GetAsync($"/api/shows/popular?type=anime&watchRegion=TR&platforms=local:{pLocalOnly.Id:D}&availability=flatrate"))
            .Content.ReadFromJsonAsync<PopularResponse>(Json);
        animeFiltered!.Source.Should().Be("catalog");
        animeFiltered.Items.Should().ContainSingle(i => i.Id == showAnimeTrId);
        animeFiltered.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "not_configured" && p.Message!.Contains("AniList", StringComparison.Ordinal));

        // 5. Read-only guarantee on /api/shows/popular: seeded counts unchanged.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Shows.CountAsync(s => s.Title.StartsWith(tag))).Should().Be(24);
            (await db.PlatformAvailability.CountAsync(a => a.StreamingPlatformId == pAlpha.Id || a.StreamingPlatformId == pBeta.Id || a.StreamingPlatformId == pLocalOnly.Id)).Should().Be(25);
        }
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string countryCode)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M523User", "en", "UTC", countryCode),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private sealed class UnconfiguredTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => throw new InvalidOperationException("Unconfigured TMDB must not be called.");
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct) => throw new InvalidOperationException("Unconfigured TMDB must not be called.");
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
    }
}
