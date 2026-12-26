using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class M51WatchlistPlatformFilterIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task Watchlist_PlatformFilter_UsesPrimaryCountryDefault_NormalizesOverride_Deduplicates_AndIsolatesUsers()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var userAId = await RegisterAsync(clientA, $"m51-plat-a-{Guid.NewGuid():N}@example.com", "US");
        var userBId = await RegisterAsync(clientB, $"m51-plat-b-{Guid.NewGuid():N}@example.com", "TR");

        Guid netflixId, otherPlatformId, usMultiTypeShowId, trOnlyShowId, otherPlatformShowId, userBOnlyShowId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var netflix = new StreamingPlatform
            {
                Name = $"Netflix-{Guid.NewGuid():N}",
                NormalizedName = $"netflix{Guid.NewGuid():N}",
                LogoPath = "https://image.tmdb.org/t/p/w92/netflix.png",
            };
            var otherPlatform = new StreamingPlatform
            {
                Name = $"Other-{Guid.NewGuid():N}",
                NormalizedName = $"other{Guid.NewGuid():N}",
            };

            Show AddShow(string title, ShowType type = ShowType.Tv)
            {
                var show = new Show
                {
                    Title = title,
                    ShowType = type,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.Shows.Add(show);
                return show;
            }

            var usMultiTypeShow = AddShow("Alpha US MultiType");
            var trOnlyShow = AddShow("Beta TR Only");
            var otherPlatformShow = AddShow("Gamma Other Platform");
            var userBOnlyShow = AddShow("Delta User B Only");

            db.StreamingPlatforms.AddRange(netflix, otherPlatform);
            // Multiple availability types for the same (show, platform, country) must not duplicate watchlist rows.
            db.PlatformAvailability.AddRange(
                new PlatformAvailability { ShowId = usMultiTypeShow.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = usMultiTypeShow.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Rent, LastCheckedAt = now },
                new PlatformAvailability { ShowId = usMultiTypeShow.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Buy, LastCheckedAt = now },
                new PlatformAvailability { ShowId = trOnlyShow.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = otherPlatformShow.Id, StreamingPlatformId = otherPlatform.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Free, LastCheckedAt = now },
                new PlatformAvailability { ShowId = userBOnlyShow.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = userBOnlyShow.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });

            db.UserShows.AddRange(
                new UserShow { UserId = userAId, ShowId = usMultiTypeShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-3) },
                new UserShow { UserId = userAId, ShowId = trOnlyShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-2) },
                new UserShow { UserId = userAId, ShowId = otherPlatformShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-1) },
                new UserShow { UserId = userBId, ShowId = userBOnlyShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });

            await db.SaveChangesAsync();

            netflixId = netflix.Id;
            otherPlatformId = otherPlatform.Id;
            usMultiTypeShowId = usMultiTypeShow.Id;
            trOnlyShowId = trOnlyShow.Id;
            otherPlatformShowId = otherPlatformShow.Id;
            userBOnlyShowId = userBOnlyShow.Id;
        }

        // Default (no platformId/country): returns all 3 shows for User A.
        var allA = (await (await clientA.GetAsync("/api/users/me/shows")).Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        allA.TotalCount.Should().Be(3);
        allA.Items.Select(i => i.Show.Id).Should().BeEquivalentTo([usMultiTypeShowId, trOnlyShowId, otherPlatformShowId]);

        // platformId without country: defaults to User A's primary country (US), deduplicates 3 availability rows to 1 row, excludes User B's show.
        var netflixUs = (await (await clientA.GetAsync($"/api/users/me/shows?platformId={netflixId}")).Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        netflixUs.TotalCount.Should().Be(1);
        netflixUs.TotalPages.Should().Be(1);
        netflixUs.Items.Should().ContainSingle(i => i.Show.Id == usMultiTypeShowId);
        netflixUs.Items.Should().NotContain(i => i.Show.Id == userBOnlyShowId);

        // Explicit lowercase country override (?country=tr): resolves to stored "TR" and excludes US-only show and User B's show.
        var netflixTr = (await (await clientA.GetAsync($"/api/users/me/shows?platformId={netflixId}&country=tr")).Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        netflixTr.TotalCount.Should().Be(1);
        netflixTr.Items.Should().ContainSingle(i => i.Show.Id == trOnlyShowId);
        netflixTr.Items.Should().NotContain(i => i.Show.Id == userBOnlyShowId);

        // Other platform returns only its matching show.
        var otherRes = (await (await clientA.GetAsync($"/api/users/me/shows?platformId={otherPlatformId}")).Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        otherRes.TotalCount.Should().Be(1);
        otherRes.Items.Should().ContainSingle(i => i.Show.Id == otherPlatformShowId);

        // Show availability endpoint normalizes lowercase ?country=tr.
        var availResp = await clientA.GetAsync($"/api/shows/{trOnlyShowId}/availability?country=tr");
        availResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var avail = (await availResp.Content.ReadFromJsonAsync<AvailabilityResponse>(Json))!;
        avail.CountryCode.Should().Be("TR");
        avail.Status.Should().Be("ok");
        avail.Platforms.Should().ContainSingle(p => p.Platform.Id == netflixId && p.AvailabilityType == AvailabilityType.Flatrate);
    }

    [Fact]
    public async Task Watchlist_PlatformFilter_CombinesWithFilters_NextEpisodeSort_AndPagination()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m51-combo-{Guid.NewGuid():N}@example.com", "US");

        Guid platformId, earlyId, lateId, excludedAnimeId, excludedUnmutedId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var platform = new StreamingPlatform
            {
                Name = $"StreamPlus-{Guid.NewGuid():N}",
                NormalizedName = $"streamplus{Guid.NewGuid():N}",
            };
            db.StreamingPlatforms.Add(platform);

            Show AddShowWithUpcomingRelease(string title, ShowType type, int daysAhead)
            {
                var show = new Show
                {
                    Title = title,
                    ShowType = type,
                    OriginCountry = "US",
                    DataOrigin = DataOrigin.Provider,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
                ep.Releases.Add(EpisodeRelease.Create(ep.Id, "US", now.AddDays(daysAhead), true, ProviderKind.Tvmaze, Confidence.High, now));
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                db.Shows.Add(show);
                db.PlatformAvailability.Add(new PlatformAvailability
                {
                    ShowId = show.Id,
                    StreamingPlatformId = platform.Id,
                    CountryCode = "US",
                    AvailabilityType = AvailabilityType.Flatrate,
                    LastCheckedAt = now,
                });
                return show;
            }

            var late = AddShowWithUpcomingRelease("Match Late TV", ShowType.Tv, 5);
            var early = AddShowWithUpcomingRelease("Match Early TV", ShowType.Tv, 1);
            var excludedAnime = AddShowWithUpcomingRelease("Match Anime", ShowType.Anime, 2);
            var excludedUnmuted = AddShowWithUpcomingRelease("Match Unmuted TV", ShowType.Tv, 3);

            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = late.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = true, AddedAt = now },
                new UserShow { UserId = userId, ShowId = early.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = true, AddedAt = now },
                new UserShow { UserId = userId, ShowId = excludedAnime.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = true, AddedAt = now },
                new UserShow { UserId = userId, ShowId = excludedUnmuted.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = false, AddedAt = now });

            await db.SaveChangesAsync();

            platformId = platform.Id;
            earlyId = early.Id;
            lateId = late.Id;
            excludedAnimeId = excludedAnime.Id;
            excludedUnmutedId = excludedUnmuted.Id;
        }

        var page1 = (await (await client.GetAsync(
            $"/api/users/me/shows?platformId={platformId}&q=Match&type=tv&status=watching&favorite=true&muted=true&sort=next_episode&page=1&pageSize=1"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;

        page1.TotalCount.Should().Be(2);
        page1.TotalPages.Should().Be(2);
        page1.Items.Should().ContainSingle(i => i.Show.Id == earlyId);
        page1.Items.Should().NotContain(i => i.Show.Id == excludedAnimeId || i.Show.Id == excludedUnmutedId);

        var page2 = (await (await client.GetAsync(
            $"/api/users/me/shows?platformId={platformId}&q=Match&type=tv&status=watching&favorite=true&muted=true&sort=next_episode&page=2&pageSize=1"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;

        page2.TotalCount.Should().Be(2);
        page2.TotalPages.Should().Be(2);
        page2.Items.Should().ContainSingle(i => i.Show.Id == lateId);
    }

    [Theory]
    [InlineData("platformId=00000000-0000-0000-0000-000000000000")]
    [InlineData("platformId=not-a-guid")]
    [InlineData("country=ZZ")]
    [InlineData("platformId=11111111-1111-1111-1111-111111111111&country=ZZ")]
    public async Task Watchlist_PlatformFilter_Returns400_ForInvalidInputs(string queryString)
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        await RegisterAsync(client, $"m51-bad-{Guid.NewGuid():N}@example.com", "US");

        var response = await client.GetAsync($"/api/users/me/shows?{queryString}");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string country)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M51User", "en", "UTC", country),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
