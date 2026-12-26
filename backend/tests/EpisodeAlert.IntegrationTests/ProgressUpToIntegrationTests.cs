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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class ProgressUpToIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task MarkWatchedUpTo_EnforcesAuthValidationCrossShow_AndIsolatesUsersTransactionally()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var anonClient = factory.CreateClient();
        using var userAClient = factory.CreateClient();
        using var userBClient = factory.CreateClient();

        var userAId = await RegisterAsync(userAClient, $"upto-a-{Guid.NewGuid():N}@example.com");
        var userBId = await RegisterAsync(userBClient, $"upto-b-{Guid.NewGuid():N}@example.com");

        Guid showAId, showBId;
        Guid s0e1Id, s1e1Id, s1e2Id, s2e1Id, s2e2Id, s2e3Id, showBEpId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var showA = new Show { Title = "Bulk Catchup Alpha", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var s0 = new Season { ShowId = showA.Id, SeasonNumber = 0, Name = "Specials" };
            var s1 = new Season { ShowId = showA.Id, SeasonNumber = 1, Name = "Season 1" };
            var s2 = new Season { ShowId = showA.Id, SeasonNumber = 2, Name = "Season 2" };
            showA.Seasons.AddRange([s0, s1, s2]);

            var s0e1 = new Episode { ShowId = showA.Id, SeasonId = s0.Id, SeasonNumber = 0, EpisodeNumber = 1, Name = "OVA 1" };
            var s1e1 = new Episode { ShowId = showA.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "S01E01" };
            var s1e2 = new Episode { ShowId = showA.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "S01E02" };
            var s2e1 = new Episode { ShowId = showA.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = 1, Name = "S02E01" };
            var s2e2 = new Episode { ShowId = showA.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = 2, Name = "S02E02" };
            var s2e3 = new Episode { ShowId = showA.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = 3, Name = "S02E03" };
            showA.Episodes.AddRange([s0e1, s1e1, s1e2, s2e1, s2e2, s2e3]);

            var showB = new Show { Title = "Other Show Beta", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var sb1 = new Season { ShowId = showB.Id, SeasonNumber = 1, Name = "Season 1" };
            var sbEp = new Episode { ShowId = showB.Id, SeasonId = sb1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Beta Pilot" };
            showB.Seasons.Add(sb1);
            showB.Episodes.Add(sbEp);

            db.Shows.AddRange([showA, showB]);
            await db.SaveChangesAsync();

            showAId = showA.Id;
            showBId = showB.Id;
            s0e1Id = s0e1.Id;
            s1e1Id = s1e1.Id;
            s1e2Id = s1e2.Id;
            s2e1Id = s2e1.Id;
            s2e2Id = s2e2.Id;
            s2e3Id = s2e3.Id;
            showBEpId = sbEp.Id;
        }

        // 1. Unauthenticated -> 401
        var unauthResp = await anonClient.PutAsJsonAsync($"/api/shows/{showAId}/progress/up-to",
            new MarkWatchedUpToRequest(s2e2Id), Json);
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 2. Empty EpisodeId -> 400 validation_failed
        var invalidResp = await userAClient.PutAsJsonAsync($"/api/shows/{showAId}/progress/up-to",
            new MarkWatchedUpToRequest(Guid.Empty), Json);
        invalidResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var invalidBody = await invalidResp.Content.ReadAsStringAsync();
        invalidBody.Should().Contain("validation_failed");

        // 3. Cross-show episode -> 404
        var crossShowResp = await userAClient.PutAsJsonAsync($"/api/shows/{showAId}/progress/up-to",
            new MarkWatchedUpToRequest(showBEpId), Json);
        crossShowResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 4. Mark S01E01 watched earlier to verify timestamp preservation
        var earlier = now.AddDays(-3);
        (await userAClient.PutAsJsonAsync($"/api/episodes/{s1e1Id}/progress", new UpdateProgressRequest(earlier), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // 5. Mark watched up to S02E02
        var markResp = await userAClient.PutAsJsonAsync($"/api/shows/{showAId}/progress/up-to",
            new MarkWatchedUpToRequest(s2e2Id), Json);
        markResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await markResp.Content.ReadFromJsonAsync<ShowProgressUpToDto>(Json))!;
        dto.ShowId.Should().Be(showAId);
        dto.UpToEpisodeId.Should().Be(s2e2Id);
        dto.SeasonNumber.Should().Be(2);
        dto.EpisodeNumber.Should().Be(2);
        dto.AffectedCount.Should().Be(3); // S01E02, S02E01, S02E02
        dto.WatchedCount.Should().Be(4);
        dto.TotalCount.Should().Be(6);

        // 6. Idempotent repeat call
        var repeatResp = await userAClient.PutAsJsonAsync($"/api/shows/{showAId}/progress/up-to",
            new MarkWatchedUpToRequest(s2e2Id), Json);
        repeatResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var repeatDto = (await repeatResp.Content.ReadFromJsonAsync<ShowProgressUpToDto>(Json))!;
        repeatDto.AffectedCount.Should().Be(0);
        repeatDto.WatchedCount.Should().Be(4);

        // 7. Verify DB state: Season 0 & S02E03 untouched, S01E01 timestamp preserved, User B isolated
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userARows = await db.UserEpisodeProgress
                .Where(p => p.UserId == userAId)
                .ToDictionaryAsync(p => p.EpisodeId);

            userARows.Keys.Should().BeEquivalentTo([s1e1Id, s1e2Id, s2e1Id, s2e2Id]);
            userARows[s1e1Id].WatchedAt.Should().BeCloseTo(earlier, TimeSpan.FromSeconds(1));
            userARows.Should().NotContainKey(s0e1Id);
            userARows.Should().NotContainKey(s2e3Id);

            var userBCount = await db.UserEpisodeProgress.CountAsync(p => p.UserId == userBId);
            userBCount.Should().Be(0);
        }

        // 8. Season 0 target marks only Season 0 specials
        var specialResp = await userAClient.PutAsJsonAsync($"/api/shows/{showAId}/progress/up-to",
            new MarkWatchedUpToRequest(s0e1Id), Json);
        specialResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var specialDto = (await specialResp.Content.ReadFromJsonAsync<ShowProgressUpToDto>(Json))!;
        specialDto.SeasonNumber.Should().Be(0);
        specialDto.EpisodeNumber.Should().Be(1);
        specialDto.AffectedCount.Should().Be(1);
        specialDto.WatchedCount.Should().Be(5);
        specialDto.TotalCount.Should().Be(6);

        // Suppress unused variable warning for showBId
        showBId.Should().NotBe(Guid.Empty);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "UpToUser", "en", "UTC", "US"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
