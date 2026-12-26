using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class UserImportIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task ExportThenDryRunAndImport_RoundTripsAcrossUsers_HandlesUnmatched_AndEnforcesAuthLimits()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var anonClient = factory.CreateClient();
        using var userAClient = factory.CreateClient();
        using var userBClient = factory.CreateClient();

        await RegisterAsync(userAClient, $"import-a-{Guid.NewGuid():N}@example.com");
        var userBId = await RegisterAsync(userBClient, $"import-b-{Guid.NewGuid():N}@example.com");

        Guid showId, ep1Id, ep2Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "Roundtrip Series",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            show.AddExternalId(ProviderKind.Tvmaze, "554433");
            var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep1 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var ep2 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2" };
            show.Seasons.Add(s1);
            show.Episodes.AddRange([ep1, ep2]);
            db.Shows.Add(show);
            await db.SaveChangesAsync();

            showId = show.Id;
            ep1Id = ep1.Id;
            ep2Id = ep2.Id;
        }

        // User A follows the show, sets favorite/status, and marks ep1 + ep2 watched.
        (await userAClient.PostAsync($"/api/shows/{showId}/follow", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await userAClient.PutAsJsonAsync($"/api/users/me/shows/{showId}",
            new UpdateUserShowRequest(IsFavorite: true, TrackingStatus: TrackingStatus.Watching, NotificationsMuted: false), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await userAClient.PutAsJsonAsync($"/api/episodes/{ep1Id}/progress", new UpdateProgressRequest(now.AddDays(-2)), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await userAClient.PutAsJsonAsync($"/api/episodes/{ep2Id}/progress", new UpdateProgressRequest(now.AddDays(-1)), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Export JSON from User A.
        var exportResp = await userAClient.GetAsync("/api/users/me/export?format=json");
        exportResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var exportJson = await exportResp.Content.ReadAsStringAsync();

        // 1. Unauthenticated -> 401
        using var unauthContent = new StringContent(exportJson, Encoding.UTF8, "application/json");
        var unauthResp = await anonClient.PostAsync("/api/users/me/import?dryRun=true", unauthContent);
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2. Unsupported schemaVersion -> 400
        var badVersionResp = await userBClient.PostAsJsonAsync("/api/users/me/import",
            new UserImportRequest(99, [], []), Json);
        badVersionResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badVersionResp.Content.ReadAsStringAsync()).Should().Contain("validation_failed");

        // 3. Payload > 2 MiB -> 413 Payload Too Large
        var oversizedJson = $"{{\"schemaVersion\":1,\"watchlist\":[],\"watchedEpisodes\":[],\"pad\":\"{new string('a', 2 * 1024 * 1024 + 1024)}\"}}";
        using var oversizedContent = new StringContent(oversizedJson, Encoding.UTF8, "application/json");
        var oversizedResp = await userBClient.PostAsync("/api/users/me/import", oversizedContent);
        oversizedResp.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        // 4. Dry-run unmodified export JSON directly into User B
        using var dryRunContent = new StringContent(exportJson, Encoding.UTF8, "application/json");
        var dryRunResp = await userBClient.PostAsync("/api/users/me/import?dryRun=true", dryRunContent);
        dryRunResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dryRunResult = (await dryRunResp.Content.ReadFromJsonAsync<UserImportResultDto>(Json))!;
        dryRunResult.DryRun.Should().BeTrue();
        dryRunResult.WatchlistAdded.Should().Be(1);
        dryRunResult.EpisodesImported.Should().Be(2);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserShows.CountAsync(us => us.UserId == userBId)).Should().Be(0);
            (await db.UserEpisodeProgress.CountAsync(p => p.UserId == userBId)).Should().Be(0);
        }

        // 5. Real import into User B
        using var importContent = new StringContent(exportJson, Encoding.UTF8, "application/json");
        var importResp = await userBClient.PostAsync("/api/users/me/import?dryRun=false", importContent);
        importResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var importResult = (await importResp.Content.ReadFromJsonAsync<UserImportResultDto>(Json))!;
        importResult.DryRun.Should().BeFalse();
        importResult.WatchlistAdded.Should().Be(1);
        importResult.EpisodesImported.Should().Be(2);

        // 6. Second idempotent import into User B + unmatched show/episode reported without failing matched items
        var mixedRequest = new UserImportRequest(
            SchemaVersion: 1,
            Watchlist:
            [
                new ImportShowItemDto(showId, "Roundtrip Series", TrackingStatus.Watching, true, false, now, null),
                new ImportShowItemDto(Guid.NewGuid(), "Ghost Show", TrackingStatus.PlanToWatch, false, false, now, null),
            ],
            WatchedEpisodes:
            [
                new ImportWatchedEpisodeDto(ep1Id, showId, 1, 1, now),
                new ImportWatchedEpisodeDto(Guid.NewGuid(), Guid.NewGuid(), 1, 1, now),
            ]);
        var repeatResp = await userBClient.PostAsJsonAsync("/api/users/me/import", mixedRequest, Json);
        repeatResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var repeatResult = (await repeatResp.Content.ReadFromJsonAsync<UserImportResultDto>(Json))!;
        repeatResult.WatchlistAdded.Should().Be(0);
        repeatResult.WatchlistUnchanged.Should().Be(1);
        repeatResult.WatchlistSkipped.Should().Be(1);
        repeatResult.EpisodesImported.Should().Be(0);
        repeatResult.EpisodesAlreadyWatched.Should().Be(1);
        repeatResult.EpisodesSkipped.Should().Be(1);
        repeatResult.UnmatchedShows.Should().ContainSingle(u => u.Title == "Ghost Show");
    }

    [Fact]
    public async Task Import_NormalizesNonUtcOffsets_NullAndFutureTimestamps_ToUtcInPostgres()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"import-tz-{Guid.NewGuid():N}@example.com");

        Guid showId, ep1Id, ep2Id, ep3Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "Timezone Offset Show",
                ShowType = ShowType.Tv,
                OriginCountry = "TR",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep1 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var ep2 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2" };
            var ep3 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 3, Name = "Ep 3" };
            show.Seasons.Add(s1);
            show.Episodes.AddRange([ep1, ep2, ep3]);
            db.Shows.Add(show);
            await db.SaveChangesAsync();

            showId = show.Id;
            ep1Id = ep1.Id;
            ep2Id = ep2.Id;
            ep3Id = ep3.Id;
        }

        // Non-UTC offsets (+03:00, -05:00), null, and future (+03:00) timestamps in raw JSON payload
        var rawJson = $$"""
        {
          "schemaVersion": 1,
          "watchlist": [
            {
              "showId": "{{showId}}",
              "title": "Timezone Offset Show",
              "trackingStatus": "watching",
              "isFavorite": true,
              "notificationsMuted": false,
              "addedAt": "2026-11-30T15:00:00+03:00"
            }
          ],
          "watchedEpisodes": [
            {
              "episodeId": "{{ep1Id}}",
              "showId": "{{showId}}",
              "seasonNumber": 1,
              "episodeNumber": 1,
              "watchedAt": "2026-11-29T20:30:00-05:00"
            },
            {
              "episodeId": "{{ep2Id}}",
              "showId": "{{showId}}",
              "seasonNumber": 1,
              "episodeNumber": 2,
              "watchedAt": null
            },
            {
              "episodeId": "{{ep3Id}}",
              "showId": "{{showId}}",
              "seasonNumber": 1,
              "episodeNumber": 3,
              "watchedAt": "2026-12-02T15:00:00+03:00"
            }
          ]
        }
        """;

        using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
        var resp = await client.PostAsync("/api/users/me/import?dryRun=false", content);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = (await resp.Content.ReadFromJsonAsync<UserImportResultDto>(Json))!;
        result.WatchlistAdded.Should().Be(1);
        result.EpisodesImported.Should().Be(3);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userShow = await db.UserShows.SingleAsync(us => us.UserId == userId && us.ShowId == showId);
            userShow.AddedAt.Should().Be(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
            userShow.AddedAt.Offset.Should().Be(TimeSpan.Zero);

            var progress = await db.UserEpisodeProgress
                .Where(p => p.UserId == userId)
                .ToDictionaryAsync(p => p.EpisodeId);

            // 2026-11-29T20:30:00-05:00 == 2026-11-30T01:30:00Z
            progress[ep1Id].WatchedAt.Should().Be(new DateTimeOffset(2026, 11, 30, 1, 30, 0, TimeSpan.Zero));
            progress[ep1Id].WatchedAt.Offset.Should().Be(TimeSpan.Zero);

            // null -> defaults to utcNow
            progress[ep2Id].WatchedAt.Should().Be(now);
            progress[ep2Id].WatchedAt.Offset.Should().Be(TimeSpan.Zero);

            // future +03:00 -> clamped to utcNow
            progress[ep3Id].WatchedAt.Should().Be(now);
            progress[ep3Id].WatchedAt.Offset.Should().Be(TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task UserImportRateLimiter_PartitionsByAuthenticatedUser_AndSeparatelyForAnonymous()
    {
        await using var factory = new EpisodeAlertApiFactory(
            postgres.ConnectionString,
            new Dictionary<string, string?>
            {
                ["RateLimiting:UserImportPermitPerMinute"] = "2",
            });

        using var userAClient = factory.CreateClient();
        using var userBClient = factory.CreateClient();
        using var anonClient = factory.CreateClient();

        await RegisterAsync(userAClient, $"rl-a-{Guid.NewGuid():N}@example.com");
        await RegisterAsync(userBClient, $"rl-b-{Guid.NewGuid():N}@example.com");

        var emptyPayload = new UserImportRequest(1, [], []);

        // User A uses both permits, then hits 429
        (await userAClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await userAClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await userAClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // User B from the same client/IP has its own user partition and still succeeds twice
        (await userBClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await userBClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await userBClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // Anonymous requests on the same IP use the IP partition independently (401 until IP limit hits 429)
        (await anonClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonClient.PostAsJsonAsync("/api/users/me/import?dryRun=true", emptyPayload, Json))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "ImportUser", "en", "UTC", "US"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
