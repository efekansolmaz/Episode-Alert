using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class UserStreamingServicesIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string PreviousMigrationId = "20261215185950_AddReleaseEvents";
    private const string Password = "Str0ngPass!23";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for UserStreamingServices integration tests.");
    }

    [Fact]
    public async Task Migration_UpAndDown_CreatesAndRevertsUserStreamingServices_WithoutPendingModelChanges()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await using var db = CreateDbContext(isolatedCs);
            await db.Database.MigrateAsync();
            db.Database.HasPendingModelChanges().Should().BeFalse();

            var tables = await QueryTablesAsync(isolatedCs);
            tables.Should().Contain("user_streaming_services");

            var indexes = await QueryIndexesAsync(isolatedCs, "user_streaming_services");
            indexes.Should().Contain("ix_user_streaming_services_user_id_platform_key");
            indexes.Should().Contain("ix_user_streaming_services_streaming_platform_id");

            var fkActions = await QueryForeignKeyDeleteRulesAsync(isolatedCs, "user_streaming_services");
            fkActions.Should().ContainKey("users").WhoseValue.Should().Be("c"); // CASCADE
            fkActions.Should().ContainKey("streaming_platforms").WhoseValue.Should().Be("n"); // SET NULL

            // Down migration back to AddReleaseEvents.
            var migrator = db.Database.GetInfrastructure().GetRequiredService<IMigrator>();
            await migrator.MigrateAsync(PreviousMigrationId);
            (await QueryTablesAsync(isolatedCs)).Should().NotContain("user_streaming_services");

            // Re-apply Up migration cleanly.
            await db.Database.MigrateAsync();
            (await QueryTablesAsync(isolatedCs)).Should().Contain("user_streaming_services");
            db.Database.HasPendingModelChanges().Should().BeFalse();
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task DatabaseConstraints_EnforceUniqueKey_SetNullOnPlatformDelete_AndCascadeOnUserDelete()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var clientA = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var clientB = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var userA = await RegisterAsync(clientA, $"uss-a-{Guid.NewGuid():N}@example.com", "TR");
        var userB = await RegisterAsync(clientB, $"uss-b-{Guid.NewGuid():N}@example.com", "US");

        StreamingPlatform customPlatform;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            customPlatform = new StreamingPlatform
            {
                Name = $"TempLocal {Guid.NewGuid():N}"[..24],
                NormalizedName = $"templocal{Guid.NewGuid():N}"[..24],
                LogoPath = "/temp-local.png",
            };
            db.StreamingPlatforms.Add(customPlatform);
            await db.SaveChangesAsync();
        }

        var localKey = $"local:{customPlatform.Id:D}";

        // User A saves local platform + TMDB BluTV; User B saves Netflix.
        var saveA = await clientA.PutAsJsonAsync("/api/users/me/streaming-services",
            new UpdateUserStreamingServicesRequest([localKey, "tmdb:341"]), Json);
        saveA.StatusCode.Should().Be(HttpStatusCode.OK);
        var saveB = await clientB.PutAsJsonAsync("/api/users/me/streaming-services",
            new UpdateUserStreamingServicesRequest(["tmdb:8"]), Json);
        saveB.StatusCode.Should().Be(HttpStatusCode.OK);

        // Unique (user_id, platform_key) constraint enforced by PostgreSQL 23505.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.UserStreamingServices.Add(new UserStreamingService
            {
                UserId = userA.Id,
                PlatformKey = "tmdb:341",
                DisplayName = "Dup",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            var dupAct = () => db.SaveChangesAsync();
            var dupEx = await dupAct.Should().ThrowAsync<DbUpdateException>();
            dupEx.Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        }

        // Deleting StreamingPlatform triggers ON DELETE SET NULL while snapshot survives.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var toDelete = await db.StreamingPlatforms.SingleAsync(p => p.Id == customPlatform.Id);
            db.StreamingPlatforms.Remove(toDelete);
            await db.SaveChangesAsync();
        }

        var afterPlatformDelete = (await clientA.GetFromJsonAsync<UserStreamingServicesResponse>(
            "/api/users/me/streaming-services", Json))!;
        var retainedLocal = afterPlatformDelete.Items.Single(i => i.PlatformKey == localKey);
        retainedLocal.StreamingPlatformId.Should().BeNull();
        retainedLocal.DisplayName.Should().Be(customPlatform.Name);
        retainedLocal.LogoPath.Should().Be("/temp-local.png");

        // Deleting User A cascades User A's rows without affecting User B.
        using var deleteReq = new HttpRequestMessage(HttpMethod.Delete, "/api/users/me")
        {
            Content = JsonContent.Create(new DeleteAccountRequest(Password), options: Json),
        };
        deleteReq.Headers.Add(AuthRequestSecurity.ClientHeader, "web");
        (await clientA.SendAsync(deleteReq)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.UserStreamingServices.CountAsync(x => x.UserId == userA.Id)).Should().Be(0);
            (await db.UserStreamingServices.CountAsync(x => x.UserId == userB.Id)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Api_EnforcesAuth_Isolation_ValidationFormat_DeterministicOrder_AndZeroOutboundGetCalls()
    {
        RequireRealPostgres();
        var countingTmdb = new CountingTmdbProvider(isConfigured: true, fail: false);
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITmdbProvider>();
                services.AddSingleton<ITmdbProvider>(countingTmdb);
            }));

        using var anon = factory.CreateClient();
        (await anon.GetAsync("/api/users/me/streaming-services")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.PutAsJsonAsync("/api/users/me/streaming-services", new UpdateUserStreamingServicesRequest([]), Json))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var clientA = factory.CreateClient();
        using var clientB = factory.CreateClient();
        await RegisterAsync(clientA, $"uss-api-a-{Guid.NewGuid():N}@example.com", "TR");
        await RegisterAsync(clientB, $"uss-api-b-{Guid.NewGuid():N}@example.com", "US");

        // Fresh user GET returns empty list, Cache-Control: no-store, and 0 outbound TMDB calls.
        countingTmdb.Reset();
        var emptyResp = await clientA.GetAsync("/api/users/me/streaming-services");
        emptyResp.StatusCode.Should().Be(HttpStatusCode.OK);
        emptyResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var emptyPayload = (await emptyResp.Content.ReadFromJsonAsync<UserStreamingServicesResponse>(Json))!;
        emptyPayload.Items.Should().BeEmpty();
        countingTmdb.CatalogCallCount.Should().Be(0);

        // Save mixed-case keys -> canonicalized, sorted by displayName then platformKey, idempotent createdAt.
        var putResp = await clientA.PutAsJsonAsync("/api/users/me/streaming-services",
            new UpdateUserStreamingServicesRequest(["TMDB:337", "tmdb:8", "tmdb:341"]), Json);
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await putResp.Content.ReadFromJsonAsync<UserStreamingServicesResponse>(Json))!;
        saved.Items.Select(i => i.PlatformKey).Should().Equal("tmdb:341", "tmdb:337", "tmdb:8"); // BluTV, Disney+, Netflix
        saved.Items.Single(i => i.PlatformKey == "tmdb:8").StreamingPlatformId.Should().NotBeNull();
        var blutvCreatedAt = saved.Items.Single(i => i.PlatformKey == "tmdb:341").CreatedAt;

        // GET does not call TMDB.
        countingTmdb.Reset();
        var fetchedA = (await clientA.GetFromJsonAsync<UserStreamingServicesResponse>("/api/users/me/streaming-services", Json))!;
        countingTmdb.CatalogCallCount.Should().Be(0);
        fetchedA.Items.Select(i => i.PlatformKey).Should().Equal("tmdb:341", "tmdb:337", "tmdb:8");

        // User B cannot see User A's saved services.
        var fetchedB = (await clientB.GetFromJsonAsync<UserStreamingServicesResponse>("/api/users/me/streaming-services", Json))!;
        fetchedB.Items.Should().BeEmpty();

        // Advance clock within the 15-minute access-token lifetime and re-PUT same list: createdAt preserved.
        baseFactory.Clock.Advance(TimeSpan.FromMinutes(5));
        var resavedResp = await clientA.PutAsJsonAsync("/api/users/me/streaming-services",
            new UpdateUserStreamingServicesRequest(["tmdb:341", "tmdb:8", "tmdb:337"]), Json);
        resavedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var resaved = await resavedResp.Content.ReadFromJsonAsync<UserStreamingServicesResponse>(Json);
        resaved!.Items.Single(i => i.PlatformKey == "tmdb:341").CreatedAt.Should().Be(blutvCreatedAt);

        // Validation errors return standard 400 validation_failed Problem Details.
        var badCases = new object[]
        {
            new { platformKeys = (string[]?)null },
            new { platformKeys = new[] { "bad-key" } },
            new { platformKeys = new[] { "tmdb:8", "TMDB:8" } },
            new { platformKeys = Enumerable.Range(1, 31).Select(i => $"tmdb:{i}").ToArray() },
            new { platformKeys = new[] { "tmdb:999999" } },
        };
        foreach (var badBody in badCases)
        {
            var badResp = await clientA.PutAsJsonAsync("/api/users/me/streaming-services", badBody, Json);
            badResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var text = await badResp.Content.ReadAsStringAsync();
            text.Should().Contain("\"code\":\"validation_failed\"");
            text.Should().Contain("platformKeys");
        }

        var badCountry = await clientA.PutAsJsonAsync("/api/users/me/streaming-services",
            new UpdateUserStreamingServicesRequest(["tmdb:8"], "ZZ"), Json);
        badCountry.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await badCountry.Content.ReadAsStringAsync()).Should().Contain("countryCode");

        // When TMDB fails, retained keys survive and unknown new keys are rejected.
        countingTmdb.Fail = true;
        var retainedResp = await clientA.PutAsJsonAsync("/api/users/me/streaming-services",
            new UpdateUserStreamingServicesRequest(["tmdb:341"]), Json);
        retainedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var retained = (await retainedResp.Content.ReadFromJsonAsync<UserStreamingServicesResponse>(Json))!;
        retained.Items.Should().ContainSingle(i => i.PlatformKey == "tmdb:341" && i.DisplayName == "BluTV");
    }

    [Fact]
    public async Task ConcurrentUpdates_SerializeCleanly_AndEnforce30ItemLimit()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(
            postgres.ConnectionString,
            new Dictionary<string, string?> { ["RateLimiting:UserStreamingServicesPermitPerMinute"] = "500" });
        using var client = factory.CreateClient();
        var user = await RegisterAsync(client, $"uss-conc-{Guid.NewGuid():N}@example.com", "TR");

        var localKeys = new List<string>(32);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < 32; i++)
            {
                var suffix = Guid.NewGuid().ToString("N")[..10];
                var p = new StreamingPlatform
                {
                    Name = $"ConcPlat {i:D2} {suffix}",
                    NormalizedName = $"concplat{i:D2}{suffix}",
                };
                db.StreamingPlatforms.Add(p);
                localKeys.Add($"local:{p.Id:D}");
            }
            await db.SaveChangesAsync();
        }

        // Build 8 distinct overlapping sets, including full 30-item sets.
        var candidateSets = new List<string[]>
        {
            localKeys.Take(30).ToArray(),
            localKeys.Skip(1).Take(30).ToArray(),
            localKeys.Skip(2).Take(30).ToArray(),
            localKeys.Take(10).ToArray(),
            localKeys.Skip(5).Take(15).ToArray(),
            localKeys.Skip(10).Take(20).ToArray(),
            localKeys.Take(25).ToArray(),
            localKeys.Skip(2).Take(5).ToArray(),
        };

        using var gate = new CountdownEvent(candidateSets.Count);
        var tasks = candidateSets.Select(set => Task.Run(async () =>
        {
            gate.Signal();
            gate.Wait();
            using var req = new HttpRequestMessage(HttpMethod.Put, "/api/users/me/streaming-services")
            {
                Content = JsonContent.Create(new UpdateUserStreamingServicesRequest(set), options: Json),
            };
            using var resp = await client.SendAsync(req);
            return resp.StatusCode;
        })).ToArray();

        var statuses = await Task.WhenAll(tasks);
        statuses.Should().AllBeEquivalentTo(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var finalKeys = await db.UserStreamingServices
                .Where(x => x.UserId == user.Id)
                .Select(x => x.PlatformKey)
                .ToListAsync();

            finalKeys.Count.Should().BeLessThanOrEqualTo(UserStreamingService.MaxPerUser);
            var finalSet = finalKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            candidateSets.Any(c => c.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(finalSet))
                .Should().BeTrue("final persisted state must match one exact winning PUT payload without torn merges");
        }
    }

    [Fact]
    public async Task ReplaceAsync_ConcurrentPlatformDeletion_RetriesWithNullPlatformId_PreservesSnapshots_AndKeepsLivePlatformLinks()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var user = await RegisterAsync(client, $"uss-fk-race-{Guid.NewGuid():N}@example.com", "TR");

        const string userFk = "fk_user_streaming_services_asp_net_users_user_id";
        const string platformFk = "fk_user_streaming_services_streaming_platforms_streaming_platf";

        // Verify AppDbContext.IsForeignKeyViolation distinguishes real PostgreSQL user vs platform FK constraints.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            db.UserStreamingServices.Add(new UserStreamingService
            {
                UserId = Guid.NewGuid(),
                PlatformKey = "tmdb:8",
                DisplayName = "MissingUser",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            var missingUserEx = await FluentActions.Invoking(() => db.SaveChangesAsync())
                .Should().ThrowAsync<DbUpdateException>();
            db.IsForeignKeyViolation(missingUserEx.Which, userFk).Should().BeTrue();
            db.IsForeignKeyViolation(missingUserEx.Which, platformFk).Should().BeFalse();
            db.IsForeignKeyViolation(missingUserEx.Which, "fk_unrelated_constraint").Should().BeFalse();
            db.ClearChangeTracker();

            db.UserStreamingServices.Add(new UserStreamingService
            {
                UserId = user.Id,
                PlatformKey = $"local:{Guid.NewGuid():D}",
                StreamingPlatformId = Guid.NewGuid(),
                DisplayName = "MissingPlatform",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            var missingPlatEx = await FluentActions.Invoking(() => db.SaveChangesAsync())
                .Should().ThrowAsync<DbUpdateException>();
            db.IsForeignKeyViolation(missingPlatEx.Which, platformFk).Should().BeTrue();
            db.IsForeignKeyViolation(missingPlatEx.Which, userFk).Should().BeFalse();
            db.IsForeignKeyViolation(missingPlatEx.Which, "fk_unrelated_constraint").Should().BeFalse();
            db.ClearChangeTracker();
        }

        // Seed two platforms that will be deleted mid-flight and one live platform that remains.
        var tmdbRaceId = 777001;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        StreamingPlatform deletedTmdbPlatform;
        StreamingPlatform deletedLocalPlatform;
        StreamingPlatform liveLocalPlatform;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            deletedTmdbPlatform = new StreamingPlatform
            {
                Name = $"RaceStream {suffix}",
                NormalizedName = $"racestream{suffix}",
                TmdbProviderId = tmdbRaceId,
                LogoPath = "/race-stream.png",
            };
            deletedLocalPlatform = new StreamingPlatform
            {
                Name = $"RaceLocal {suffix}",
                NormalizedName = $"racelocal{suffix}",
                LogoPath = "/race-local.png",
            };
            liveLocalPlatform = new StreamingPlatform
            {
                Name = $"LiveLocal {suffix}",
                NormalizedName = $"livelocal{suffix}",
                LogoPath = "/live-local.png",
            };
            db.StreamingPlatforms.AddRange(deletedTmdbPlatform, deletedLocalPlatform, liveLocalPlatform);
            await db.SaveChangesAsync();
        }

        var sawRealPostgresPlatformFkViolation = false;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var wrapper = new PlatformDeletingOnFirstSaveDbContext(
                db,
                async () =>
                {
                    await using var deleterDb = CreateDbContext(postgres.ConnectionString);
                    await deleterDb.StreamingPlatforms
                        .Where(p => p.Id == deletedTmdbPlatform.Id || p.Id == deletedLocalPlatform.Id)
                        .ExecuteDeleteAsync();
                },
                ex =>
                {
                    if (db.IsForeignKeyViolation(ex, platformFk))
                    {
                        sawRealPostgresPlatformFkViolation = true;
                    }
                });

            var currentUser = new FixedCurrentUser(user.Id);
            var contexts = new UserContextLoader(wrapper);
            var registry = new ProviderRegistry(
                scope.ServiceProvider.GetRequiredService<ITvMazeProvider>(),
                new CountingTmdbProvider(isConfigured: false, fail: false),
                scope.ServiceProvider.GetRequiredService<IAniListProvider>());
            var platforms = new PlatformService(wrapper, currentUser, contexts, registry, NullLogger<PlatformService>.Instance);
            var sut = new UserStreamingServicesService(wrapper, currentUser, contexts, platforms, factory.Clock);

            var saved = await sut.ReplaceAsync(
                new UpdateUserStreamingServicesRequest([
                    $"tmdb:{tmdbRaceId}",
                    $"local:{deletedLocalPlatform.Id:D}",
                    $"local:{liveLocalPlatform.Id:D}",
                ]),
                CancellationToken.None);

            sawRealPostgresPlatformFkViolation.Should().BeTrue(
                "real PostgreSQL 17 must raise 23503 on fk_user_streaming_services_streaming_platforms_streaming_platf before retry succeeds");

            saved.Items.Should().HaveCount(3);
        }

        // Verify via HTTP GET that all 3 entries persisted cleanly with intact snapshots and live link preserved.
        var fetched = (await client.GetFromJsonAsync<UserStreamingServicesResponse>("/api/users/me/streaming-services", Json))!;
        fetched.Items.Should().HaveCount(3);

        var tmdbItem = fetched.Items.Single(i => i.PlatformKey == $"tmdb:{tmdbRaceId}");
        tmdbItem.StreamingPlatformId.Should().BeNull();
        tmdbItem.TmdbProviderId.Should().Be(tmdbRaceId);
        tmdbItem.DisplayName.Should().Be(deletedTmdbPlatform.Name);
        tmdbItem.LogoPath.Should().Be("/race-stream.png");

        var localDeletedItem = fetched.Items.Single(i => i.PlatformKey == $"local:{deletedLocalPlatform.Id:D}");
        localDeletedItem.StreamingPlatformId.Should().BeNull();
        localDeletedItem.DisplayName.Should().Be(deletedLocalPlatform.Name);
        localDeletedItem.LogoPath.Should().Be("/race-local.png");

        var liveItem = fetched.Items.Single(i => i.PlatformKey == $"local:{liveLocalPlatform.Id:D}");
        liveItem.StreamingPlatformId.Should().Be(liveLocalPlatform.Id);
        liveItem.DisplayName.Should().Be(liveLocalPlatform.Name);
        liveItem.LogoPath.Should().Be("/live-local.png");
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class PlatformDeletingOnFirstSaveDbContext(
        AppDbContext inner,
        Func<Task> beforeFirstSave,
        Action<DbUpdateException> onDbUpdateException) : IAppDbContext
    {
        private bool _deleted;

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
        public DbSet<UserStreamingService> UserStreamingServices => inner.UserStreamingServices;
        public DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!_deleted)
            {
                _deleted = true;
                await beforeFirstSave();
            }

            try
            {
                return await inner.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex)
            {
                onDbUpdateException(ex);
                throw;
            }
        }

        public void Detach(object entity) => inner.Detach(entity);
        public void DetachUnchanged<TEntity>() where TEntity : class => inner.DetachUnchanged<TEntity>();
        public void ClearChangeTracker() => inner.ClearChangeTracker();
        public bool IsUniqueConstraintViolation(DbUpdateException exception) => inner.IsUniqueConstraintViolation(exception);
        public bool IsUniqueConstraintViolation(DbUpdateException exception, string constraintName, params string[] additionalConstraintNames) =>
            inner.IsUniqueConstraintViolation(exception, constraintName, additionalConstraintNames);
        public bool IsPermanentDataException(Exception exception) => inner.IsPermanentDataException(exception);
        public bool IsForeignKeyViolation(DbUpdateException exception) => inner.IsForeignKeyViolation(exception);
        public bool IsForeignKeyViolation(DbUpdateException exception, string constraintName, params string[] additionalConstraintNames) =>
            inner.IsForeignKeyViolation(exception, constraintName, additionalConstraintNames);
        public Task<bool> AcquireUserRowLockAsync(Guid userId, bool exclusive = false, CancellationToken cancellationToken = default) =>
            inner.AcquireUserRowLockAsync(userId, exclusive, cancellationToken);
        public Task<IReadOnlySet<Guid>> AcquireUserRowLocksAsync(IReadOnlyCollection<Guid> userIds, bool exclusive = false, CancellationToken cancellationToken = default) =>
            inner.AcquireUserRowLocksAsync(userIds, exclusive, cancellationToken);
        public Task AcquireUserTransactionLockAsync(string scope, Guid userId, CancellationToken cancellationToken = default) =>
            inner.AcquireUserTransactionLockAsync(scope, userId, cancellationToken);
        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }

    private static async Task<UserDto> RegisterAsync(HttpClient client, string email, string country)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, Password, "USS User", "en", "UTC", country), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User;
    }

    private static AppDbContext CreateDbContext(string connectionString) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options);

    private async Task<string> CreateIsolatedDatabaseAsync()
    {
        RequireRealPostgres();
        var adminCsb = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        var dbName = $"ep_uss_{Guid.NewGuid():N}";
        await using var conn = new NpgsqlConnection(adminCsb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\";", conn);
        await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private static async Task DropIsolatedDatabaseAsync(string connectionString)
    {
        NpgsqlConnection.ClearAllPools();
        var dbName = new NpgsqlConnectionStringBuilder(connectionString).Database;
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

    private static async Task<HashSet<string>> QueryTablesAsync(string connectionString)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public';", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result;
    }

    private static async Task<HashSet<string>> QueryIndexesAsync(string connectionString, string tableName)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT indexname FROM pg_indexes WHERE schemaname = 'public' AND tablename = @table;", conn);
        cmd.Parameters.AddWithValue("table", tableName);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result;
    }

    private static async Task<Dictionary<string, string>> QueryForeignKeyDeleteRulesAsync(string connectionString, string tableName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT ref.relname, c.confdeltype::text
            FROM pg_constraint c
            JOIN pg_class tbl ON tbl.oid = c.conrelid
            JOIN pg_class ref ON ref.oid = c.confrelid
            WHERE c.contype = 'f' AND tbl.relname = @table;
            """, conn);
        cmd.Parameters.AddWithValue("table", tableName);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    private sealed class CountingTmdbProvider(bool isConfigured, bool fail) : ITmdbProvider
    {
        private int _catalogCallCount;
        public ProviderKind Kind => ProviderKind.Tmdb;
        public bool IsConfigured => isConfigured;
        public bool Fail { get; set; } = fail;
        public int CatalogCallCount => Volatile.Read(ref _catalogCallCount);
        public void Reset() => Interlocked.Exchange(ref _catalogCallCount, 0);

        public Task<IReadOnlyList<ProviderShowSummary>> SearchAsync(string query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<ProviderShowDetails?> GetShowDetailsAsync(string externalId, CancellationToken ct) => Task.FromResult<ProviderShowDetails?>(null);
        public Task<IReadOnlyList<ProviderShowSummary>> DiscoverAsync(DiscoverQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderShowSummary>>([]);
        public Task<IReadOnlyList<ProviderGenre>> GetGenresAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderGenre>>([]);
        public Task<IReadOnlyList<ProviderAvailability>> GetWatchProvidersAsync(string tmdbId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderAvailability>>([]);
        public Task<IReadOnlyList<ProviderWatchProvider>> GetAvailableWatchProvidersAsync(string countryCode, CancellationToken ct)
        {
            Interlocked.Increment(ref _catalogCallCount);
            if (Fail) throw new ProviderUnavailableException(ProviderKind.Tmdb, "Simulated outage.");
            IReadOnlyList<ProviderWatchProvider> list = countryCode.Equals("TR", StringComparison.OrdinalIgnoreCase)
                ? [new(8, "Netflix", null, 1), new(337, "Disney+", null, 2), new(341, "BluTV", null, 3)]
                : [new(8, "Netflix", null, 1), new(337, "Disney+", null, 2)];
            return Task.FromResult(list);
        }
        public Task<string?> FindAsync(ProviderKind externalProvider, string externalId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<ProviderEpisode>?> GetSeasonEpisodesAsync(string tmdbId, int seasonNumber, string? originCountry, string? network, string? showStatus, CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderEpisode>?>([]);
    }
}
