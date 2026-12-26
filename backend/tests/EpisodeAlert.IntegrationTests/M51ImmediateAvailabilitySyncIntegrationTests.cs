using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class M51ImmediateAvailabilitySyncIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for M5.1-F1 integration tests");
    }

    [Fact]
    public async Task ImportAndFollow_AutomaticallySyncsAvailabilityInBackground_AndCoalescesConcurrentRequests()
    {
        RequireRealPostgres();
        var watchProviderCalls = 0;
        var tmdb = new CountingTmdbProvider(
            tmdbId: "910001",
            title: "Immediate Avail Series",
            onGetWatchProviders: _ =>
            {
                Interlocked.Increment(ref watchProviderCalls);
                return
                [
                    new ProviderAvailability("TR", 8, "Netflix", "https://image.tmdb.org/t/p/w92/netflix.png", AvailabilityType.Flatrate),
                    new ProviderAvailability("US", 8, "Netflix", "https://image.tmdb.org/t/p/w92/netflix.png", AvailabilityType.Flatrate),
                ];
            });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<ITmdbProvider>();
            s.AddSingleton<ITmdbProvider>(tmdb);
        }));

        using var client = factory.CreateClient();
        var (_, token) = await RegisterAsync(client, $"m51f1-auto-{Guid.NewGuid():N}@example.com", "TR");

        // Fire concurrent import requests for the same TMDB show.
        var importTasks = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var res = await c.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tmdb:910001"), Json);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await res.Content.ReadFromJsonAsync<ImportShowResponse>(Json))!.Id;
        }).ToArray();

        var importedIds = await Task.WhenAll(importTasks);
        importedIds.Distinct().Should().ContainSingle();
        var showId = importedIds[0];

        // Concurrent follow requests right after import must stay idempotent and coalesce cleanly.
        var followTasks = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var res = await c.PostAsync($"/api/shows/{showId}/follow", content: null);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
        }).ToArray();
        await Task.WhenAll(followTasks);

        // Wait for the hosted AvailabilitySyncBackgroundService to populate PlatformAvailability (no manual worker call!).
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        List<PlatformDto> trPlatforms = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            trPlatforms = (await client.GetFromJsonAsync<List<PlatformDto>>("/api/platforms?country=TR", Json))!;
            if (trPlatforms.Any(p => p.Name == "Netflix"))
            {
                break;
            }
            await Task.Delay(50);
        }

        trPlatforms.Should().Contain(p => p.Name == "Netflix");
        var netflixId = trPlatforms.First(p => p.Name == "Netflix").Id;

        var filtered = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>(
            $"/api/users/me/shows?platformId={netflixId}&country=TR",
            Json))!;
        filtered.TotalCount.Should().Be(1);
        filtered.Items.Should().ContainSingle(i => i.Show.Id == showId);

        // Concurrent imports + follows must have coalesced to a single watch-provider call.
        watchProviderCalls.Should().Be(1);
    }

    [Fact]
    public async Task PlatformOptions_MatchFilterableAvailabilityOnly_PreservingOwnershipPaginationAndSorting()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var (userAId, _) = await RegisterAsync(clientA, $"m51f1-opt-a-{Guid.NewGuid():N}@example.com", "TR");
        var (userBId, _) = await RegisterAsync(clientB, $"m51f1-opt-b-{Guid.NewGuid():N}@example.com", "TR");

        Guid availPlatformId, releaseOnlyPlatformId, showA1Id, showA2Id, showBId;
        var now = factory.Clock.GetUtcNow();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var availPlatform = new StreamingPlatform { Name = $"AvailOnly-{Guid.NewGuid():N}", NormalizedName = $"availonly{Guid.NewGuid():N}" };
            var releaseOnlyPlatform = new StreamingPlatform { Name = $"ReleaseOnly-{Guid.NewGuid():N}", NormalizedName = $"releaseonly{Guid.NewGuid():N}" };
            db.StreamingPlatforms.AddRange(availPlatform, releaseOnlyPlatform);

            var showA1 = new Show { Title = "Alpha Avail Show", ShowType = ShowType.Tv, OriginCountry = "TR", CreatedAt = now, UpdatedAt = now };
            var showA2 = new Show { Title = "Beta Avail Show", ShowType = ShowType.Tv, OriginCountry = "TR", CreatedAt = now, UpdatedAt = now };
            var showB = new Show { Title = "UserB Private Avail", ShowType = ShowType.Tv, OriginCountry = "TR", CreatedAt = now, UpdatedAt = now };

            var season = new Season { ShowId = showA1.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = showA1.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
            var rel = EpisodeRelease.Create(ep.Id, "TR", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now);
            rel.StreamingPlatformId = releaseOnlyPlatform.Id;
            ep.Releases.Add(rel);
            showA1.Seasons.Add(season);
            showA1.Episodes.Add(ep);

            db.Shows.AddRange(showA1, showA2, showB);
            db.PlatformAvailability.AddRange(
                new PlatformAvailability { ShowId = showA1.Id, StreamingPlatformId = availPlatform.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showA2.Id, StreamingPlatformId = availPlatform.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = showB.Id, StreamingPlatformId = availPlatform.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });
            db.UserShows.AddRange(
                new UserShow { UserId = userAId, ShowId = showA1.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddMinutes(-10) },
                new UserShow { UserId = userAId, ShowId = showA2.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddMinutes(-5) },
                new UserShow { UserId = userBId, ShowId = showB.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();

            availPlatformId = availPlatform.Id;
            releaseOnlyPlatformId = releaseOnlyPlatform.Id;
            showA1Id = showA1.Id;
            showA2Id = showA2.Id;
            showBId = showB.Id;
        }

        var trPlatforms = (await clientA.GetFromJsonAsync<List<PlatformDto>>("/api/platforms?country=TR", Json))!;
        trPlatforms.Should().Contain(p => p.Id == availPlatformId);
        trPlatforms.Should().NotContain(p => p.Id == releaseOnlyPlatformId);

        // User A sees only their own shows with sorting + pagination intact.
        var page1 = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>(
            $"/api/users/me/shows?platformId={availPlatformId}&country=TR&sort=added_desc&page=1&pageSize=1",
            Json))!;
        page1.TotalCount.Should().Be(2);
        page1.TotalPages.Should().Be(2);
        page1.Items.Should().ContainSingle(i => i.Show.Id == showA2Id);
        page1.Items.Should().NotContain(i => i.Show.Id == showBId);

        var page2 = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>(
            $"/api/users/me/shows?platformId={availPlatformId}&country=TR&sort=title&page=2&pageSize=1",
            Json))!;
        page2.TotalCount.Should().Be(2);
        page2.Items.Should().ContainSingle(i => i.Show.Id == showA2Id);

        var byNext = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>(
            $"/api/users/me/shows?platformId={availPlatformId}&country=TR&sort=next_episode&page=1&pageSize=1",
            Json))!;
        byNext.Items.Should().ContainSingle(i => i.Show.Id == showA1Id);
    }

    [Fact]
    public async Task AvailabilitySync_Postgres17_TransientFailurePreservesValidRows_WhileEmptyClearsStaleRows()
    {
        RequireRealPostgres();
        var mode = "fail";
        var tmdb = new CountingTmdbProvider(
            tmdbId: "920001",
            title: "Preservation Show",
            onGetWatchProviders: _ => mode switch
            {
                "fail" => throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated 503"),
                "empty" => [],
                _ => [new ProviderAvailability("TR", 8, "Netflix", "https://image.tmdb.org/t/p/w92/n.png", AvailabilityType.Flatrate)],
            });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<ITmdbProvider>();
            s.AddSingleton<ITmdbProvider>(tmdb);
        }));

        Guid showId;
        var now = baseFactory.Clock.GetUtcNow();
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Preservation Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tmdb, "920001");
            var platform = new StreamingPlatform { Name = $"PreserveNet-{Guid.NewGuid():N}", NormalizedName = $"preservenet{Guid.NewGuid():N}" };
            db.Shows.Add(show);
            db.StreamingPlatforms.Add(platform);
            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = show.Id,
                StreamingPlatformId = platform.Id,
                CountryCode = "TR",
                AvailabilityType = AvailabilityType.Flatrate,
                LastCheckedAt = now.AddDays(-1),
            });
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        // Transient failure must throw and preserve the previously valid row.
        using (var failScope = factory.Services.CreateScope())
        {
            var svc = failScope.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
            var act = () => svc.SyncShowDetailedAsync(showId, CancellationToken.None);
            await act.Should().ThrowAsync<ProviderUnavailableException>();
        }
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.PlatformAvailability.CountAsync(a => a.ShowId == showId)).Should().Be(1);
        }

        // Genuinely empty response clears stale rows cleanly.
        mode = "empty";
        using (var emptyScope = factory.Services.CreateScope())
        {
            var svc = emptyScope.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
            var result = await svc.SyncShowDetailedAsync(showId, CancellationToken.None);
            result.Outcome.Should().Be(AvailabilitySyncOutcome.SyncedEmpty);
            result.RowCount.Should().Be(0);
        }
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.PlatformAvailability.CountAsync(a => a.ShowId == showId)).Should().Be(0);
        }
    }

    private static async Task<(Guid UserId, string Token)> RegisterAsync(HttpClient client, string email, string country)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M51F1User", "en", "UTC", country),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (auth.User.Id, auth.AccessToken);
    }

    private sealed class CountingTmdbProvider(
        string tmdbId,
        string title,
        Func<string, IReadOnlyList<ProviderAvailability>> onGetWatchProviders) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult(externalId == tmdbId
                ? new ProviderShowDetails(
                    new ProviderShowSummary(ProviderKind.Tmdb, tmdbId, title, null, null, null, null, ShowType.Tv, "running", new DateOnly(2026, 10, 1), ["Drama"], "US", 90, new Dictionary<ProviderKind, string>()),
                    null, "en", "Netflix", [], [])
                : null);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string id, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string id, CancellationToken ct) =>
            Task.FromResult(onGetWatchProviders(id));
    }
}
