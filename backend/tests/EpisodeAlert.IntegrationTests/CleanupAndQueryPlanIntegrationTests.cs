using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Calendar;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit.Abstractions;

namespace EpisodeAlert.IntegrationTests;

public sealed class CleanupAndQueryPlanIntegrationTests(PostgresFixture postgres, ITestOutputHelper output) : IClassFixture<PostgresFixture>
{
    private const string PreviousMigrationId = "20261203122344_AddRefreshTokenSecurityStamp";

    private static readonly string[] ExpectedNewIndexes =
    [
        "ix_user_episode_progress_user_watched_at",
        "ix_scheduled_notifications_claimable_due_at",
        "ix_scheduled_notifications_pending_user_due",
        "ix_scheduled_notifications_terminal_updated_at",
        "ix_refresh_tokens_active_user_family_expires",
        "ix_refresh_tokens_revoked_at",
        "ix_platform_availability_show_country",
        "ix_platform_availability_show_last_checked",
        "ix_notification_outbox_active_next_attempt",
        "ix_notification_outbox_pending_user_show",
        "ix_notification_outbox_terminal_created_at",
        "ix_notification_history_sent_at",
        "ix_notification_history_unread_in_app",
        "ix_notification_devices_inactive_activity",
        "ix_episode_source_observations_observed_at",
        "ix_episode_releases_episode_scheduled",
        "ix_episode_releases_verifiable_order",
    ];

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for migration and EXPLAIN verification.");
    }

    private static AppDbContext CreateDbContext(string connectionString)
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(opts);
    }

    private async Task<string> CreateIsolatedDatabaseAsync()
    {
        RequireRealPostgres();
        var adminCsb = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        var dbName = $"ep_c9_{Guid.NewGuid():N}";
        await using var conn = new NpgsqlConnection(adminCsb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\";", conn);
        await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private async Task DropIsolatedDatabaseAsync(string connectionString)
    {
        NpgsqlConnection.ClearAllPools();
        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        var dbName = csb.Database;
        var adminCsb = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(adminCsb.ConnectionString);
        await conn.OpenAsync();
        await using var terminateCmd = new NpgsqlCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid();",
            conn);
        terminateCmd.Parameters.AddWithValue("db", dbName!);
        await terminateCmd.ExecuteNonQueryAsync();

        await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{dbName}\";", conn);
        await dropCmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Migration_UpAndDown_CreatesAndRevertsAll17Indexes_WithoutPendingModelChanges_OrDeviceFk()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await using var db = CreateDbContext(isolatedCs);
            await db.Database.MigrateAsync();

            db.Database.HasPendingModelChanges().Should().BeFalse();

            var indexes = await QueryIndexNamesAsync(isolatedCs);
            foreach (var indexName in ExpectedNewIndexes)
            {
                indexes.Should().Contain(indexName);
            }

            // Verify existing indexes and invariants remained untouched.
            indexes.Should().Contain("ix_notification_outbox_user_id");
            indexes.Should().Contain("ix_notification_history_user_id_sent_at");
            indexes.Should().Contain("ix_notification_history_outbox_id_channel_device_id");

            var deviceFks = await QueryForeignKeysTargetingDevicesFromHistoryAsync(isolatedCs);
            deviceFks.Should().BeEmpty("notification_history.device_id must remain FK-free");

            // Verify clean Up -> Down reversibility back to previous migration.
            var migrator = db.Database.GetInfrastructure()
                .GetRequiredService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync(PreviousMigrationId);

            var revertedIndexes = await QueryIndexNamesAsync(isolatedCs);
            foreach (var indexName in ExpectedNewIndexes)
            {
                revertedIndexes.Should().NotContain(indexName);
            }

            revertedIndexes.Should().Contain("ix_notification_outbox_user_id");
            revertedIndexes.Should().Contain("ix_notification_history_user_id_sent_at");
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task CleanupService_AndCleanupStore_OnPostgres17_RespectAllSixCutoffs_AndIsolateFailure()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICleanupStore>();
        store.Should().BeOfType<CleanupStore>();

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE notification_history, notification_outbox, scheduled_notifications, notification_devices, refresh_tokens, episode_source_observations, episode_releases, episodes, seasons, shows, users CASCADE;");

        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var user = CreateUser("cleanup-pg17");
        var show = new Show { Title = "PG17 Cleanup Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
        var season = new Season { ShowId = show.Id, SeasonNumber = 1 };
        var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
        var rel = EpisodeRelease.Create(ep.Id, "US", now, true, ProviderKind.Tvmaze, Confidence.High, now);
        ep.Releases.Add(rel);
        show.Seasons.Add(season);
        show.Episodes.Add(ep);

        db.Users.Add(user);
        db.Shows.Add(show);

        db.RefreshTokens.AddRange(
            new RefreshToken { UserId = user.Id, TokenHash = "pg-rt-exp-del", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-20), ExpiresAt = now.AddDays(-7).AddSeconds(-1) },
            new RefreshToken { UserId = user.Id, TokenHash = "pg-rt-rev-del", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-20), ExpiresAt = now.AddDays(7), RevokedAt = now.AddDays(-7).AddSeconds(-1) },
            new RefreshToken { UserId = user.Id, TokenHash = "pg-rt-rev-keep", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-2), ExpiresAt = now.AddDays(7), RevokedAt = now.AddDays(-7).AddSeconds(1) },
            new RefreshToken { UserId = user.Id, TokenHash = "pg-rt-act-keep", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-1), ExpiresAt = now.AddDays(7) });

        db.NotificationOutbox.AddRange(
            new NotificationOutboxMessage { UserId = user.Id, IdempotencyKey = "pg-ob-proc-del", Status = OutboxStatus.Processed, CreatedAt = now.AddDays(-30).AddSeconds(-1), NextAttemptAt = now },
            new NotificationOutboxMessage { UserId = user.Id, IdempotencyKey = "pg-ob-fail-del", Status = OutboxStatus.Failed, CreatedAt = now.AddDays(-30).AddSeconds(-1), NextAttemptAt = now },
            new NotificationOutboxMessage { UserId = user.Id, IdempotencyKey = "pg-ob-pend-keep", Status = OutboxStatus.Pending, CreatedAt = now.AddDays(-40), NextAttemptAt = now },
            new NotificationOutboxMessage { UserId = user.Id, IdempotencyKey = "pg-ob-fresh-keep", Status = OutboxStatus.Processed, CreatedAt = now.AddDays(-30).AddSeconds(1), NextAttemptAt = now });

        db.ScheduledNotifications.AddRange(
            new ScheduledNotification { UserId = user.Id, EpisodeReleaseId = rel.Id, IdempotencyKey = "pg-sn-sent-del", Status = ScheduledNotificationStatus.Sent, UpdatedAt = now.AddDays(-90).AddSeconds(-1), CreatedAt = now.AddDays(-91), DueAtUtc = now, ReleaseScheduledAtUtc = now },
            new ScheduledNotification { UserId = user.Id, EpisodeReleaseId = rel.Id, IdempotencyKey = "pg-sn-pend-keep", Status = ScheduledNotificationStatus.Pending, UpdatedAt = now.AddDays(-95), CreatedAt = now.AddDays(-95), DueAtUtc = now, ReleaseScheduledAtUtc = now },
            new ScheduledNotification { UserId = user.Id, EpisodeReleaseId = rel.Id, IdempotencyKey = "pg-sn-enq-keep", Status = ScheduledNotificationStatus.Enqueued, UpdatedAt = now.AddDays(-95), CreatedAt = now.AddDays(-95), DueAtUtc = now, ReleaseScheduledAtUtc = now },
            new ScheduledNotification { UserId = user.Id, EpisodeReleaseId = rel.Id, IdempotencyKey = "pg-sn-canc-keep", Status = ScheduledNotificationStatus.Cancelled, UpdatedAt = now.AddDays(-90).AddSeconds(1), CreatedAt = now.AddDays(-95), DueAtUtc = now, ReleaseScheduledAtUtc = now });

        db.EpisodeSourceObservations.AddRange(
            new EpisodeSourceObservation { EpisodeId = ep.Id, Provider = ProviderKind.Tvmaze, ObservedAt = now.AddDays(-365).AddSeconds(-1) },
            new EpisodeSourceObservation { EpisodeId = ep.Id, Provider = ProviderKind.Tvmaze, ObservedAt = now.AddDays(-365).AddSeconds(1) });

        db.NotificationDevices.AddRange(
            new NotificationDevice { UserId = user.Id, PushEndpoint = "https://pg.test/inact-used-del", IsActive = false, CreatedAt = now.AddDays(-60), LastUsedAt = now.AddDays(-30).AddSeconds(-1) },
            new NotificationDevice { UserId = user.Id, PushEndpoint = "https://pg.test/inact-null-del", IsActive = false, CreatedAt = now.AddDays(-30).AddSeconds(-1), LastUsedAt = null },
            new NotificationDevice { UserId = user.Id, PushEndpoint = "https://pg.test/inact-fresh-keep", IsActive = false, CreatedAt = now.AddDays(-60), LastUsedAt = now.AddDays(-30).AddSeconds(1) },
            new NotificationDevice { UserId = user.Id, PushEndpoint = "https://pg.test/act-old-keep", IsActive = true, CreatedAt = now.AddDays(-90), LastUsedAt = now.AddDays(-60) });

        db.NotificationHistory.AddRange(
            new NotificationHistoryEntry { UserId = user.Id, OutboxId = Guid.NewGuid(), Title = "pg-old", Body = "pg-old", SentAt = now.AddDays(-180).AddSeconds(-1), Channel = NotificationChannel.InApp, DeliveryStatus = DeliveryStatus.Delivered },
            new NotificationHistoryEntry { UserId = user.Id, OutboxId = Guid.NewGuid(), Title = "pg-new", Body = "pg-new", SentAt = now.AddDays(-180).AddSeconds(1), Channel = NotificationChannel.InApp, DeliveryStatus = DeliveryStatus.Delivered });

        await db.SaveChangesAsync();

        var svc = new CleanupService(store, new FakeTimeProvider(now), NullLogger<CleanupService>.Instance);
        var result = await svc.CleanupAsync(CancellationToken.None);

        result.RefreshTokensDeleted.Should().Be(2);
        result.OutboxMessagesDeleted.Should().Be(2);
        result.ScheduledNotificationsDeleted.Should().Be(1);
        result.SourceObservationsDeleted.Should().Be(1);
        result.InactiveDevicesDeleted.Should().Be(2);
        result.NotificationHistoryDeleted.Should().Be(1);
        result.FailedSteps.Should().BeEmpty();

        (await db.RefreshTokens.Select(x => x.TokenHash).ToListAsync()).Should().BeEquivalentTo(["pg-rt-rev-keep", "pg-rt-act-keep"]);
        (await db.NotificationOutbox.Select(x => x.IdempotencyKey).ToListAsync()).Should().BeEquivalentTo(["pg-ob-pend-keep", "pg-ob-fresh-keep"]);
        (await db.ScheduledNotifications.Select(x => x.IdempotencyKey).ToListAsync()).Should().BeEquivalentTo(["pg-sn-pend-keep", "pg-sn-enq-keep", "pg-sn-canc-keep"]);
        (await db.EpisodeSourceObservations.CountAsync()).Should().Be(1);
        (await db.NotificationDevices.Select(x => x.PushEndpoint).ToListAsync()).Should().BeEquivalentTo(["https://pg.test/inact-fresh-keep", "https://pg.test/act-old-keep"]);
        (await db.NotificationHistory.Select(x => x.Title).ToListAsync()).Should().Equal("pg-new");

        // Verify per-step failure isolation on PostgreSQL 17: re-seed one expired token + one old history row,
        // inject failure in outbox step, and verify other steps still commit deletions cleanly.
        db.RefreshTokens.Add(new RefreshToken { UserId = user.Id, TokenHash = "pg-rt-iso-del", FamilyId = Guid.NewGuid(), CreatedAt = now.AddDays(-20), ExpiresAt = now.AddDays(-7).AddSeconds(-1) });
        db.NotificationHistory.Add(new NotificationHistoryEntry { UserId = user.Id, OutboxId = Guid.NewGuid(), Title = "pg-iso-old", Body = "pg-iso-old", SentAt = now.AddDays(-180).AddSeconds(-1), Channel = NotificationChannel.InApp, DeliveryStatus = DeliveryStatus.Delivered });
        await db.SaveChangesAsync();

        var failingOutboxStore = new FailingOutboxCleanupStore(store);
        var isolatedSvc = new CleanupService(failingOutboxStore, new FakeTimeProvider(now), NullLogger<CleanupService>.Instance);
        var isolatedResult = await isolatedSvc.CleanupAsync(CancellationToken.None);

        isolatedResult.RefreshTokensDeleted.Should().Be(1);
        isolatedResult.OutboxMessagesDeleted.Should().Be(0);
        isolatedResult.NotificationHistoryDeleted.Should().Be(1);
        isolatedResult.FailedSteps.Should().Equal("notification_outbox");
    }

    [Fact]
    public async Task HotPathQueries_AndPostgres17ExplainPlans_NarrowResults_AndUseIndexes()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await using var db = CreateDbContext(isolatedCs);
            await db.Database.MigrateAsync();

            var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
            var clock = new FakeTimeProvider(now);
            var targetUser = CreateUser("plan-target");
            var noiseUser = CreateUser("plan-noise");
            var familyId = Guid.NewGuid();

            db.Users.AddRange(targetUser, noiseUser);
            db.UserPreferences.Add(new UserPreferences { UserId = targetUser.Id, DefaultCountryCode = "US", TimeZone = "UTC", UpdatedAt = now });
            db.UserPreferences.Add(new UserPreferences { UserId = noiseUser.Id, DefaultCountryCode = "GB", TimeZone = "UTC", UpdatedAt = now });

            var platform = new StreamingPlatform { Name = "StreamMax", NormalizedName = "streammax" };
            db.StreamingPlatforms.Add(platform);

            // Seed target followed show with JP original release + unfollowed US regional + unfollowed JP noise
            var followedJpShow = new Show { Title = "Target Anime", ShowType = ShowType.Anime, CreatedAt = now, UpdatedAt = now };
            var targetShowId = followedJpShow.Id;
            followedJpShow.AddExternalId(ProviderKind.Tvmaze, "ext-collision");
            var fSeason = new Season { ShowId = followedJpShow.Id, SeasonNumber = 1 };
            var fEp = new Episode { ShowId = followedJpShow.Id, SeasonId = fSeason.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var targetEpisodeId = fEp.Id;
            var fRel = EpisodeRelease.Create(fEp.Id, "JP", now.AddHours(2), true, ProviderKind.Anilist, Confidence.High, now);
            var targetReleaseId = fRel.Id;
            fEp.Releases.Add(fRel);
            followedJpShow.Seasons.Add(fSeason);
            followedJpShow.Episodes.Add(fEp);
            db.Shows.Add(followedJpShow);
            db.UserShows.Add(new UserShow { UserId = targetUser.Id, ShowId = followedJpShow.Id, AddedAt = now });
            db.PlatformAvailability.Add(new PlatformAvailability { ShowId = followedJpShow.Id, StreamingPlatformId = platform.Id, CountryCode = "US", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now });
            var multiCountries = new[] { "GB", "CA", "DE", "FR", "JP", "KR", "BR", "AU", "TR", "ES", "IT", "NL", "SE", "NO", "DK", "FI", "PL", "MX", "AR", "IN" };
            for (var cIdx = 0; cIdx < multiCountries.Length; cIdx++)
            {
                db.PlatformAvailability.Add(new PlatformAvailability
                {
                    ShowId = followedJpShow.Id,
                    StreamingPlatformId = platform.Id,
                    CountryCode = multiCountries[cIdx],
                    AvailabilityType = AvailabilityType.Flatrate,
                    LastCheckedAt = now.AddMinutes(-cIdx - 1),
                });
            }

            // Bulk seed realistic multi-thousand row dataset so natural planner statistics favor index scans.
            var bulkShows = new List<Show>(600);
            var bulkSeasons = new List<Season>(600);
            var bulkEpisodes = new List<Episode>(600);
            var bulkReleases = new List<EpisodeRelease>(2400);
            var bulkObservations = new List<EpisodeSourceObservation>(2500);
            var bulkTokens = new List<RefreshToken>(2500);
            var bulkScheduled = new List<ScheduledNotification>(2500);
            var bulkOutbox = new List<NotificationOutboxMessage>(2500);
            var bulkHistory = new List<NotificationHistoryEntry>(2500);
            var bulkProgress = new List<UserEpisodeProgress>(2500);
            var bulkDevices = new List<NotificationDevice>(2500);
            var bulkAvail = new List<PlatformAvailability>(600);
            var countries = new[] { "JP", "FR", "DE", "BR" };

            for (var i = 0; i < 600; i++)
            {
                var show = new Show { Title = $"Bulk Show {i}", ShowType = ShowType.Tv, CreatedAt = now.AddDays(-200), UpdatedAt = now };
                show.ExternalIds.Add(new ShowExternalId { ShowId = show.Id, Provider = ProviderKind.Tvmaze, ExternalId = $"bulk-{i}" });
                show.ExternalIds.Add(new ShowExternalId { ShowId = show.Id, Provider = ProviderKind.Tmdb, ExternalId = $"tmdb-{i}" });
                var season = new Season { ShowId = show.Id, SeasonNumber = 1 };
                var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };

                foreach (var c in countries)
                {
                    var rel = EpisodeRelease.Create(ep.Id, c, now.AddHours(1 + (i % 6)), true, ProviderKind.Tvmaze, Confidence.Medium, now);
                    if (i >= 10)
                    {
                        rel.MarkAiredConfirmed("Bulk aired", Confidence.High, now.AddHours(-1));
                    }
                    bulkReleases.Add(rel);
                }

                // First bulk show gets a US release too so GetTodayAsync verifies unfollowed US inclusion alongside JP exclusion.
                if (i == 0)
                {
                    bulkReleases.Add(EpisodeRelease.Create(ep.Id, "US", now.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, now));
                }

                bulkShows.Add(show);
                bulkSeasons.Add(season);
                bulkEpisodes.Add(ep);
                bulkAvail.Add(new PlatformAvailability { ShowId = show.Id, StreamingPlatformId = platform.Id, CountryCode = "DE", AvailabilityType = AvailabilityType.Flatrate, LastCheckedAt = now.AddDays(-i % 30) });
            }

            var firstEpisodeId = bulkEpisodes[0].Id;
            var firstReleaseId = bulkReleases[0].Id;
            for (var i = 0; i < 2500; i++)
            {
                bulkObservations.Add(new EpisodeSourceObservation { EpisodeId = bulkEpisodes[i % 600].Id, Provider = ProviderKind.Tvmaze, ObservedAt = i < 50 ? now.AddDays(-400) : now.AddDays(-(i % 100)) });
                bulkTokens.Add(new RefreshToken
                {
                    UserId = i == 0 ? targetUser.Id : noiseUser.Id,
                    FamilyId = i == 0 ? familyId : Guid.NewGuid(),
                    TokenHash = $"tok-{i:D5}",
                    CreatedAt = now.AddDays(-5),
                    ExpiresAt = i < 20 ? now.AddDays(-10) : now.AddDays(10),
                    RevokedAt = i % 20 == 1 ? now.AddDays(-10) : null,
                });
                bulkScheduled.Add(new ScheduledNotification
                {
                    UserId = i == 0 ? targetUser.Id : noiseUser.Id,
                    EpisodeReleaseId = firstReleaseId,
                    IdempotencyKey = $"sn-{i:D5}",
                    Status = i < 5 ? ScheduledNotificationStatus.Pending : ScheduledNotificationStatus.Sent,
                    DueAtUtc = now.AddMinutes(i - 5),
                    ReleaseScheduledAtUtc = now.AddHours(1),
                    CreatedAt = now.AddDays(-120),
                    UpdatedAt = i % 50 == 0 ? now.AddDays(-120) : now.AddDays(-10),
                });
                bulkOutbox.Add(new NotificationOutboxMessage
                {
                    UserId = i == 0 ? targetUser.Id : noiseUser.Id,
                    ShowId = targetShowId,
                    IdempotencyKey = $"ob-{i:D5}",
                    Status = i < 5 ? OutboxStatus.Pending : OutboxStatus.Processed,
                    NextAttemptAt = now.AddMinutes(i - 5),
                    CreatedAt = i < 40 ? now.AddDays(-45) : now.AddDays(-2),
                });
                bulkHistory.Add(new NotificationHistoryEntry
                {
                    UserId = i < 3 ? targetUser.Id : noiseUser.Id,
                    OutboxId = Guid.NewGuid(),
                    Title = $"Msg {i}",
                    Body = "Body",
                    Channel = NotificationChannel.InApp,
                    DeliveryStatus = DeliveryStatus.Delivered,
                    SentAt = i >= 2480 ? now.AddDays(-200) : now.AddMinutes(-i),
                    ReadAt = i < 3 ? null : now,
                });
                bulkProgress.Add(new UserEpisodeProgress
                {
                    UserId = i < 3 ? targetUser.Id : noiseUser.Id,
                    EpisodeId = bulkEpisodes[i % 600].Id == firstEpisodeId && i >= 600
                        ? targetEpisodeId
                        : bulkEpisodes[i % 600].Id,
                    IsWatched = i % 2 == 0,
                    WatchedAt = now.AddMinutes(-i),
                });
                bulkDevices.Add(new NotificationDevice
                {
                    UserId = i == 0 ? targetUser.Id : noiseUser.Id,
                    PushEndpoint = $"https://push.plan/{i:D5}",
                    IsActive = i >= 25,
                    CreatedAt = now.AddDays(-60),
                    LastUsedAt = i < 25 ? now.AddDays(-45) : now.AddDays(-1),
                });
            }

            // Ensure UserEpisodeProgress unique (UserId, EpisodeId) across all bulkProgress rows:
            var distinctProgress = bulkProgress
                .GroupBy(p => (p.UserId, p.EpisodeId))
                .Select(g => g.First())
                .ToList();

            db.Shows.AddRange(bulkShows);
            db.Seasons.AddRange(bulkSeasons);
            db.Episodes.AddRange(bulkEpisodes);
            db.EpisodeReleases.AddRange(bulkReleases);
            db.PlatformAvailability.AddRange(bulkAvail);
            db.EpisodeSourceObservations.AddRange(bulkObservations);
            db.RefreshTokens.AddRange(bulkTokens);
            db.ScheduledNotifications.AddRange(bulkScheduled);
            db.NotificationOutbox.AddRange(bulkOutbox);
            db.NotificationHistory.AddRange(bulkHistory);
            db.UserEpisodeProgress.AddRange(distinctProgress);
            db.NotificationDevices.AddRange(bulkDevices);
            await db.SaveChangesAsync();

            await db.Database.ExecuteSqlRawAsync("ANALYZE;");

            // 1. Verify narrowed application queries behave accurately against PG17.
            var tvMaze = new StubTvMazeProvider();
            var tmdb = new StubTmdbProvider([
                new ProviderShowSummary(
                    ProviderKind.Tmdb, "ext-collision", "TMDb Unlinked", null, null, null, null,
                    ShowType.Tv, "returning", null, [], "US", 50, new Dictionary<ProviderKind, string>())
            ]);
            var aniList = new StubAniListProvider();

            var catalog = new ShowCatalogService(db, new StubCurrentUser(targetUser.Id), new ProviderRegistry(tvMaze, tmdb, aniList), NullLogger<ShowCatalogService>.Instance);
            var search = await catalog.SearchAsync("collision", "tv", CancellationToken.None);
            search.Items.Should().ContainSingle();
            search.Items[0].Id.Should().BeNull();

            var calendar = new CalendarService(db, new StubCurrentUser(targetUser.Id), new UserContextLoader(db), new ReleaseQueries(db), clock);
            var todayItems = await calendar.GetTodayAsync(CancellationToken.None);
            todayItems.Select(x => x.ShowTitle).Should().BeEquivalentTo(["Target Anime", "Bulk Show 0"]);

            // 2. Verify PostgreSQL 17 cost-based planner uses indexes naturally (no enable_seqscan = off!).
            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "show_external_ids provider+external lookup",
                "EXPLAIN (FORMAT TEXT) SELECT show_id FROM show_external_ids WHERE provider = 'tmdb' AND external_id = ANY(ARRAY['tmdb-1','tmdb-2'])",
                ["ix_show_external_ids_provider_external_id"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "refresh_tokens active lookup",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM refresh_tokens WHERE user_id = '{targetUser.Id}' AND family_id = '{familyId}' AND revoked_at IS NULL AND expires_at > TIMESTAMPTZ '2026-12-07T12:00:00Z'",
                ["ix_refresh_tokens_active_user_family_expires"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "refresh_tokens cleanup",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM refresh_tokens WHERE expires_at < TIMESTAMPTZ '2026-11-30T12:00:00Z' OR (revoked_at IS NOT NULL AND revoked_at < TIMESTAMPTZ '2026-11-30T12:00:00Z')",
                ["ix_refresh_tokens_expires_at", "ix_refresh_tokens_revoked_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "scheduled_notifications due claim",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM scheduled_notifications WHERE status IN ('pending', 'enqueued') AND due_at_utc <= TIMESTAMPTZ '2026-12-07T12:00:00Z' ORDER BY due_at_utc LIMIT 100",
                ["ix_scheduled_notifications_claimable_due_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "scheduled_notifications pending user feed",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM scheduled_notifications WHERE user_id = '{targetUser.Id}' AND status = 'pending' ORDER BY due_at_utc LIMIT 50",
                ["ix_scheduled_notifications_pending_user_due"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "scheduled_notifications terminal cleanup",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM scheduled_notifications WHERE status <> 'pending' AND status <> 'enqueued' AND updated_at < TIMESTAMPTZ '2026-09-08T12:00:00Z'",
                ["ix_scheduled_notifications_terminal_updated_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "notification_outbox active claim",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM notification_outbox WHERE status IN ('pending', 'processing') AND next_attempt_at <= TIMESTAMPTZ '2026-12-07T12:00:00Z' ORDER BY next_attempt_at LIMIT 50",
                ["ix_notification_outbox_active_next_attempt"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "notification_outbox terminal cleanup",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM notification_outbox WHERE status IN ('processed', 'failed') AND created_at < TIMESTAMPTZ '2026-11-07T12:00:00Z'",
                ["ix_notification_outbox_terminal_created_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "notification_history unread in_app",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM notification_history WHERE user_id = '{targetUser.Id}' AND channel = 'in_app' AND read_at IS NULL ORDER BY sent_at DESC LIMIT 20",
                ["ix_notification_history_unread_in_app"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "notification_history retention cleanup",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM notification_history WHERE sent_at < TIMESTAMPTZ '2026-06-10T12:00:00Z'",
                ["ix_notification_history_sent_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "episode_source_observations retention cleanup",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM episode_source_observations WHERE observed_at < TIMESTAMPTZ '2025-12-07T12:00:00Z'",
                ["ix_episode_source_observations_observed_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "notification_devices inactive cleanup",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM notification_devices WHERE NOT is_active AND ((last_used_at IS NOT NULL AND last_used_at < TIMESTAMPTZ '2026-11-07T12:00:00Z') OR (last_used_at IS NULL AND created_at < TIMESTAMPTZ '2026-11-07T12:00:00Z'))",
                ["ix_notification_devices_inactive_activity"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "episode_releases verifiable order",
                "EXPLAIN (FORMAT TEXT) SELECT id FROM episode_releases WHERE status IN ('scheduled', 'delayed') AND source <> 'dev_seed' AND scheduled_at_utc <= TIMESTAMPTZ '2026-12-07T14:00:00Z' ORDER BY last_verified_at NULLS FIRST, scheduled_at_utc LIMIT 50",
                ["ix_episode_releases_verifiable_order", "ix_episode_releases_scheduled_at_utc"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "platform_availability show+country",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM platform_availability WHERE show_id = '{targetShowId}' AND country_code = 'US'",
                ["ix_platform_availability_show_country", "ix_platform_availability_show_id_streaming_platform_id_countr"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "platform_availability show+last_checked",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM platform_availability WHERE show_id = '{targetShowId}' ORDER BY last_checked_at DESC LIMIT 5",
                ["ix_platform_availability_show_last_checked"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "user_episode_progress user+watched_at",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM user_episode_progress WHERE user_id = '{targetUser.Id}' AND is_watched ORDER BY watched_at DESC LIMIT 20",
                ["ix_user_episode_progress_user_watched_at"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "notification_outbox pending user+show",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM notification_outbox WHERE user_id = '{targetUser.Id}' AND show_id = '{targetShowId}' AND status = 'pending'",
                ["ix_notification_outbox_pending_user_show"]);

            await AssertPlanUsesIndexAsync(
                isolatedCs,
                "episode_releases episode+scheduled",
                $"EXPLAIN (FORMAT TEXT) SELECT id FROM episode_releases WHERE episode_id = '{targetEpisodeId}' ORDER BY scheduled_at_utc LIMIT 10",
                ["ix_episode_releases_episode_scheduled"]);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    private async Task AssertPlanUsesIndexAsync(string connectionString, string label, string explainSql, string[] acceptedIndexes)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(explainSql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }

        var planText = string.Join(Environment.NewLine, lines);
        output.WriteLine($"=== {label} ===");
        output.WriteLine(planText);

        planText.Should().Match(
            p => p.Contains("Index Scan", StringComparison.Ordinal)
                || p.Contains("Index Only Scan", StringComparison.Ordinal)
                || p.Contains("Bitmap Index Scan", StringComparison.Ordinal),
            $"query '{label}' should use an index plan on PostgreSQL 17:\n{planText}");

        acceptedIndexes.Any(idx => planText.Contains(idx, StringComparison.Ordinal))
            .Should().BeTrue($"query '{label}' should use one of [{string.Join(", ", acceptedIndexes)}], actual plan:\n{planText}");
    }

    private static async Task<HashSet<string>> QueryIndexNamesAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT indexname FROM pg_indexes WHERE schemaname = 'public';", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            set.Add(reader.GetString(0));
        }
        return set;
    }

    private static async Task<List<string>> QueryForeignKeysTargetingDevicesFromHistoryAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        const string sql = """
            SELECT conname
            FROM pg_constraint
            WHERE conrelid = 'notification_history'::regclass
              AND confrelid = 'notification_devices'::regclass
              AND contype = 'f';
            """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var fks = new List<string>();
        while (await reader.ReadAsync())
        {
            fks.Add(reader.GetString(0));
        }
        return fks;
    }

    private static ApplicationUser CreateUser(string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@example.com";
        return new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
        };
    }

    private sealed class FailingOutboxCleanupStore(ICleanupStore inner) : ICleanupStore
    {
        public Task<int> DeleteExpiredRefreshTokensAsync(DateTimeOffset cutoff, CancellationToken ct) => inner.DeleteExpiredRefreshTokensAsync(cutoff, ct);
        public Task<int> DeleteProcessedOutboxAsync(DateTimeOffset cutoff, CancellationToken ct) => throw new InvalidOperationException("Simulated PG17 outbox failure");
        public Task<int> DeleteTerminalScheduledNotificationsAsync(DateTimeOffset cutoff, CancellationToken ct) => inner.DeleteTerminalScheduledNotificationsAsync(cutoff, ct);
        public Task<int> DeleteOldSourceObservationsAsync(DateTimeOffset cutoff, CancellationToken ct) => inner.DeleteOldSourceObservationsAsync(cutoff, ct);
        public Task<int> DeleteInactiveDevicesAsync(DateTimeOffset cutoff, CancellationToken ct) => inner.DeleteInactiveDevicesAsync(cutoff, ct);
        public Task<int> DeleteOldNotificationHistoryAsync(DateTimeOffset cutoff, CancellationToken ct) => inner.DeleteOldNotificationHistoryAsync(cutoff, ct);
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class StubTvMazeProvider : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => false;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class StubTmdbProvider(IReadOnlyList<ProviderShowSummary> searchResults) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult(searchResults);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);
    }

    private sealed class StubAniListProvider : IAniListProvider
    {
        public ProviderKind Kind => ProviderKind.Anilist;
        public bool IsConfigured => false;
        public IReadOnlyList<ProviderGenre> Genres => [];
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> BrowseAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
    }
}
