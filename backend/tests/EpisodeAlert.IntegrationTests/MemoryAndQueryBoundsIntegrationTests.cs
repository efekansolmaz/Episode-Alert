using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace EpisodeAlert.IntegrationTests;

public sealed class MemoryAndQueryBoundsIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for C10-T2.2 memory and query bounds verification");
    }

    [Fact]
    public async Task C10M1_PaginationEndpoints_Handle_MaxIntPage_WithoutOverflowOr500()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"c10m1-{Guid.NewGuid():N}@example.com");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Pagination Bound Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            db.ScheduledNotifications.Add(new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddHours(2),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                IdempotencyKey = $"c10m1-sn-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            });
            var outbox = new NotificationOutboxMessage
            {
                UserId = userId,
                ShowId = show.Id,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                Payload = "{}",
                IdempotencyKey = $"c10m1-ob-{Guid.NewGuid():N}",
                Status = OutboxStatus.Processed,
                CreatedAt = now,
                ProcessedAt = now,
            };
            db.NotificationOutbox.Add(outbox);
            db.NotificationHistory.Add(new NotificationHistoryEntry
            {
                UserId = userId,
                OutboxId = outbox.Id,
                ShowId = show.Id,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                Title = "Upcoming",
                Body = "Ep 1 soon",
                DeliveryStatus = DeliveryStatus.Delivered,
                SentAt = now,
            });
            await db.SaveChangesAsync();
        }

        async Task AssertOverflowHandledAsync<T>(string url)
        {
            var resp = await client.GetAsync(url);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, url);
            var page = (await resp.Content.ReadFromJsonAsync<PagedResult<T>>(Json))!;
            page.Items.Should().BeEmpty();
            page.Page.Should().Be(int.MaxValue);
            page.PageSize.Should().Be(20);
            page.TotalCount.Should().Be(1);
            page.TotalPages.Should().Be(1);
        }

        await AssertOverflowHandledAsync<UserShowDto>("/api/users/me/shows?page=2147483647&pageSize=20");
        await AssertOverflowHandledAsync<UserShowDto>("/api/users/me/shows?sort=next_episode&page=2147483647&pageSize=20");
        await AssertOverflowHandledAsync<ScheduledNotificationDto>("/api/notifications/upcoming?page=2147483647&pageSize=20");
        await AssertOverflowHandledAsync<NotificationHistoryDto>("/api/notifications/history?page=2147483647&pageSize=20");

        // Oversized pageSize is clamped to MaxPageSize (100) and page=1 still returns seeded item.
        var clampedResp = await client.GetAsync("/api/users/me/shows?page=1&pageSize=500");
        clampedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var clamped = (await clampedResp.Content.ReadFromJsonAsync<PagedResult<UserShowDto>>(Json))!;
        clamped.PageSize.Should().Be(PageRequest.MaxPageSize);
        clamped.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task C10H5_ShowsPopular_ValidatesGenre_And_EnforcesDiscoveryRateLimitsPerUser()
    {
        RequireRealPostgres();

        // 1. Genre validation returns 400 with field error for invalid inputs, 200 for valid inputs.
        await using (var factory = new EpisodeAlertApiFactory(postgres.ConnectionString))
        {
            using var client = factory.CreateClient();
            _ = await RegisterAsync(client, $"genre-{Guid.NewGuid():N}@example.com");

            foreach (var invalid in new[] { new string('a', 65), "-invalid", "Drama;DROP", "<script>" })
            {
                var resp = await client.GetAsync($"/api/shows/popular?type=tv&genre={Uri.EscapeDataString(invalid)}");
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                var body = await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
                body.GetProperty("code").GetString().Should().Be("validation_failed");
                body.GetProperty("errors").TryGetProperty("genre", out _).Should().BeTrue();
            }

            foreach (var valid in new[] { "18", "Sci-Fi", "Action & Adventure" })
            {
                var resp = await client.GetAsync($"/api/shows/popular?type=tv&genre={Uri.EscapeDataString(valid)}");
                resp.StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }

        // 2. Per-user "shows_search" rate limit (permit 2): 3rd request by userA hits 429; userB retains independent quota.
        await using (var searchFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "5000",
            ["RateLimiting:ShowsSearchPermitPerMinute"] = "2",
        }))
        {
            using var clientA = searchFactory.CreateClient();
            using var clientB = searchFactory.CreateClient();
            _ = await RegisterAsync(clientA, $"rl-search-a-{Guid.NewGuid():N}@example.com");
            _ = await RegisterAsync(clientB, $"rl-search-b-{Guid.NewGuid():N}@example.com");

            (await clientA.GetAsync("/api/shows/search?q=Fixture&type=all")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await clientA.GetAsync("/api/shows/search?q=Fixture&type=tv")).StatusCode.Should().Be(HttpStatusCode.OK);
            var blocked = await clientA.GetAsync("/api/shows/search?q=Fixture&type=anime");
            blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            blocked.Headers.RetryAfter.Should().NotBeNull();

            (await clientB.GetAsync("/api/shows/search?q=Fixture&type=all")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 3. Per-user "shows_popular" rate limit (permit 2): 3rd request by userA hits 429; userB retains independent quota.
        await using (var popularFactory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:GlobalPermitPerMinute"] = "5000",
            ["RateLimiting:ShowsPopularPermitPerMinute"] = "2",
        }))
        {
            using var clientA = popularFactory.CreateClient();
            using var clientB = popularFactory.CreateClient();
            _ = await RegisterAsync(clientA, $"rl-pop-a-{Guid.NewGuid():N}@example.com");
            _ = await RegisterAsync(clientB, $"rl-pop-b-{Guid.NewGuid():N}@example.com");

            (await clientA.GetAsync("/api/shows/popular?type=tv")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await clientA.GetAsync("/api/shows/popular?type=anime")).StatusCode.Should().Be(HttpStatusCode.OK);
            var blocked = await clientA.GetAsync("/api/shows/popular?type=tv&sort=trending");
            blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            blocked.Headers.RetryAfter.Should().NotBeNull();

            (await clientB.GetAsync("/api/shows/popular?type=tv")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task C10H6_UpNext_PushesBoundsAndSingleAntiJoin_ToPostgres_AndPreservesSemantics()
    {
        RequireRealPostgres();
        var sqlInterceptor = new SqlCaptureInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSqlCapture(baseFactory, sqlInterceptor);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"c10h6-upnext-{Guid.NewGuid():N}@example.com", "TR");

        Guid ep1Id, epDelayedId;
        var futureEpisodeIds = new List<Guid>();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = baseFactory.Clock.GetUtcNow();

            var show = new Show { Title = "Bounded Up Next", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            show.Seasons.Add(season);

            // Ep 1: aired confirmed -3d (next up)
            var ep1 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var r1 = EpisodeRelease.Create(ep1.Id, "TR", now.AddDays(-3), true, ProviderKind.Tvmaze, Confidence.High, now);
            r1.MarkAiredConfirmed("verified", Confidence.High, now);
            ep1.Releases.Add(r1);
            ep1Id = ep1.Id;

            // Ep 2: aired -1d (scheduled, counts toward remaining = 2)
            var ep2 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2" };
            ep2.Releases.Add(EpisodeRelease.Create(ep2.Id, "TR", now.AddDays(-1), true, ProviderKind.Tvmaze, Confidence.High, now));

            // Ep 3: Delayed to future (+5d) with past AirDate -> MUST be excluded in SQL (not treated as AirDate fallback!)
            var epDelayed = new Episode
            {
                ShowId = show.Id,
                SeasonId = season.Id,
                SeasonNumber = 1,
                EpisodeNumber = 3,
                Name = "Ep 3 Delayed",
                AirDate = DateOnly.FromDateTime(now.AddDays(-2).UtcDateTime),
            };
            var delayedRel = EpisodeRelease.Create(epDelayed.Id, "TR", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now);
            delayedRel.ApplyObservation(now.AddDays(5), true, now);
            epDelayed.Releases.Add(delayedRel);
            epDelayedId = epDelayed.Id;

            // Ep 4: Regional split (US AiredConfirmed -2d, TR Scheduled +4d) -> excluded after TR release resolution
            var epSplit = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 4, Name = "Ep 4 Split" };
            var rSplitUs = EpisodeRelease.Create(epSplit.Id, "US", now.AddDays(-2), true, ProviderKind.Tvmaze, Confidence.High, now);
            rSplitUs.MarkAiredConfirmed("verified", Confidence.High, now);
            var rSplitTr = EpisodeRelease.Create(epSplit.Id, "TR", now.AddDays(4), true, ProviderKind.Tvmaze, Confidence.High, now);
            epSplit.Releases.Add(rSplitUs);
            epSplit.Releases.Add(rSplitTr);

            show.Episodes.AddRange([ep1, ep2, epDelayed, epSplit]);

            // 25 future episodes (+10d..+34d) -> MUST NOT be returned or queried in EpisodeReleases
            for (var i = 0; i < 25; i++)
            {
                var epF = new Episode
                {
                    ShowId = show.Id,
                    SeasonId = season.Id,
                    SeasonNumber = 1,
                    EpisodeNumber = 5 + i,
                    Name = $"Future {i + 1}",
                    AirDate = DateOnly.FromDateTime(now.AddDays(10 + i).UtcDateTime),
                };
                epF.Releases.Add(EpisodeRelease.Create(epF.Id, "TR", now.AddDays(10 + i), true, ProviderKind.Tvmaze, Confidence.High, now));
                show.Episodes.Add(epF);
                futureEpisodeIds.Add(epF.Id);
            }

            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
        }

        sqlInterceptor.Clear();
        var items = (await (await client.GetAsync("/api/users/me/up-next"))
            .Content.ReadFromJsonAsync<List<UpNextItemDto>>(Json))!;

        items.Should().ContainSingle();
        items[0].EpisodeId.Should().Be(ep1Id);
        items[0].RemainingAiredUnwatchedCount.Should().Be(2);

        var sqls = sqlInterceptor.Commands.ToList();
        var episodeQueries = sqls.Where(c => c.Sql.Contains("FROM episodes ", StringComparison.OrdinalIgnoreCase)).ToList();
        episodeQueries.Should().ContainSingle();
        var episodesSql = episodeQueries[0];
        var releaseQueries = sqls.Where(c =>
            c.Sql.Contains("FROM episode_releases ", StringComparison.OrdinalIgnoreCase) &&
            !c.Sql.Contains("FROM episodes ", StringComparison.OrdinalIgnoreCase)).ToList();
        releaseQueries.Should().ContainSingle();
        var releasesSql = releaseQueries[0];

        episodesSql.Sql.Should().Contain("NOT EXISTS")
            .And.Contain("scheduled_at_utc <=")
            .And.Contain("air_date <");

        releasesSql.Sql.Should().NotContain("NOT EXISTS", "anti-join must execute once on episodes, not be repeated on episode_releases");
        releasesSql.Sql.Should().Contain("ANY (");
        releasesSql.ParameterText.Should().NotContain(epDelayedId.ToString("D"));
        foreach (var futureId in futureEpisodeIds)
        {
            releasesSql.ParameterText.Should().NotContain(futureId.ToString("D"));
        }
    }

    [Fact]
    public async Task C10H6_CalendarAndNextReleases_ProjectMinimalColumns_AndEnforceRangeAndRowBounds()
    {
        RequireRealPostgres();
        var sqlInterceptor = new SqlCaptureInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSqlCapture(baseFactory, sqlInterceptor);

        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"c10h6-cal-{Guid.NewGuid():N}@example.com", "US");

        Guid showId, nearEpId, farEpId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = baseFactory.Clock.GetUtcNow();

            var show = new Show
            {
                Title = "Bounded Calendar Show",
                Overview = "LARGE_SHOW_OVERVIEW_MUST_NOT_BE_PROJECTED",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var nearEp = new Episode
            {
                ShowId = show.Id,
                SeasonId = season.Id,
                SeasonNumber = 1,
                EpisodeNumber = 1,
                Name = "Near Ep",
                Overview = "LARGE_EPISODE_OVERVIEW_MUST_NOT_BE_PROJECTED",
            };
            var farEp = new Episode
            {
                ShowId = show.Id,
                SeasonId = season.Id,
                SeasonNumber = 1,
                EpisodeNumber = 2,
                Name = "Far Ep",
                Overview = "FAR_EPISODE_OVERVIEW",
            };
            nearEp.Releases.Add(EpisodeRelease.Create(nearEp.Id, "US", now.AddDays(10), true, ProviderKind.Tvmaze, Confidence.High, now));
            nearEp.Releases.Add(EpisodeRelease.Create(nearEp.Id, "GB", now.AddDays(10), true, ProviderKind.Tvmaze, Confidence.High, now));
            farEp.Releases.Add(EpisodeRelease.Create(farEp.Id, "US", now.AddDays(ReleaseQueries.NextReleaseHorizonDays + 30), true, ProviderKind.Tvmaze, Confidence.High, now));
            show.Seasons.Add(season);
            show.Episodes.AddRange([nearEp, farEp]);
            db.Shows.Add(show);
            await db.SaveChangesAsync();

            showId = show.Id;
            nearEpId = nearEp.Id;
            farEpId = farEp.Id;
        }

        // 1. followedOnly=false rejects >45 days (MaxGlobalRangeDays) with 400 validation_failed.
        var tooWide = await client.GetAsync("/api/calendar?followedOnly=false&from=2026-10-01&to=2026-11-16");
        tooWide.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var tooWideJson = await tooWide.Content.ReadFromJsonAsync<JsonElement>(Json);
        tooWideJson.GetProperty("code").GetString().Should().Be("validation_failed");

        // 2. Full 6-week month grid (41 day diff = 42 inclusive days) succeeds, excludes overview columns, and applies SQL LIMIT.
        sqlInterceptor.Clear();
        var monthGrid = await client.GetAsync("/api/calendar?followedOnly=false&from=2026-11-02&to=2026-12-13");
        monthGrid.StatusCode.Should().Be(HttpStatusCode.OK);
        var cal = (await monthGrid.Content.ReadFromJsonAsync<CalendarResponse>(Json))!;
        cal.Items.Should().ContainSingle(i => i.EpisodeId == nearEpId);

        var calendarSql = sqlInterceptor.Commands.Single(c => c.Sql.Contains("FROM episode_releases", StringComparison.OrdinalIgnoreCase));
        calendarSql.Sql.Should().NotContain("overview", "ReleaseQueries projection must exclude large Show/Episode Overview columns");
        calendarSql.Sql.Should().Contain("LIMIT", "global calendar query must enforce SQL row cap before materialization");

        // 3. ReleaseQueries.NextReleasesAsync enforces upper ScheduledAtUtc bound and passes only final selected items to UserStateAsync.
        sqlInterceptor.Clear();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ctx = await new UserContextLoader(db).LoadAsync(userId, CancellationToken.None);
            var queries = new ReleaseQueries(db);
            var next = await queries.NextReleasesAsync(ctx, [showId], baseFactory.Clock.GetUtcNow(), CancellationToken.None);

            next.Should().ContainKey(showId);
            next[showId].EpisodeId.Should().Be(nearEpId);

            var nextReleaseSql = sqlInterceptor.Commands.Single(c => c.Sql.Contains("FROM episode_releases", StringComparison.OrdinalIgnoreCase));
            nextReleaseSql.Sql.Should().Contain("scheduled_at_utc <=", "NextReleasesAsync must apply upper ScheduledAtUtc horizon in SQL");
            nextReleaseSql.Sql.Should().NotContain("overview");

            var progressSql = sqlInterceptor.Commands.Single(c => c.Sql.Contains("FROM user_episode_progress", StringComparison.OrdinalIgnoreCase));
            progressSql.ParameterText.Should().Contain(nearEpId.ToString("D"));
            progressSql.ParameterText.Should().NotContain(farEpId.ToString("D"));

            // If a show only has releases beyond NextReleaseHorizonDays, UserStateAsync is skipped (0 queries to user_episode_progress).
            var farOnlyShow = new Show { Title = "Far Only", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = baseFactory.Clock.GetUtcNow(), UpdatedAt = baseFactory.Clock.GetUtcNow() };
            var farOnlySeason = new Season { ShowId = farOnlyShow.Id, SeasonNumber = 1, Name = "S1" };
            var farOnlyEp = new Episode { ShowId = farOnlyShow.Id, SeasonId = farOnlySeason.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            farOnlyEp.Releases.Add(EpisodeRelease.Create(farOnlyEp.Id, "US", baseFactory.Clock.GetUtcNow().AddDays(ReleaseQueries.NextReleaseHorizonDays + 60), true, ProviderKind.Tvmaze, Confidence.High, baseFactory.Clock.GetUtcNow()));
            farOnlyShow.Seasons.Add(farOnlySeason);
            farOnlyShow.Episodes.Add(farOnlyEp);
            db.Shows.Add(farOnlyShow);
            await db.SaveChangesAsync();

            sqlInterceptor.Clear();
            var emptyNext = await queries.NextReleasesAsync(ctx, [farOnlyShow.Id], baseFactory.Clock.GetUtcNow(), CancellationToken.None);
            emptyNext.Should().BeEmpty();
            sqlInterceptor.Commands.Should().NotContain(c => c.Sql.Contains("FROM user_episode_progress", StringComparison.OrdinalIgnoreCase));
        }
    }

    private WebApplicationFactory<EpisodeAlert.API.Controllers.AuthController> WithSqlCapture(
        EpisodeAlertApiFactory baseFactory,
        SqlCaptureInterceptor interceptor) =>
        baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(s => s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                                                      s.ServiceType == typeof(DbContextOptions) ||
                                                      s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
                    services.Remove(d);
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention()
                           .AddInterceptors(interceptor));
            });
        });

    private static async Task<Guid> RegisterAsync(HttpClient client, string email, string country = "US")
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Bounds Tester", "en", "UTC", country), Json);
        resp.EnsureSuccessStatusCode();
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }

    private sealed record CapturedSqlCommand(string Sql, string ParameterText);

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<CapturedSqlCommand> _commands = new();
        public IReadOnlyCollection<CapturedSqlCommand> Commands => _commands;
        public void Clear() => _commands.Clear();

        private void Record(DbCommand command)
        {
            var paramValues = string.Join(", ", command.Parameters.Cast<DbParameter>()
                .Select(p => p.Value is IEnumerable<Guid> guids
                    ? string.Join(",", guids.Select(g => g.ToString("D")))
                    : p.Value?.ToString() ?? ""));
            _commands.Enqueue(new CapturedSqlCommand(command.CommandText, paramValues));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
