using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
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

public sealed class ScheduleSyncIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private sealed class PostExternalIdQueryInterceptor(Func<DbCommand, CancellationToken, ValueTask> onShowExternalIdRead) : DbCommandInterceptor
    {
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("show_external_ids", StringComparison.OrdinalIgnoreCase))
            {
                await onShowExternalIdRead(command, cancellationToken);
            }
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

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

    private sealed class FailScheduledNotificationCommandInterceptor(string errorMessage) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO release_events", StringComparison.OrdinalIgnoreCase) ||
                command.CommandText.Contains("INSERT INTO scheduled_notifications", StringComparison.OrdinalIgnoreCase))
            {
                throw new DbUpdateException(errorMessage);
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO release_events", StringComparison.OrdinalIgnoreCase))
            {
                throw new DbUpdateException(errorMessage);
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_Deduplicates_TmdbShow_Via_ImdbCrossRef_And_Prunes_LowConfidence_TmdbRelease()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td015-dedup-{Guid.NewGuid():N}@example.com");
        var now = factory.Clock.GetUtcNow();

        Guid tmdbShowId, relTmdbId, snPendingId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "CrossRef Drama", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tmdb, "tmdb-700");
            show.AddExternalId(ProviderKind.Imdb, "tt7000700");
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
            var tmdbRelease = EpisodeRelease.Create(ep.Id, "US", now.AddDays(3), isTimeKnown: false, ProviderKind.Tmdb, Confidence.Low, now);
            ep.Releases.Add(tmdbRelease);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);

            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = tmdbRelease.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddDays(2),
                ReleaseScheduledAtUtc = tmdbRelease.ScheduledAtUtc,
                IdempotencyKey = $"td015-pending-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.ScheduledNotifications.Add(sn);
            await db.SaveChangesAsync();

            tmdbShowId = show.Id;
            relTmdbId = tmdbRelease.Id;
            snPendingId = sn.Id;
        }

        using (var runScope = factory.Services.CreateScope())
        {
            var sync = runScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var entry = MakeEntry("tvm-700", "CrossRef Drama", 1, 1, now.AddDays(3).AddHours(2),
                new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt7000700" });

            var processed = await sync.ApplyScheduleEntriesAsync([entry], CancellationToken.None);
            processed.Should().Be(1);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Shows.CountAsync()).Should().Be(1);
            var ext = await db.ShowExternalIds.AsNoTracking().Where(e => e.ShowId == tmdbShowId).ToListAsync();
            ext.Should().Contain(e => e.Provider == ProviderKind.Tvmaze && e.ExternalId == "tvm-700");
            ext.Should().Contain(e => e.Provider == ProviderKind.Tmdb && e.ExternalId == "tmdb-700");
            ext.Should().Contain(e => e.Provider == ProviderKind.Imdb && e.ExternalId == "tt7000700");

            var releases = await db.EpisodeReleases.AsNoTracking().ToListAsync();
            releases.Should().ContainSingle(r => r.Source == ProviderKind.Tvmaze && r.Confidence == Confidence.High);
            releases.Should().NotContain(r => r.Id == relTmdbId);

            (await db.ScheduledNotifications.AnyAsync(s => s.Id == snPendingId)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_Deduplicates_InBatch_Shared_CrossReference()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await ResetTablesAsync(factory.Services);
        var now = factory.Clock.GetUtcNow();

        using (var runScope = factory.Services.CreateScope())
        {
            var sync = runScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var sharedImdb = new Dictionary<ProviderKind, string> { [ProviderKind.Imdb] = "tt8888888" };
            var entry1 = MakeEntry("tvm-801", "Shared Identity", 1, 1, now.AddDays(2), sharedImdb);
            var entry2 = MakeEntry("tvm-802", "Shared Identity", 1, 2, now.AddDays(9), sharedImdb);

            var processed = await sync.ApplyScheduleEntriesAsync([entry1, entry2], CancellationToken.None);
            processed.Should().Be(2);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Shows.CountAsync()).Should().Be(1);
            (await db.Episodes.CountAsync()).Should().Be(2);
        }
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_Recovers_From_Postgres23505_Race_Without_Duplicate_Show()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        await ResetTablesAsync(factory.Services);
        var now = baseFactory.Clock.GetUtcNow();

        var racedOnce = false;
        interceptor.BeforeSaving = async data =>
        {
            var ctx = data.Context;
            if (!racedOnce && ctx is not null &&
                ctx.ChangeTracker.Entries<ShowExternalId>().Any(e => e.State == EntityState.Added && e.Entity.ExternalId == "tvm-race-900"))
            {
                racedOnce = true;
                // Simulate a concurrent worker inserting and committing the exact same TVmaze external ID first
                // so PostgreSQL throws real SQLSTATE 23505 on ix_show_external_ids_provider_external_id.
                using var racerScope = baseFactory.Services.CreateScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var winner = new Show { Title = "Winner Show", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
                winner.AddExternalId(ProviderKind.Tvmaze, "tvm-race-900");
                var season = new Season { ShowId = winner.Id, SeasonNumber = 1, Name = "Season 1" };
                var ep = new Episode { ShowId = winner.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Pilot" };
                winner.Seasons.Add(season);
                winner.Episodes.Add(ep);
                racerDb.Shows.Add(winner);
                await racerDb.SaveChangesAsync();
            }
        };

        using (var runScope = factory.Services.CreateScope())
        {
            var sync = runScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var entry = MakeEntry("tvm-race-900", "Winner Show", 1, 1, now.AddDays(4), new Dictionary<ProviderKind, string>());
            var processed = await sync.ApplyScheduleEntriesAsync([entry], CancellationToken.None);
            processed.Should().Be(1);
        }

        racedOnce.Should().BeTrue();
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Shows.CountAsync()).Should().Be(1);
            (await db.Episodes.CountAsync()).Should().Be(1);
            (await db.EpisodeReleases.CountAsync()).Should().Be(1);
        }
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_Isolates_ShowA_Failure_So_ShowB_Persists_And_Rolls_Back_ShowA()
    {
        var interceptor = new PredicateSaveInterceptor();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithSaveInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        await ResetTablesAsync(factory.Services);
        var now = baseFactory.Clock.GetUtcNow();

        // Fail when persisting Show A's episode observation/release OR when notifier triggers mid-transaction;
        // first let SaveChangesAsync fail on Show A to prove isolation for Show B.
        interceptor.ThrowOnSave = data =>
        {
            if (data.Context is { } ctx &&
                ctx.ChangeTracker.Entries<Show>().Any(e => e.Entity.Title == "Failing Show A"))
            {
                return new DbUpdateException("Simulated non-unique DB error for Show A");
            }
            return null;
        };

        using (var runScope = factory.Services.CreateScope())
        {
            var sync = runScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var entries = new[]
            {
                MakeEntry("tvm-fail-a", "Failing Show A", 1, 1, now.AddDays(1), new Dictionary<ProviderKind, string>()),
                MakeEntry("tvm-ok-b", "Surviving Show B", 1, 1, now.AddDays(2), new Dictionary<ProviderKind, string>()),
            };

            var processed = await sync.ApplyScheduleEntriesAsync(entries, CancellationToken.None);
            processed.Should().Be(1);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var shows = await db.Shows.AsNoTracking().ToListAsync();
            shows.Should().ContainSingle(s => s.Title == "Surviving Show B");
            (await db.Episodes.CountAsync()).Should().Be(1);
            (await db.EpisodeReleases.CountAsync()).Should().Be(1);
        }
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_MidTransactionFailure_RollsBack_Partial_Show_Graph()
    {
        // Trigger a failure AFTER initial SaveChangesAsync inside the per-show transaction (e.g. during HandleReleaseEventsAsync -> ScheduledNotification insert)
        // to prove PostgreSQL rolls back the uncommitted Show/Season/Episode/EpisodeRelease rows completely.
        var interceptor = new FailScheduledNotificationCommandInterceptor("Simulated scheduled notification failure after show graph SaveChangesAsync");
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = WithCommandInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        using var client = factory.CreateClient();
        await ResetTablesAsync(factory.Services);
        var userId = await RegisterAsync(client, $"td015-rollback-{Guid.NewGuid():N}@example.com");
        var now = baseFactory.Clock.GetUtcNow();

        // Follow a placeholder show or ensure user has a reminder rule; wait: we want ScheduledNotification creation during ReconcileEpisodesAsync to fail!
        // Since HandleReleaseEventsAsync calls ReconcileEpisodesAsync which creates ScheduledNotification only when followed, let's attach a NotificationOutbox failure
        // by updating an existing followed show with a reschedule event >= 5m (which fires ReleaseEventNotifier -> NotificationOutbox -> SaveChangesAsync!).
        Guid existingShowId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Rollback Target", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
            show.AddExternalId(ProviderKind.Tvmaze, "tvm-rb-1");
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
            var ep1 = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel1 = EpisodeRelease.Create(ep1.Id, "US", now.AddHours(10), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep1.Releases.Add(rel1);
            show.Seasons.Add(season);
            show.Episodes.Add(ep1);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            await db.SaveChangesAsync();
            existingShowId = show.Id;
        }

        using (var runScope = factory.Services.CreateScope())
        {
            var sync = runScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var entries = new[]
            {
                // Reschedules Ep 1 by +2h (triggers ReleaseEventNotifier ScheduledNotification) AND adds brand-new Ep 2 in the same show group:
                MakeEntry("tvm-rb-1", "Rollback Target", 1, 1, now.AddHours(12), new Dictionary<ProviderKind, string>()),
                MakeEntry("tvm-rb-1", "Rollback Target", 1, 2, now.AddDays(5), new Dictionary<ProviderKind, string>()),
            };

            var processed = await sync.ApplyScheduleEntriesAsync(entries, CancellationToken.None);
            processed.Should().Be(0);
        }

        // Ep 2 must NOT be partially persisted and Ep 1's release time must still be at its original +10h timestamp!
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var episodes = await db.Episodes.AsNoTracking().Where(e => e.ShowId == existingShowId).ToListAsync();
            episodes.Should().ContainSingle(e => e.EpisodeNumber == 1);

            var rel = await db.EpisodeReleases.AsNoTracking().SingleAsync();
            rel.ScheduledAtUtc.Should().Be(EpisodeRelease.Normalize(now.AddHours(10), true));
            (await db.ScheduledNotifications.CountAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task ApplyScheduleEntriesAsync_Prevents_OrphanShow_When_Concurrent_Commit_Occurs_Between_Lookup_And_Attach()
    {
        var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var _ = baseFactory;
        var now = baseFactory.Clock.GetUtcNow();
        var lookupCount = 0;

        var interceptor = new PostExternalIdQueryInterceptor(async (_, ct) =>
        {
            // Wait until PersistScheduleShowGroupAsync runs its ResolveShowIdFromDatabaseAsync lookup (2nd show_external_ids query,
            // after BatchResolveExternalIdsAsync's upfront query), then commit a competing Show before AttachExternalIdsSafelyAsync runs.
            if (Interlocked.Increment(ref lookupCount) == 2)
            {
                using var racerScope = baseFactory.Services.CreateScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var winner = new Show { Title = "TOCTOU Winner", ShowType = ShowType.Tv, OriginCountry = "US", CreatedAt = now, UpdatedAt = now };
                winner.AddExternalId(ProviderKind.Tvmaze, "tvm-toctou-race");
                var season = new Season { ShowId = winner.Id, SeasonNumber = 1, Name = "Season 1" };
                var ep = new Episode { ShowId = winner.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
                winner.Seasons.Add(season);
                winner.Episodes.Add(ep);
                racerDb.Shows.Add(winner);
                await racerDb.SaveChangesAsync(ct);
            }
        });

        await using var factory = WithCommandInterceptor(baseFactory, postgres.ConnectionString, interceptor);
        await ResetTablesAsync(factory.Services);

        using (var runScope = factory.Services.CreateScope())
        {
            var sync = runScope.ServiceProvider.GetRequiredService<ShowSyncService>();
            var entry = MakeEntry("tvm-toctou-race", "TOCTOU Winner", 1, 1, now.AddDays(3), new Dictionary<ProviderKind, string>());
            var processed = await sync.ApplyScheduleEntriesAsync([entry], CancellationToken.None);
            processed.Should().Be(1);
        }

        lookupCount.Should().BeGreaterThanOrEqualTo(2);
        using (var verifyScope = factory.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Shows.CountAsync()).Should().Be(1, "no orphan duplicate Show row may be created across TOCTOU lookup windows");
            (await db.ShowExternalIds.CountAsync(e => e.Provider == ProviderKind.Tvmaze && e.ExternalId == "tvm-toctou-race")).Should().Be(1);
            (await db.EpisodeReleases.CountAsync()).Should().Be(1);
        }
    }

    private static ProviderScheduleEntry MakeEntry(
        string tvMazeId,
        string title,
        int season,
        int episode,
        DateTimeOffset airUtc,
        IReadOnlyDictionary<ProviderKind, string> crossRefs) =>
        new(
            new ProviderShowSummary(
                ProviderKind.Tvmaze, tvMazeId, title, null, null, null, null,
                ShowType.Tv, "running", null, ["Drama"], "US", 50, crossRefs),
            new ProviderEpisode(
                season, episode, $"Ep {episode}", null, 45, DateOnly.FromDateTime(airUtc.UtcDateTime),
                new ProviderReleaseInfo("US", airUtc, true, Confidence.High, "HBO", null),
                $"tvmaze:ep:{tvMazeId}:{season}:{episode}", false, "Running"));

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<AuthController> WithCommandInterceptor(
        EpisodeAlertApiFactory baseFactory,
        string connectionString,
        IInterceptor interceptor) =>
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

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<AuthController> WithSaveInterceptor(
        EpisodeAlertApiFactory baseFactory,
        string connectionString,
        PredicateSaveInterceptor interceptor) =>
        WithCommandInterceptor(baseFactory, connectionString, interceptor);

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
            new RegisterRequest(email, "Str0ngPass!23", "TD015Tester", "en", "UTC", "US"), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
