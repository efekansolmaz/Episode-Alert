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

public sealed class MissedEpisodesIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task MissedEndpoint_EnforcesAuthFiltersDroppedAndWatched_RespectsWindowAndIsolatesUsers()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var anonClient = factory.CreateClient();
        using var userAClient = factory.CreateClient();
        using var userBClient = factory.CreateClient();

        var userAId = await RegisterAsync(userAClient, $"missed-a-{Guid.NewGuid():N}@example.com");
        _ = await RegisterAsync(userBClient, $"missed-b-{Guid.NewGuid():N}@example.com");

        Guid ep2DaysId, ep10DaysId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var watchingShow = new Show { Title = "Missed Alpha", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var ws1 = new Season { ShowId = watchingShow.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep2d = new Episode { ShowId = watchingShow.Id, SeasonId = ws1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Two Days Ago" };
            var ep10d = new Episode { ShowId = watchingShow.Id, SeasonId = ws1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ten Days Ago" };
            var epFuture = new Episode { ShowId = watchingShow.Id, SeasonId = ws1.Id, SeasonNumber = 1, EpisodeNumber = 3, Name = "Next Week" };
            watchingShow.Seasons.Add(ws1);
            watchingShow.Episodes.AddRange([ep10d, ep2d, epFuture]);

            var droppedShow = new Show { Title = "Missed Dropped", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var ds1 = new Season { ShowId = droppedShow.Id, SeasonNumber = 1, Name = "Season 1" };
            var droppedEp = new Episode { ShowId = droppedShow.Id, SeasonId = ds1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Dropped Ep" };
            droppedShow.Seasons.Add(ds1);
            droppedShow.Episodes.Add(droppedEp);

            var unfollowedShow = new Show { Title = "Missed Unfollowed", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var us1 = new Season { ShowId = unfollowedShow.Id, SeasonNumber = 1, Name = "Season 1" };
            var unfollowedEp = new Episode { ShowId = unfollowedShow.Id, SeasonId = us1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Unfollowed Ep" };
            unfollowedShow.Seasons.Add(us1);
            unfollowedShow.Episodes.Add(unfollowedEp);

            db.Shows.AddRange([watchingShow, droppedShow, unfollowedShow]);
            db.UserShows.AddRange(
                new UserShow { UserId = userAId, ShowId = watchingShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-20) },
                new UserShow { UserId = userAId, ShowId = droppedShow.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now.AddDays(-20) });

            db.EpisodeReleases.AddRange(
                CreateRelease(ep2d.Id, now.AddDays(-2), ReleaseStatus.AiredConfirmed, now),
                CreateRelease(ep10d.Id, now.AddDays(-10), ReleaseStatus.AiredConfirmed, now),
                CreateRelease(epFuture.Id, now.AddDays(5), ReleaseStatus.Scheduled, now),
                CreateRelease(droppedEp.Id, now.AddDays(-1), ReleaseStatus.AiredConfirmed, now),
                CreateRelease(unfollowedEp.Id, now.AddDays(-1), ReleaseStatus.AiredConfirmed, now));

            await db.SaveChangesAsync();
            ep2DaysId = ep2d.Id;
            ep10DaysId = ep10d.Id;
        }

        // 1. Unauthenticated -> 401
        var unauthResp = await anonClient.GetAsync("/api/calendar/missed");
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2. User A default (14d) returns both aired unwatched episodes, most recent first
        var defaultResp = await userAClient.GetAsync("/api/calendar/missed");
        defaultResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var defaultItems = (await defaultResp.Content.ReadFromJsonAsync<List<CalendarItemDto>>(Json))!;
        defaultItems.Select(i => i.EpisodeId).Should().Equal(ep2DaysId, ep10DaysId);

        // 3. Window days=7 returns only ep2DaysId
        var sevenResp = await userAClient.GetAsync("/api/calendar/missed?days=7&limit=10");
        sevenResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var sevenItems = (await sevenResp.Content.ReadFromJsonAsync<List<CalendarItemDto>>(Json))!;
        sevenItems.Select(i => i.EpisodeId).Should().Equal(ep2DaysId);

        // 4. Limit=1 returns only the most recent item
        var limitResp = await userAClient.GetAsync("/api/calendar/missed?days=14&limit=1");
        limitResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var limitItems = (await limitResp.Content.ReadFromJsonAsync<List<CalendarItemDto>>(Json))!;
        limitItems.Select(i => i.EpisodeId).Should().Equal(ep2DaysId);

        // 5. User B sees nothing (multi-user isolation)
        var userBResp = await userBClient.GetAsync("/api/calendar/missed");
        userBResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var userBItems = (await userBResp.Content.ReadFromJsonAsync<List<CalendarItemDto>>(Json))!;
        userBItems.Should().BeEmpty();

        // 6. Marking ep2DaysId watched removes it from /api/calendar/missed
        var markResp = await userAClient.PutAsJsonAsync($"/api/episodes/{ep2DaysId}/progress", new UpdateProgressRequest(null), Json);
        markResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var afterMarkResp = await userAClient.GetAsync("/api/calendar/missed?days=14&limit=10");
        afterMarkResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var afterMarkItems = (await afterMarkResp.Content.ReadFromJsonAsync<List<CalendarItemDto>>(Json))!;
        afterMarkItems.Select(i => i.EpisodeId).Should().Equal(ep10DaysId);
    }

    private static EpisodeRelease CreateRelease(Guid episodeId, DateTimeOffset scheduledAtUtc, ReleaseStatus status, DateTimeOffset now)
    {
        var release = EpisodeRelease.Create(episodeId, "US", scheduledAtUtc, true, ProviderKind.Tvmaze, Confidence.High, now);
        release.ForceStatus(status);
        return release;
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "MissedUser", "en", "UTC", "US"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
