using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class SeasonWatchedProgressIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task GetDetail_And_GetSeasons_ReturnGroupedPerSeasonWatchedCount_IsolatedPerUser_OnPostgres17()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userAId = await RegisterAsync(clientA, $"prod012-a-{Guid.NewGuid():N}@example.com");
        await RegisterAsync(clientB, $"prod012-b-{Guid.NewGuid():N}@example.com");

        var now = factory.Clock.GetUtcNow();
        Guid showId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "Season Progress Test Series",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                LastSyncedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            };

            var s0 = new Season { ShowId = show.Id, SeasonNumber = 0, Name = "Specials" };
            var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var s2 = new Season { ShowId = show.Id, SeasonNumber = 2, Name = "Season 2" };
            var s3 = new Season { ShowId = show.Id, SeasonNumber = 3, Name = "Season 3" };
            var s4 = new Season { ShowId = show.Id, SeasonNumber = 4, Name = "Season 4 (TBA)" };
            show.Seasons.AddRange(s0, s1, s2, s3, s4);

            var sp1 = new Episode { ShowId = show.Id, SeasonId = s0.Id, SeasonNumber = 0, EpisodeNumber = 1, Name = "Special 1" };
            var s1Eps = Enumerable.Range(1, 3)
                .Select(n => new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = n, Name = $"S1E{n}" })
                .ToList();
            var s2Eps = Enumerable.Range(1, 4)
                .Select(n => new Episode { ShowId = show.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = n, Name = $"S2E{n}" })
                .ToList();
            var s3Eps = Enumerable.Range(1, 2)
                .Select(n => new Episode { ShowId = show.Id, SeasonId = s3.Id, SeasonNumber = 3, EpisodeNumber = n, Name = $"S3E{n}" })
                .ToList();

            show.Episodes.Add(sp1);
            show.Episodes.AddRange(s1Eps);
            show.Episodes.AddRange(s2Eps);
            show.Episodes.AddRange(s3Eps);

            db.Shows.Add(show);
            db.UserShows.Add(new UserShow
            {
                UserId = userAId,
                ShowId = show.Id,
                TrackingStatus = TrackingStatus.Watching,
                AddedAt = now,
            });

            // User A watched: S0 (1/1), S1 (3/3), S2 (2/4), S3 (0/2), S4 (0/0).
            foreach (var ep in new[] { sp1 }.Concat(s1Eps).Concat(s2Eps.Take(2)))
            {
                db.UserEpisodeProgress.Add(new UserEpisodeProgress
                {
                    UserId = userAId,
                    EpisodeId = ep.Id,
                    IsWatched = true,
                    WatchedAt = now,
                });
            }

            await db.SaveChangesAsync();
            showId = show.Id;
        }

        // User A: GET /api/shows/{id}
        var detailA = await clientA.GetFromJsonAsync<ShowDetailDto>($"/api/shows/{showId}", Json);
        detailA.Should().NotBeNull();
        detailA!.Tracking.Should().NotBeNull();
        detailA.Tracking!.WatchedCount.Should().Be(6);
        detailA.Tracking.TotalEpisodes.Should().Be(10);
        detailA.Seasons.Select(s => (s.SeasonNumber, s.EpisodeCount, s.WatchedCount)).Should().Equal(
            (1, 3, 3),
            (2, 4, 2),
            (3, 2, 0),
            (4, 0, 0),
            (0, 1, 1));

        // User A: GET /api/shows/{id}/seasons
        var seasonsA = await clientA.GetFromJsonAsync<List<SeasonDto>>($"/api/shows/{showId}/seasons", Json);
        seasonsA.Should().NotBeNull();
        seasonsA!.Select(s => (s.SeasonNumber, s.EpisodeCount, s.WatchedCount)).Should().Equal(
            (1, 3, 3),
            (2, 4, 2),
            (3, 2, 0),
            (4, 0, 0),
            (0, 1, 1));

        // User B (another user with no progress): all WatchedCount values must be 0.
        var detailB = await clientB.GetFromJsonAsync<ShowDetailDto>($"/api/shows/{showId}", Json);
        detailB!.Tracking.Should().BeNull();
        detailB.Seasons.Should().OnlyContain(s => s.WatchedCount == 0);

        var seasonsB = await clientB.GetFromJsonAsync<List<SeasonDto>>($"/api/shows/{showId}/seasons", Json);
        seasonsB!.Should().OnlyContain(s => s.WatchedCount == 0);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Prod012Tester", "en", "UTC", "US"), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
