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

public sealed class Prod019WatchlistUnwatchedIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task Watchlist_UnwatchedOnly_FiltersAccurately_Paginates_AndExcludesDroppedByDefault()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"prod019-page-{Guid.NewGuid():N}@example.com", "TR");

        Guid showAId, showBId, showCId, showRegionalFutureId, showDelayedId, showDroppedId, showCaughtUpId;
        Guid showAEp1Id, showAEp2Id, showBEp1Id, showCEp1Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var showA = CreateShow(db, "Alpha Aired", ShowType.Tv, now);
            var a1 = AddEp(db, showA, 1, 1, "Alpha Ep 1");
            var a2 = AddEp(db, showA, 1, 2, "Alpha Ep 2");
            AddRel(db, a1, "TR", now.AddDays(-3), true, ReleaseStatus.AiredConfirmed, now);
            AddRel(db, a2, "TR", now.AddDays(-1), true, ReleaseStatus.Scheduled, now);

            var showB = CreateShow(db, "Bravo Aired", ShowType.Anime, now);
            var b1 = AddEp(db, showB, 1, 1, "Bravo Ep 1");
            var bFuture = AddEp(db, showB, 1, 2, "Bravo Future");
            AddRel(db, b1, RegionCodes.Worldwide, now.AddHours(-6), true, ReleaseStatus.Scheduled, now);
            AddRel(db, bFuture, RegionCodes.Worldwide, now.AddDays(4), true, ReleaseStatus.Scheduled, now);

            var showC = CreateShow(db, "Charlie Aired", ShowType.Tv, now);
            var c1 = AddEp(db, showC, 1, 1, "Charlie Ep 1");
            AddRel(db, c1, "TR", now.AddDays(-2), true, ReleaseStatus.AiredConfirmed, now);

            // SQL prefilter sees US past release, but TR (user primary) is future -> MUST be excluded before totalCount!
            var showRegionalFuture = CreateShow(db, "Delta TR Future", ShowType.Tv, now);
            var rf1 = AddEp(db, showRegionalFuture, 1, 1, "Delta Ep 1");
            AddRel(db, rf1, "US", now.AddDays(-4), true, ReleaseStatus.AiredConfirmed, now);
            AddRel(db, rf1, "TR", now.AddDays(3), true, ReleaseStatus.Scheduled, now);

            // Delayed past release -> excluded on Watchlist, still included on Up Next.
            var showDelayed = CreateShow(db, "Echo Delayed", ShowType.Tv, now);
            var d1 = AddEp(db, showDelayed, 1, 1, "Echo Ep 1");
            AddRel(db, d1, "TR", now.AddDays(-1), true, ReleaseStatus.Delayed, now);

            // Dropped show with aired unwatched episode -> excluded unless status=dropped explicitly requested.
            var showDropped = CreateShow(db, "Foxtrot Dropped", ShowType.Tv, now);
            var dr1 = AddEp(db, showDropped, 1, 1, "Foxtrot Ep 1");
            AddRel(db, dr1, "TR", now.AddDays(-2), true, ReleaseStatus.AiredConfirmed, now);

            // Caught-up show -> watched all aired episodes.
            var showCaughtUp = CreateShow(db, "Golf CaughtUp", ShowType.Tv, now);
            var cu1 = AddEp(db, showCaughtUp, 1, 1, "Golf Ep 1");
            AddRel(db, cu1, "TR", now.AddDays(-2), true, ReleaseStatus.AiredConfirmed, now);
            db.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userId,
                EpisodeId = cu1.Id,
                IsWatched = true,
                WatchedAt = now.AddHours(-1),
            });

            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = showA.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = true, AddedAt = now.AddDays(-10) },
                new UserShow { UserId = userId, ShowId = showB.Id, TrackingStatus = TrackingStatus.PlanToWatch, AddedAt = now.AddDays(-8) },
                new UserShow { UserId = userId, ShowId = showC.Id, TrackingStatus = TrackingStatus.Paused, AddedAt = now.AddDays(-6) },
                new UserShow { UserId = userId, ShowId = showRegionalFuture.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userId, ShowId = showDelayed.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-4) },
                new UserShow { UserId = userId, ShowId = showDropped.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now.AddDays(-3) },
                new UserShow { UserId = userId, ShowId = showCaughtUp.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-2) });

            await db.SaveChangesAsync();

            showAId = showA.Id;
            showBId = showB.Id;
            showCId = showC.Id;
            showRegionalFutureId = showRegionalFuture.Id;
            showDelayedId = showDelayed.Id;
            showDroppedId = showDropped.Id;
            showCaughtUpId = showCaughtUp.Id;
            showAEp1Id = a1.Id;
            showAEp2Id = a2.Id;
            showBEp1Id = b1.Id;
            showCEp1Id = c1.Id;
        }

        // Omitted unwatchedOnly keeps all 7 shows (including Dropped, Delayed, CaughtUp, Delta).
        var allResp = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?sort=title&pageSize=20", Json))!;
        allResp.TotalCount.Should().Be(7);
        allResp.Items.Select(x => x.Show.Id).Should().Contain([showDroppedId, showDelayedId, showCaughtUpId, showRegionalFutureId]);
        allResp.Items.Single(x => x.Show.Id == showDelayedId).AiredUnwatchedCount.Should().Be(0);
        allResp.Items.Single(x => x.Show.Id == showDelayedId).NextUnwatchedEpisode.Should().BeNull();
        allResp.Items.Single(x => x.Show.Id == showRegionalFutureId).AiredUnwatchedCount.Should().Be(0);
        allResp.Items.Single(x => x.Show.Id == showCaughtUpId).AiredUnwatchedCount.Should().Be(0);
        allResp.Items.Single(x => x.Show.Id == showDroppedId).AiredUnwatchedCount.Should().Be(1);

        // unwatchedOnly=false matches omitted behavior.
        var falseResp = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?unwatchedOnly=false&pageSize=20", Json))!;
        falseResp.TotalCount.Should().Be(7);

        // unwatchedOnly=true returns EXACTLY Alpha, Bravo, Charlie -> totalCount = 3, pageSize = 2 -> totalPages = 2.
        var page1 = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?unwatchedOnly=true&sort=title&page=1&pageSize=2", Json))!;
        page1.TotalCount.Should().Be(3);
        page1.TotalPages.Should().Be(2);
        page1.Items.Select(x => x.Show.Id).Should().Equal(showAId, showBId);
        page1.Items[0].AiredUnwatchedCount.Should().Be(2);
        page1.Items[0].NextUnwatchedEpisode!.EpisodeId.Should().Be(showAEp1Id);
        page1.Items[1].AiredUnwatchedCount.Should().Be(1);
        page1.Items[1].NextUnwatchedEpisode!.EpisodeId.Should().Be(showBEp1Id);

        var page2 = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?unwatchedOnly=true&sort=title&page=2&pageSize=2", Json))!;
        page2.TotalCount.Should().Be(3);
        page2.TotalPages.Should().Be(2);
        page2.Items.Select(x => x.Show.Id).Should().Equal(showCId);
        page2.Items[0].NextUnwatchedEpisode!.EpisodeId.Should().Be(showCEp1Id);

        // No duplicates across pages.
        page1.Items.Concat(page2.Items).Select(x => x.Show.Id).Should().OnlyHaveUniqueItems();

        // Out-of-range page returns empty items with accurate totalCount.
        var page3 = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?unwatchedOnly=true&sort=title&page=3&pageSize=2", Json))!;
        page3.TotalCount.Should().Be(3);
        page3.Items.Should().BeEmpty();

        // Explicit status=dropped&unwatchedOnly=true honors Dropped selection.
        var droppedUnwatched = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>("/api/users/me/shows?unwatchedOnly=true&status=dropped", Json))!;
        droppedUnwatched.TotalCount.Should().Be(1);
        droppedUnwatched.Items[0].Show.Id.Should().Be(showDroppedId);
        droppedUnwatched.Items[0].AiredUnwatchedCount.Should().Be(1);

        // Composition with q, type, favorite, muted.
        var composed = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>(
            "/api/users/me/shows?unwatchedOnly=true&q=Alpha&type=tv&favorite=true&muted=true", Json))!;
        composed.TotalCount.Should().Be(1);
        composed.Items[0].Show.Id.Should().Be(showAId);

        var animeOnly = (await client.GetFromJsonAsync<PagedResult<UserShowDto>>(
            "/api/users/me/shows?unwatchedOnly=true&type=anime", Json))!;
        animeOnly.TotalCount.Should().Be(1);
        animeOnly.Items[0].Show.Id.Should().Be(showBId);

        // Verify Up Next STILL includes past Delayed episode (Echo Delayed) while excluding PlanToWatch/Paused/Dropped.
        var upNext = (await client.GetFromJsonAsync<List<UpNextItemDto>>("/api/users/me/up-next", Json))!;
        upNext.Select(x => x.ShowId).Should().BeEquivalentTo([showAId, showDelayedId]);
        upNext.Single(x => x.ShowId == showDelayedId).ReleaseStatus.Should().Be(ReleaseStatus.Delayed);
        _ = showAEp2Id;
    }

    [Fact]
    public async Task Watchlist_CountryParamAffectsStreamingFilterOnly_ComposesWithPlatformAndMyServices_AndIsolatesUsers()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        // User A primary region is TR; User B primary region is US.
        var userAId = await RegisterAsync(clientA, $"prod019-iso-a-{Guid.NewGuid():N}@example.com", "TR");
        var userBId = await RegisterAsync(clientB, $"prod019-iso-b-{Guid.NewGuid():N}@example.com", "US");

        Guid netflixId, huluId, show1Id, show2Id, ep1Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var netflixTmdbId = Random.Shared.Next(700_000, 799_999);
            var huluTmdbId = Random.Shared.Next(800_000, 899_999);
            var netflix = new StreamingPlatform
            {
                Name = $"Netflix-{Guid.NewGuid():N}",
                NormalizedName = $"netflix{Guid.NewGuid():N}",
                TmdbProviderId = netflixTmdbId,
            };
            var hulu = new StreamingPlatform
            {
                Name = $"Hulu-{Guid.NewGuid():N}",
                NormalizedName = $"hulu{Guid.NewGuid():N}",
                TmdbProviderId = huluTmdbId,
            };
            db.StreamingPlatforms.AddRange(netflix, hulu);

            // Show 1: US release is PAST (aired), TR release is FUTURE (not aired in TR).
            // Streaming availability: Netflix Flatrate in US, Hulu Flatrate in TR.
            var show1 = CreateShow(db, "Split Region Show", ShowType.Tv, now);
            var ep1 = AddEp(db, show1, 1, 1, "Split Ep 1");
            AddRel(db, ep1, "US", now.AddDays(-2), true, ReleaseStatus.AiredConfirmed, now);
            AddRel(db, ep1, "TR", now.AddDays(4), true, ReleaseStatus.Scheduled, now);

            // Show 2: Aired in BOTH TR and US.
            // Streaming availability: Netflix Flatrate in US & TR.
            var show2 = CreateShow(db, "Global Aired Show", ShowType.Tv, now);
            var ep2 = AddEp(db, show2, 1, 1, "Global Ep 1");
            AddRel(db, ep2, RegionCodes.Worldwide, now.AddDays(-1), true, ReleaseStatus.AiredConfirmed, now);

            db.PlatformAvailability.AddRange(
                new PlatformAvailability { ShowId = show1.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = show1.Id, StreamingPlatformId = hulu.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = show2.Id, StreamingPlatformId = netflix.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now },
                new PlatformAvailability { ShowId = show2.Id, StreamingPlatformId = netflix.Id, CountryCode = "TR", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });

            db.UserShows.AddRange(
                new UserShow { UserId = userAId, ShowId = show1.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userAId, ShowId = show2.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-4) },
                new UserShow { UserId = userBId, ShowId = show1.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-5) },
                new UserShow { UserId = userBId, ShowId = show2.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-4) });

            // User A saved Netflix; User B watched Show 2 Ep 1 (must NOT affect User A).
            db.UserStreamingServices.Add(new UserStreamingService
            {
                UserId = userAId,
                PlatformKey = $"tmdb:{netflixTmdbId}",
                StreamingPlatformId = netflix.Id,
                TmdbProviderId = netflixTmdbId,
                DisplayName = netflix.Name,
                CreatedAt = now,
            });
            db.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userBId,
                EpisodeId = ep2.Id,
                IsWatched = true,
                WatchedAt = now.AddHours(-2),
            });

            await db.SaveChangesAsync();

            netflixId = netflix.Id;
            huluId = hulu.Id;
            show1Id = show1.Id;
            show2Id = show2.Id;
            ep1Id = ep1.Id;
        }

        // User A queries with country=US & platformId=Netflix & unwatchedOnly=true:
        // Streaming filter checks US availability (matches both show1 and show2),
        // BUT aired-unwatched MUST still use User A's primary region (TR), where show1 is FUTURE -> ONLY show2 returned!
        var userAPlatform = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>(
            $"/api/users/me/shows?country=US&platformId={netflixId}&unwatchedOnly=true", Json))!;
        userAPlatform.TotalCount.Should().Be(1);
        userAPlatform.Items[0].Show.Id.Should().Be(show2Id);
        userAPlatform.Items[0].AiredUnwatchedCount.Should().Be(1); // User B's watch did NOT affect User A!

        // User A queries with country=US & myServices=true & unwatchedOnly=true -> same: ONLY show2.
        var userAMyServices = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>(
            "/api/users/me/shows?country=US&myServices=true&unwatchedOnly=true", Json))!;
        userAMyServices.TotalCount.Should().Be(1);
        userAMyServices.Items[0].Show.Id.Should().Be(show2Id);

        // User A queries with platformId=Hulu (TR) & unwatchedOnly=true -> show1 is NOT aired in TR -> 0 results.
        var userAHulu = (await clientA.GetFromJsonAsync<PagedResult<UserShowDto>>(
            $"/api/users/me/shows?country=TR&platformId={huluId}&unwatchedOnly=true", Json))!;
        userAHulu.TotalCount.Should().Be(0);
        userAHulu.Items.Should().BeEmpty();

        // User B (primary=US) queries with unwatchedOnly=true -> show1 IS aired in US, show2 is watched by User B -> ONLY show1!
        var userBResp = (await clientB.GetFromJsonAsync<PagedResult<UserShowDto>>(
            "/api/users/me/shows?unwatchedOnly=true", Json))!;
        userBResp.TotalCount.Should().Be(1);
        userBResp.Items[0].Show.Id.Should().Be(show1Id);
        userBResp.Items[0].NextUnwatchedEpisode!.EpisodeId.Should().Be(ep1Id);
    }

    private static Show CreateShow(AppDbContext db, string title, ShowType type, DateTimeOffset now)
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
        show.Seasons.Add(new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" });
        db.Shows.Add(show);
        return show;
    }

    private static Episode AddEp(AppDbContext db, Show show, int seasonNumber, int episodeNumber, string name)
    {
        var season = show.Seasons.First(s => s.SeasonNumber == seasonNumber);
        var ep = new Episode
        {
            ShowId = show.Id,
            SeasonId = season.Id,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            Name = name,
        };
        db.Episodes.Add(ep);
        return ep;
    }

    private static void AddRel(
        AppDbContext db,
        Episode ep,
        string country,
        DateTimeOffset scheduledAtUtc,
        bool isTimeKnown,
        ReleaseStatus status,
        DateTimeOffset now)
    {
        var rel = EpisodeRelease.Create(ep.Id, country, scheduledAtUtc, isTimeKnown, ProviderKind.Tvmaze, Confidence.High, now);
        if (status == ReleaseStatus.AiredConfirmed)
        {
            rel.MarkAiredConfirmed("verified", Confidence.High, now);
        }
        else if (status == ReleaseStatus.Delayed)
        {
            rel.ForceStatus(ReleaseStatus.Delayed);
        }
        else if (status == ReleaseStatus.Unknown)
        {
            rel.MarkUnknown("unknown", now);
        }
        db.EpisodeReleases.Add(rel);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string countryCode)
    {
        var reg = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Prod019User", "en", "UTC", countryCode),
            Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
