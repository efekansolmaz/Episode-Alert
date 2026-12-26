using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class NotificationCorrectnessIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for C10-H1/C10-H2 integration verification");
    }

    [Fact]
    public async Task ReminderRule_EditAndDisableReEnable_PreservesAndRestoresUpcomingReminders_OnPostgres()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var (userId, _) = await RegisterAsync(client, $"c10-rule-{Guid.NewGuid():N}@example.com");
        var releaseAt = now.AddHours(8);
        var (showId, _, relId) = await SeedShowWithReleaseAsync(factory, "Rule Lifecycle Show", releaseAt, ReleaseStatus.Scheduled, now);

        (await client.PostAsync($"/api/shows/{showId}/follow", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var createResp = await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(120, true, NotificationChannel.InApp), Json);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var rule = (await createResp.Content.ReadFromJsonAsync<ReminderRuleDto>(Json))!;

        var upcoming1 = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        upcoming1.Items.Should().Contain(x => x.OffsetMinutes == 120 && x.Channel == NotificationChannel.InApp);

        // 1. Edit enabled rule: 120m InApp -> 45m WebPush.
        var editResp = await client.PutAsJsonAsync($"/api/notifications/rules/{rule.Id}",
            new ReminderRuleRequest(45, true, NotificationChannel.WebPush), Json);
        editResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var upcoming2 = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        upcoming2.Items.Should().NotContain(x => x.OffsetMinutes == 120);
        upcoming2.Items.Should().ContainSingle(x => x.OffsetMinutes == 45 && x.Channel == NotificationChannel.WebPush);

        // 2. Disable rule -> cancels only this rule's pending reminder with rule_disabled.
        (await client.PutAsJsonAsync($"/api/notifications/rules/{rule.Id}",
            new ReminderRuleRequest(45, false, NotificationChannel.WebPush), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var disabledSn = await db.ScheduledNotifications.AsNoTracking()
                .SingleAsync(s => s.UserId == userId && s.ReminderRuleId == rule.Id && s.EpisodeReleaseId == relId);
            disabledSn.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            disabledSn.CancelReason.Should().Be(ShowNotificationPolicy.ReasonRuleDisabled);
        }

        // 3. Re-enable rule -> restores Pending reminder without creating duplicate rows.
        (await client.PutAsJsonAsync($"/api/notifications/rules/{rule.Id}",
            new ReminderRuleRequest(45, true, NotificationChannel.WebPush), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var upcoming3 = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        upcoming3.Items.Should().ContainSingle(x => x.OffsetMinutes == 45 && x.Channel == NotificationChannel.WebPush);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.ScheduledNotifications.AsNoTracking()
                .Where(s => s.UserId == userId && s.ReminderRuleId == rule.Id && s.EpisodeReleaseId == relId)
                .ToListAsync();
            rows.Should().ContainSingle();
            rows[0].Status.Should().Be(ScheduledNotificationStatus.Pending);
            rows[0].DueAtUtc.Should().Be(releaseAt.AddMinutes(-45));
        }
    }

    [Fact]
    public async Task UnfollowRefollow_And_WatchUnwatch_RestoreUpcomingReminders_WithoutDuplicatesOrPastScheduling_OnPostgres()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var client = factory.CreateClient();
        var (userId, _) = await RegisterAsync(client, $"c10-life-{Guid.NewGuid():N}@example.com");

        var (showId, epUpcomingId, relUpcomingId) = await SeedShowWithReleaseAsync(
            factory, "Unfollow Watch Show", now.AddHours(8), ReleaseStatus.Scheduled, now, includePastAiredEpisode: true);

        (await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(90, true, NotificationChannel.InApp), Json))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        (await client.PostAsync($"/api/shows/{showId}/follow", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var initialCount = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!.TotalCount;
        initialCount.Should().BeGreaterThan(0);

        // 1. Unfollow -> cancels reminders; re-follow -> restores exact eligible reminders, never past episode.
        (await client.DeleteAsync($"/api/shows/{showId}/follow")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!.TotalCount.Should().Be(0);

        (await client.PostAsync($"/api/shows/{showId}/follow", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var afterRefollow = (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!;
        afterRefollow.TotalCount.Should().Be(initialCount);
        afterRefollow.Items.Should().OnlyContain(x => x.EpisodeNumber == 2);

        // 2. Mark upcoming episode watched -> immediately suppressed; unmark -> immediately restored.
        (await client.PutAsJsonAsync($"/api/episodes/{epUpcomingId}/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!.TotalCount.Should().Be(0);

        (await client.DeleteAsync($"/api/episodes/{epUpcomingId}/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!.TotalCount.Should().Be(initialCount);

        // 3. Mark season watched -> suppressed; unmark season -> restored; repeated reconcile -> zero duplicates.
        (await client.PutAsJsonAsync($"/api/shows/{showId}/seasons/1/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!.TotalCount.Should().Be(0);

        (await client.DeleteAsync($"/api/shows/{showId}/seasons/1/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await (await client.GetAsync("/api/notifications/upcoming"))
            .Content.ReadFromJsonAsync<PagedResult<ScheduledNotificationDto>>(Json))!.TotalCount.Should().Be(initialCount);

        using (var scope = factory.Services.CreateScope())
        {
            var scheduler = scope.ServiceProvider.GetRequiredService<ReminderScheduler>();
            (await scheduler.ReconcileUserAsync(userId, CancellationToken.None)).Should().Be(0);
            (await scheduler.ReconcileUserAsync(userId, CancellationToken.None)).Should().Be(0);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var dbRows = await db.ScheduledNotifications.AsNoTracking()
                .Where(s => s.UserId == userId)
                .ToListAsync();
            dbRows.Should().HaveCount(initialCount);
            dbRows.Should().OnlyContain(s => s.EpisodeReleaseId == relUpcomingId && s.Status == ScheduledNotificationStatus.Pending);
        }
    }

    [Fact]
    public async Task ReleaseEventNotifier_RealPostgresUniqueViolation_InsideOuterTransaction_RecoversUnrelatedFollowers()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var (userA, _) = await RegisterAsync(setupClient, $"c10-fan-a-{Guid.NewGuid():N}@example.com");
        var (userB, _) = await RegisterAsync(setupClient, $"c10-fan-b-{Guid.NewGuid():N}@example.com");
        var (userC, _) = await RegisterAsync(setupClient, $"c10-fan-c-{Guid.NewGuid():N}@example.com");

        var (showId, epId, relId) = await SeedShowWithReleaseAsync(factory, "PG Fanout Collision", now.AddMinutes(-15), ReleaseStatus.AiredConfirmed, now);

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userB, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userC, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await seedDb.SaveChangesAsync();
        }

        var orderedUsers = new[] { userA, userB, userC }.OrderBy(id => id).ToArray();
        var firstCollidingUser = orderedUsers[0];
        var secondCollidingUser = orderedUsers[1];

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();

        var release = await db.EpisodeReleases.FirstAsync(r => r.Id == relId);
        release.VerificationNote = "Confirmed inside outer transaction";
        await db.SaveChangesAsync();

        var saveAttempt = 0;
        var racingDb = new RacingDbContext(db, async () =>
        {
            saveAttempt++;
            if (saveAttempt == 1)
            {
                // Race #1: collide on first follower right before batch SaveChangesAsync.
                await InsertAiredExternallyAsync(factory, firstCollidingUser, relId, epId, now);
            }
            else if (saveAttempt == 2)
            {
                // Race #2: collide on second follower right before its isolated fallback SaveChangesAsync!
                await InsertAiredExternallyAsync(factory, secondCollidingUser, relId, epId, now);
            }
        });

        var notifier = new ReleaseEventNotifier(racingDb, new UserContextLoader(racingDb), factory.Clock, NullLogger<ReleaseEventNotifier>.Instance);
        var inserted = await notifier.OnReleaseAiredAsync(release, CancellationToken.None);
        await tx.CommitAsync();

        inserted.Should().Be(1, "the third non-colliding follower must still be inserted inside the same outer transaction");

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await verifyDb.ScheduledNotifications.AsNoTracking()
            .Where(s => s.EpisodeReleaseId == relId && s.NotificationType == NotificationType.Aired)
            .ToListAsync();
        rows.Select(r => r.UserId).Should().BeEquivalentTo(orderedUsers);
        (await verifyDb.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == relId)).VerificationNote
            .Should().Be("Confirmed inside outer transaction");
    }

    [Fact]
    public async Task ReleaseEventNotifier_ConcurrentBarrierFanOut_OnPostgres_CreatesSingleNotificationPerFollower()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var followers = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var (uid, _) = await RegisterAsync(setupClient, $"c10-bar-{i}-{Guid.NewGuid():N}@example.com");
            followers.Add(uid);
        }

        var (showId, _, relId) = await SeedShowWithReleaseAsync(factory, "PG Barrier Fanout", now.AddHours(12), ReleaseStatus.Delayed, now);
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var uid in followers)
            {
                seedDb.UserShows.Add(new UserShow { UserId = uid, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            }
            await seedDb.SaveChangesAsync();
        }

        const int workers = 4;
        using var ready = new CountdownEvent(workers);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
            var release = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == relId);
            ready.Signal();
            await startGate.Task;
            return await notifier.OnReleaseChangedAsync(release, CancellationToken.None);
        })).ToArray();

        ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        startGate.SetResult();
        var counts = await Task.WhenAll(tasks);

        counts.Sum().Should().Be(followers.Count);
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await verifyDb.ScheduledNotifications.AsNoTracking()
            .Where(s => s.EpisodeReleaseId == relId && s.NotificationType == NotificationType.ReleaseChanged)
            .ToListAsync();
        rows.Should().HaveCount(followers.Count);
        rows.Select(r => r.UserId).Should().BeEquivalentTo(followers);
    }

    [Fact]
    public async Task ReleaseEventNotifier_RealPostgresNonUniqueFailure_PropagatesWithoutSwallowing()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var (userId, _) = await RegisterAsync(setupClient, $"c10-fk-{Guid.NewGuid():N}@example.com");
        var (showId, _, relId) = await SeedShowWithReleaseAsync(factory, "PG NonUnique FK", now.AddMinutes(-15), ReleaseStatus.AiredConfirmed, now);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        await db.SaveChangesAsync();

        var racingDb = new RacingDbContext(db, async () =>
        {
            // Delete EpisodeRelease externally before SaveChangesAsync so PostgreSQL throws FK 23503 (non-unique).
            using var otherScope = factory.Services.CreateScope();
            var otherDb = otherScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await otherDb.EpisodeReleases.Where(r => r.Id == relId).ExecuteDeleteAsync();
        });

        var release = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == relId);
        var notifier = new ReleaseEventNotifier(racingDb, new UserContextLoader(racingDb), factory.Clock, NullLogger<ReleaseEventNotifier>.Instance);

        await FluentActions.Invoking(() => notifier.OnReleaseAiredAsync(release, CancellationToken.None))
            .Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task ReleaseEventNotifier_RepeatedConcurrentBarrierFanOut_OnPostgres_NeverDeadlocksAndCreatesExactCounts()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var followers = new List<Guid>(10);
        for (var i = 0; i < 10; i++)
        {
            var (uid, _) = await RegisterAsync(setupClient, $"c10-stress-{i}-{Guid.NewGuid():N}@example.com");
            followers.Add(uid);
        }

        Guid showId;
        var delayedReleaseIds = new List<Guid>(3);
        var airedReleaseIds = new List<Guid>(3);
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show
            {
                Title = "PG Stress Fanout",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                LastSyncedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            show.Seasons.Add(season);

            for (var r = 1; r <= 3; r++)
            {
                var delayedEp = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = r, Name = $"Delayed {r}" };
                var delayedRel = EpisodeRelease.Create(delayedEp.Id, "US", now.AddHours(6 + r), true, ProviderKind.Tvmaze, Confidence.High, now);
                delayedRel.ForceStatus(ReleaseStatus.Delayed);
                delayedEp.Releases.Add(delayedRel);
                show.Episodes.Add(delayedEp);
                delayedReleaseIds.Add(delayedRel.Id);

                var airedEp = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 10 + r, Name = $"Aired {r}" };
                var airedRel = EpisodeRelease.Create(airedEp.Id, "US", now.AddMinutes(-15 * r), true, ProviderKind.Tvmaze, Confidence.High, now);
                airedRel.ForceStatus(ReleaseStatus.AiredConfirmed);
                airedEp.Releases.Add(airedRel);
                show.Episodes.Add(airedEp);
                airedReleaseIds.Add(airedRel.Id);
            }

            db.Shows.Add(show);
            foreach (var uid in followers)
            {
                db.UserShows.Add(new UserShow { UserId = uid, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            }

            await db.SaveChangesAsync();
            showId = show.Id;
        }

        showId.Should().NotBeEmpty();
        const int workers = 6;

        async Task RunBarrierRoundAsync(Guid releaseId, NotificationType type)
        {
            using var ready = new CountdownEvent(workers);
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
                var release = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releaseId);
                ready.Signal();
                await startGate.Task;
                return type == NotificationType.ReleaseChanged
                    ? await notifier.OnReleaseChangedAsync(release, CancellationToken.None)
                    : await notifier.OnReleaseAiredAsync(release, CancellationToken.None);
            })).ToArray();

            ready.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
            startGate.SetResult();
            var counts = await Task.WhenAll(tasks);

            counts.Sum().Should().Be(followers.Count);
            using var verifyScope = factory.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await verifyDb.ScheduledNotifications.AsNoTracking()
                .Where(s => s.EpisodeReleaseId == releaseId && s.NotificationType == type)
                .ToListAsync();
            rows.Should().HaveCount(followers.Count);
            rows.Select(r => r.UserId).Should().BeEquivalentTo(followers);
        }

        foreach (var relId in delayedReleaseIds)
        {
            await RunBarrierRoundAsync(relId, NotificationType.ReleaseChanged);
        }

        foreach (var relId in airedReleaseIds)
        {
            await RunBarrierRoundAsync(relId, NotificationType.Aired);
        }
    }

    [Fact]
    public async Task ReleaseEventNotifier_PostgresStorePath_OuterTransactionWithPreExistingCollision_InsertsRemainingAndCommits()
    {
        RequireRealPostgres();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        baseFactory.Clock.SetUtcNow(now);

        Guid collidedUser = Guid.Empty, collidedRelId = Guid.Empty, collidedEpId = Guid.Empty;
        var interceptorFired = false;
        var interceptor = new BeforeScheduledInsertCommandInterceptor(async _ =>
        {
            // Races userA into committed storage AFTER ReleaseEventNotifier's upfront existingKeys check
            // and RIGHT BEFORE INSERT INTO scheduled_notifications executes, forcing PostgreSQL ON CONFLICT DO NOTHING
            // inside the active outer transaction (verifying zero 25P02 aborted-transaction errors).
            interceptorFired = true;
            await InsertAiredExternallyAsync(baseFactory, collidedUser, collidedRelId, collidedEpId, now);
        });

        await using var factory = WithCommandInterceptor(baseFactory, interceptor);
        using var setupClient = factory.CreateClient();
        var (userA, _) = await RegisterAsync(setupClient, $"c10-store-a-{Guid.NewGuid():N}@example.com");
        var (userB, _) = await RegisterAsync(setupClient, $"c10-store-b-{Guid.NewGuid():N}@example.com");
        var (userC, _) = await RegisterAsync(setupClient, $"c10-store-c-{Guid.NewGuid():N}@example.com");

        var (showId, epId, relId) = await SeedShowWithReleaseAsync(baseFactory, "PG Store OuterTx", now.AddMinutes(-15), ReleaseStatus.AiredConfirmed, now);
        collidedUser = userA;
        collidedRelId = relId;
        collidedEpId = epId;

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.UserShows.AddRange(
                new UserShow { UserId = userA, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userB, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = userC, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await seedDb.SaveChangesAsync();
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
        await using var tx = await db.Database.BeginTransactionAsync();

        var release = await db.EpisodeReleases.FirstAsync(r => r.Id == relId);
        release.VerificationNote = "Confirmed via store inside outer tx";
        await db.SaveChangesAsync();

        var inserted = await notifier.OnReleaseAiredAsync(release, CancellationToken.None);
        await tx.CommitAsync();

        interceptorFired.Should().BeTrue();
        inserted.Should().Be(2, "userB and userC must be inserted while userA hits ON CONFLICT DO NOTHING without aborting outer tx (25P02)");

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await verifyDb.ScheduledNotifications.AsNoTracking()
            .Where(s => s.EpisodeReleaseId == relId && s.NotificationType == NotificationType.Aired)
            .ToListAsync();
        rows.Should().HaveCount(3);
        rows.Select(r => r.UserId).Should().BeEquivalentTo([userA, userB, userC]);
        (await verifyDb.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == relId)).VerificationNote
            .Should().Be("Confirmed via store inside outer tx");
    }

    [Fact]
    public async Task ReleaseEventNotifier_PostgresStorePath_NonUniqueForeignKeyFailure_PropagatesPostgresException()
    {
        RequireRealPostgres();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        baseFactory.Clock.SetUtcNow(now);

        Guid targetReleaseId = Guid.Empty;
        var interceptor = new BeforeScheduledInsertCommandInterceptor(async ct =>
        {
            using var deleteScope = baseFactory.Services.CreateScope();
            var deleteDb = deleteScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await deleteDb.EpisodeReleases.Where(r => r.Id == targetReleaseId).ExecuteDeleteAsync(ct);
        });

        await using var factory = WithCommandInterceptor(baseFactory, interceptor);

        using var setupClient = factory.CreateClient();
        var (userId, _) = await RegisterAsync(setupClient, $"c10-store-fk-{Guid.NewGuid():N}@example.com");
        var (showId, _, relId) = await SeedShowWithReleaseAsync(baseFactory, "PG Store NonUnique FK", now.AddMinutes(-15), ReleaseStatus.AiredConfirmed, now);
        targetReleaseId = relId;

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.UserShows.Add(new UserShow { UserId = userId, ShowId = showId, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await seedDb.SaveChangesAsync();
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var release = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == relId);

        var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
        var act = () => notifier.OnReleaseAiredAsync(release, CancellationToken.None);
        var ex = await act.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<API.Controllers.AuthController> WithCommandInterceptor(
        EpisodeAlertApiFactory baseFactory,
        DbCommandInterceptor interceptor) =>
        baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(s =>
                             s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                             s.ServiceType == typeof(DbContextOptions) ||
                             s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
                {
                    services.Remove(d);
                }
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention()
                           .AddInterceptors(interceptor));
            }));

    private sealed class BeforeScheduledInsertCommandInterceptor(Func<CancellationToken, Task> onBeforeInsert) : DbCommandInterceptor
    {
        private int _fired;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO scheduled_notifications", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await onBeforeInsert(cancellationToken);
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static async Task InsertAiredExternallyAsync(
        EpisodeAlertApiFactory factory, Guid userId, Guid releaseId, Guid episodeId, DateTimeOffset now)
    {
        using var otherScope = factory.Services.CreateScope();
        var otherDb = otherScope.ServiceProvider.GetRequiredService<AppDbContext>();
        otherDb.ScheduledNotifications.Add(new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = releaseId,
            NotificationType = NotificationType.Aired,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now,
            ReleaseScheduledAtUtc = now.AddMinutes(-15),
            IdempotencyKey = NotificationKeys.Aired(userId, episodeId),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await otherDb.SaveChangesAsync();
    }

    private static async Task<(Guid UserId, string AccessToken)> RegisterAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "C10 User", "en", "UTC", "US"), Json);
        reg.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (auth.User.Id, auth.AccessToken);
    }

    private static async Task<(Guid ShowId, Guid EpisodeId, Guid ReleaseId)> SeedShowWithReleaseAsync(
        EpisodeAlertApiFactory factory,
        string title,
        DateTimeOffset scheduledAtUtc,
        ReleaseStatus status,
        DateTimeOffset now,
        bool includePastAiredEpisode = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var show = new Show
        {
            Title = title,
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        if (includePastAiredEpisode)
        {
            var pastEp = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Past Ep" };
            var pastRel = EpisodeRelease.Create(pastEp.Id, "US", now.AddHours(-4), true, ProviderKind.Tvmaze, Confidence.High, now);
            pastRel.ForceStatus(ReleaseStatus.AiredConfirmed);
            pastEp.Releases.Add(pastRel);
            show.Episodes.Add(pastEp);
        }

        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Target Ep" };
        var rel = EpisodeRelease.Create(ep.Id, "US", scheduledAtUtc, true, ProviderKind.Tvmaze, Confidence.High, now);
        rel.ForceStatus(status);
        ep.Releases.Add(rel);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        db.Shows.Add(show);
        await db.SaveChangesAsync();
        return (show.Id, ep.Id, rel.Id);
    }

    private sealed class RacingDbContext(AppDbContext inner, Func<Task> beforeSave) : IAppDbContext
    {
        public DbSet<UserPreferences> UserPreferences => inner.UserPreferences;
        public DbSet<UserRegion> UserRegions => inner.UserRegions;
        public DbSet<Show> Shows => inner.Shows;
        public DbSet<ShowExternalId> ShowExternalIds => inner.ShowExternalIds;
        public DbSet<Season> Seasons => inner.Seasons;
        public DbSet<Episode> Episodes => inner.Episodes;
        public DbSet<EpisodeSourceObservation> EpisodeSourceObservations => inner.EpisodeSourceObservations;
        public DbSet<EpisodeRelease> EpisodeReleases => inner.EpisodeReleases;
        public DbSet<StreamingPlatform> StreamingPlatforms => inner.StreamingPlatforms;
        public DbSet<PlatformAvailability> PlatformAvailability => inner.PlatformAvailability;
        public DbSet<UserShow> UserShows => inner.UserShows;
        public DbSet<UserEpisodeProgress> UserEpisodeProgress => inner.UserEpisodeProgress;
        public DbSet<NotificationPreferences> NotificationPreferences => inner.NotificationPreferences;
        public DbSet<ReminderRule> ReminderRules => inner.ReminderRules;
        public DbSet<NotificationDevice> NotificationDevices => inner.NotificationDevices;
        public DbSet<ScheduledNotification> ScheduledNotifications => inner.ScheduledNotifications;
        public DbSet<NotificationOutboxMessage> NotificationOutbox => inner.NotificationOutbox;
        public DbSet<NotificationHistoryEntry> NotificationHistory => inner.NotificationHistory;
        public DbSet<RefreshToken> RefreshTokens => inner.RefreshTokens;
        public DbSet<UserCalendarFeed> UserCalendarFeeds => inner.UserCalendarFeeds;
        public DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            await beforeSave();
            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) => inner.FilterUserShowsByTitle(query, searchTerm);
    }
}
