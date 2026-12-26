using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace EpisodeAlert.IntegrationTests;

public sealed class MilestoneM33IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task CalendarFeed_Lifecycle_Rotate_Revoke_Filtering_And_Security()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        using var anonClient = factory.CreateClient();
        var email = $"m33-ical-{Guid.NewGuid():N}@example.com";
        var userId = await RegisterAsync(client, email, "US");

        // Seed 3 followed shows: active watching (included), muted watching (excluded), paused (excluded)
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var activeShow = CreateShowWithEpisode("Active Feed Show", ShowType.Tv, now.AddDays(2), isTimeKnown: true, runtime: 50, now);
            var mutedShow = CreateShowWithEpisode("Muted Feed Show", ShowType.Tv, now.AddDays(3), isTimeKnown: true, runtime: 40, now);
            var pausedShow = CreateShowWithEpisode("Paused Feed Show", ShowType.Anime, now.AddDays(4), isTimeKnown: false, runtime: 24, now);
            db.Shows.AddRange(activeShow, mutedShow, pausedShow);
            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = activeShow.Id, TrackingStatus = TrackingStatus.Watching, NotificationsMuted = false, AddedAt = now },
                new UserShow { UserId = userId, ShowId = mutedShow.Id, TrackingStatus = TrackingStatus.Watching, NotificationsMuted = true, AddedAt = now },
                new UserShow { UserId = userId, ShowId = pausedShow.Id, TrackingStatus = TrackingStatus.Paused, NotificationsMuted = false, AddedAt = now });
            await db.SaveChangesAsync();
        }

        // Initially inactive
        var initialStatus = (await (await client.GetAsync("/api/calendar/feed"))
            .Content.ReadFromJsonAsync<CalendarFeedStatusDto>(Json))!;
        initialStatus.HasActiveFeed.Should().BeFalse();
        initialStatus.CreatedAt.Should().BeNull();

        // Generate token
        var rotated = (await (await client.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        rotated.FeedPath.Should().StartWith("/api/calendar/feed/").And.EndWith(".ics");
        var rawToken = rotated.FeedPath["/api/calendar/feed/".Length..^4];

        // Verify DB stores ONLY the hash, not the raw token
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var feedRow = await db.UserCalendarFeeds.SingleAsync(f => f.UserId == userId);
            feedRow.TokenHash.Should().Be(CalendarFeedService.HashToken(rawToken));
            feedRow.TokenHash.Should().NotContain(rawToken);
        }

        // Anonymous fetch succeeds with valid RFC 5545 and respects eligibility + privacy
        var icsResp = await anonClient.GetAsync(rotated.FeedPath);
        icsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        icsResp.Content.Headers.ContentType!.MediaType.Should().Be("text/calendar");
        var ics = await icsResp.Content.ReadAsStringAsync();
        ics.Should().StartWith("BEGIN:VCALENDAR\r\n");
        ics.Should().EndWith("END:VCALENDAR\r\n");
        ics.Should().Contain("Active Feed Show");
        ics.Should().NotContain("Muted Feed Show");
        ics.Should().NotContain("Paused Feed Show");
        ics.Should().NotContain(email);
        ics.Should().NotContain(userId.ToString("D"));
        ics.Should().NotContain(rawToken);

        // Status now reflects active feed and last accessed timestamp
        var activeStatus = (await (await client.GetAsync("/api/calendar/feed"))
            .Content.ReadFromJsonAsync<CalendarFeedStatusDto>(Json))!;
        activeStatus.HasActiveFeed.Should().BeTrue();
        activeStatus.LastAccessedAt.Should().NotBeNull();

        // Invalid token returns 404
        (await anonClient.GetAsync("/api/calendar/feed/invalid-token-value-123456.ics"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Rotate invalidates old token and activates new token
        var rotated2 = (await (await client.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        rotated2.FeedPath.Should().NotBe(rotated.FeedPath);
        (await anonClient.GetAsync(rotated.FeedPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonClient.GetAsync(rotated2.FeedPath)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Revoke invalidates current token and resets status
        (await client.DeleteAsync("/api/calendar/feed")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anonClient.GetAsync(rotated2.FeedPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var revokedStatus = (await (await client.GetAsync("/api/calendar/feed"))
            .Content.ReadFromJsonAsync<CalendarFeedStatusDto>(Json))!;
        revokedStatus.HasActiveFeed.Should().BeFalse();
    }

    [Fact]
    public async Task UserStatistics_AccurateAggregates_RuntimeDistinction_And_CrossUserIsolation()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        var userA = await RegisterAsync(clientA, $"m33-stats-a-{Guid.NewGuid():N}@example.com", "US");
        var userB = await RegisterAsync(clientB, $"m33-stats-b-{Guid.NewGuid():N}@example.com", "US");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var show1 = new Show { Title = "Stats TV One", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var s1 = new Season { ShowId = show1.Id, SeasonNumber = 1, Name = "S1" };
            var ep1 = new Episode { ShowId = show1.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = 45 };
            var ep2 = new Episode { ShowId = show1.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2", Runtime = 50 };
            var ep3 = new Episode { ShowId = show1.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 3, Name = "Ep 3", Runtime = null };
            var ep4 = new Episode { ShowId = show1.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 4, Name = "Upcoming 3d", Runtime = 45 };
            var ep5 = new Episode { ShowId = show1.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 5, Name = "Upcoming 15d", Runtime = 45 };
            var ep6 = new Episode { ShowId = show1.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 6, Name = "Upcoming 45d", Runtime = 45 };
            ep4.Releases.Add(EpisodeRelease.Create(ep4.Id, "US", now.AddDays(3), true, ProviderKind.Tvmaze, Confidence.High, now));
            ep5.Releases.Add(EpisodeRelease.Create(ep5.Id, "US", now.AddDays(15), true, ProviderKind.Tvmaze, Confidence.High, now));
            ep6.Releases.Add(EpisodeRelease.Create(ep6.Id, "US", now.AddDays(45), true, ProviderKind.Tvmaze, Confidence.High, now));
            show1.Seasons.Add(s1);
            show1.Episodes.AddRange([ep1, ep2, ep3, ep4, ep5, ep6]);

            var show2 = new Show { Title = "Stats TV Completed", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var show3 = new Show { Title = "Stats Anime Plan", ShowType = ShowType.Anime, OriginCountry = "JP", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };

            db.Shows.AddRange(show1, show2, show3);
            db.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = show1.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = true, NotificationsMuted = false, AddedAt = now },
                new UserShow { UserId = userA, ShowId = show2.Id, TrackingStatus = TrackingStatus.Completed, IsFavorite = false, NotificationsMuted = true, AddedAt = now },
                new UserShow { UserId = userA, ShowId = show3.Id, TrackingStatus = TrackingStatus.PlanToWatch, IsFavorite = false, NotificationsMuted = false, AddedAt = now },
                new UserShow { UserId = userB, ShowId = show1.Id, TrackingStatus = TrackingStatus.Watching, IsFavorite = false, NotificationsMuted = false, AddedAt = now });

            db.UserEpisodeProgress.AddRange(
                new UserEpisodeProgress { UserId = userA, EpisodeId = ep1.Id, IsWatched = true, WatchedAt = now.AddHours(-3) },
                new UserEpisodeProgress { UserId = userA, EpisodeId = ep2.Id, IsWatched = true, WatchedAt = now.AddHours(-2) },
                new UserEpisodeProgress { UserId = userA, EpisodeId = ep3.Id, IsWatched = true, WatchedAt = now.AddHours(-1) },
                // User B watched only an episode with null runtime
                new UserEpisodeProgress { UserId = userB, EpisodeId = ep3.Id, IsWatched = true, WatchedAt = now.AddMinutes(-30) });

            await db.SaveChangesAsync();
        }

        var statsA = (await (await clientA.GetAsync("/api/users/me/stats"))
            .Content.ReadFromJsonAsync<UserStatsDto>(Json))!;
        statsA.TotalShows.Should().Be(3);
        statsA.FavoriteShows.Should().Be(1);
        statsA.MutedShows.Should().Be(1);
        statsA.ByStatus.Watching.Should().Be(1);
        statsA.ByStatus.Completed.Should().Be(1);
        statsA.ByStatus.PlanToWatch.Should().Be(1);
        statsA.ByStatus.Paused.Should().Be(0);
        statsA.ByStatus.Dropped.Should().Be(0);
        statsA.ByType.Tv.Should().Be(2);
        statsA.ByType.Anime.Should().Be(1);
        statsA.TotalWatchedEpisodes.Should().Be(3);
        statsA.TotalTrackedEpisodes.Should().Be(6);
        statsA.WatchedTrackedEpisodes.Should().Be(3);
        statsA.WatchedEpisodesWithRuntime.Should().Be(2);
        statsA.WatchedEpisodesWithoutRuntime.Should().Be(1);
        statsA.EstimatedWatchTimeMinutes.Should().Be(95);
        statsA.UpcomingNext7Days.Should().Be(1);
        statsA.UpcomingNext30Days.Should().Be(2);
        statsA.RecentlyWatched.Should().HaveCount(3);
        statsA.RecentlyWatched[0].EpisodeNumber.Should().Be(3);

        // User B: runtime is unavailable (null, NOT 0) and isolated from User A
        var statsB = (await (await clientB.GetAsync("/api/users/me/stats"))
            .Content.ReadFromJsonAsync<UserStatsDto>(Json))!;
        statsB.TotalShows.Should().Be(1);
        statsB.TotalWatchedEpisodes.Should().Be(1);
        statsB.WatchedEpisodesWithRuntime.Should().Be(0);
        statsB.WatchedEpisodesWithoutRuntime.Should().Be(1);
        statsB.EstimatedWatchTimeMinutes.Should().BeNull();
    }

    [Fact]
    public async Task UserExport_JsonAndCsv_Complete_Escaped_Isolated_And_ExcludesSecrets()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        var userA = await RegisterAsync(clientA, $"m33-exp-a-{Guid.NewGuid():N}@example.com", "US");
        await RegisterAsync(clientB, $"m33-exp-b-{Guid.NewGuid():N}@example.com", "US");

        // Create a calendar feed token and a push device for User A to verify neither leaks in export
        var rotated = (await (await clientA.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        var rawFeedToken = rotated.FeedPath["/api/calendar/feed/".Length..^4];
        const string secretPushAuth = "SUPER_SECRET_PUSH_AUTH_KEY_999";

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            var show = new Show
            {
                Title = "=SUM(A1:A2), \"Quoted\" Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            show.AddExternalId(ProviderKind.Tvmaze, "998877");
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot, \"Special\"", Runtime = 42 };
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow
            {
                UserId = userA,
                ShowId = show.Id,
                TrackingStatus = TrackingStatus.Watching,
                IsFavorite = true,
                NotificationsMuted = false,
                AddedAt = now,
            });
            db.UserEpisodeProgress.Add(new UserEpisodeProgress
            {
                UserId = userA,
                EpisodeId = ep.Id,
                IsWatched = true,
                WatchedAt = now.AddMinutes(-5),
            });
            db.NotificationDevices.Add(new NotificationDevice
            {
                UserId = userA,
                DeviceType = DeviceType.WebPush,
                PushEndpoint = "https://push.example.test/secret-endpoint",
                PublicKey = "SECRET_P256DH_KEY",
                AuthKey = secretPushAuth,
                IsActive = true,
                CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        // JSON export
        var jsonResp = await clientA.GetAsync("/api/users/me/export?format=json");
        jsonResp.StatusCode.Should().Be(HttpStatusCode.OK);
        jsonResp.Content.Headers.ContentDisposition?.DispositionType.Should().Be("attachment");
        var rawJson = await jsonResp.Content.ReadAsStringAsync();
        rawJson.Should().NotContain(rawFeedToken);
        rawJson.Should().NotContain(secretPushAuth);
        rawJson.Should().NotContain("SECRET_P256DH_KEY");
        rawJson.Should().NotContain("passwordHash");

        var exported = JsonSerializer.Deserialize<UserExportDto>(rawJson, Json)!;
        exported.SchemaVersion.Should().Be(1);
        exported.Watchlist.Should().HaveCount(1);
        exported.Watchlist[0].Title.Should().Be("=SUM(A1:A2), \"Quoted\" Show");
        exported.Watchlist[0].ExternalIds.Should().ContainSingle(e => e.Provider == "tvmaze" && e.ExternalId == "998877");
        exported.WatchedEpisodes.Should().ContainSingle(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1 && e.Runtime == 42);
        exported.ReminderRules.Should().NotBeEmpty();

        // CSV export
        var csvResp = await clientA.GetAsync("/api/users/me/export?format=csv");
        csvResp.StatusCode.Should().Be(HttpStatusCode.OK);
        csvResp.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        csvResp.Content.Headers.ContentDisposition?.DispositionType.Should().Be("attachment");
        var csv = await csvResp.Content.ReadAsStringAsync();
        csv.Should().StartWith("record_type,show_title,show_type,tracking_status");
        // Formula neutralized and RFC 4180 quoted
        csv.Should().Contain("\"'=SUM(A1:A2), \"\"Quoted\"\" Show\"");
        csv.Should().Contain("watched_episode");
        csv.Should().NotContain(rawFeedToken);
        csv.Should().NotContain(secretPushAuth);

        // Unsupported format -> 400
        (await clientA.GetAsync("/api/users/me/export?format=xml")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Cross-user isolation: User B export has empty watchlist and watched episodes
        var exportB = (await (await clientB.GetAsync("/api/users/me/export?format=json"))
            .Content.ReadFromJsonAsync<UserExportDto>(Json))!;
        exportB.Watchlist.Should().BeEmpty();
        exportB.WatchedEpisodes.Should().BeEmpty();
    }

    [Fact]
    public async Task CalendarFeed_RequestLogs_RedactRawToken()
    {
        var sink = new InMemorySerilogSink();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(services => services.AddSingleton<ILogEventSink>(sink)));

        using var client = factory.CreateClient();
        using var anonClient = factory.CreateClient();
        await RegisterAsync(client, $"m33-log-{Guid.NewGuid():N}@example.com", "US");

        var rotated = (await (await client.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        var rawToken = rotated.FeedPath["/api/calendar/feed/".Length..^4];

        var icsResp = await anonClient.GetAsync(rotated.FeedPath);
        icsResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var renderedLogs = sink.Events.Select(e => e.RenderMessage()).ToList();
        renderedLogs.Should().Contain(m => m.Contains("/api/calendar/feed/[redacted].ics", StringComparison.Ordinal));
        renderedLogs.Should().NotContain(m => m.Contains(rawToken, StringComparison.Ordinal));

        foreach (var logEvent in sink.Events)
        {
            foreach (var prop in logEvent.Properties.Values)
            {
                prop.ToString().Should().NotContain(rawToken);
            }
        }
    }

    [Fact]
    public async Task CalendarFeed_ConcurrentInitialRotation_DoesNotFailWith500_AndLeavesSingleActiveToken()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var authClient = factory.CreateClient();
        var userId = await RegisterAsync(authClient, $"m33-race-{Guid.NewGuid():N}@example.com", "US");
        var bearer = authClient.DefaultRequestHeaders.Authorization!.Parameter!;

        // Fire 6 concurrent first-time rotation requests for a user with no existing feed row.
        var tasks = Enumerable.Range(0, 6).Select(async _ =>
        {
            using var c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await c.PostAsync("/api/calendar/feed/rotate", null);
        }).ToArray();

        var responses = await Task.WhenAll(tasks);
        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);

        var feedPaths = new List<string>();
        foreach (var r in responses)
        {
            var dto = (await r.Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
            feedPaths.Add(dto.FeedPath);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var count = await db.UserCalendarFeeds.CountAsync(f => f.UserId == userId);
            count.Should().Be(1);
        }

        // Exactly one of the concurrently generated tokens is active; all others are invalidated (404).
        using var anonClient = factory.CreateClient();
        var okCount = 0;
        var notFoundCount = 0;
        foreach (var path in feedPaths)
        {
            var res = await anonClient.GetAsync(path);
            if (res.StatusCode == HttpStatusCode.OK) okCount++;
            else if (res.StatusCode == HttpStatusCode.NotFound) notFoundCount++;
        }
        okCount.Should().Be(1);
        notFoundCount.Should().Be(5);
    }

    [Fact]
    public async Task CalendarFeed_RateLimit_EnforcesDedicatedPolicy()
    {
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.UseSetting("RateLimiting:CalendarFeedPermitPerMinute", "2"));

        using var anonClient = factory.CreateClient();
        var path = "/api/calendar/feed/nonexistent-token-1234567890.ics";

        (await anonClient.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonClient.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonClient.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task UserStatistics_DateOnlyRelease_RespectsUserLocalTimezoneNearMidnight()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        // 2026-11-23 16:00 UTC == 2026-11-24 01:00 Asia/Tokyo (UTC+9)
        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 11, 23, 16, 0, 0, TimeSpan.Zero));
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m33-tz-{Guid.NewGuid():N}@example.com", "JP", "Asia/Tokyo");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Tokyo Midnight Anime", ShowType = ShowType.Anime, OriginCountry = "JP", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            // 2026-11-23 is already yesterday in Tokyo (local date is 2026-11-24), even though it's still 2026-11-23 in UTC.
            var epPastLocal = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Past Local" };
            epPastLocal.Releases.Add(EpisodeRelease.Create(epPastLocal.Id, "JP", new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), false, ProviderKind.Anilist, Confidence.High, now));
            // 2026-12-01 is 7 days from Tokyo's 2026-11-24 (would be 8 days from UTC's 2026-11-23).
            var epDay7Local = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Day 7 Local" };
            epDay7Local.Releases.Add(EpisodeRelease.Create(epDay7Local.Id, "JP", new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), false, ProviderKind.Anilist, Confidence.High, now));

            show.Seasons.Add(season);
            show.Episodes.AddRange([epPastLocal, epDay7Local]);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
        }

        var stats = (await (await client.GetAsync("/api/users/me/stats"))
            .Content.ReadFromJsonAsync<UserStatsDto>(Json))!;
        stats.UpcomingNext7Days.Should().Be(1);
        stats.UpcomingNext30Days.Should().Be(1);
    }

    private sealed class InMemorySerilogSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private static Show CreateShowWithEpisode(
        string title, ShowType type, DateTimeOffset releaseUtc, bool isTimeKnown, int runtime, DateTimeOffset now)
    {
        var show = new Show { Title = title, ShowType = type, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = runtime };
        ep.Releases.Add(EpisodeRelease.Create(ep.Id, "US", releaseUtc, isTimeKnown, ProviderKind.Tvmaze, Confidence.High, now));
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        return show;
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string country, string timeZone = "UTC")
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "M33Tester", "en", timeZone, country), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
