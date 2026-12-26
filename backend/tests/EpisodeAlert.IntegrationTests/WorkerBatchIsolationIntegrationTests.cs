using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class WorkerBatchIsolationIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private sealed class PredicateSaveInterceptor : SaveChangesInterceptor
    {
        public Func<DbContextEventData, ValueTask>? BeforeSaving { get; set; }
        public Func<DbContextEventData, Exception?>? ThrowOnSave { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (BeforeSaving is not null)
            {
                await BeforeSaving(eventData);
            }

            if (ThrowOnSave?.Invoke(eventData) is { } ex)
            {
                throw ex;
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FixedOutboxStore(IReadOnlyList<Guid> ids) : IOutboxStore
    {
        public Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct) =>
            Task.FromResult(ids);
    }

    private sealed class FixedScheduledStore(IReadOnlyList<Guid> ids) : IScheduledNotificationStore
    {
        public Task<IReadOnlyList<Guid>> ClaimDueBatchAsync(int batchSize, CancellationToken ct) =>
            Task.FromResult(ids);

        public Task<int> InsertIgnoreConflictsAsync(IReadOnlyList<ScheduledNotification> notifications, CancellationToken ct) =>
            Task.FromResult(0);
    }

    [Fact]
    public async Task OutboxDispatcher_DispatchAsync_IsolatesItem1DbFailure_SoItem2DeliversOnPostgres17()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var clock = baseFactory.Clock;
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td014-outbox-{Guid.NewGuid():N}@example.com");

        Guid msg1Id, msg2Id;
        var now = clock.GetUtcNow();
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var msg1 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
            var msg2 = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now.AddSeconds(1));
            seedDb.NotificationOutbox.AddRange(msg1, msg2);
            await seedDb.SaveChangesAsync();
            msg1Id = msg1.Id;
            msg2Id = msg2.Id;
        }

        // Simulate a non-unique database failure whenever saving delivery state for msg1;
        // item 1 leaves dirty entities in its isolated scope, yet msg2 must still deliver cleanly.
        interceptor.ThrowOnSave = data =>
        {
            var ctx = data.Context;
            if (ctx is not null &&
                ctx.ChangeTracker.Entries<NotificationHistoryEntry>().Any(e => e.Entity.OutboxId == msg1Id))
            {
                return new DbUpdateException("Simulated non-unique DB failure for outbox item 1");
            }
            return null;
        };

        using (var runScope = factory.Services.CreateScope())
        {
            var db = runScope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var scopeFactory = runScope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
            var dispatcher = new OutboxDispatcher(
                db,
                new FixedOutboxStore([msg1Id, msg2Id]),
                [new InAppNotificationChannel()],
                clock,
                NullLogger<OutboxDispatcher>.Instance,
                scopeFactory: scopeFactory);

            var processed = await dispatcher.DispatchAsync(10, CancellationToken.None);
            processed.Should().Be(1);
        }

        // Verify msg2 delivered cleanly once while msg1 left zero history rows.
        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var m1 = await verifyDb.NotificationOutbox.AsNoTracking().FirstAsync(x => x.Id == msg1Id);
            var m2 = await verifyDb.NotificationOutbox.AsNoTracking().FirstAsync(x => x.Id == msg2Id);
            m1.Status.Should().Be(OutboxStatus.Pending);
            m2.Status.Should().Be(OutboxStatus.Processed);

            var histories = await verifyDb.NotificationHistory.AsNoTracking()
                .Where(h => h.UserId == userId)
                .ToListAsync();
            histories.Should().ContainSingle(h => h.OutboxId == msg2Id && h.DeliveryStatus == DeliveryStatus.Delivered);
            histories.Should().NotContain(h => h.OutboxId == msg1Id);
        }
    }

    [Fact]
    public async Task ReminderScheduler_ReconcileAllAsync_IsolatesUser1Failure_SoUser2RemindersPersistOnPostgres17()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var clock = baseFactory.Clock;
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);

        using var c1 = factory.CreateClient();
        using var c2 = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var user1Id = await RegisterAsync(c1, $"td014-rem1-{Guid.NewGuid():N}@example.com");
        var user2Id = await RegisterAsync(c2, $"td014-rem2-{Guid.NewGuid():N}@example.com");

        var now = clock.GetUtcNow();
        Guid releaseId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "TD014 Reminder Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddDays(3), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            seedDb.Shows.Add(show);
            seedDb.UserShows.AddRange(
                new UserShow { UserId = user1Id, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now },
                new UserShow { UserId = user2Id, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            // RegisterAsync already seeds default 60m InApp rule; add distinct 30m rule to verify reconciliation.
            seedDb.ReminderRules.AddRange(
                new ReminderRule { UserId = user1Id, OffsetMinutes = 30, NotificationChannel = NotificationChannel.InApp, IsEnabled = true, CreatedAt = now, UpdatedAt = now },
                new ReminderRule { UserId = user2Id, OffsetMinutes = 30, NotificationChannel = NotificationChannel.InApp, IsEnabled = true, CreatedAt = now, UpdatedAt = now });
            await seedDb.SaveChangesAsync();
            releaseId = rel.Id;
        }

        interceptor.ThrowOnSave = data =>
        {
            var ctx = data.Context;
            if (ctx is not null &&
                ctx.ChangeTracker.Entries<ScheduledNotification>().Any(e => e.Entity.UserId == user1Id))
            {
                return new DbUpdateException("Simulated non-unique failure during user 1 reminder reconciliation");
            }
            return null;
        };

        using (var runScope = factory.Services.CreateScope())
        {
            var scheduler = runScope.ServiceProvider.GetRequiredService<ReminderScheduler>();
            var changes = await scheduler.ReconcileAllAsync(CancellationToken.None);
            changes.Should().BeGreaterThanOrEqualTo(1);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var u1Count = await verifyDb.ScheduledNotifications.CountAsync(s => s.UserId == user1Id && s.EpisodeReleaseId == releaseId);
            var u2Count = await verifyDb.ScheduledNotifications.CountAsync(s => s.UserId == user2Id && s.EpisodeReleaseId == releaseId);
            u1Count.Should().Be(0);
            u2Count.Should().Be(2);
        }
    }

    [Fact]
    public async Task FollowedShowsSyncService_SyncStaleAsync_IsolatesShow1Failure_SoShow2SyncsOnPostgres17()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var clock = baseFactory.Clock;
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td014-sync-{Guid.NewGuid():N}@example.com");

        var now = clock.GetUtcNow();
        var stale1At = now.AddDays(-5);
        var stale2At = now.AddDays(-3);
        Guid show1Id, show2Id;
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show1 = new Show
            {
                Title = "Stale TV Show",
                ShowType = ShowType.Tv,
                OriginCountry = "US",
                DataOrigin = DataOrigin.Provider,
                LastSyncedAt = stale1At,
                CreatedAt = stale1At,
                UpdatedAt = stale1At,
            };
            show1.ExternalIds.Add(new ShowExternalId { ShowId = show1.Id, Provider = ProviderKind.Tvmaze, ExternalId = FixtureTvMazeProvider.FixtureShowId });

            var show2 = new Show
            {
                Title = "Stale Anime Show",
                ShowType = ShowType.Anime,
                OriginCountry = "JP",
                DataOrigin = DataOrigin.Provider,
                LastSyncedAt = stale2At,
                CreatedAt = stale2At,
                UpdatedAt = stale2At,
            };
            show2.ExternalIds.Add(new ShowExternalId { ShowId = show2.Id, Provider = ProviderKind.Anilist, ExternalId = FixtureAniListProvider.FixtureAnimeId });

            seedDb.Shows.AddRange(show1, show2);
            seedDb.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = show1.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = stale1At },
                new UserShow { UserId = userId, ShowId = show2.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = stale2At });
            await seedDb.SaveChangesAsync();
            show1Id = show1.Id;
            show2Id = show2.Id;
        }

        // Fail inside SaveChangesAsync for show1 (the older stale show processed first);
        // show2 must still sync cleanly in its own isolated scope and persist LastSyncedAt = now.
        interceptor.ThrowOnSave = data =>
        {
            var ctx = data.Context;
            if (ctx is not null &&
                ctx.ChangeTracker.Entries<Show>().Any(e => e.Entity.Id == show1Id))
            {
                return new DbUpdateException("Simulated sync failure for show 1");
            }
            return null;
        };

        using (var runScope = factory.Services.CreateScope())
        {
            var syncService = runScope.ServiceProvider.GetRequiredService<FollowedShowsSyncService>();
            var synced = await syncService.SyncStaleAsync(TimeSpan.FromHours(12), 10, CancellationToken.None);
            synced.Should().Be(1);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var s1 = await verifyDb.Shows.AsNoTracking().FirstAsync(s => s.Id == show1Id);
            var s2 = await verifyDb.Shows.AsNoTracking().FirstAsync(s => s.Id == show2Id);
            s1.LastSyncedAt.Should().Be(stale1At);
            s2.LastSyncedAt.Should().Be(now);
        }
    }

    [Fact]
    public async Task DueNotificationProcessor_UniqueConstraintConflict_FallsBackCleanlyWithoutDuplicateDeliveryOrMetrics()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var clock = baseFactory.Clock;
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td014-due-uniq-{Guid.NewGuid():N}@example.com");

        var now = clock.GetUtcNow();
        var (sn1, sn2, showId, rel1Id, _) = await SeedTwoDueNotificationsAsync(factory.Services, userId, now, "td014-uniq");

        // Inject a competing NotificationOutboxMessage for sn1 right when the batch tries to save
        // BOTH sn1 and sn2, provoking a genuine PostgreSQL 23505 unique constraint violation on batch save.
        var raceInjected = false;
        interceptor.BeforeSaving = async data =>
        {
            var ctx = data.Context;
            if (raceInjected || ctx is null)
            {
                return;
            }

            var addedOutboxes = ctx.ChangeTracker.Entries<NotificationOutboxMessage>()
                .Where(e => e.State == EntityState.Added)
                .Select(e => e.Entity)
                .ToList();
            if (addedOutboxes.Count == 2)
            {
                raceInjected = true;
                var racingOutbox = new NotificationOutboxMessage
                {
                    UserId = userId,
                    ScheduledNotificationId = null,
                    EpisodeReleaseId = rel1Id,
                    ShowId = showId,
                    NotificationType = NotificationType.UpcomingReminder,
                    Channel = NotificationChannel.InApp,
                    Payload = addedOutboxes.First(o => o.IdempotencyKey == sn1.IdempotencyKey).Payload,
                    IdempotencyKey = sn1.IdempotencyKey,
                    NextAttemptAt = now,
                    CreatedAt = now,
                };
                using var racerScope = factory.Services.CreateScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                racerDb.NotificationOutbox.Add(racingOutbox);
                await racerDb.SaveChangesAsync();
            }
        };

        using var metrics = new EpisodeAlertMetrics();
        var samples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = CreateInstanceScopedLongListener(metrics, samples);

        using (var runScope = factory.Services.CreateScope())
        {
            var db = runScope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var contexts = runScope.ServiceProvider.GetRequiredService<UserContextLoader>();
            var scopeFactory = runScope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
            var processor = new DueNotificationProcessor(
                db,
                new FixedScheduledStore([sn1.Id, sn2.Id]),
                contexts,
                clock,
                NullLogger<DueNotificationProcessor>.Instance,
                metrics,
                scopeFactory);

            // Batch save hits 23505 -> clears tracker -> isolated per-item fallback:
            // sn1 reconciles with existing outbox row (returns 0 new inserts), sn2 inserts 1 new outbox row.
            var enqueued = await processor.ProcessAsync(10, CancellationToken.None);
            enqueued.Should().Be(1);
        }

        // Metric invariant: failed batch emitted 0 metrics; per-item fallback emitted exactly 1 sample per item (2 total).
        var processedSamples = samples.Where(s => s.Name == EpisodeAlertMetrics.NotificationsProcessedName).ToList();
        processedSamples.Should().HaveCount(2);
        processedSamples.Should().OnlyContain(s => Equals(s.Tags["outcome"], "enqueued"));

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sn1Row = await verifyDb.ScheduledNotifications.AsNoTracking().FirstAsync(x => x.Id == sn1.Id);
            var sn2Row = await verifyDb.ScheduledNotifications.AsNoTracking().FirstAsync(x => x.Id == sn2.Id);
            sn1Row.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
            sn2Row.Status.Should().Be(ScheduledNotificationStatus.Enqueued);

            (await verifyDb.NotificationOutbox.CountAsync(o => o.IdempotencyKey == sn1.IdempotencyKey)).Should().Be(1);
            (await verifyDb.NotificationOutbox.CountAsync(o => o.IdempotencyKey == sn2.IdempotencyKey)).Should().Be(1);
        }

        // Dispatch both outbox messages cleanly -> exactly 1 delivery per notification, zero duplicates.
        using (var dispatchScope = factory.Services.CreateScope())
        {
            var dispatcher = dispatchScope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
            var dispatched = await dispatcher.DispatchAsync(10, CancellationToken.None);
            dispatched.Should().Be(2);
        }

        using (var finalScope = factory.Services.CreateScope())
        {
            var finalDb = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await finalDb.NotificationHistory.CountAsync(h => h.UserId == userId)).Should().Be(2);
        }
    }

    [Fact]
    public async Task DueNotificationProcessor_NonUniqueFailure_CompletesItem2OnceAndPreservesItem1LeaseRecovery()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var clock = baseFactory.Clock;
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td014-due-nonuniq-{Guid.NewGuid():N}@example.com");

        var now = clock.GetUtcNow();
        var (sn1, sn2, _, _, _) = await SeedTwoDueNotificationsAsync(factory.Services, userId, now, "td014-nonuniq");

        // Fail BOTH batch save (which contains sn1) and sn1's isolated fallback attempt with a non-unique error.
        interceptor.ThrowOnSave = data =>
        {
            var ctx = data.Context;
            if (ctx is not null &&
                ctx.ChangeTracker.Entries<ScheduledNotification>().Any(e => e.Entity.Id == sn1.Id))
            {
                return new DbUpdateException("Simulated non-unique failure for scheduled notification 1");
            }
            return null;
        };

        using var metrics = new EpisodeAlertMetrics();
        var samples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = CreateInstanceScopedLongListener(metrics, samples);

        // Claim via real ScheduledNotificationStore so status transitions to Enqueued with claim lease timestamp.
        using (var runScope = factory.Services.CreateScope())
        {
            var db = runScope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var store = runScope.ServiceProvider.GetRequiredService<IScheduledNotificationStore>();
            var contexts = runScope.ServiceProvider.GetRequiredService<UserContextLoader>();
            var scopeFactory = runScope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
            var processor = new DueNotificationProcessor(
                db,
                store,
                contexts,
                clock,
                NullLogger<DueNotificationProcessor>.Instance,
                metrics,
                scopeFactory);

            var enqueued = await processor.ProcessAsync(10, CancellationToken.None);
            enqueued.Should().Be(1);
        }

        // Only sn2 committed & recorded a metric; sn1 stayed orphaned in Enqueued with zero outbox rows.
        samples.Where(s => s.Name == EpisodeAlertMetrics.NotificationsProcessedName).Should().HaveCount(1);
        using (var midScope = factory.Services.CreateScope())
        {
            var midDb = midScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await midDb.NotificationOutbox.CountAsync(o => o.IdempotencyKey == sn1.IdempotencyKey)).Should().Be(0);
            (await midDb.NotificationOutbox.CountAsync(o => o.IdempotencyKey == sn2.IdempotencyKey)).Should().Be(1);
            var sn1Mid = await midDb.ScheduledNotifications.AsNoTracking().FirstAsync(s => s.Id == sn1.Id);
            sn1Mid.Status.Should().Be(ScheduledNotificationStatus.Enqueued);

            // Before 5-minute lease expires (+4m): sn1 must NOT be reclaimed prematurely.
            clock.Advance(TimeSpan.FromMinutes(4));
            var store = midScope.ServiceProvider.GetRequiredService<IScheduledNotificationStore>();
            (await store.ClaimDueBatchAsync(10, CancellationToken.None)).Should().BeEmpty();
        }

        // Clear transient fault, advance past 5-minute lease (+2m -> total +6m): sn1 is reclaimed and processed once.
        interceptor.ThrowOnSave = null;
        clock.Advance(TimeSpan.FromMinutes(2));

        using (var recoveryScope = factory.Services.CreateScope())
        {
            var db = recoveryScope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var store = recoveryScope.ServiceProvider.GetRequiredService<IScheduledNotificationStore>();
            var contexts = recoveryScope.ServiceProvider.GetRequiredService<UserContextLoader>();
            var scopeFactory = recoveryScope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
            var processor = new DueNotificationProcessor(
                db,
                store,
                contexts,
                clock,
                NullLogger<DueNotificationProcessor>.Instance,
                metrics,
                scopeFactory);

            var recovered = await processor.ProcessAsync(10, CancellationToken.None);
            recovered.Should().Be(1);
        }

        // Exactly 2 total metric samples (1 for sn2, 1 for recovered sn1) and 1 outbox row each.
        samples.Where(s => s.Name == EpisodeAlertMetrics.NotificationsProcessedName).Should().HaveCount(2);
        using (var finalScope = factory.Services.CreateScope())
        {
            var finalDb = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await finalDb.NotificationOutbox.CountAsync(o => o.IdempotencyKey == sn1.IdempotencyKey)).Should().Be(1);
            (await finalDb.NotificationOutbox.CountAsync(o => o.IdempotencyKey == sn2.IdempotencyKey)).Should().Be(1);
        }
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<AuthController> WithSaveInterceptor(
        EpisodeAlertApiFactory baseFactory,
        string connectionString,
        PredicateSaveInterceptor interceptor) =>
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
                {
                    options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention()
                           .AddInterceptors(interceptor);
                });
            }));

    private static async Task<(ScheduledNotification Sn1, ScheduledNotification Sn2, Guid ShowId, Guid Rel1Id, Guid Rel2Id)>
        SeedTwoDueNotificationsAsync(IServiceProvider services, Guid userId, DateTimeOffset now, string keyPrefix)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var show = new Show { Title = $"Show {keyPrefix}", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep1 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var ep2 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2" };
        var rel1 = EpisodeRelease.Create(ep1.Id, "US", now.AddHours(2), true, ProviderKind.Tvmaze, Confidence.High, now);
        var rel2 = EpisodeRelease.Create(ep2.Id, "US", now.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, now);
        ep1.Releases.Add(rel1);
        ep2.Releases.Add(rel2);
        show.Seasons.Add(season);
        show.Episodes.Add(ep1);
        show.Episodes.Add(ep2);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });

        var sn1 = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel1.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-2),
            ReleaseScheduledAtUtc = rel1.ScheduledAtUtc,
            IdempotencyKey = $"{keyPrefix}-1-{Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var sn2 = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel2.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-1),
            ReleaseScheduledAtUtc = rel2.ScheduledAtUtc,
            IdempotencyKey = $"{keyPrefix}-2-{Guid.NewGuid():N}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ScheduledNotifications.AddRange(sn1, sn2);
        await db.SaveChangesAsync();
        return (sn1, sn2, show.Id, rel1.Id, rel2.Id);
    }

    private static MeterListener CreateInstanceScopedLongListener(
        EpisodeAlertMetrics metrics,
        ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)> samples)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (inst, ml) =>
        {
            if (ReferenceEquals(inst.Meter, metrics.Meter))
            {
                ml.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            if (!ReferenceEquals(inst.Meter, metrics.Meter))
            {
                return;
            }
            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags)
            {
                dict[kv.Key] = kv.Value;
            }
            samples.Add((inst.Name, val, dict));
        });
        listener.Start();
        return listener;
    }

    private static async Task ResetTablesAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            """
            TRUNCATE TABLE
                notification_history,
                notification_outbox,
                scheduled_notifications,
                reminder_rules,
                notification_devices,
                notification_preferences,
                user_episode_progress,
                user_shows,
                user_calendar_feeds,
                user_regions,
                user_preferences,
                refresh_tokens,
                platform_availability,
                episode_source_observations,
                episode_releases,
                episodes,
                seasons,
                show_external_ids,
                shows,
                streaming_platforms,
                users
            CASCADE;
            """);
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "TD014Tester", "en", "UTC", "US"), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
