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
using EpisodeAlert.Infrastructure.Providers.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class M521ShowRecommendationsIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task Recommendations_RequiresAuth_Returns404ForUnknown_AndNoStoreHeader()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var unauthClient = factory.CreateClient();
        var unauthResp = await unauthClient.GetAsync($"/api/shows/{Guid.NewGuid()}/recommendations");
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var authClient = factory.CreateClient();
        await RegisterAsync(authClient, $"m521-auth-{Guid.NewGuid():N}@example.com");

        var missingResp = await authClient.GetAsync($"/api/shows/{Guid.NewGuid()}/recommendations");
        missingResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missingResp.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task Recommendations_ReturnsTmdbAndAniListRelations_WithIsolatedPerUserFollowState()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userA = await RegisterAsync(clientA, $"m521-a-{Guid.NewGuid():N}@example.com");
        await RegisterAsync(clientB, $"m521-b-{Guid.NewGuid():N}@example.com");

        Guid tmdbSourceId, tmdbRecId, animeSourceId, animeSequelId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var tmdbSource = new Show { Title = "Fixture Chronicles", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            tmdbSource.AddExternalId(ProviderKind.Tmdb, FixtureTmdbProvider.FixtureShowId);

            var tmdbRec = new Show { Title = "Fixture Horizon", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            tmdbRec.AddExternalId(ProviderKind.Tmdb, "800002");

            var animeSource = new Show { Title = "Aether Journey", ShowType = ShowType.Anime, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            animeSource.AddExternalId(ProviderKind.Anilist, FixtureAniListProvider.FixtureAnimeId);

            var animeSequel = new Show { Title = "Aether Journey: Season 2", ShowType = ShowType.Anime, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            animeSequel.AddExternalId(ProviderKind.Anilist, "700002");

            db.Shows.AddRange(tmdbSource, tmdbRec, animeSource, animeSequel);
            db.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = tmdbRec.Id, AddedAt = now },
                new UserShow { UserId = userA, ShowId = animeSequel.Id, AddedAt = now });
            await db.SaveChangesAsync();

            tmdbSourceId = tmdbSource.Id;
            tmdbRecId = tmdbRec.Id;
            animeSourceId = animeSource.Id;
            animeSequelId = animeSequel.Id;
        }

        // TMDB TV recommendations
        var tvRespA = await clientA.GetAsync($"/api/shows/{tmdbSourceId}/recommendations");
        tvRespA.StatusCode.Should().Be(HttpStatusCode.OK);
        tvRespA.Headers.CacheControl?.NoStore.Should().BeTrue();
        var tvPayloadA = (await tvRespA.Content.ReadFromJsonAsync<ShowRecommendationsResponse>(Json))!;
        tvPayloadA.ShowId.Should().Be(tmdbSourceId);
        tvPayloadA.Items.Should().HaveCount(2);
        tvPayloadA.Items.Should().OnlyContain(i => i.RelationType == RecommendationRelationType.Similar);
        tvPayloadA.Items.Single(i => i.SourceKey == "tmdb:800002").Id.Should().Be(tmdbRecId);
        tvPayloadA.Items.Single(i => i.SourceKey == "tmdb:800002").IsFollowed.Should().BeTrue();
        tvPayloadA.Items.Single(i => i.SourceKey == "tmdb:800003").IsFollowed.Should().BeFalse();

        // User B must see IsFollowed=false (no cross-user leakage)
        var tvPayloadB = (await (await clientB.GetAsync($"/api/shows/{tmdbSourceId}/recommendations"))
            .Content.ReadFromJsonAsync<ShowRecommendationsResponse>(Json))!;
        tvPayloadB.Items.Should().OnlyContain(i => !i.IsFollowed);

        // AniList anime recommendations & snake_case relationType wire values
        var animeRaw = await clientA.GetAsync($"/api/shows/{animeSourceId}/recommendations");
        animeRaw.StatusCode.Should().Be(HttpStatusCode.OK);
        var animeJson = await animeRaw.Content.ReadAsStringAsync();
        animeJson.Should().Contain("\"relationType\":\"sequel\"");
        animeJson.Should().Contain("\"relationType\":\"side_story\"");
        animeJson.Should().Contain("\"relationType\":\"similar\"");

        var animePayloadA = JsonSerializer.Deserialize<ShowRecommendationsResponse>(animeJson, Json)!;
        animePayloadA.Items.Should().HaveCount(3);
        animePayloadA.Items.Single(i => i.SourceKey == "anilist:700002").Id.Should().Be(animeSequelId);
        animePayloadA.Items.Single(i => i.SourceKey == "anilist:700002").IsFollowed.Should().BeTrue();

        var animePayloadB = (await (await clientB.GetAsync($"/api/shows/{animeSourceId}/recommendations"))
            .Content.ReadFromJsonAsync<ShowRecommendationsResponse>(Json))!;
        animePayloadB.Items.Should().OnlyContain(i => !i.IsFollowed);
    }

    [Fact]
    public async Task Recommendations_Returns503_WhenProviderFails_AndEnforcesRateLimit()
    {
        await using var baseFactory = new EpisodeAlertApiFactory(
            postgres.ConnectionString,
            new Dictionary<string, string?> { ["RateLimiting:ShowsPopularPermitPerMinute"] = "2" });

        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITmdbProvider>();
                services.AddSingleton<ITmdbProvider>(new FailingTmdbProvider());
            });
        });

        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m521-err-{Guid.NewGuid():N}@example.com");

        Guid showId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = baseFactory.Clock.GetUtcNow();
            var show = new Show { Title = "Outage Show", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tmdb, "55555");
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        var first = await client.GetAsync($"/api/shows/{showId}/recommendations");
        first.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await first.Content.ReadAsStringAsync();
        body.Should().Contain("\"code\":\"provider_unavailable\"");

        var second = await client.GetAsync($"/api/shows/{showId}/recommendations");
        second.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        // 3rd request within the same minute exceeds shows_popular (permit=2) -> 429 with Retry-After
        var limited = await client.GetAsync($"/api/shows/{showId}/recommendations");
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M521User", "en", "UTC", "US"),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private sealed class FailingTmdbProvider : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct) =>
            throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated TMDB outage");
    }
}
