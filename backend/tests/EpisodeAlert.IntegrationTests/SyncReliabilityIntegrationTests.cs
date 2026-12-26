using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EpisodeAlert.IntegrationTests;

public sealed class SyncReliabilityIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task ImportAsync_ExistingShowMatchedViaCrossRef_PersistsNewExternalIdWithoutConcurrencyException()
    {
        var customTvMaze = new DynamicTvMazeProvider(
            detailsById: new Dictionary<string, ProviderShowDetails>
            {
                ["900777"] = new ProviderShowDetails(
                    new ProviderShowSummary(
                        ProviderKind.Tvmaze, "900777", "CrossRef Import Show", null, null, null, null,
                        ShowType.Tv, "running", new DateOnly(2026, 10, 1), ["Drama"], "US", 80,
                        new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt9007770" }),
                    null, "en", "HBO",
                    [new ProviderSeason(1, "Season 1", null, new DateOnly(2026, 10, 1))],
                    [
                        new ProviderEpisode(
                            1, 1, "Pilot", null, 50, new DateOnly(2026, 12, 1),
                            new ProviderReleaseInfo("US", new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero), true, Confidence.High, "HBO", null),
                            "tvmaze:ep:900777:1:1", false, "Running",
                            AdditionalReleases:
                            [
                                new ProviderReleaseInfo("WW", new DateTimeOffset(2026, 12, 1, 21, 0, 0, TimeSpan.Zero), true, Confidence.High, "Max", "Max"),
                            ])
                    ])
            });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory
            .WithWebHostBuilder(b => b.ConfigureServices(s =>
            {
                s.RemoveAll<ITvMazeProvider>();
                s.AddSingleton<ITvMazeProvider>(customTvMaze);
            }));

        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        await RegisterAsync(client, $"td019-import-{Guid.NewGuid():N}@example.com");

        Guid existingShowId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            var show = new Show { Title = "CrossRef Import Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tmdb, "tmdb-900777");
            show.AddExternalId(ProviderKind.Imdb, "tt9007770");
            db.Shows.Add(show);
            await db.SaveChangesAsync();
            existingShowId = show.Id;
        }

        // Before TD-019, importing tvmaze:900777 crashed with DbUpdateConcurrencyException (HTTP 500)
        // because ShowExternalId was added only to show.ExternalIds on an Unchanged Show.
        var importRes = await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900777"), Json);
        importRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var imported = (await importRes.Content.ReadFromJsonAsync<ImportShowResponse>(Json))!;
        imported.Id.Should().Be(existingShowId);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Shows.CountAsync()).Should().Be(1);
            var extIds = await db.ShowExternalIds.AsNoTracking().Where(e => e.ShowId == existingShowId).ToListAsync();
            extIds.Should().Contain(e => e.Provider == ProviderKind.Tvmaze && e.ExternalId == "900777");

            // Also verify hybrid AdditionalReleases persisted for both US and WW.
            var releases = await db.EpisodeReleases.AsNoTracking().OrderBy(r => r.CountryCode).ToListAsync();
            releases.Should().Contain(r => r.CountryCode == "US" && r.Source == ProviderKind.Tvmaze);
            releases.Should().Contain(r => r.CountryCode == "WW" && r.Source == ProviderKind.Tvmaze);
        }
    }

    [Fact]
    public async Task ImportAsync_ConcurrentUniqueViolationOnCrossRef_ReturnsWinnerWithout500()
    {
        var customTvMaze = new DynamicTvMazeProvider(
            detailsById: new Dictionary<string, ProviderShowDetails>
            {
                ["900888"] = new ProviderShowDetails(
                    new ProviderShowSummary(
                        ProviderKind.Tvmaze, "900888", "Race Import Show", null, null, null, null,
                        ShowType.Tv, "running", new DateOnly(2026, 10, 1), ["Drama"], "US", 80,
                        new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt9008880" }),
                    null, "en", "HBO", [], [])
            });

        var raced = 0;
        var interceptor = new BeforeSaveActionInterceptor(async (eventData, ct) =>
        {
            if (eventData.Context is not AppDbContext ctx) return;
            var insertingTarget = ctx.ChangeTracker.Entries<ShowExternalId>()
                .Any(e => e.State == EntityState.Added && e.Entity.Provider == ProviderKind.Tvmaze && e.Entity.ExternalId == "900888");
            if (!insertingTarget || Interlocked.Exchange(ref raced, 1) != 0) return;

            // Another transaction wins the race to insert the show + IMDb cross-ref (or tvmaze id) first.
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                .UseSnakeCaseNamingConvention()
                .Options;
            await using var winnerDb = new AppDbContext(options);
            var now = DateTimeOffset.UtcNow;
            var winner = new Show { Title = "Race Winner", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            winner.AddExternalId(ProviderKind.Tvmaze, "900888");
            winner.AddExternalId(ProviderKind.Imdb, "tt9008880");
            winnerDb.Shows.Add(winner);
            await winnerDb.SaveChangesAsync(ct);
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor, customTvMaze);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        await RegisterAsync(client, $"td019-race-{Guid.NewGuid():N}@example.com");

        var importRes = await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900888"), Json);
        importRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var imported = (await importRes.Content.ReadFromJsonAsync<ImportShowResponse>(Json))!;
        raced.Should().Be(1);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Shows.CountAsync()).Should().Be(1);
        var actualShow = await db.Shows.AsNoTracking().SingleAsync();
        imported.Id.Should().Be(actualShow.Id);
    }

    [Fact]
    public async Task AvailabilitySync_Postgres17_PreventsStarvation_DeduplicatesPlatforms_AndIsolatesFailures()
    {
        var tmdb = new DynamicTmdbProvider(
            new Dictionary<string, IReadOnlyList<ProviderAvailability>>
            {
                ["tmdb-ok-1"] =
                [
                    new ProviderAvailability("US", 337, "Disney-Plus", "https://img/d1.png", AvailabilityType.Flatrate),
                    new ProviderAvailability("US", 9999, "Disney Plus", "https://img/d2.png", AvailabilityType.Flatrate),
                    new ProviderAvailability("TR", 9999, "Disney Plus", "https://img/d2.png", AvailabilityType.Flatrate),
                ],
                ["tmdb-fail"] = [],
            },
            failingIds: ["tmdb-fail"]);

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory
            .WithWebHostBuilder(b => b.ConfigureServices(s =>
            {
                s.RemoveAll<ITmdbProvider>();
                s.AddSingleton<ITmdbProvider>(tmdb);
            }));

        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td019-avail-{Guid.NewGuid():N}@example.com");
        var now = baseFactory.Clock.GetUtcNow();

        Guid nonTmdbShowId, failShowId, okShowId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var nonTmdb = new Show { Title = "AniList Only", ShowType = ShowType.Anime, CreatedAt = now, UpdatedAt = now };
            nonTmdb.AddExternalId(ProviderKind.Anilist, "ani-1");

            var failShow = new Show { Title = "Failing TMDB", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            failShow.AddExternalId(ProviderKind.Tmdb, "tmdb-fail");

            var okShow = new Show { Title = "Healthy TMDB", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            okShow.AddExternalId(ProviderKind.Tmdb, "tmdb-ok-1");

            db.Shows.AddRange(nonTmdb, failShow, okShow);
            db.UserShows.AddRange(
                new UserShow { UserId = userId, ShowId = nonTmdb.Id, AddedAt = now },
                new UserShow { UserId = userId, ShowId = failShow.Id, AddedAt = now },
                new UserShow { UserId = userId, ShowId = okShow.Id, AddedAt = now });
            await db.SaveChangesAsync();

            nonTmdbShowId = nonTmdb.Id;
            failShowId = failShow.Id;
            okShowId = okShow.Id;
        }

        // First run: non-TMDB is excluded, failShow isolates failure, okShow commits normalized platforms cleanly.
        using (var runScope = factory.Services.CreateScope())
        {
            var svc = runScope.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
            var synced = await svc.SyncFollowedAsync(CancellationToken.None);
            synced.Should().Be(2);
        }

        // Second run: re-syncing okShow replaces existing availability atomically without 23505 collision.
        baseFactory.Clock.Advance(TimeSpan.FromHours(24));
        using (var rerunScope = factory.Services.CreateScope())
        {
            var svc = rerunScope.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
            var resynced = await svc.SyncShowAsync(okShowId, CancellationToken.None);
            resynced.Should().Be(2);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.StreamingPlatforms.CountAsync(p => p.NormalizedName == "disney+")).Should().Be(1);
            (await db.PlatformAvailability.CountAsync(a => a.ShowId == nonTmdbShowId)).Should().Be(0);
            (await db.PlatformAvailability.CountAsync(a => a.ShowId == failShowId)).Should().Be(0);
            var okRows = await db.PlatformAvailability.AsNoTracking().Where(a => a.ShowId == okShowId).ToListAsync();
            okRows.Select(r => r.CountryCode).Should().BeEquivalentTo(["TR", "US"]);
        }
    }

    [Fact]
    public async Task ImportAsync_ConcurrentUniqueViolationOnCompanionTmdbId_ReturnsWinnerWithout500()
    {
        var customTvMaze = new DynamicTvMazeProvider(
            detailsById: new Dictionary<string, ProviderShowDetails>
            {
                ["900999"] = new ProviderShowDetails(
                    new ProviderShowSummary(
                        ProviderKind.Tvmaze, "900999", "Companion Race Show", null, null, null, null,
                        ShowType.Tv, "running", new DateOnly(2026, 10, 1), ["Drama"], "US", 80,
                        new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "  tt9009990  " }),
                    null, "en", "HBO", [], [])
            });
        var customTmdb = new DynamicTmdbProvider(
            byId: new Dictionary<string, IReadOnlyList<ProviderAvailability>>(),
            findByExternalId: new Dictionary<(ProviderKind, string), string>
            {
                [(ProviderKind.Imdb, "tt9009990")] = "tmdb-comp-999",
            });

        var raced = 0;
        var interceptor = new BeforeSaveActionInterceptor(async (eventData, ct) =>
        {
            if (eventData.Context is not AppDbContext ctx) return;
            var attachingCompanion = ctx.ChangeTracker.Entries<ShowExternalId>()
                .Any(e => e.State == EntityState.Added && e.Entity.Provider == ProviderKind.Tmdb && e.Entity.ExternalId == "tmdb-comp-999");
            if (!attachingCompanion || Interlocked.Exchange(ref raced, 1) != 0) return;

            // Concurrent request wins ONLY on the companion TMDB ID (no overlapping TVmaze/IMDb IDs).
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                .UseSnakeCaseNamingConvention()
                .Options;
            await using var winnerDb = new AppDbContext(options);
            var now = DateTimeOffset.UtcNow;
            var winner = new Show { Title = "Companion Winner", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            winner.AddExternalId(ProviderKind.Tmdb, "tmdb-comp-999");
            winnerDb.Shows.Add(winner);
            await winnerDb.SaveChangesAsync(ct);
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor, customTvMaze, customTmdb);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        await RegisterAsync(client, $"td019-comp-race-{Guid.NewGuid():N}@example.com");

        var importRes = await client.PostAsJsonAsync("/api/shows/import", new ImportShowRequest("tvmaze:900999"), Json);
        importRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var imported = (await importRes.Content.ReadFromJsonAsync<ImportShowResponse>(Json))!;
        raced.Should().Be(1);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Shows.CountAsync()).Should().Be(1);
        var actualShow = await db.Shows.AsNoTracking().SingleAsync();
        imported.Id.Should().Be(actualShow.Id);
    }

    [Fact]
    public async Task AvailabilitySync_ResolvePlatformsAsync_RecoversFromConcurrentPlatformInsert_AndTmdbIdBackfill23505()
    {
        var customTmdb = new DynamicTmdbProvider(new Dictionary<string, IReadOnlyList<ProviderAvailability>>
        {
            ["tmdb-new-plat"] = [new ProviderAvailability("US", 8881, "ConcurrentStream", null, AvailabilityType.Flatrate)],
            ["tmdb-backfill"] = [new ProviderAvailability("TR", 7777, "BackfillStream", "https://img/backfill.png", AvailabilityType.Flatrate)],
        });

        var racedNew = 0;
        var racedBackfill = 0;
        var interceptor = new BeforeSaveActionInterceptor(async (eventData, ct) =>
        {
            if (eventData.Context is not AppDbContext ctx) return;

            var addingNew = ctx.ChangeTracker.Entries<StreamingPlatform>()
                .Any(e => e.State == EntityState.Added && e.Entity.TmdbProviderId == 8881);
            if (addingNew && Interlocked.Exchange(ref racedNew, 1) == 0)
            {
                await InsertPlatformOnSeparateConnectionAsync("ConcurrentStream", 8881, ct);
                return;
            }

            var backfillingExisting = ctx.ChangeTracker.Entries<StreamingPlatform>()
                .Any(e => e.State == EntityState.Modified && e.Entity.NormalizedName == "backfillstream" && e.Entity.TmdbProviderId == 7777);
            if (backfillingExisting && Interlocked.Exchange(ref racedBackfill, 1) == 0)
            {
                await InsertPlatformOnSeparateConnectionAsync("WinnerByTmdbId", 7777, ct);
            }
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(
            baseFactory,
            postgres.ConnectionString,
            interceptor,
            new DynamicTvMazeProvider([]),
            customTmdb);
        await ResetTablesAsync(factory.Services);
        var now = baseFactory.Clock.GetUtcNow();

        Guid showNewId, showBackfillId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var showNew = new Show { Title = "New Platform Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            showNew.AddExternalId(ProviderKind.Tmdb, "tmdb-new-plat");
            var showBackfill = new Show { Title = "Backfill Platform Show", ShowType = ShowType.Tv, CreatedAt = now, UpdatedAt = now };
            showBackfill.AddExternalId(ProviderKind.Tmdb, "tmdb-backfill");
            // Seed existing platform without TmdbProviderId so ResolvePlatformsAsync must backfill it under savepoint.
            db.StreamingPlatforms.Add(new StreamingPlatform { Name = "BackfillStream", NormalizedName = "backfillstream", TmdbProviderId = null });
            db.Shows.AddRange(showNew, showBackfill);
            await db.SaveChangesAsync();
            showNewId = showNew.Id;
            showBackfillId = showBackfill.Id;
        }

        // 1. New platform 23505 inside savepoint recovers cleanly.
        using (var scope1 = factory.Services.CreateScope())
        {
            var svc = scope1.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
            (await svc.SyncShowAsync(showNewId, CancellationToken.None)).Should().Be(1);
        }

        // 2. Existing platform TmdbProviderId backfill 23505 rolls back savepoint, detaches modified entity, and resolves winner cleanly.
        using (var scope2 = factory.Services.CreateScope())
        {
            var svc = scope2.ServiceProvider.GetRequiredService<AvailabilitySyncService>();
            (await svc.SyncShowAsync(showBackfillId, CancellationToken.None)).Should().Be(1);
        }

        racedNew.Should().Be(1);
        racedBackfill.Should().Be(1);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var winner7777 = await db.StreamingPlatforms.AsNoTracking().SingleAsync(p => p.TmdbProviderId == 7777);
            winner7777.NormalizedName.Should().Be("winnerbytmdbid");
            var oldBackfill = await db.StreamingPlatforms.AsNoTracking().SingleAsync(p => p.NormalizedName == "backfillstream");
            oldBackfill.TmdbProviderId.Should().BeNull("savepoint rollback must not leave stale TmdbProviderId mutation");

            var availBackfill = await db.PlatformAvailability.AsNoTracking().SingleAsync(a => a.ShowId == showBackfillId);
            availBackfill.StreamingPlatformId.Should().Be(winner7777.Id);
        }
    }

    [Fact]
    public async Task SyncShowAsync_NoReleaseEvents_SkipsReminderReconciliation_AndPostCommitReconciliationFailure_DoesNotRollBackShowSync()
    {
        var initialAirAt = new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.Zero);
        var updatedAirAt = initialAirAt.AddHours(3);
        var returnUpdatedRelease = false;

        var customTvMaze = new DynamicTvMazeProvider(
            new Dictionary<string, ProviderShowDetails>(),
            getDetailsOverride: externalId =>
            {
                if (externalId != "900888") return null;
                var airAt = returnUpdatedRelease ? updatedAirAt : initialAirAt;
                return new ProviderShowDetails(
                    new ProviderShowSummary(
                        ProviderKind.Tvmaze, "900888", "PostCommit Reminder Show", null, null, null, null,
                        ShowType.Tv, "running", new DateOnly(2026, 12, 1), ["Drama"], "US", 80, new Dictionary<ProviderKind, string>()),
                    null, "en", "HBO",
                    [new ProviderSeason(1, "Season 1", null, new DateOnly(2026, 12, 10))],
                    [
                        new ProviderEpisode(
                            1, 1, "Finale", null, 50, new DateOnly(2026, 12, 10),
                            new ProviderReleaseInfo("US", airAt, true, Confidence.High, "HBO", null),
                            "tvmaze:ep:900888:1:1", false, "Running"),
                    ]);
            });

        var reconcileSavesObserved = 0;
        var failScheduledNotificationSave = false;
        var interceptor = new BeforeSaveActionInterceptor((eventData, _) =>
        {
            if (eventData.Context is AppDbContext ctx &&
                ctx.ChangeTracker.Entries<ScheduledNotification>().Any(e => e.State == EntityState.Added && e.Entity.NotificationType == NotificationType.UpcomingReminder))
            {
                Interlocked.Increment(ref reconcileSavesObserved);
                if (failScheduledNotificationSave)
                    throw new InvalidOperationException("Simulated post-commit reminder reconciliation DB failure");
            }
            return ValueTask.CompletedTask;
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor, customTvMaze);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td020-postcommit-{Guid.NewGuid():N}@example.com");

        Guid showId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = baseFactory.Clock.GetUtcNow();
            var show = new Show { Title = "PostCommit Reminder Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tvmaze, "900888");
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Finale" };
            ep.Releases.Add(EpisodeRelease.Create(ep.Id, "US", initialAirAt, true, ProviderKind.Tvmaze, Confidence.High, now));
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
            showId = show.Id;
        }

        // Remove any existing pending reminders so if ReconcileEpisodesAsync ran, it would attempt to insert one.
        using (var clearScope = factory.Services.CreateScope())
        {
            var db = clearScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ScheduledNotifications.ExecuteDeleteAsync();
        }

        // 1. Sync with identical schedule (events.Count == 0): reminder reconciliation must be skipped completely.
        using (var noChangeScope = factory.Services.CreateScope())
        {
            var sync = noChangeScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            await sync.SyncShowAsync(showId, CancellationToken.None);
        }
        reconcileSavesObserved.Should().Be(0, "SyncShowAsync must skip reminder reconciliation when zero release events occur");

        // 2. Sync with schedule shift (events.Count > 0) while post-commit reconciliation throws:
        // ShowSyncService must commit the updated release time BEFORE reconciliation and NOT fail/roll back.
        returnUpdatedRelease = true;
        failScheduledNotificationSave = true;
        using (var changeScope = factory.Services.CreateScope())
        {
            var sync = changeScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            await sync.SyncShowAsync(showId, CancellationToken.None);
        }

        reconcileSavesObserved.Should().BeGreaterThanOrEqualTo(1);
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var release = await db.EpisodeReleases.AsNoTracking().SingleAsync();
            release.ScheduledAtUtc.Should().Be(EpisodeRelease.Normalize(updatedAirAt, true));
            var syncedShow = await db.Shows.AsNoTracking().SingleAsync(s => s.Id == showId);
            syncedShow.LastSyncedAt.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task PersistScheduleShowGroupAsync_MidTransactionCancellation_ExecutesRollbackWithCancellationNone_AndClearsChangeTracker()
    {
        using var cts = new CancellationTokenSource();
        var interceptor = new BeforeSaveActionInterceptor((eventData, _) =>
        {
            if (eventData.Context is AppDbContext ctx &&
                ctx.ChangeTracker.Entries<EpisodeRelease>().Any(e => e.State == EntityState.Added))
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
            return ValueTask.CompletedTask;
        });

        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor, new DynamicTvMazeProvider([]));
        await ResetTablesAsync(factory.Services);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var providers = scope.ServiceProvider.GetRequiredService<ProviderRegistry>();
        var contexts = new EpisodeAlert.Application.Common.UserContextLoader(db);
        var reminders = new EpisodeAlert.Application.Features.Notifications.ReminderScheduler(
            db, contexts, baseFactory.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<EpisodeAlert.Application.Features.Notifications.ReminderScheduler>.Instance);
        var notifier = new EpisodeAlert.Application.Features.Notifications.ReleaseEventNotifier(
            db, contexts, baseFactory.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<EpisodeAlert.Application.Features.Notifications.ReleaseEventNotifier>.Instance);
        var sync = new ShowSyncService(
            db, providers, reminders, notifier, baseFactory.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ShowSyncService>.Instance,
            scopeFactory: null);
        var airAt = baseFactory.Clock.GetUtcNow().AddDays(2);
        var entry = new ProviderScheduleEntry(
            new ProviderShowSummary(
                ProviderKind.Tvmaze, "900771", "Cancel Rollback Show", null, null, null, null,
                ShowType.Tv, "running", null, ["Drama"], "US", 40, new Dictionary<ProviderKind, string>()),
            new ProviderEpisode(
                1, 1, "Pilot", null, 45, DateOnly.FromDateTime(airAt.UtcDateTime),
                new ProviderReleaseInfo("US", airAt, true, Confidence.High, "HBO", null),
                "tvmaze:ep:900771:1:1", false, "Running"));

        await FluentActions.Awaiting(() => sync.ApplyScheduleEntriesAsync([entry], cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        db.ChangeTracker.Entries().Should().BeEmpty("catch block must still roll back and clear ChangeTracker even when ct is cancelled");

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.Shows.CountAsync()).Should().Be(0);
    }

    private async Task InsertPlatformOnSeparateConnectionAsync(string name, int tmdbProviderId, CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        await using var otherDb = new AppDbContext(options);
        otherDb.StreamingPlatforms.Add(new StreamingPlatform
        {
            Name = name,
            NormalizedName = StreamingPlatform.Normalize(name),
            TmdbProviderId = tmdbProviderId,
        });
        await otherDb.SaveChangesAsync(ct);
    }

    private sealed class DynamicTvMazeProvider(
        Dictionary<string, ProviderShowDetails> detailsById,
        Func<string, ProviderShowDetails?>? getDetailsOverride = null) : ITvMazeProvider
    {
        public ProviderKind Kind => ProviderKind.Tvmaze;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) =>
            Task.FromResult(getDetailsOverride?.Invoke(externalId) ?? detailsById.GetValueOrDefault(externalId));
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetScheduleAsync(string countryCode, DateOnly date, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<IReadOnlyList<ProviderScheduleEntry>> GetWebScheduleAsync(DateOnly date, string? countryCode, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderScheduleEntry>>([]);
        public Task<string?> LookupAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class DynamicTmdbProvider(
        Dictionary<string, IReadOnlyList<ProviderAvailability>> byId,
        HashSet<string>? failingIds = null,
        Dictionary<(ProviderKind, string), string>? findByExternalId = null) : ITmdbProvider
    {
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => true;
        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) =>
            Task.FromResult(findByExternalId?.GetValueOrDefault((externalProvider, externalId)));
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProviderEpisode>?>(null);

        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct)
        {
            if (failingIds?.Contains(tmdbId) == true)
                throw new InvalidOperationException($"Simulated availability failure for {tmdbId}");
            return Task.FromResult(byId.GetValueOrDefault(tmdbId) ?? []);
        }
    }

    private sealed class BeforeSaveActionInterceptor(Func<DbContextEventData, CancellationToken, ValueTask> onSaving) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await onSaving(eventData, cancellationToken);
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<AuthController> WithSaveInterceptor(
        EpisodeAlertApiFactory baseFactory,
        string connectionString,
        IInterceptor interceptor,
        ITvMazeProvider tvMaze,
        ITmdbProvider? tmdb = null) =>
        baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ITvMazeProvider>();
                services.AddSingleton(tvMaze);
                if (tmdb is not null)
                {
                    services.RemoveAll<ITmdbProvider>();
                    services.AddSingleton(tmdb);
                }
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
            new RegisterRequest(email, "Str0ngPass!23", "TD019Tester", "en", "UTC", "US"), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
