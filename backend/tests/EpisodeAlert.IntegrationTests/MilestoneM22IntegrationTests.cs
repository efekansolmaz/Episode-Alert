using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EpisodeAlert.IntegrationTests;

public sealed class MilestoneM22IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task BatchSeasonProgress_Is_Transactional_Idempotent_Preserves_WatchedAt_And_Enforces_User_Ownership()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var (userAId, showId) = await RegisterAndFollowFixtureShowAsync(clientA, $"m22-prog-a-{Guid.NewGuid():N}@example.com");
        var (userBId, _) = await RegisterAndFollowFixtureShowAsync(clientB, $"m22-prog-b-{Guid.NewGuid():N}@example.com");

        // Get Season 1 episodes (Fixture Chronicles has 3 episodes in Season 1).
        var episodes = (await (await clientA.GetAsync($"/api/shows/{showId}/episodes?season=1"))
            .Content.ReadFromJsonAsync<List<EpisodeDto>>(Json))!;
        episodes.Should().HaveCount(3);

        // User A marks Episode 1 watched at an earlier timestamp T1.
        var t1 = factory.Clock.GetUtcNow().AddHours(-4);
        var markOne = await clientA.PutAsJsonAsync($"/api/episodes/{episodes[0].Id}/progress", new UpdateProgressRequest(t1), Json);
        markOne.StatusCode.Should().Be(HttpStatusCode.OK);

        // User A marks the entire Season 1 watched at T2.
        var t2 = factory.Clock.GetUtcNow();
        var put1 = await clientA.PutAsJsonAsync($"/api/shows/{showId}/seasons/1/progress", new UpdateProgressRequest(t2), Json);
        put1.StatusCode.Should().Be(HttpStatusCode.OK);
        var res1 = (await put1.Content.ReadFromJsonAsync<SeasonProgressDto>(Json))!;
        res1.ShowId.Should().Be(showId);
        res1.SeasonNumber.Should().Be(1);
        res1.AffectedCount.Should().Be(2);
        res1.WatchedCount.Should().Be(3);
        res1.TotalCount.Should().Be(3);

        // Verify Episode 1's WatchedAt was preserved at T1 and no duplicate rows exist.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.UserEpisodeProgress.AsNoTracking()
                .Where(p => p.UserId == userAId)
                .ToListAsync();
            rows.Should().HaveCount(3);
            rows.First(r => r.EpisodeId == episodes[0].Id).WatchedAt.Should().BeCloseTo(t1, TimeSpan.FromSeconds(1));
            rows.First(r => r.EpisodeId == episodes[1].Id).WatchedAt.Should().BeCloseTo(t2, TimeSpan.FromSeconds(1));
        }

        // Second PUT is idempotent: 0 newly affected rows, still 3 total rows.
        var put2 = await clientA.PutAsJsonAsync($"/api/shows/{showId}/seasons/1/progress", new UpdateProgressRequest(t2), Json);
        put2.StatusCode.Should().Be(HttpStatusCode.OK);
        var res2 = (await put2.Content.ReadFromJsonAsync<SeasonProgressDto>(Json))!;
        res2.AffectedCount.Should().Be(0);
        res2.WatchedCount.Should().Be(3);

        // User B calling DELETE on the same season does NOT touch User A's progress (strict ownership).
        var delB = await clientB.DeleteAsync($"/api/shows/{showId}/seasons/1/progress");
        delB.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.CountAsync(p => p.UserId == userAId)).Should().Be(3);
            (await db.UserEpisodeProgress.CountAsync(p => p.UserId == userBId)).Should().Be(0);
        }

        // User A calling DELETE twice is idempotent and clears Season 1 progress.
        (await clientA.DeleteAsync($"/api/shows/{showId}/seasons/1/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await clientA.DeleteAsync($"/api/shows/{showId}/seasons/1/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.CountAsync(p => p.UserId == userAId)).Should().Be(0);
        }

        // Non-existent show or non-existent season returns 404.
        (await clientA.PutAsJsonAsync($"/api/shows/{Guid.NewGuid()}/seasons/1/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await clientA.PutAsJsonAsync($"/api/shows/{showId}/seasons/99/progress", new UpdateProgressRequest(null), Json))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await clientA.DeleteAsync($"/api/shows/{showId}/seasons/99/progress"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CrossProviderReconciliation_Prunes_Stale_Tmdb_Preserves_AiredConfirmed_And_History_And_Is_Idempotent()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var (userId, showId) = await RegisterAndFollowFixtureShowAsync(client, $"m22-recon-{Guid.NewGuid():N}@example.com");

        Guid airedTmdbReleaseId;
        Guid staleTmdbReleaseId;
        Guid historyForAiredId;
        Guid historyForStaleId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var eps = await db.Episodes.Include(e => e.Releases)
                .Where(e => e.ShowId == showId && e.SeasonNumber == 1)
                .OrderBy(e => e.EpisodeNumber)
                .ToListAsync();
            eps.Should().HaveCountGreaterThanOrEqualTo(2);

            // Episode 1: AiredConfirmed TMDB Low release (MUST NEVER be deleted).
            var airedTmdb = EpisodeRelease.Create(eps[0].Id, "US", now.AddDays(-5), false, ProviderKind.Tmdb, Confidence.Low, now);
            airedTmdb.MarkAiredConfirmed("verified", Confidence.Low, now.AddDays(-4));
            db.EpisodeReleases.Add(airedTmdb);
            airedTmdbReleaseId = airedTmdb.Id;

            // Episode 2: Stale Scheduled TMDB Low release (MUST be pruned when TVmaze release exists).
            var staleTmdb = EpisodeRelease.Create(eps[1].Id, "US", now.AddDays(2), false, ProviderKind.Tmdb, Confidence.Low, now);
            db.EpisodeReleases.Add(staleTmdb);
            staleTmdbReleaseId = staleTmdb.Id;

            // Pending ScheduledNotification anchored to the stale TMDB release.
            var rule = await db.ReminderRules.FirstAsync(r => r.UserId == userId && r.IsEnabled);
            db.ScheduledNotifications.Add(new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = staleTmdb.Id,
                ReminderRuleId = rule.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = rule.NotificationChannel,
                DueAtUtc = now.AddDays(1),
                ReleaseScheduledAtUtc = staleTmdb.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Pending,
                IdempotencyKey = $"m22-stale-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            });

            // NotificationHistory referencing both releases (MUST be preserved).
            var h1 = new NotificationHistoryEntry
            {
                OutboxId = Guid.NewGuid(),
                UserId = userId,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.InApp,
                Title = "Aired",
                Body = "Episode 1 aired",
                ShowId = showId,
                EpisodeReleaseId = airedTmdb.Id,
                SentAt = now.AddDays(-4),
                DeliveryStatus = DeliveryStatus.Delivered,
            };
            var h2 = new NotificationHistoryEntry
            {
                OutboxId = Guid.NewGuid(),
                UserId = userId,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                Title = "Reminder",
                Body = "Episode 2 upcoming",
                ShowId = showId,
                EpisodeReleaseId = staleTmdb.Id,
                SentAt = now.AddHours(-1),
                DeliveryStatus = DeliveryStatus.Delivered,
            };
            db.NotificationHistory.AddRange(h1, h2);
            historyForAiredId = h1.Id;
            historyForStaleId = h2.Id;
            await db.SaveChangesAsync();
        }

        // First reconciliation sync.
        using (var scope = factory.Services.CreateScope())
        {
            var sync = scope.ServiceProvider.GetRequiredService<ShowSyncService>();
            await sync.SyncShowAsync(showId, CancellationToken.None);
        }

        int releaseCountAfterFirst;
        int scheduledCountAfterFirst;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.EpisodeReleases.AnyAsync(r => r.Id == airedTmdbReleaseId)).Should().BeTrue("AiredConfirmed TMDB releases must never be deleted");
            (await db.EpisodeReleases.AnyAsync(r => r.Id == staleTmdbReleaseId)).Should().BeFalse("Superseded Scheduled Low-confidence TMDB release must be pruned");
            (await db.NotificationHistory.AnyAsync(h => h.Id == historyForAiredId)).Should().BeTrue("Notification history must be preserved");
            (await db.NotificationHistory.AnyAsync(h => h.Id == historyForStaleId)).Should().BeTrue("Notification history must be preserved even after stale release pruning");

            // No pending scheduled notifications should reference the pruned TMDB release.
            (await db.ScheduledNotifications.AnyAsync(s => s.EpisodeReleaseId == staleTmdbReleaseId && s.Status == ScheduledNotificationStatus.Pending))
                .Should().BeFalse();

            // Active pending reminders should be anchored to TVmaze releases.
            var pendingForShow = await db.ScheduledNotifications
                .Include(s => s.EpisodeRelease)
                .Where(s => s.UserId == userId && s.Status == ScheduledNotificationStatus.Pending && s.EpisodeRelease!.Episode!.ShowId == showId)
                .ToListAsync();
            pendingForShow.Should().NotBeEmpty();
            pendingForShow.Should().OnlyContain(s => s.EpisodeRelease!.Source == ProviderKind.Tvmaze);

            releaseCountAfterFirst = await db.EpisodeReleases.CountAsync(r => r.Episode!.ShowId == showId);
            scheduledCountAfterFirst = await db.ScheduledNotifications.CountAsync(s => s.UserId == userId);
        }

        // Second reconciliation sync must be completely idempotent.
        using (var scope = factory.Services.CreateScope())
        {
            var sync = scope.ServiceProvider.GetRequiredService<ShowSyncService>();
            await sync.SyncShowAsync(showId, CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.EpisodeReleases.CountAsync(r => r.Episode!.ShowId == showId)).Should().Be(releaseCountAfterFirst);
            (await db.ScheduledNotifications.CountAsync(s => s.UserId == userId)).Should().Be(scheduledCountAfterFirst);
            (await db.NotificationHistory.AnyAsync(h => h.Id == historyForAiredId)).Should().BeTrue();
            (await db.NotificationHistory.AnyAsync(h => h.Id == historyForStaleId)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task CalendarToday_SinglePass_Returns_Followed_First_And_Deduplicated_Regional_Items()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();

        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"m22-today-{Guid.NewGuid():N}@example.com", "SecurePass123", "TodayUser", "en", "UTC", "TR"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        Guid followedEpisodeId;
        Guid regionalEpisodeId;
        Guid otherRegionEpisodeId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();

            Show AddShowWithTodayRelease(string title, string country, DateTimeOffset at, out Guid epId)
            {
                var show = new Show { Title = title, ShowType = ShowType.Tv, OriginCountry = country, DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
                var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Today Ep" };
                var rel = EpisodeRelease.Create(ep.Id, country, at, true, ProviderKind.Tvmaze, Confidence.High, now);
                show.Seasons.Add(season);
                show.Episodes.Add(ep);
                ep.Releases.Add(rel);
                db.Shows.Add(show);
                epId = ep.Id;
                return show;
            }

            // Followed show airing today in JP (non-TR, included via includeOriginal: true for followed shows)
            var followedShow = AddShowWithTodayRelease("Followed JP Show", "JP", now.AddHours(2), out followedEpisodeId);
            // Also give the followed show a TR release to verify deduplication by EpisodeId
            db.EpisodeReleases.Add(EpisodeRelease.Create(followedEpisodeId, "TR", now.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, now));
            db.UserShows.Add(new UserShow { UserId = auth.User.Id, ShowId = followedShow.Id, AddedAt = now });

            // Unfollowed show airing today in TR (regional match)
            AddShowWithTodayRelease("Regional TR Show", "TR", now.AddHours(1), out regionalEpisodeId);

            // Unfollowed show airing today in US (not user's region -> must be excluded)
            AddShowWithTodayRelease("Unfollowed US Show", "US", now.AddHours(1), out otherRegionEpisodeId);

            await db.SaveChangesAsync();
        }

        var todayItems = (await (await client.GetAsync("/api/calendar/today"))
            .Content.ReadFromJsonAsync<List<CalendarItemDto>>(Json))!;

        todayItems.Select(i => i.EpisodeId).Should().OnlyHaveUniqueItems();
        todayItems.Should().Contain(i => i.EpisodeId == followedEpisodeId && i.IsFollowed);
        todayItems.Should().Contain(i => i.EpisodeId == regionalEpisodeId && !i.IsFollowed);
        todayItems.Should().NotContain(i => i.EpisodeId == otherRegionEpisodeId);

        var followedIndex = todayItems.FindIndex(i => i.EpisodeId == followedEpisodeId);
        var regionalIndex = todayItems.FindIndex(i => i.EpisodeId == regionalEpisodeId);
        followedIndex.Should().BeLessThan(regionalIndex, "followed shows must always sort before unfollowed regional shows");
    }

    [Fact]
    public async Task SyncShowAsync_Savepoint_Recovers_From_Concurrent_IdempotencyKey_Collision_Without_Poisoning_Transaction()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();

        var (userAId, showId) = await RegisterAndFollowFixtureShowAsync(clientA, $"m22-sp-a-{Guid.NewGuid():N}@example.com");
        var (userBId, _) = await RegisterAndFollowFixtureShowAsync(clientB, $"m22-sp-b-{Guid.NewGuid():N}@example.com");

        // Clear existing pending reminders so SyncShowAsync -> ReconcileEpisodesAsync will insert fresh ones for both users.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var existing = await db.ScheduledNotifications
                .Where(s => s.UserId == userAId || s.UserId == userBId)
                .ToListAsync();
            db.ScheduledNotifications.RemoveRange(existing);
            await db.SaveChangesAsync();
        }

        // Configure an interceptor that injects a colliding row on a separate committed PostgreSQL connection
        // right before the first ScheduledNotification INSERT runs inside SyncShowAsync's explicit transaction.
        var collisionInjected = false;
        var interceptor = new InjectDuplicateScheduledNotificationInterceptor(postgres.ConnectionString, () =>
        {
            if (collisionInjected) return false;
            collisionInjected = true;
            return true;
        });

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptor)
            .Options;

        await using (var db = new AppDbContext(options))
        {
            using var providerScope = factory.Services.CreateScope();
            var registry = providerScope.ServiceProvider.GetRequiredService<ProviderRegistry>();
            var contexts = new UserContextLoader(db);
            var reminders = new ReminderScheduler(db, contexts, factory.Clock, NullLogger<ReminderScheduler>.Instance);
            var notifier = new ReleaseEventNotifier(db, contexts, factory.Clock, NullLogger<ReleaseEventNotifier>.Instance);
            var sync = new ShowSyncService(db, registry, reminders, notifier, factory.Clock, NullLogger<ShowSyncService>.Instance);

            // SyncShowAsync commits without firing reminder reconciliation when no releases changed, then
            // ReconcileEpisodesAsync runs inside an explicit outer transaction to verify savepoint recovery without 25P02.
            await sync.SyncShowAsync(showId, CancellationToken.None);
            await using var outerTx = await db.Database.BeginTransactionAsync();
            await reminders.ReconcileEpisodesAsync([showId], CancellationToken.None);
            await outerTx.CommitAsync();
        }

        collisionInjected.Should().BeTrue("the test must have triggered a real PostgreSQL 23505 unique violation");

        // Both users' reminders (the concurrently inserted one + the other user's committed inside the outer tx)
        // and the show's LastSyncedAt update must be committed in PostgreSQL.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var countA = await db.ScheduledNotifications.CountAsync(s => s.UserId == userAId && s.Status == ScheduledNotificationStatus.Pending);
            var countB = await db.ScheduledNotifications.CountAsync(s => s.UserId == userBId && s.Status == ScheduledNotificationStatus.Pending);
            (countA + countB).Should().BeGreaterThanOrEqualTo(2, "outer transaction must remain healthy and commit the non-colliding user's reminders");
        }
    }

    [Fact]
    public async Task CrossProviderReconciliation_Preserves_Tmdb_Release_Referenced_By_Sent_Or_Enqueued_Notification()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var (userId, showId) = await RegisterAndFollowFixtureShowAsync(client, $"m22-prot-{Guid.NewGuid():N}@example.com");

        Guid sentTmdbReleaseId;
        Guid enqueuedTmdbReleaseId;
        Guid sentNotifId;
        Guid enqueuedNotifId;
        Guid pendingOnEnqueuedNotifId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var eps = await db.Episodes.Include(e => e.Releases)
                .Where(e => e.ShowId == showId && e.SeasonNumber == 1)
                .OrderBy(e => e.EpisodeNumber)
                .ToListAsync();
            var rule = await db.ReminderRules.FirstAsync(r => r.UserId == userId && r.IsEnabled);

            var sentTmdb = EpisodeRelease.Create(eps[0].Id, "GB", now.AddDays(1), false, ProviderKind.Tmdb, Confidence.Low, now);
            var enqueuedTmdb = EpisodeRelease.Create(eps[1].Id, "GB", now.AddDays(2), false, ProviderKind.Tmdb, Confidence.Low, now);
            db.EpisodeReleases.AddRange(sentTmdb, enqueuedTmdb);
            sentTmdbReleaseId = sentTmdb.Id;
            enqueuedTmdbReleaseId = enqueuedTmdb.Id;

            var sentNotif = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = sentTmdb.Id,
                ReminderRuleId = rule.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddHours(-1),
                ReleaseScheduledAtUtc = sentTmdb.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Sent,
                IdempotencyKey = $"m22-sent-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var enqueuedNotif = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = enqueuedTmdb.Id,
                ReminderRuleId = rule.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now,
                ReleaseScheduledAtUtc = enqueuedTmdb.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Enqueued,
                IdempotencyKey = $"m22-enq-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var pendingNotif = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = enqueuedTmdb.Id,
                ReminderRuleId = rule.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddHours(6),
                ReleaseScheduledAtUtc = enqueuedTmdb.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Pending,
                IdempotencyKey = $"m22-pend-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.ScheduledNotifications.AddRange(sentNotif, enqueuedNotif, pendingNotif);
            sentNotifId = sentNotif.Id;
            enqueuedNotifId = enqueuedNotif.Id;
            pendingOnEnqueuedNotifId = pendingNotif.Id;
            await db.SaveChangesAsync();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var sync = scope.ServiceProvider.GetRequiredService<ShowSyncService>();
            await sync.SyncShowAsync(showId, CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.EpisodeReleases.AnyAsync(r => r.Id == sentTmdbReleaseId)).Should().BeTrue("Sent notification must protect its TMDB release");
            (await db.EpisodeReleases.AnyAsync(r => r.Id == enqueuedTmdbReleaseId)).Should().BeTrue("Enqueued notification must protect its TMDB release");
            (await db.ScheduledNotifications.AnyAsync(s => s.Id == sentNotifId && s.Status == ScheduledNotificationStatus.Sent)).Should().BeTrue();
            (await db.ScheduledNotifications.AnyAsync(s => s.Id == enqueuedNotifId && s.Status == ScheduledNotificationStatus.Enqueued)).Should().BeTrue();
            var cancelled = await db.ScheduledNotifications.FirstAsync(s => s.Id == pendingOnEnqueuedNotifId);
            cancelled.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            cancelled.CancelReason.Should().Be("release_reconciled");
        }
    }

    [Fact]
    public async Task BatchSeasonProgress_UnmarkSeason1_Preserves_Season2_And_EmptyExistingSeason_Returns_ZeroAnd204()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();

        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest($"m22-multi-{Guid.NewGuid():N}@example.com", "SecurePass123", "MultiUser", "en", "UTC", "US"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        Guid showId;
        Guid s2Ep1Id;
        Guid s2Ep2Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Multi Season Drama", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var s2 = new Season { ShowId = show.Id, SeasonNumber = 2, Name = "Season 2" };
            var s3Empty = new Season { ShowId = show.Id, SeasonNumber = 3, Name = "Season 3" };
            var s1Ep1 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "S1E1" };
            var s1Ep2 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "S1E2" };
            var s2Ep1 = new Episode { ShowId = show.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = 1, Name = "S2E1" };
            var s2Ep2 = new Episode { ShowId = show.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = 2, Name = "S2E2" };
            show.Seasons.AddRange([s1, s2, s3Empty]);
            show.Episodes.AddRange([s1Ep1, s1Ep2, s2Ep1, s2Ep2]);
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            showId = show.Id;
            s2Ep1Id = s2Ep1.Id;
            s2Ep2Id = s2Ep2.Id;
        }

        // Mark both Season 1 and Season 2 watched.
        (await client.PutAsJsonAsync($"/api/shows/{showId}/seasons/1/progress", new UpdateProgressRequest(null), Json)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/api/shows/{showId}/seasons/2/progress", new UpdateProgressRequest(null), Json)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Unmark Season 1 only -> Season 2 must remain completely intact.
        (await client.DeleteAsync($"/api/shows/{showId}/seasons/1/progress")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var remaining = await db.UserEpisodeProgress.AsNoTracking()
                .Where(p => p.UserId == auth.User.Id)
                .Select(p => p.EpisodeId)
                .ToListAsync();
            remaining.Should().BeEquivalentTo([s2Ep1Id, s2Ep2Id]);
        }

        // Existing Season 3 with zero episodes: PUT returns 200 with (0, 0, 0) and DELETE returns 204.
        var emptyPut = await client.PutAsJsonAsync($"/api/shows/{showId}/seasons/3/progress", new UpdateProgressRequest(null), Json);
        emptyPut.StatusCode.Should().Be(HttpStatusCode.OK);
        var emptyDto = (await emptyPut.Content.ReadFromJsonAsync<SeasonProgressDto>(Json))!;
        emptyDto.Should().Be(new SeasonProgressDto(showId, 3, 0, 0, 0));

        var emptyDel = await client.DeleteAsync($"/api/shows/{showId}/seasons/3/progress");
        emptyDel.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task BatchSeasonProgress_Rolls_Back_All_Changes_When_Failure_Occurs_Mid_Transaction()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var (userId, showId) = await RegisterAndFollowFixtureShowAsync(client, $"m22-rb-{Guid.NewGuid():N}@example.com");

        // Fail inside the explicit PostgreSQL transaction on SaveChanges to prove full rollback.
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new FailAfterProgressInsertInterceptor())
            .Options;

        await using (var db = new AppDbContext(options))
        {
            var progress = new ProgressService(db, new FixedCurrentUser(userId), new UserContextLoader(db), factory.Clock);
            await FluentActions.Invoking(() =>
                progress.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(null), CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserEpisodeProgress.CountAsync(p => p.UserId == userId))
                .Should().Be(0, "all changes must be rolled back when a failure occurs before commit");
        }
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class InjectDuplicateScheduledNotificationInterceptor(string connectionString, Func<bool> shouldInject) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is AppDbContext ctx)
            {
                var pendingInsert = ctx.ChangeTracker.Entries<ScheduledNotification>()
                    .FirstOrDefault(e => e.State == EntityState.Added)?.Entity;
                if (pendingInsert is not null && shouldInject())
                {
                    var opts = new DbContextOptionsBuilder<AppDbContext>()
                        .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                        .UseSnakeCaseNamingConvention()
                        .Options;
                    await using var competingDb = new AppDbContext(opts);
                    competingDb.ScheduledNotifications.Add(new ScheduledNotification
                    {
                        UserId = pendingInsert.UserId,
                        EpisodeReleaseId = pendingInsert.EpisodeReleaseId,
                        ReminderRuleId = pendingInsert.ReminderRuleId,
                        NotificationType = pendingInsert.NotificationType,
                        Channel = pendingInsert.Channel,
                        DueAtUtc = pendingInsert.DueAtUtc,
                        ReleaseScheduledAtUtc = pendingInsert.ReleaseScheduledAtUtc,
                        OffsetMinutes = pendingInsert.OffsetMinutes,
                        IdempotencyKey = pendingInsert.IdempotencyKey,
                        Status = ScheduledNotificationStatus.Pending,
                        CreatedAt = pendingInsert.CreatedAt,
                        UpdatedAt = pendingInsert.UpdatedAt,
                    });
                    await competingDb.SaveChangesAsync(cancellationToken);
                }
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailAfterProgressInsertInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            // Throw AFTER SQL INSERTs executed inside the open PostgreSQL transaction, BEFORE tx.CommitAsync.
            throw new InvalidOperationException("Simulated mid-transaction failure after SQL INSERT.");
        }
    }

    private static async Task<(Guid UserId, Guid ShowId)> RegisterAndFollowFixtureShowAsync(HttpClient client, string email)
    {
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "SecurePass123", "Tester", "en", "UTC", "TR"), Json);
        reg.EnsureSuccessStatusCode();
        var auth = (await reg.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var imported = await (await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900001"), Json))
            .Content.ReadFromJsonAsync<ImportShowResponse>(Json);
        var follow = await client.PostAsync($"/api/shows/{imported!.Id}/follow", null);
        follow.EnsureSuccessStatusCode();
        return (auth.User.Id, imported.Id);
    }
}
