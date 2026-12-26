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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit.Abstractions;

namespace EpisodeAlert.IntegrationTests;

public sealed class M522PersonalizedRecommendationsIntegrationTests(PostgresFixture postgres, ITestOutputHelper output) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for M5.2-2 integration tests.");
    }

    [Fact]
    public async Task Recommendations_RequiresAuth_ReturnsEmptyWatchlist_AndNoStoreHeaders()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);

        using var unauthClient = factory.CreateClient();
        var unauth = await unauthClient.GetAsync("/api/users/me/recommendations");
        unauth.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m522-empty-{Guid.NewGuid():N}@example.com");

        var resp = await client.GetAsync("/api/users/me/recommendations");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        resp.Headers.CacheControl?.NoStore.Should().BeTrue();
        resp.Headers.Pragma.ToString().Should().Contain("no-cache");

        var raw = await resp.Content.ReadAsStringAsync();
        raw.Should().Contain("\"mode\":\"empty_watchlist\"");
        var payload = JsonSerializer.Deserialize<PersonalizedRecommendationsResponse>(raw, Json)!;
        payload.Mode.Should().Be(PersonalizedRecommendationMode.EmptyWatchlist);
        payload.Items.Should().BeEmpty();
        payload.Providers.Should().BeEmpty();
    }

    [Fact]
    public async Task Recommendations_BlendsTvAndAnime_ExcludesDropped_IsolatesUsers_AndClampsLimit()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userA = await RegisterAsync(clientA, $"m522-a-{Guid.NewGuid():N}@example.com");
        await RegisterAsync(clientB, $"m522-b-{Guid.NewGuid():N}@example.com");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var tvSeed = new Show { Title = "Fixture Chronicles", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, Genres = ["Drama"], CreatedAt = now, UpdatedAt = now };
            tvSeed.AddExternalId(ProviderKind.Tmdb, FixtureTmdbProvider.FixtureShowId);

            var animeSeed = new Show { Title = "Aether Journey", ShowType = ShowType.Anime, DataOrigin = DataOrigin.Provider, Genres = ["Fantasy"], CreatedAt = now, UpdatedAt = now };
            animeSeed.AddExternalId(ProviderKind.Anilist, FixtureAniListProvider.FixtureAnimeId);

            var droppedShow = new Show { Title = "Fixture Outpost", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, Genres = ["Drama"], CreatedAt = now, UpdatedAt = now };
            droppedShow.AddExternalId(ProviderKind.Tmdb, "800003");

            db.Shows.AddRange(tvSeed, animeSeed, droppedShow);
            db.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = tvSeed.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, AddedAt = now },
                new UserShow { UserId = userA, ShowId = animeSeed.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userA, ShowId = droppedShow.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now });
            await db.SaveChangesAsync();
        }

        // User A receives mixed TV + Anime with Dropped "Fixture Outpost" and followed seeds excluded.
        var respA = await clientA.GetAsync("/api/users/me/recommendations?limit=99");
        respA.StatusCode.Should().Be(HttpStatusCode.OK);
        respA.Headers.CacheControl?.NoStore.Should().BeTrue();
        respA.Headers.Pragma.ToString().Should().Contain("no-cache");

        var rawA = await respA.Content.ReadAsStringAsync();
        rawA.Should().Contain("\"mode\":\"personalized\"");
        rawA.Should().Contain("\"because_you_follow\"");
        rawA.Should().Contain("\"related_to_followed\"");

        var payloadA = JsonSerializer.Deserialize<PersonalizedRecommendationsResponse>(rawA, Json)!;
        payloadA.Items.Should().HaveCountLessThanOrEqualTo(20);
        payloadA.Items.Should().Contain(i => i.SourceKey == "tmdb:800002" && i.ShowType == ShowType.Tv);
        payloadA.Items.Should().Contain(i => i.SourceKey == "anilist:700002" && i.ShowType == ShowType.Anime);
        payloadA.Items.Should().NotContain(i => i.SourceKey == "tmdb:800001");
        payloadA.Items.Should().NotContain(i => i.SourceKey == "tmdb:800003");
        payloadA.Items.Should().NotContain(i => i.SourceKey == "anilist:700001");
        payloadA.Items.Should().OnlyContain(i => !i.IsFollowed);

        // limit=0 clamps to 1
        var clamped = await (await clientA.GetAsync("/api/users/me/recommendations?limit=0"))
            .Content.ReadFromJsonAsync<PersonalizedRecommendationsResponse>(Json);
        clamped!.Items.Should().HaveCount(1);

        // Invalid non-integer limit returns 400 validation_failed
        var invalid = await clientA.GetAsync("/api/users/me/recommendations?limit=abc");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await invalid.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"validation_failed\"");

        // User B sees strictly empty_watchlist (zero cross-user leakage).
        var payloadB = await (await clientB.GetAsync("/api/users/me/recommendations"))
            .Content.ReadFromJsonAsync<PersonalizedRecommendationsResponse>(Json);
        payloadB!.Mode.Should().Be(PersonalizedRecommendationMode.EmptyWatchlist);
        payloadB.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Recommendations_ProviderOutage_Returns503WithoutCatalog_And200FallbackCatalogWithCatalog_And200WhenEmpty()
    {
        RequireRealPostgres();

        // 1. Total outage with empty unfollowed catalog -> 503 provider_unavailable
        await using (var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString))
        await using (var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ITmdbProvider>();
            s.AddSingleton<ITmdbProvider>(new FailingTmdbProvider());
        })))
        {
            using var client = factory.CreateClient();
            var userId = await RegisterAsync(client, $"m522-503-{Guid.NewGuid():N}@example.com");

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = baseFactory.Clock.GetUtcNow();
                var seed = new Show { Title = $"Outage Seed {Guid.NewGuid():N}", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, Genres = ["Drama"], CreatedAt = now, UpdatedAt = now };
                seed.AddExternalId(ProviderKind.Tmdb, $"out-{Guid.NewGuid():N}"[..16]);
                db.Shows.Add(seed);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = seed.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
                await db.SaveChangesAsync();

                // Clean unfollowed TV rows in this shared fixture DB so we verify strict 503 path cleanly.
                var existingIds = await db.Shows.Where(sh => sh.ShowType == ShowType.Tv && sh.Id != seed.Id).Select(sh => sh.Id).ToListAsync();
                foreach (var eid in existingIds)
                {
                    db.UserShows.Add(new UserShow { UserId = userId, ShowId = eid, TrackingStatus = TrackingStatus.Dropped, AddedAt = now });
                }
                await db.SaveChangesAsync();
            }

            var resp = await client.GetAsync("/api/users/me/recommendations");
            resp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await resp.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"provider_unavailable\"");
        }

        // 2. Total outage with unfollowed local catalog -> 200 fallback_catalog
        await using (var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString))
        await using (var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ITmdbProvider>();
            s.AddSingleton<ITmdbProvider>(new FailingTmdbProvider());
        })))
        {
            using var client = factory.CreateClient();
            var userId = await RegisterAsync(client, $"m522-fb-{Guid.NewGuid():N}@example.com");

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = baseFactory.Clock.GetUtcNow();
                var seed = new Show { Title = $"FB Seed {Guid.NewGuid():N}", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, Genres = ["Drama"], CreatedAt = now, UpdatedAt = now };
                seed.AddExternalId(ProviderKind.Tmdb, $"fb-{Guid.NewGuid():N}"[..16]);
                var rescue = new Show { Title = "Catalog Rescue Series", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, Genres = ["Drama"], Popularity = 999, CreatedAt = now, UpdatedAt = now };
                rescue.AddExternalId(ProviderKind.Tmdb, $"rs-{Guid.NewGuid():N}"[..16]);
                db.Shows.AddRange(seed, rescue);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = seed.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
                await db.SaveChangesAsync();
            }

            var resp = await client.GetAsync("/api/users/me/recommendations");
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            var raw = await resp.Content.ReadAsStringAsync();
            raw.Should().Contain("\"mode\":\"fallback_catalog\"");
            var payload = JsonSerializer.Deserialize<PersonalizedRecommendationsResponse>(raw, Json)!;
            payload.Items.Should().Contain(i => i.Title == "Catalog Rescue Series");
            payload.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "unavailable");
        }

        // 3. Successful empty provider -> 200 (never 503)
        await using (var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString))
        await using (var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ITmdbProvider>();
            s.AddSingleton<ITmdbProvider>(new EmptyTmdbProvider());
        })))
        {
            using var client = factory.CreateClient();
            var userId = await RegisterAsync(client, $"m522-ok-empty-{Guid.NewGuid():N}@example.com");

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = baseFactory.Clock.GetUtcNow();
                var seed = new Show { Title = $"Empty Seed {Guid.NewGuid():N}", ShowType = ShowType.Tv, DataOrigin = DataOrigin.Provider, Genres = [], CreatedAt = now, UpdatedAt = now };
                seed.AddExternalId(ProviderKind.Tmdb, $"em-{Guid.NewGuid():N}"[..16]);
                db.Shows.Add(seed);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = seed.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
                await db.SaveChangesAsync();
            }

            var resp = await client.GetAsync("/api/users/me/recommendations");
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            var payload = await resp.Content.ReadFromJsonAsync<PersonalizedRecommendationsResponse>(Json);
            payload!.Mode.Should().Be(PersonalizedRecommendationMode.Personalized);
            payload.Providers.Should().ContainSingle(p => p.Provider == "tmdb" && p.Status == "ok");
        }
    }

    [Fact]
    public async Task Recommendations_EnforcesPerUserRateLimit_AndNoPendingModelChanges()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(
            postgres.ConnectionString,
            new Dictionary<string, string?> { ["RateLimiting:UsersRecommendationsPermitPerMinute"] = "2" });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.HasPendingModelChanges().Should().BeFalse();
        }

        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m522-rl-{Guid.NewGuid():N}@example.com");

        (await client.GetAsync("/api/users/me/recommendations")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/users/me/recommendations")).StatusCode.Should().Be(HttpStatusCode.OK);

        var limited = await client.GetAsync("/api/users/me/recommendations");
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.Should().NotBeNull();
        (await limited.Content.ReadAsStringAsync()).Should().Contain("\"code\":\"rate_limited\"");
    }

    [Fact]
    public async Task Recommendations_Postgres17ExplainPlans_UseIndexesNaturally()
    {
        RequireRealPostgres();
        var adminCsb = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        var dbName = $"ep_m522_{Guid.NewGuid():N}";
        await using (var adminConn = new NpgsqlConnection(adminCsb.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        var isolatedCs = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = dbName }.ConnectionString;
        try
        {
            var opts = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(isolatedCs, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                .UseSnakeCaseNamingConvention()
                .Options;
            await using var db = new AppDbContext(opts);
            await db.Database.MigrateAsync();

            var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
            var targetUser = CreateUser("m522-target");
            var noiseUser = CreateUser("m522-noise");
            db.Users.AddRange(targetUser, noiseUser);

            var shows = new List<Show>(600);
            var extIds = new List<ShowExternalId>(1200);
            var seasons = new List<Season>(600);
            var episodes = new List<Episode>(600);
            var userShows = new List<UserShow>(600);
            var progress = new List<UserEpisodeProgress>(600);

            for (var i = 0; i < 600; i++)
            {
                var show = new Show { Title = $"Plan Show {i}", ShowType = ShowType.Tv, Popularity = i, CreatedAt = now, UpdatedAt = now };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
                shows.Add(show);
                extIds.Add(new ShowExternalId { ShowId = show.Id, Provider = ProviderKind.Tmdb, ExternalId = $"p-tmdb-{i}" });
                extIds.Add(new ShowExternalId { ShowId = show.Id, Provider = ProviderKind.Tvmaze, ExternalId = $"p-mz-{i}" });
                seasons.Add(season);
                episodes.Add(ep);
                userShows.Add(new UserShow
                {
                    UserId = i < 5 ? targetUser.Id : noiseUser.Id,
                    ShowId = show.Id,
                    TrackingStatus = TrackingStatus.Watching,
                    AddedAt = now.AddDays(-i % 30),
                });
                progress.Add(new UserEpisodeProgress
                {
                    UserId = i < 5 ? targetUser.Id : noiseUser.Id,
                    EpisodeId = ep.Id,
                    IsWatched = true,
                    WatchedAt = now.AddMinutes(-i),
                });
            }

            db.Shows.AddRange(shows);
            db.ShowExternalIds.AddRange(extIds);
            db.Seasons.AddRange(seasons);
            db.Episodes.AddRange(episodes);
            db.UserShows.AddRange(userShows);
            db.UserEpisodeProgress.AddRange(progress);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("ANALYZE;");

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "Query 1: user_shows watchlist",
                $"EXPLAIN (FORMAT TEXT) SELECT us.show_id, us.tracking_status, us.is_favorite, us.added_at FROM user_shows us WHERE us.user_id = '{targetUser.Id}'",
                ["ix_user_shows_user_id_show_id"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "Query 2: show_external_ids followed semi-join",
                $"EXPLAIN (FORMAT TEXT) SELECT e.show_id, e.provider, e.external_id FROM show_external_ids e WHERE EXISTS (SELECT 1 FROM user_shows us WHERE us.user_id = '{targetUser.Id}' AND us.show_id = e.show_id)",
                ["ix_user_shows_user_id_show_id", "ix_show_external_ids_show_id"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "Query 3: user_episode_progress grouped aggregation",
                $"EXPLAIN (FORMAT TEXT) SELECT ep.show_id, count(*), max(p.watched_at) FROM user_episode_progress p INNER JOIN episodes ep ON ep.id = p.episode_id WHERE p.user_id = '{targetUser.Id}' AND p.is_watched AND EXISTS (SELECT 1 FROM user_shows us WHERE us.user_id = '{targetUser.Id}' AND us.show_id = ep.show_id AND us.tracking_status <> 'dropped') GROUP BY ep.show_id",
                ["ix_user_episode_progress_user_watched_at", "ix_user_episode_progress_user_id_episode_id"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "Query 4: show_external_ids candidate batch lookup",
                "EXPLAIN (FORMAT TEXT) SELECT provider, external_id, show_id FROM show_external_ids WHERE provider = ANY(ARRAY['tmdb']) AND external_id = ANY(ARRAY['p-tmdb-1','p-tmdb-2'])",
                ["ix_show_external_ids_provider_external_id"]);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var dropConn = new NpgsqlConnection(adminCsb.ConnectionString);
            await dropConn.OpenAsync();
            await using var termCmd = new NpgsqlCommand(
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid();",
                dropConn);
            termCmd.Parameters.AddWithValue("db", dbName);
            await termCmd.ExecuteNonQueryAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{dbName}\";", dropConn);
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    private async Task AssertPlanUsesIndexAsync(string connectionString, string label, string explainSql, string[] acceptedIndexes)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(explainSql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        var planText = string.Join(Environment.NewLine, lines);
        output.WriteLine($"=== {label} ===");
        output.WriteLine(planText);

        planText.Should().Match(
            p => p.Contains("Index Scan", StringComparison.Ordinal)
                || p.Contains("Index Only Scan", StringComparison.Ordinal)
                || p.Contains("Bitmap Index Scan", StringComparison.Ordinal),
            $"query '{label}' should use an index plan on PostgreSQL 17:\n{planText}");

        acceptedIndexes.Any(idx => planText.Contains(idx, StringComparison.Ordinal))
            .Should().BeTrue($"query '{label}' should use one of [{string.Join(", ", acceptedIndexes)}], actual plan:\n{planText}");
    }

    private static ApplicationUser CreateUser(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.com";
        return new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
        };
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M522User", "en", "UTC", "US"),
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
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) =>
            throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated TMDB outage");
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) =>
            throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated TMDB outage");
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct) =>
            throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated TMDB outage");
    }

    private sealed class EmptyTmdbProvider : ITmdbProvider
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
        public Task<IReadOnlyList<ProviderRecommendation>> GetRecommendationsAsync(string tmdbId, int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderRecommendation>>([]);
    }
}
