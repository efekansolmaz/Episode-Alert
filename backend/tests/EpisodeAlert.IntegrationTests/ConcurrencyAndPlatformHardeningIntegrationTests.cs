using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed class ConcurrencyAndPlatformHardeningIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task ConcurrentFirstTimePreferences_GetAndUpdate_NeverReturns500_AndPersistsSingleRow()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"prefs-race-{Guid.NewGuid():N}@example.com");

        // Remove the default UserPreferences row so concurrent requests race on initial creation.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.UserPreferences.Where(p => p.UserId == userId).ExecuteDeleteAsync();
        }

        const int concurrency = 6;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(i => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = i % 2 == 0
                ? await client.GetAsync("/api/users/me")
                : await client.PutAsJsonAsync(
                    "/api/users/me/preferences",
                    new PreferencesDto("en", "UTC", "GB", ThemePreference.Dark, false, "23:00", "08:00"),
                    Json);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        })).ToArray();

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            startGate.TrySetResult();
        }

        var results = await Task.WhenAll(tasks);
        results.Should().OnlyContain(
            r => r.StatusCode == HttpStatusCode.OK,
            "failures: {0}",
            string.Join("; ", results.Where(r => r.StatusCode != HttpStatusCode.OK).Select(r => $"{r.StatusCode}: {r.body}")));

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.UserPreferences.CountAsync(p => p.UserId == userId)).Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentRegionUpdates_And_PreferenceUpdates_AlwaysMaintainSingleValidPrimaryRegion()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"regions-race-{Guid.NewGuid():N}@example.com");

        const int concurrency = 6;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var targets = new[] { "TR", "GB", "DE", "JP", "CA", "FR" };
        var tasks = Enumerable.Range(0, concurrency).Select(i => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var primary = targets[i];
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));

            using var res = i % 2 == 0
                ? await client.PutAsJsonAsync(
                    "/api/users/me/regions",
                    new UpdateRegionsRequest(primary, ["US"]),
                    Json)
                : await client.PutAsJsonAsync(
                    "/api/users/me/preferences",
                    new PreferencesDto("en", "UTC", primary, ThemePreference.System, false, "23:00", "08:00"),
                    Json);

            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        })).ToArray();

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            startGate.TrySetResult();
        }

        var results = await Task.WhenAll(tasks);
        results.Should().OnlyContain(
            r => r.StatusCode == HttpStatusCode.OK,
            "failures: {0}",
            string.Join("; ", results.Where(r => r.StatusCode != HttpStatusCode.OK).Select(r => $"{r.StatusCode}: {r.body}")));

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var regions = await verifyDb.UserRegions.AsNoTracking().Where(r => r.UserId == userId).ToListAsync();
        var prefs = await verifyDb.UserPreferences.AsNoTracking().SingleAsync(p => p.UserId == userId);

        regions.Should().ContainSingle(r => r.IsPrimary);
        regions.Single(r => r.IsPrimary).CountryCode.Should().Be(prefs.DefaultCountryCode);
    }

    [Fact]
    public async Task ConcurrentNotificationPreferences_Update_CreatesSingleRow_WithNo500()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"notif-prefs-race-{Guid.NewGuid():N}@example.com");

        // Remove both preference tables so concurrent PUTs race on first-time LoadPreferencesAsync creation.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.NotificationPreferences.Where(p => p.UserId == userId).ExecuteDeleteAsync();
            await db.UserPreferences.Where(p => p.UserId == userId).ExecuteDeleteAsync();
        }

        const int concurrency = 6;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(i => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = await client.PutAsJsonAsync(
                "/api/notifications/preferences",
                new NotificationPreferencesDto(true, [NotificationChannel.InApp], true, i % 2 == 0, false, "23:00", "08:00"),
                Json);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        })).ToArray();

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            startGate.TrySetResult();
        }

        var results = await Task.WhenAll(tasks);
        results.Should().OnlyContain(
            r => r.StatusCode == HttpStatusCode.OK,
            "failures: {0}",
            string.Join("; ", results.Where(r => r.StatusCode != HttpStatusCode.OK).Select(r => $"{r.StatusCode}: {r.body}")));

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.NotificationPreferences.CountAsync(p => p.UserId == userId)).Should().Be(1);
        (await verifyDb.UserPreferences.CountAsync(p => p.UserId == userId)).Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentCreateRule_DuplicateOffsetChannel_AllowsAtMostOne_AndReturns409Conflict()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"rule-dup-race-{Guid.NewGuid():N}@example.com");

        const int concurrency = 6;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = await client.PostAsJsonAsync(
                "/api/notifications/rules",
                new ReminderRuleRequest(30, true, NotificationChannel.InApp),
                Json);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        })).ToArray();

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            startGate.TrySetResult();
        }

        var results = await Task.WhenAll(tasks);
        results.Should().NotContain(r => (int)r.StatusCode >= 500);

        var created = results.Where(r => r.StatusCode == HttpStatusCode.Created).ToList();
        var conflicts = results.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();

        created.Should().ContainSingle();
        conflicts.Should().HaveCount(concurrency - 1);
        foreach (var conflict in conflicts)
        {
            using var doc = JsonDocument.Parse(conflict.body);
            doc.RootElement.GetProperty("code").GetString().Should().Be("duplicate_rule");
        }

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.ReminderRules.CountAsync(r =>
            r.UserId == userId && r.OffsetMinutes == 30 && r.NotificationChannel == NotificationChannel.InApp)).Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentCreateRule_EnforcesMaxRulesPerUser_UnderConcurrency()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"rule-limit-race-{Guid.NewGuid():N}@example.com");

        // User starts with 1 default rule (60m); seed up to MaxRulesPerUser - 1 (19 total).
        var now = factory.Clock.GetUtcNow();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var existingCount = await db.ReminderRules.CountAsync(r => r.UserId == userId);
            var needed = ReminderRule.MaxRulesPerUser - 1 - existingCount;
            for (var i = 0; i < needed; i++)
            {
                db.ReminderRules.Add(new ReminderRule
                {
                    UserId = userId,
                    OffsetMinutes = 100 + i,
                    IsEnabled = true,
                    NotificationChannel = NotificationChannel.InApp,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            await db.SaveChangesAsync();
        }

        const int concurrency = 4;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var offsets = new[] { 15, 30, 45, 90 };
        var tasks = Enumerable.Range(0, concurrency).Select(i => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = await client.PostAsJsonAsync(
                "/api/notifications/rules",
                new ReminderRuleRequest(offsets[i], true, NotificationChannel.InApp),
                Json);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        })).ToArray();

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            startGate.TrySetResult();
        }

        var results = await Task.WhenAll(tasks);
        results.Should().NotContain(r => (int)r.StatusCode >= 500);

        var created = results.Where(r => r.StatusCode == HttpStatusCode.Created).ToList();
        var conflicts = results.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();

        created.Should().ContainSingle("only one concurrent request may occupy the final MaxRulesPerUser slot");
        conflicts.Should().HaveCount(concurrency - 1);
        foreach (var conflict in conflicts)
        {
            using var doc = JsonDocument.Parse(conflict.body);
            doc.RootElement.GetProperty("code").GetString().Should().Be("rule_limit_reached");
        }

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.ReminderRules.CountAsync(r => r.UserId == userId)).Should().Be(ReminderRule.MaxRulesPerUser);
    }

    [Fact]
    public async Task ConcurrentUpdateRule_SameTargetOffsetChannel_AllowsOneWinner_AndReturns409Conflict()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var setupClient = factory.CreateClient();
        var (_, accessToken) = await RegisterAsync(setupClient, $"rule-upd-race-{Guid.NewGuid():N}@example.com");
        setupClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var resA = await setupClient.PostAsJsonAsync("/api/notifications/rules", new ReminderRuleRequest(15, true, NotificationChannel.InApp), Json);
        resA.StatusCode.Should().Be(HttpStatusCode.Created);
        var ruleA = (await resA.Content.ReadFromJsonAsync<ReminderRuleDto>(Json))!;

        var resB = await setupClient.PostAsJsonAsync("/api/notifications/rules", new ReminderRuleRequest(30, true, NotificationChannel.InApp), Json);
        resB.StatusCode.Should().Be(HttpStatusCode.Created);
        var ruleB = (await resB.Content.ReadFromJsonAsync<ReminderRuleDto>(Json))!;

        using var ready = new CountdownEvent(2);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var ruleIds = new[] { ruleA.Id, ruleB.Id };
        var tasks = ruleIds.Select(ruleId => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = await client.PutAsJsonAsync(
                $"/api/notifications/rules/{ruleId}",
                new ReminderRuleRequest(120, true, NotificationChannel.InApp),
                Json);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        })).ToArray();

        try
        {
            ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        }
        finally
        {
            startGate.TrySetResult();
        }

        var results = await Task.WhenAll(tasks);
        results.Should().NotContain(r => (int)r.StatusCode >= 500);
        results.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        var conflict = results.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        using var doc = JsonDocument.Parse(conflict.body);
        doc.RootElement.GetProperty("code").GetString().Should().Be("duplicate_rule");
    }

    [Fact]
    public async Task CalendarFeed_RevokeDuringRender_NeverThrows500_NeverResurrectsToken_AndBlocksRevokedFeed()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var (userId, _) = await RegisterAsync(client, $"feed-lock-race-{Guid.NewGuid():N}@example.com");

        var rotated = (await (await client.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        var rawToken = rotated.FeedPath["/api/calendar/feed/".Length..^4];

        // Case 1: Revoke completes after initial token read and before LastAccessedAt update lock.
        var initialLookupHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAfterLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preLockGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("user_calendar_feeds", StringComparison.OrdinalIgnoreCase) &&
                   cmd.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => initialLookupHit.TrySetResult(),
            gate: releaseAfterLookup.Task);

        await using (var renderDb = CreatePostgresDb(preLockGate))
        await using (var revokeDb = CreatePostgresDb())
        {
            var renderSvc = CreateCalendarFeedService(renderDb, userId, factory.Clock);
            var revokeSvc = CreateCalendarFeedService(revokeDb, userId, factory.Clock);

            var renderTask = Task.Run(async () =>
            {
                try
                {
                    return await renderSvc.RenderFeedByTokenAsync(rawToken, CancellationToken.None);
                }
                finally
                {
                    initialLookupHit.TrySetResult();
                }
            });

            await initialLookupHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (renderTask.IsFaulted)
            {
                await renderTask;
            }

            try
            {
                await revokeSvc.RevokeAsync(CancellationToken.None);
            }
            finally
            {
                releaseAfterLookup.TrySetResult();
            }

            var ics = await renderTask.WaitAsync(TimeSpan.FromSeconds(15));
            ics.Should().BeNull("a feed revoked before LastAccessedAt update must return null (404) without throwing or resurrecting");
        }

        // Case 2: Re-issue token, then revoke while RenderFeedByTokenAsync is rendering shows after LastAccessedAt update.
        var rotated2 = (await (await client.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        var rawToken2 = rotated2.FeedPath["/api/calendar/feed/".Length..^4];

        var showsReadHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMidRender = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var midRenderGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("user_shows", StringComparison.OrdinalIgnoreCase) &&
                   cmd.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => showsReadHit.TrySetResult(),
            gate: releaseMidRender.Task);

        await using (var renderDb = CreatePostgresDb(midRenderGate))
        await using (var revokeDb = CreatePostgresDb())
        {
            var renderSvc = CreateCalendarFeedService(renderDb, userId, factory.Clock);
            var revokeSvc = CreateCalendarFeedService(revokeDb, userId, factory.Clock);

            var renderTask = Task.Run(async () =>
            {
                try
                {
                    return await renderSvc.RenderFeedByTokenAsync(rawToken2, CancellationToken.None);
                }
                finally
                {
                    showsReadHit.TrySetResult();
                }
            });

            await showsReadHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (renderTask.IsFaulted)
            {
                await renderTask;
            }

            try
            {
                await revokeSvc.RevokeAsync(CancellationToken.None);
            }
            finally
            {
                releaseMidRender.TrySetResult();
            }

            var ics = await renderTask.WaitAsync(TimeSpan.FromSeconds(15));
            ics.Should().BeNull("a token revoked mid-render must not return feed content");
        }

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.UserCalendarFeeds.CountAsync(f => f.UserId == userId)).Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentHttp_CalendarFeedFetch_And_Revoke_NeverReturns500_AndPostRevokeAlways404()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);

        for (var i = 0; i < 5; i++)
        {
            using var setupClient = factory.CreateClient();
            var (userId, accessToken) = await RegisterAsync(setupClient, $"http-feed-race-{i}-{Guid.NewGuid():N}@example.com");
            setupClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var rotated = (await (await setupClient.PostAsync("/api/calendar/feed/rotate", null))
                .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;

            // Advance clock so each fetch attempts a LastAccessedAt write against RevokeAsync.
            factory.Clock.Advance(TimeSpan.FromMinutes(10));

            using var barrier = new CountdownEvent(2);
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var fetchTask = Task.Run(async () =>
            {
                using var anon = factory.CreateClient();
                barrier.Signal();
                await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
                using var res = await anon.GetAsync(rotated.FeedPath);
                return res.StatusCode;
            });

            var revokeTask = Task.Run(async () =>
            {
                using var authed = factory.CreateClient();
                authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                barrier.Signal();
                await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
                using var res = await authed.DeleteAsync("/api/calendar/feed");
                return res.StatusCode;
            });

            try
            {
                barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            finally
            {
                startGate.TrySetResult();
            }

            var fetchStatus = await fetchTask;
            var revokeStatus = await revokeTask;

            revokeStatus.Should().Be(HttpStatusCode.NoContent);
            fetchStatus.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.UserCalendarFeeds.CountAsync(f => f.UserId == userId)).Should().Be(0);
            }

            using var postRevokeAnon = factory.CreateClient();
            (await postRevokeAnon.GetAsync(rotated.FeedPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Platforms_CountryValidation_Normalization_ReleaseFiltering_And_ShowIdsBounds()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var (userId, _) = await RegisterAsync(client, $"platforms-country-{Guid.NewGuid():N}@example.com");

        var now = factory.Clock.GetUtcNow();
        Guid showUsId, showJpId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var pNetflix = new StreamingPlatform { Name = "Netflix-23B", NormalizedName = StreamingPlatform.Normalize($"Netflix-23B-{Guid.NewGuid():N}") };
            var pHulu = new StreamingPlatform { Name = "Hulu-23B", NormalizedName = StreamingPlatform.Normalize($"Hulu-23B-{Guid.NewGuid():N}") };
            var pCrunchy = new StreamingPlatform { Name = "Crunchyroll-23B", NormalizedName = StreamingPlatform.Normalize($"Crunchyroll-23B-{Guid.NewGuid():N}") };
            var pTvingJp = new StreamingPlatform { Name = "TVing-JP-23B", NormalizedName = StreamingPlatform.Normalize($"TVing-JP-23B-{Guid.NewGuid():N}") };
            db.StreamingPlatforms.AddRange(pNetflix, pHulu, pCrunchy, pTvingJp);

            var showUs = new Show { Title = "US + WW Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            var sUs = new Season { ShowId = showUs.Id, SeasonNumber = 1, Name = "S1" };
            var eUs1 = new Episode { ShowId = showUs.Id, SeasonId = sUs.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
            var relUs = EpisodeRelease.Create(eUs1.Id, "US", now.AddDays(1), true, ProviderKind.Tvmaze, Confidence.High, now);
            relUs.StreamingPlatformId = pHulu.Id;
            var relWw = EpisodeRelease.Create(eUs1.Id, RegionCodes.Worldwide, now.AddDays(1), true, ProviderKind.Tvmaze, Confidence.High, now);
            relWw.StreamingPlatformId = pCrunchy.Id;
            eUs1.Releases.AddRange([relUs, relWw]);
            showUs.Seasons.Add(sUs);
            showUs.Episodes.Add(eUs1);

            var showJp = new Show { Title = "JP Only Show", ShowType = ShowType.Tv, OriginCountry = "JP", CreatedAt = now, UpdatedAt = now };
            var sJp = new Season { ShowId = showJp.Id, SeasonNumber = 1, Name = "S1" };
            var eJp1 = new Episode { ShowId = showJp.Id, SeasonId = sJp.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
            var relJp = EpisodeRelease.Create(eJp1.Id, "JP", now.AddDays(2), true, ProviderKind.Tvmaze, Confidence.High, now);
            relJp.StreamingPlatformId = pTvingJp.Id;
            eJp1.Releases.Add(relJp);
            showJp.Seasons.Add(sJp);
            showJp.Episodes.Add(eJp1);

            db.Shows.AddRange(showUs, showJp);
            db.PlatformAvailability.Add(new PlatformAvailability
            {
                ShowId = showUs.Id,
                CountryCode = "US",
                StreamingPlatformId = pNetflix.Id,
                AvailabilityType = AvailabilityType.Flatrate,
                LastCheckedAt = now,
            });
            db.UserShows.Add(new UserShow
            {
                UserId = userId,
                ShowId = showUs.Id,
                TrackingStatus = TrackingStatus.Watching,
                AddedAt = now,
            });

            await db.SaveChangesAsync();
            showUsId = showUs.Id;
            showJpId = showJp.Id;
        }

        // 1. Lowercase country normalization ('us' -> 'US') returns only platforms backed by US PlatformAvailability,
        //    excluding release-only platforms (Hulu/Crunchyroll) and other-country platforms (TVing-JP).
        var usRes = await client.GetAsync("/api/platforms?country=us");
        usRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var usPlatforms = (await usRes.Content.ReadFromJsonAsync<List<PlatformDto>>(Json))!;
        usPlatforms.Select(p => p.Name).Should().Contain("Netflix-23B");
        usPlatforms.Select(p => p.Name).Should().NotContain(["Hulu-23B", "Crunchyroll-23B", "TVing-JP-23B"]);

        // 2. Country 'jp' has no PlatformAvailability rows, so release-only JP/WW platforms are excluded.
        var jpRes = await client.GetAsync("/api/platforms?country=jp");
        jpRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var jpPlatforms = (await jpRes.Content.ReadFromJsonAsync<List<PlatformDto>>(Json))!;
        jpPlatforms.Select(p => p.Name).Should().NotContain(["Netflix-23B", "Hulu-23B", "Crunchyroll-23B", "TVing-JP-23B"]);

        // 3. Unsupported countries rejected with established validation_failed format on both /api/platforms and /api/platforms/availability.
        foreach (var badCountry in new[] { "XX", "WW", "usa" })
        {
            foreach (var path in new[]
                     {
                         $"/api/platforms?country={Uri.EscapeDataString(badCountry)}",
                         $"/api/platforms/availability?country={Uri.EscapeDataString(badCountry)}",
                     })
            {
                var badRes = await client.GetAsync(path);
                badRes.StatusCode.Should().Be(HttpStatusCode.BadRequest, path);
                var body = await badRes.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                doc.RootElement.GetProperty("code").GetString().Should().Be("validation_failed");
                doc.RootElement.GetProperty("errors").TryGetProperty("country", out _).Should().BeTrue();
            }
        }

        // Empty optional country query binds as null and falls back cleanly without 400/500.
        (await client.GetAsync("/api/platforms?country=")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/platforms/availability?country=")).StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Excessively long showIds (>8192 chars) rejected with 400 validation_failed.
        var tooLongShowIds = new string('a', PlatformsController.MaxShowIdsQueryLength + 1);
        var tooLongRes = await client.GetAsync($"/api/platforms/availability?country=us&showIds={tooLongShowIds}");
        tooLongRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var doc = JsonDocument.Parse(await tooLongRes.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("code").GetString().Should().Be("validation_failed");
            doc.RootElement.GetProperty("errors").TryGetProperty("showIds", out _).Should().BeTrue();
        }

        // 5. Excessive count of showIds (>200 items, total length < 8192) rejected with 400 validation_failed.
        var tooManyShowIds = string.Join(",", Enumerable.Range(0, PlatformsController.MaxShowIdsCount + 1).Select(_ => Guid.NewGuid()));
        tooManyShowIds.Length.Should().BeLessThanOrEqualTo(PlatformsController.MaxShowIdsQueryLength);
        var tooManyRes = await client.GetAsync($"/api/platforms/availability?country=us&showIds={tooManyShowIds}");
        tooManyRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var doc = JsonDocument.Parse(await tooManyRes.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("code").GetString().Should().Be("validation_failed");
            doc.RootElement.GetProperty("errors").TryGetProperty("showIds", out _).Should().BeTrue();
        }

        // 6. Valid availability requests: explicit lowercase country + explicit showIds, and default country + watchlist fallback.
        var explicitAvail = await client.GetAsync($"/api/platforms/availability?country=us&showIds={showUsId},{showJpId}");
        explicitAvail.StatusCode.Should().Be(HttpStatusCode.OK);
        var explicitDtos = (await explicitAvail.Content.ReadFromJsonAsync<List<ShowAvailabilitySummaryDto>>(Json))!;
        explicitDtos.Should().HaveCount(2);
        explicitDtos.Single(d => d.ShowId == showUsId).Platforms.Select(p => p.Platform.Name).Should().ContainSingle("Netflix-23B");
        explicitDtos.Single(d => d.ShowId == showJpId).Platforms.Should().BeEmpty();

        var defaultAvail = await client.GetAsync("/api/platforms/availability");
        defaultAvail.StatusCode.Should().Be(HttpStatusCode.OK);
        var defaultDtos = (await defaultAvail.Content.ReadFromJsonAsync<List<ShowAvailabilitySummaryDto>>(Json))!;
        defaultDtos.Should().ContainSingle(d => d.ShowId == showUsId);
        defaultDtos.Single().Platforms.Select(p => p.Platform.Name).Should().ContainSingle("Netflix-23B");
    }

    private AppDbContext CreatePostgresDb(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention();
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }
        return new AppDbContext(builder.Options);
    }

    private static CalendarFeedService CreateCalendarFeedService(IAppDbContext db, Guid userId, TimeProvider clock) =>
        new(db, new FixedCurrentUser(userId), new UserContextLoader(db), new ReleaseQueries(db), clock);

    private static async Task<(Guid UserId, string AccessToken)> RegisterAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Hardening User", "en", "UTC", "US"),
            Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (auth.User.Id, auth.AccessToken);
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class SqlGateInterceptor(
        Func<DbCommand, bool> predicate,
        bool pauseAfterExecution,
        Action onHit,
        Task gate) : DbCommandInterceptor
    {
        private int _triggered;

        private async ValueTask MaybeGateBeforeAsync(DbCommand command)
        {
            if (!pauseAfterExecution && predicate(command) && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                onHit();
                await gate.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        private async ValueTask MaybeGateAfterAsync(DbCommand command)
        {
            if (pauseAfterExecution && predicate(command) && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                onHit();
                await gate.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await MaybeGateBeforeAsync(command);
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await MaybeGateBeforeAsync(command);
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }
}
