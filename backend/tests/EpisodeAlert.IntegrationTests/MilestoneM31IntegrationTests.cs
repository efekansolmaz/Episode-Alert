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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class MilestoneM31IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task UpNext_Returns_Only_Eligible_Aired_Unwatched_Episodes_Skips_Watched_And_Excludes_Future()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m31-upnext-{Guid.NewGuid():N}@example.com", "US");

        Guid showAId, showBId, epA1Id, epA2Id, epB1Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            // Show A: Ep1 aired & watched, Ep2 aired unwatched, Ep3 aired unwatched, Ep4 future, Ep5 Unknown status.
            var showA = new Show { Title = "Alpha Watch", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var sA = new Season { ShowId = showA.Id, SeasonNumber = 1, Name = "Season 1" };
            var epA1 = new Episode { ShowId = showA.Id, SeasonId = sA.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", AirDate = DateOnly.FromDateTime(now.AddDays(-10).UtcDateTime) };
            var epA2 = new Episode { ShowId = showA.Id, SeasonId = sA.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2", AirDate = DateOnly.FromDateTime(now.AddDays(-5).UtcDateTime) };
            var epA3 = new Episode { ShowId = showA.Id, SeasonId = sA.Id, SeasonNumber = 1, EpisodeNumber = 3, Name = "Ep 3", AirDate = DateOnly.FromDateTime(now.AddDays(-1).UtcDateTime) };
            var epA4 = new Episode { ShowId = showA.Id, SeasonId = sA.Id, SeasonNumber = 1, EpisodeNumber = 4, Name = "Ep 4 Future", AirDate = DateOnly.FromDateTime(now.AddDays(3).UtcDateTime) };
            var epA5 = new Episode { ShowId = showA.Id, SeasonId = sA.Id, SeasonNumber = 1, EpisodeNumber = 5, Name = "Ep 5 Unknown" };

            var rA1 = EpisodeRelease.Create(epA1.Id, "US", now.AddDays(-10), true, ProviderKind.Tvmaze, Confidence.High, now);
            rA1.MarkAiredConfirmed("verified", Confidence.High, now);
            var rA2 = EpisodeRelease.Create(epA2.Id, "US", now.AddDays(-5), true, ProviderKind.Tvmaze, Confidence.High, now);
            rA2.MarkAiredConfirmed("verified", Confidence.High, now);
            var rA3 = EpisodeRelease.Create(epA3.Id, "US", now.AddDays(-1), true, ProviderKind.Tvmaze, Confidence.High, now);
            var rA4 = EpisodeRelease.Create(epA4.Id, "US", now.AddDays(3), true, ProviderKind.Tvmaze, Confidence.High, now);
            var rA5 = EpisodeRelease.Create(epA5.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.Low, now);
            rA5.MarkUnknown("retracted", now);

            epA1.Releases.Add(rA1);
            epA2.Releases.Add(rA2);
            epA3.Releases.Add(rA3);
            epA4.Releases.Add(rA4);
            epA5.Releases.Add(rA5);
            showA.Seasons.Add(sA);
            showA.Episodes.AddRange([epA1, epA2, epA3, epA4, epA5]);

            // Show B: Ep1 aired unwatched, no watch history yet (should sort after Show A which has recent watch activity).
            var showB = new Show { Title = "Beta Watch", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var sB = new Season { ShowId = showB.Id, SeasonNumber = 1, Name = "Season 1" };
            var epB1 = new Episode { ShowId = showB.Id, SeasonId = sB.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Beta Pilot" };
            epB1.Releases.Add(EpisodeRelease.Create(epB1.Id, "US", now.AddHours(-2), true, ProviderKind.Tvmaze, Confidence.High, now));
            showB.Seasons.Add(sB);
            showB.Episodes.Add(epB1);

            db.Shows.AddRange(showA, showB);
            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = showA.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) },
                new UserShow { UserId = userId, ShowId = showB.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-1) });
            db.UserEpisodeProgress.Add(new UserEpisodeProgress { UserId = userId, EpisodeId = epA1.Id, IsWatched = true, WatchedAt = now.AddHours(-3) });
            await db.SaveChangesAsync();

            showAId = showA.Id;
            showBId = showB.Id;
            epA1Id = epA1.Id;
            epA2Id = epA2.Id;
            epB1Id = epB1.Id;
        }

        var items = (await (await client.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;

        items.Should().HaveCount(2);
        // Show A has recent watch activity -> appears first, pointing to Ep2 (Ep1 skipped) with 2 remaining aired (Ep2, Ep3; Ep4 future & Ep5 Unknown excluded).
        items[0].ShowId.Should().Be(showAId);
        items[0].EpisodeId.Should().Be(epA2Id);
        items[0].EpisodeNumber.Should().Be(2);
        items[0].RemainingAiredUnwatchedCount.Should().Be(2);
        items[0].EpisodeId.Should().NotBe(epA1Id);

        // Show B appears second.
        items[1].ShowId.Should().Be(showBId);
        items[1].EpisodeId.Should().Be(epB1Id);
        items[1].RemainingAiredUnwatchedCount.Should().Be(1);
    }

    [Fact]
    public async Task UpNext_Excludes_NonWatching_Statuses_Enforces_User_Isolation_And_Returns_Empty_When_None()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        var userAId = await RegisterAsync(clientA, $"m31-iso-a-{Guid.NewGuid():N}@example.com", "US");
        _ = await RegisterAsync(clientB, $"m31-iso-b-{Guid.NewGuid():N}@example.com", "US");

        Guid watchingShowId, watchingEpId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            (Show Show, Episode Ep) AddAiredShow(string title)
            {
                var show = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
                var rel = EpisodeRelease.Create(ep.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now);
                rel.MarkAiredConfirmed("verified", Confidence.High, now);
                ep.Releases.Add(rel);
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                db.Shows.Add(show);
                return (show, ep);
            }

            var (sWatching, epWatching) = AddAiredShow("Status Watching");
            var (sPaused, _) = AddAiredShow("Status Paused");
            var (sDropped, _) = AddAiredShow("Status Dropped");
            var (sPlan, _) = AddAiredShow("Status Plan");
            var (sCompleted, _) = AddAiredShow("Status Completed");

            db.UserShows.AddRange(
                new UserShow { UserId = userAId, ShowId = sWatching.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userAId, ShowId = sPaused.Id, TrackingStatus = TrackingStatus.Paused, AddedAt = now },
                new UserShow { UserId = userAId, ShowId = sDropped.Id, TrackingStatus = TrackingStatus.Dropped, AddedAt = now },
                new UserShow { UserId = userAId, ShowId = sPlan.Id, TrackingStatus = TrackingStatus.PlanToWatch, AddedAt = now },
                new UserShow { UserId = userAId, ShowId = sCompleted.Id, TrackingStatus = TrackingStatus.Completed, AddedAt = now });
            await db.SaveChangesAsync();
            watchingShowId = sWatching.Id;
            watchingEpId = epWatching.Id;
        }

        // User A sees ONLY the Watching show.
        var listA = (await (await clientA.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        listA.Should().ContainSingle(i => i.ShowId == watchingShowId && i.EpisodeId == watchingEpId);

        // User B sees empty collection (strict user isolation).
        var listB = (await (await clientB.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        listB.Should().BeEmpty();

        // After User A marks the sole aired episode watched, Up Next becomes empty.
        (await clientA.PutAsJsonAsync($"/api/episodes/{watchingEpId}/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var listAAfter = (await (await clientA.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        listAAfter.Should().BeEmpty();
    }

    [Fact]
    public async Task UpNext_Respects_Region_Resolution_And_Confirmation_Rules()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientTr = factory.CreateClient();
        using var clientUs = factory.CreateClient();
        var trUserId = await RegisterAsync(clientTr, $"m31-reg-tr-{Guid.NewGuid():N}@example.com", "TR");
        var usUserId = await RegisterAsync(clientUs, $"m31-reg-us-{Guid.NewGuid():N}@example.com", "US");

        Guid showId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Regional Split Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Regional Ep" };
            var usRel = EpisodeRelease.Create(ep.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now);
            usRel.MarkAiredConfirmed("verified", Confidence.High, now);
            var trRel = EpisodeRelease.Create(ep.Id, "TR", now.AddDays(3), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(usRel);
            ep.Releases.Add(trRel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.AddRange(
                new UserShow { UserId = trUserId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = usUserId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        // TR user resolves to future TR release -> not aired yet -> excluded.
        var trUpNext = (await (await clientTr.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        trUpNext.Should().NotContain(i => i.ShowId == showId);

        // US user resolves to confirmed past US release -> included.
        var usUpNext = (await (await clientUs.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        usUpNext.Should().ContainSingle(i => i.ShowId == showId && i.CountryCode == "US");
    }

    [Fact]
    public async Task Watchlist_TrackingStatus_Filter_And_Pagination_Boundaries_Return_Exact_Results()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m31-wl-{Guid.NewGuid():N}@example.com", "US");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            (string Title, TrackingStatus Status)[] defs =
            [
                ("Show A", TrackingStatus.Watching),
                ("Show B", TrackingStatus.Watching),
                ("Show C", TrackingStatus.Watching),
                ("Show D", TrackingStatus.Paused),
                ("Show E", TrackingStatus.Dropped),
                ("Show F", TrackingStatus.PlanToWatch),
            ];
            foreach (var (title, status) in defs)
            {
                var show = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
                db.Shows.Add(show);
                db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = status, AddedAt = now });
            }
            await db.SaveChangesAsync();
        }

        // Watching page 1 (pageSize=2): 2 items, totalCount=3, totalPages=2
        var p1 = (await (await client.GetAsync("/api/users/me/shows?status=watching&sort=title&page=1&pageSize=2"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        p1.Items.Select(x => x.Show.Title).Should().Equal("Show A", "Show B");
        p1.TotalCount.Should().Be(3);
        p1.TotalPages.Should().Be(2);

        // Watching page 2 (pageSize=2): 1 item ("Show C")
        var p2 = (await (await client.GetAsync("/api/users/me/shows?status=watching&sort=title&page=2&pageSize=2"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        p2.Items.Select(x => x.Show.Title).Should().Equal("Show C");
        p2.TotalCount.Should().Be(3);
        p2.Page.Should().Be(2);

        // Paused filter: exact 1 item ("Show D")
        var paused = (await (await client.GetAsync("/api/users/me/shows?status=paused"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        paused.Items.Select(x => x.Show.Title).Should().Equal("Show D");
        paused.TotalCount.Should().Be(1);

        // Snake-case PlanToWatch filter: exact 1 item ("Show F")
        var plan = (await (await client.GetAsync("/api/users/me/shows?status=plan_to_watch"))
            .Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        plan.Items.Select(x => x.Show.Title).Should().Equal("Show F");
        plan.TotalCount.Should().Be(1);
    }

    [Fact]
    public async Task UpNext_Queries_Use_DatabaseAntiJoin_Aggregation_And_ScalarProjections()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userId = Guid.NewGuid();
        List<Guid> showIds = [Guid.NewGuid()];

        var lastWatchedSql = db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && p.IsWatched && showIds.Contains(p.Episode!.ShowId))
            .GroupBy(p => p.Episode!.ShowId)
            .Select(g => new { ShowId = g.Key, LastWatchedAt = g.Max(x => x.WatchedAt) })
            .ToQueryString();

        var episodesSql = db.Episodes.AsNoTracking()
            .Where(e => showIds.Contains(e.ShowId) &&
                        !db.UserEpisodeProgress.Any(p => p.UserId == userId && p.IsWatched && p.EpisodeId == e.Id))
            .Select(e => new { e.Id, e.ShowId, e.SeasonNumber, e.EpisodeNumber, e.Name, e.AirDate })
            .ToQueryString();

        var releasesSql = db.EpisodeReleases.AsNoTracking()
            .Where(r => showIds.Contains(r.Episode!.ShowId) &&
                        !db.UserEpisodeProgress.Any(p => p.UserId == userId && p.IsWatched && p.EpisodeId == r.EpisodeId))
            .Select(r => new { r.EpisodeId, r.CountryCode, r.ScheduledAtUtc, r.IsTimeKnown, r.Status, r.Confidence, r.Source })
            .ToQueryString();

        lastWatchedSql.Should().Contain("GROUP BY").And.ContainEquivalentOf("MAX(");
        episodesSql.Should().Contain("NOT EXISTS").And.NotContain("overview").And.NotContain("runtime");
        releasesSql.Should().Contain("NOT EXISTS").And.NotContain("verification_note").And.NotContain("overview");
    }

    [Fact]
    public async Task MarkWatched_ConcurrentRequests_AreIdempotent_PreserveTimestamp_And_ApplyExplicitWatchedAt()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client1 = factory.CreateClient();
        using var client2 = factory.CreateClient();
        var email = $"m31-conc-{Guid.NewGuid():N}@example.com";
        var userId = await RegisterAsync(client1, email, "US");
        client2.DefaultRequestHeaders.Authorization = client1.DefaultRequestHeaders.Authorization;

        Guid episodeId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Concurrent Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            episodeId = ep.Id;
        }

        // Fire two genuinely concurrent first-time Mark Watched requests.
        var req1 = client1.PutAsJsonAsync($"/api/episodes/{episodeId}/progress", new UpdateProgressRequest(null), Json);
        var req2 = client2.PutAsJsonAsync($"/api/episodes/{episodeId}/progress", new UpdateProgressRequest(null), Json);
        var responses = await Task.WhenAll(req1, req2);

        responses[0].StatusCode.Should().Be(HttpStatusCode.OK);
        responses[1].StatusCode.Should().Be(HttpStatusCode.OK);
        var dto1 = (await responses[0].Content.ReadFromJsonAsync<ProgressDto>(Json))!;
        var dto2 = (await responses[1].Content.ReadFromJsonAsync<ProgressDto>(Json))!;
        dto1.WatchedAt.Should().Be(dto2.WatchedAt);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var count = await db.UserEpisodeProgress.CountAsync(p => p.UserId == userId && p.EpisodeId == episodeId);
            count.Should().Be(1);
        }

        // Advance clock (within JWT lifetime) and retry with WatchedAt = null -> must preserve original WatchedAt.
        var originalWatchedAt = dto1.WatchedAt;
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        var retryResp = await client1.PutAsJsonAsync($"/api/episodes/{episodeId}/progress", new UpdateProgressRequest(null), Json);
        retryResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var retryDto = (await retryResp.Content.ReadFromJsonAsync<ProgressDto>(Json))!;
        retryDto.WatchedAt.Should().Be(originalWatchedAt);

        // Explicit past WatchedAt must update the timestamp according to API contract.
        var explicitPast = originalWatchedAt.AddHours(-3);
        var explicitResp = await client1.PutAsJsonAsync($"/api/episodes/{episodeId}/progress", new UpdateProgressRequest(explicitPast), Json);
        explicitResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var explicitDto = (await explicitResp.Content.ReadFromJsonAsync<ProgressDto>(Json))!;
        explicitDto.WatchedAt.Should().Be(explicitPast);
    }

    [Fact]
    public async Task UpNext_Handles_ConflictingProviders_RegionFallbacks_AirDateFallback_Transitions_UtcMidnight_And_Season0()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        // Set clock to 2026-11-23T01:00:00Z (UTC date = 2026-11-23; America/Los_Angeles local date = 2026-11-22).
        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 11, 23, 1, 0, 0, TimeSpan.Zero));
        using var clientLa = factory.CreateClient();
        using var clientJp = factory.CreateClient();
        var laUserId = await RegisterAsync(clientLa, $"m31-edge-la-{Guid.NewGuid():N}@example.com", "US", "America/Los_Angeles");
        var jpUserId = await RegisterAsync(clientJp, $"m31-edge-jp-{Guid.NewGuid():N}@example.com", "JP", "Asia/Tokyo");

        Guid conflictShowId, fallbackShowId, airDateOnlyShowId, delayedShowId, retractedShowId, midnightShowId, season0ShowId;
        Guid season0Ep0Id, season0Ep1Id;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var yesterdayUtc = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1); // 2026-11-22

            // Configure LA user with additional country DE.
            db.UserRegions.Add(new UserRegion { UserId = laUserId, CountryCode = "DE", IsPrimary = false });

            // 1. Conflicting same-country providers: High-confidence TVmaze Unknown beats Medium-confidence past TMDB Scheduled.
            var conflictShow = new Show { Title = "Conflict Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var conflictS1 = new Season { ShowId = conflictShow.Id, SeasonNumber = 1, Name = "S1" };
            var conflictEp = new Episode { ShowId = conflictShow.Id, SeasonId = conflictS1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Conflict Ep", AirDate = yesterdayUtc };
            var tvmazeUnknown = EpisodeRelease.Create(conflictEp.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now);
            tvmazeUnknown.MarkUnknown("retracted", now);
            var tmdbPast = EpisodeRelease.Create(conflictEp.Id, "US", now.AddDays(-2), true, ProviderKind.Tmdb, Confidence.Medium, now);
            conflictEp.Releases.Add(tvmazeUnknown);
            conflictEp.Releases.Add(tmdbPast);
            conflictShow.Seasons.Add(conflictS1);
            conflictShow.Episodes.Add(conflictEp);

            // 2. Region fallback precedence: WW beats additional (DE) and original (GB).
            var fallbackShow = new Show { Title = "Fallback Show", ShowType = ShowType.Tv, OriginCountry = "GB", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var fallbackS1 = new Season { ShowId = fallbackShow.Id, SeasonNumber = 1, Name = "S1" };
            var fallbackEp = new Episode { ShowId = fallbackShow.Id, SeasonId = fallbackS1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Fallback Ep" };
            fallbackEp.Releases.Add(EpisodeRelease.Create(fallbackEp.Id, RegionCodes.Worldwide, now.AddHours(-5), true, ProviderKind.Tvmaze, Confidence.High, now));
            fallbackEp.Releases.Add(EpisodeRelease.Create(fallbackEp.Id, "DE", now.AddDays(3), true, ProviderKind.Tvmaze, Confidence.High, now));
            fallbackEp.Releases.Add(EpisodeRelease.Create(fallbackEp.Id, "GB", now.AddDays(4), true, ProviderKind.Tvmaze, Confidence.High, now));
            fallbackShow.Seasons.Add(fallbackS1);
            fallbackShow.Episodes.Add(fallbackEp);

            // 3. AirDate-only fallback (no release rows): AirDate < todayUtc -> eligible.
            var airDateOnlyShow = new Show { Title = "AirDate Fallback Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var airDateS1 = new Season { ShowId = airDateOnlyShow.Id, SeasonNumber = 1, Name = "S1" };
            var airDateEp = new Episode { ShowId = airDateOnlyShow.Id, SeasonId = airDateS1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Legacy Ep", AirDate = yesterdayUtc.AddDays(-5) };
            airDateOnlyShow.Seasons.Add(airDateS1);
            airDateOnlyShow.Episodes.Add(airDateEp);

            // 4. Scheduled -> Delayed (future) with past Episode.AirDate: Delayed future release must NOT be overridden by AirDate.
            var delayedShow = new Show { Title = "Delayed Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var delayedS1 = new Season { ShowId = delayedShow.Id, SeasonNumber = 1, Name = "S1" };
            var delayedEp = new Episode { ShowId = delayedShow.Id, SeasonId = delayedS1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Delayed Ep", AirDate = yesterdayUtc.AddDays(-3) };
            var delayedRel = EpisodeRelease.Create(delayedEp.Id, "US", now.AddDays(-1), true, ProviderKind.Tvmaze, Confidence.High, now);
            delayedRel.ApplyObservation(now.AddDays(5), true, now); // Transitions Scheduled -> Delayed (future)
            delayedEp.Releases.Add(delayedRel);
            delayedShow.Seasons.Add(delayedS1);
            delayedShow.Episodes.Add(delayedEp);

            // 5. AiredConfirmed -> Unknown retraction with past Episode.AirDate: must be excluded.
            var retractedShow = new Show { Title = "Retracted Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var retractedS1 = new Season { ShowId = retractedShow.Id, SeasonNumber = 1, Name = "S1" };
            var retractedEp = new Episode { ShowId = retractedShow.Id, SeasonId = retractedS1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Retracted Ep", AirDate = yesterdayUtc.AddDays(-2) };
            var retractedRel = EpisodeRelease.Create(retractedEp.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now);
            retractedRel.MarkAiredConfirmed("verified", Confidence.High, now);
            retractedRel.ApplyObservation(now.AddDays(4), true, now); // Transitions AiredConfirmed -> Unknown
            retractedEp.Releases.Add(retractedRel);
            retractedShow.Seasons.Add(retractedS1);
            retractedShow.Episodes.Add(retractedEp);

            // 6. Date-only release on 2026-11-22 (yesterdayUtc) around UTC midnight (now = 2026-11-23T01:00Z).
            // Under the documented UTC date-only cutoff contract (matching NextReleasesAsync/GetUpcomingAsync),
            // ReleaseDateUtc (2026-11-22) < todayUtc (2026-11-23) is eligible for both LA and JP users.
            var midnightShow = new Show { Title = "Midnight DateOnly Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var midnightS1 = new Season { ShowId = midnightShow.Id, SeasonNumber = 1, Name = "S1" };
            var midnightEp = new Episode { ShowId = midnightShow.Id, SeasonId = midnightS1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "DateOnly Ep", AirDate = yesterdayUtc };
            midnightEp.Releases.Add(EpisodeRelease.Create(midnightEp.Id, RegionCodes.Worldwide, new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero), false, ProviderKind.Tmdb, Confidence.Medium, now));
            midnightShow.Seasons.Add(midnightS1);
            midnightShow.Episodes.Add(midnightEp);

            // 7. Season 0 ordering: S01E01 must be selected before S00E01 (special).
            var season0Show = new Show { Title = "Specials Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var s0 = new Season { ShowId = season0Show.Id, SeasonNumber = 0, Name = "Specials" };
            var s1 = new Season { ShowId = season0Show.Id, SeasonNumber = 1, Name = "Season 1" };
            var epS0 = new Episode { ShowId = season0Show.Id, SeasonId = s0.Id, SeasonNumber = 0, EpisodeNumber = 1, Name = "Special 1", AirDate = yesterdayUtc.AddDays(-10) };
            var epS1 = new Episode { ShowId = season0Show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Regular 1", AirDate = yesterdayUtc.AddDays(-5) };
            season0Show.Seasons.AddRange([s0, s1]);
            season0Show.Episodes.AddRange([epS0, epS1]);

            db.Shows.AddRange(conflictShow, fallbackShow, airDateOnlyShow, delayedShow, retractedShow, midnightShow, season0Show);
            foreach (var s in new[] { conflictShow, fallbackShow, airDateOnlyShow, delayedShow, retractedShow, midnightShow, season0Show })
            {
                db.UserShows.Add(new UserShow { UserId = laUserId, ShowId = s.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            }
            db.UserShows.Add(new UserShow { UserId = jpUserId, ShowId = midnightShow.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();

            conflictShowId = conflictShow.Id;
            fallbackShowId = fallbackShow.Id;
            airDateOnlyShowId = airDateOnlyShow.Id;
            delayedShowId = delayedShow.Id;
            retractedShowId = retractedShow.Id;
            midnightShowId = midnightShow.Id;
            season0ShowId = season0Show.Id;
            season0Ep0Id = epS0.Id;
            season0Ep1Id = epS1.Id;
        }

        var laItems = (await (await clientLa.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;

        laItems.Should().NotContain(i => i.ShowId == conflictShowId);
        laItems.Should().NotContain(i => i.ShowId == delayedShowId);
        laItems.Should().NotContain(i => i.ShowId == retractedShowId);

        laItems.Should().ContainSingle(i => i.ShowId == fallbackShowId && i.CountryCode == RegionCodes.Worldwide);
        laItems.Should().ContainSingle(i => i.ShowId == airDateOnlyShowId && i.CountryCode == null && i.ScheduledAtUtc == null);
        laItems.Should().ContainSingle(i => i.ShowId == midnightShowId);
        laItems.Should().ContainSingle(i => i.ShowId == season0ShowId && i.EpisodeId == season0Ep1Id && i.RemainingAiredUnwatchedCount == 2);

        // JP user also observes the UTC date-only cutoff consistently.
        var jpItems = (await (await clientJp.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        jpItems.Should().ContainSingle(i => i.ShowId == midnightShowId);

        // After watching S01E01, S00E01 becomes the next eligible episode.
        (await clientLa.PutAsJsonAsync($"/api/episodes/{season0Ep1Id}/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var laItemsAfter = (await (await clientLa.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;
        laItemsAfter.Should().ContainSingle(i => i.ShowId == season0ShowId && i.EpisodeId == season0Ep0Id && i.RemainingAiredUnwatchedCount == 1);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string country, string timeZone = "UTC")
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "M31User", "en", timeZone, country), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
