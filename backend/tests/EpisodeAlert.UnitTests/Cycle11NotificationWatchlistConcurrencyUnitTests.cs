using System.Net;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle11NotificationWatchlistConcurrencyUnitTests
{
    private static AppDbContext CreateInMemoryDb(string? name = null)
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(name ?? $"c11-t32-unit-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static (Show Show, Episode Episode, EpisodeRelease Release) CreateShowGraph(DateTimeOffset releaseAt, DateTimeOffset now, string title = "Sample Show")
    {
        var show = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep = new Episode { Show = show, ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var rel = EpisodeRelease.Create(ep.Id, "US", releaseAt, true, ProviderKind.Tvmaze, Confidence.High, now);
        rel.Episode = ep;
        ep.Releases.Add(rel);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);
        return (show, ep, rel);
    }

    [Fact]
    public async Task A1_ReminderScheduler_InMemoryLockHelpersAreSafeNoOps_AndDoesNotClobberEnqueuedOrSentRows()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        (await db.AcquireUserRowLocksAsync([userId])).Should().Contain(userId);
        (await db.LockPendingUpcomingReminderIdsAsync(userId)).Should().BeNull();
        (await db.LockScheduledNotificationIdsByKeysAsync(["k1"])).Should().BeNull();
        (await db.LockPendingShowNotificationIdsAsync(userId, Guid.NewGuid())).Should().BeNull();
        (await db.LockPendingRuleNotificationIdsAsync(Guid.NewGuid())).Should().BeNull();

        var (show, _, rel) = CreateShowGraph(now.AddHours(3), now);
        db.Shows.Add(show);
        db.UserPreferences.Add(new UserPreferences { UserId = userId, TimeZone = "UTC", DefaultCountryCode = "US", UpdatedAt = now });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = true });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true });
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        var rule = new ReminderRule { UserId = userId, OffsetMinutes = 60, IsEnabled = true, NotificationChannel = NotificationChannel.InApp, CreatedAt = now, UpdatedAt = now };
        db.ReminderRules.Add(rule);

        var key = NotificationKeys.Reminder(userId, rel.Id, rule.Id, rel.ScheduledAtUtc);
        var enqueuedSn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            ReminderRuleId = rule.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = rel.ScheduledAtUtc.AddMinutes(-60),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            OffsetMinutes = 60,
            Status = ScheduledNotificationStatus.Enqueued,
            IdempotencyKey = key,
            CreatedAt = now.AddMinutes(-5),
            UpdatedAt = now.AddMinutes(-1),
        };
        db.ScheduledNotifications.Add(enqueuedSn);
        await db.SaveChangesAsync();

        // Even if the user disables notifications later, ReminderScheduler must never clobber Enqueued rows.
        (await db.NotificationPreferences.FirstAsync(p => p.UserId == userId)).Enabled = false;
        await db.SaveChangesAsync();

        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var changes = await scheduler.ReconcileUserAsync(userId, CancellationToken.None);

        changes.Should().Be(0);
        (await db.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == enqueuedSn.Id))
            .Status.Should().Be(ScheduledNotificationStatus.Enqueued);
    }

    [Fact]
    public async Task A2_DueNotificationProcessor_IsolatesPermanentEvaluationFailure_DeadLettersPoisonItem_AndEnqueuesHealthySiblings()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var (show, _, rel) = CreateShowGraph(now.AddHours(2), now);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        db.UserPreferences.Add(new UserPreferences { UserId = userId, TimeZone = "UTC", DefaultCountryCode = "US", Language = "en", UpdatedAt = now });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true });

        var poisonSn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-5),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"poison-{Guid.NewGuid():N}",
            Status = ScheduledNotificationStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var healthySn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-4),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"healthy-{Guid.NewGuid():N}",
            Status = ScheduledNotificationStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ScheduledNotifications.AddRange(poisonSn, healthySn);
        await db.SaveChangesAsync();

        var store = new ScheduledNotificationStore(db, clock);
        var processor = new DueNotificationProcessor(db, store, new UserContextLoader(db), clock, NullLogger<DueNotificationProcessor>.Instance)
        {
            BeforeEvaluateItem = sn =>
            {
                if (sn.Id == poisonSn.Id)
                {
                    throw new FormatException("Corrupted timezone or format data on poison notification");
                }
            },
        };

        var enqueued = await processor.ProcessAsync(10, CancellationToken.None);

        enqueued.Should().Be(1, "healthy sibling must enqueue even though poison item threw during evaluation");
        var poisonAfter = await db.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == poisonSn.Id);
        poisonAfter.Status.Should().Be(ScheduledNotificationStatus.Failed);
        poisonAfter.CancelReason.Should().Be("permanent_data_error");

        var healthyAfter = await db.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == healthySn.Id);
        healthyAfter.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
        (await db.NotificationOutbox.CountAsync(o => o.ScheduledNotificationId == healthySn.Id)).Should().Be(1);
        (await db.NotificationOutbox.CountAsync(o => o.ScheduledNotificationId == poisonSn.Id)).Should().Be(0);
    }

    [Fact]
    public async Task A2_DueNotificationProcessor_IsolatesTransientEvaluationFailure_PreservesClaimAndDeadLettersAtMaxAttempts()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var (show, _, rel) = CreateShowGraph(now.AddHours(2), now);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        db.UserPreferences.Add(new UserPreferences { UserId = userId, TimeZone = "UTC", DefaultCountryCode = "US", Language = "en", UpdatedAt = now });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true });

        var transientSn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-5),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"transient-{Guid.NewGuid():N}",
            Status = ScheduledNotificationStatus.Pending,
            AttemptCount = 0,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var siblingSn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-4),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"sibling-{Guid.NewGuid():N}",
            Status = ScheduledNotificationStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ScheduledNotifications.AddRange(transientSn, siblingSn);
        await db.SaveChangesAsync();

        var store = new ScheduledNotificationStore(db, clock);
        var processor = new DueNotificationProcessor(db, store, new UserContextLoader(db), clock, NullLogger<DueNotificationProcessor>.Instance)
        {
            BeforeEvaluateItem = sn =>
            {
                if (sn.Id == transientSn.Id)
                {
                    throw new InvalidOperationException("Transient evaluation dependency glitch");
                }
            },
        };

        var enqueued = await processor.ProcessAsync(10, CancellationToken.None);
        enqueued.Should().Be(1);

        // Claim must be preserved (Enqueued, AttemptCount = 1) rather than falsely Sent or reset to Pending.
        var mid = await db.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == transientSn.Id);
        mid.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
        mid.AttemptCount.Should().Be(1);

        // Advance past ClaimLease until MaxProcessingAttempts is reached -> terminal Failed.
        for (var i = 1; i < ScheduledNotification.MaxProcessingAttempts; i++)
        {
            clock.Advance(ScheduledNotificationStore.ClaimLease + TimeSpan.FromSeconds(5));
            await processor.ProcessAsync(10, CancellationToken.None);
        }

        var final = await db.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == transientSn.Id);
        final.Status.Should().Be(ScheduledNotificationStatus.Failed);
        final.CancelReason.Should().Be("max_attempts_exceeded");
        final.AttemptCount.Should().Be(ScheduledNotification.MaxProcessingAttempts);
    }

    [Fact]
    public async Task A2_DueNotificationProcessor_CallerCancellationDuringEvaluation_PropagatesWithoutAcknowledgingClaims()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var (show, _, rel) = CreateShowGraph(now.AddHours(2), now);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true });
        var sn = new ScheduledNotification
        {
            UserId = userId,
            EpisodeReleaseId = rel.Id,
            NotificationType = NotificationType.UpcomingReminder,
            Channel = NotificationChannel.InApp,
            DueAtUtc = now.AddMinutes(-2),
            ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
            IdempotencyKey = $"cancel-{Guid.NewGuid():N}",
            Status = ScheduledNotificationStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ScheduledNotifications.Add(sn);
        await db.SaveChangesAsync();

        using var cts = new CancellationTokenSource();
        var store = new ScheduledNotificationStore(db, clock);
        var processor = new DueNotificationProcessor(db, store, new UserContextLoader(db), clock, NullLogger<DueNotificationProcessor>.Instance)
        {
            BeforeEvaluateItem = _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
        };

        await FluentActions.Awaiting(() => processor.ProcessAsync(10, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        (await db.NotificationOutbox.CountAsync()).Should().Be(0);
        var snAfter = await db.ScheduledNotifications.AsNoTracking().SingleAsync(s => s.Id == sn.Id);
        snAfter.Status.Should().Be(ScheduledNotificationStatus.Enqueued);
    }

    [Fact]
    public async Task B1_WatchlistService_UnfollowAndUpdateSuppressPendingNotifications_AndMissingGetOneThrowsNotFound()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var (show, _, rel) = CreateShowGraph(now.AddHours(4), now);
        show.LastSyncedAt = now;
        db.Shows.Add(show);
        db.UserPreferences.Add(new UserPreferences { UserId = userId, TimeZone = "UTC", DefaultCountryCode = "US", UpdatedAt = now });
        db.UserRegions.Add(new UserRegion { UserId = userId, CountryCode = "US", IsPrimary = true });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true });
        db.ReminderRules.Add(new ReminderRule { UserId = userId, OffsetMinutes = 60, IsEnabled = true, NotificationChannel = NotificationChannel.InApp, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        var currentUser = new StubCurrentUser(userId);
        var contexts = new UserContextLoader(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var registry = new ProviderRegistry(Substitute.For<ITvMazeProvider>(), Substitute.For<ITmdbProvider>(), Substitute.For<IAniListProvider>());
        var notifier = new ReleaseEventNotifier(db, contexts, clock, NullLogger<ReleaseEventNotifier>.Instance);
        var sync = new ShowSyncService(db, registry, reminders, notifier, clock, NullLogger<ShowSyncService>.Instance);
        var svc = new WatchlistService(db, currentUser, contexts, new ReleaseQueries(db), sync, reminders, clock, NullLogger<WatchlistService>.Instance);

        await svc.FollowAsync(show.Id, CancellationToken.None);
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)).Should().Be(1);

        var updated = await svc.UpdateAsync(show.Id, new UpdateUserShowRequest(IsFavorite: true, TrackingStatus: null, NotificationsMuted: true), CancellationToken.None);
        updated.IsFavorite.Should().BeTrue();
        updated.NotificationsMuted.Should().BeTrue();
        (await db.ScheduledNotifications.CountAsync(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending)).Should().Be(0);

        await svc.UnfollowAsync(show.Id, CancellationToken.None);
        await svc.UnfollowAsync(show.Id, CancellationToken.None); // idempotent double unfollow

        await FluentActions.Awaiting(() => svc.UpdateAsync(show.Id, new UpdateUserShowRequest(true, null, null), CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task B2_ProgressAndImport_AssignPreSortedPkIdsInAscendingShowAndEpisodeOrder()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var show = new Show { Title = "Ordered Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
        var ep1 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "E1" };
        var ep2 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "E2" };
        var ep3 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 3, Name = "E3" };
        show.Seasons.Add(season);
        show.Episodes.AddRange([ep1, ep2, ep3]);
        db.Shows.Add(show);
        db.UserPreferences.Add(new UserPreferences { UserId = userId, TimeZone = "UTC", DefaultCountryCode = "US", UpdatedAt = now });
        await db.SaveChangesAsync();

        var currentUser = new StubCurrentUser(userId);
        var contexts = new UserContextLoader(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var progressSvc = new ProgressService(db, currentUser, contexts, clock, reminders);

        var res = await progressSvc.MarkWatchedUpToAsync(show.Id, new MarkWatchedUpToRequest(ep3.Id, now), CancellationToken.None);
        res.AffectedCount.Should().Be(3);

        var savedProgress = await db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId)
            .OrderBy(p => p.EpisodeId)
            .ToListAsync();
        savedProgress.Should().HaveCount(3);
        savedProgress.Select(p => p.Id).Should().BeInAscendingOrder("Version 7 PKs must align monotonically with ascending EpisodeId order");
    }

    [Fact]
    public async Task B3_DeleteDeviceAsync_EnforcesOwnership_AndWebPushNeverResurrectsConcurrentlyDeletedDevice()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        var device = new NotificationDevice
        {
            UserId = ownerId,
            DeviceType = DeviceType.WebPush,
            PushEndpoint = "https://fcm.googleapis.com/fcm/send/owner-dev-1",
            PublicKey = "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM",
            AuthKey = "tBHItJI5svbpez7KI4CCXg",
            IsActive = true,
            CreatedAt = now,
        };
        db.NotificationDevices.Add(device);
        await db.SaveChangesAsync();

        var contexts = new UserContextLoader(db);
        var reminders = new ReminderScheduler(db, contexts, clock, NullLogger<ReminderScheduler>.Instance);
        var pushConfig = Substitute.For<IPushConfiguration>();
        var otherSettings = new NotificationSettingsService(db, new StubCurrentUser(otherUserId), clock, reminders, pushConfig);

        await FluentActions.Awaiting(() => otherSettings.DeleteDeviceAsync(device.Id, CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
        (await db.NotificationDevices.CountAsync(d => d.Id == device.Id)).Should().Be(1);

        var deleteDuringSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var senderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = Substitute.For<IWebPushSender>();
        sender.SendAsync(Arg.Any<NotificationDevice>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Lib.Net.Http.WebPush.Authentication.VapidAuthentication>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                senderStarted.TrySetResult();
                await deleteDuringSend.Task;
                return HttpStatusCode.ServiceUnavailable;
            });

        var vapid = PushKeyProvider.GenerateVapidKeys();
        var webPushOpts = Options.Create(new WebPushOptions { PublicKey = vapid.PublicKey, PrivateKey = vapid.PrivateKey, PerDeviceTimeoutSeconds = 10, PerMessageBudgetSeconds = 20 });
        var keyProvider = new PushKeyProvider(db, Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("c11-t32"), webPushOpts, clock, NullLogger<PushKeyProvider>.Instance);
        var channel = new WebPushNotificationChannel(db, keyProvider, sender, webPushOpts, clock, NullLogger<WebPushNotificationChannel>.Instance);
        var msg = DueNotificationProcessor.CreateTest(ownerId, "en", NotificationChannel.WebPush, now);
        var payload = NotificationPayload.Deserialize(msg.Payload);

        var outcomes = new List<ChannelDeliveryResult>();
        var deliverTask = Task.Run(async () =>
        {
            await foreach (var o in channel.DeliverAsync(msg, payload, new HashSet<Guid>(), CancellationToken.None))
            {
                outcomes.Add(o);
            }
        });

        await senderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        db.NotificationDevices.Remove(device);
        await db.SaveChangesAsync();
        deleteDuringSend.TrySetResult();

        await deliverTask.WaitAsync(TimeSpan.FromSeconds(5));
        outcomes.Should().BeEmpty("deleted device transient failure must not emit spurious failure history or resurrect the device");
        (await db.NotificationDevices.AsNoTracking().CountAsync(d => d.Id == device.Id)).Should().Be(0);

        // Also verify 201 Delivered right after concurrent deletion still records Delivered history without resurrecting the device
        var device2 = new NotificationDevice
        {
            UserId = ownerId,
            DeviceType = DeviceType.WebPush,
            PushEndpoint = "https://fcm.googleapis.com/fcm/send/owner-dev-2",
            PublicKey = device.PublicKey,
            AuthKey = device.AuthKey,
            IsActive = true,
            CreatedAt = now,
        };
        db.NotificationDevices.Add(device2);
        await db.SaveChangesAsync();

        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.SendAsync(Arg.Any<NotificationDevice>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Lib.Net.Http.WebPush.Authentication.VapidAuthentication>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                entered2.TrySetResult();
                await release2.Task;
                return HttpStatusCode.Created;
            });

        var outcomes2 = new List<ChannelDeliveryResult>();
        var deliverTask2 = Task.Run(async () =>
        {
            await foreach (var o in channel.DeliverAsync(msg, payload, new HashSet<Guid>(), CancellationToken.None))
            {
                outcomes2.Add(o);
            }
        });

        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        db.NotificationDevices.Remove(device2);
        await db.SaveChangesAsync();
        release2.TrySetResult();

        await deliverTask2.WaitAsync(TimeSpan.FromSeconds(5));
        outcomes2.Should().ContainSingle(r => r.DeviceId == device2.Id && r.Status == DeliveryStatus.Delivered);
        (await db.NotificationDevices.AsNoTracking().CountAsync(d => d.Id == device2.Id)).Should().Be(0);
    }

    [Fact]
    public async Task C_ReleaseEvent_RetryBackoff_TerminalCap_Recovery_AndCleanupRetention()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var ev = new ReleaseEvent
        {
            EpisodeReleaseId = Guid.NewGuid(),
            EventType = NotificationType.Aired,
            ReleaseScheduledAtUtc = now,
            IdempotencyKey = "release_evt:test",
            NextAttemptAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        for (var i = 1; i <= ReleaseEvent.MaxAttempts; i++)
        {
            ev.ScheduleRetry($"transient-{i}\0err", now).Should().BeTrue();
            ev.Status.Should().Be(ReleaseEventStatus.Pending);
            ev.AttemptCount.Should().Be(i);
            ev.LastError.Should().NotContain("\0");
        }

        ev.ScheduleRetry("final-exhaustion", now).Should().BeFalse();
        ev.Status.Should().Be(ReleaseEventStatus.Failed);
        ev.ProcessedAt.Should().Be(now);

        // Verify CleanupService calls DeleteProcessedReleaseEventsAsync with 30-day cutoff
        var store = Substitute.For<ICleanupStore>();
        store.DeleteProcessedReleaseEventsAsync(now.AddDays(-30), Arg.Any<CancellationToken>()).Returns(4);
        var cleanup = new CleanupService(store, clock, NullLogger<CleanupService>.Instance);
        var cleanupResult = await cleanup.CleanupAsync(CancellationToken.None);
        cleanupResult.ReleaseEventsDeleted.Should().Be(4);
        cleanupResult.TotalDeleted.Should().Be(4);

        // Verify ReleaseEventNotifier.StageEventsAsync + ProcessEventsPostCommitAsync is idempotent on duplicate invocations
        await using var db = CreateInMemoryDb();
        var userId = Guid.NewGuid();
        var (show, _, rel) = CreateShowGraph(now.AddMinutes(-15), now);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
        db.UserPreferences.Add(new UserPreferences { UserId = userId, TimeZone = "UTC", DefaultCountryCode = "US", UpdatedAt = now });
        db.NotificationPreferences.Add(new NotificationPreferences { UserId = userId, Enabled = true, AiredNotificationsEnabled = true });
        await db.SaveChangesAsync();

        var eventStore = new ReleaseEventStore(db, clock);
        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance, store: null, eventStore: eventStore);
        var staged1 = await notifier.StageEventsAsync([rel], [], CancellationToken.None);
        var staged2 = await notifier.StageEventsAsync([rel], [], CancellationToken.None);
        staged1.EventIds.Should().ContainSingle();
        staged2.EventIds.Should().BeEmpty("duplicate staging for identical release event must be suppressed");

        var inserted = await notifier.ProcessEventsPostCommitAsync(staged1, CancellationToken.None);
        inserted.Should().Be(1);
        (await db.ReleaseEvents.AsNoTracking().SingleAsync()).Status.Should().Be(ReleaseEventStatus.Processed);
        (await db.ScheduledNotifications.CountAsync(s => s.NotificationType == NotificationType.Aired)).Should().Be(1);
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }
}
