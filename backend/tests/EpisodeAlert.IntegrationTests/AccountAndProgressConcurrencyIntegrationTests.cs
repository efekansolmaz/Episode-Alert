using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class AccountAndProgressConcurrencyIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private static Dictionary<string, string?> HighAuthLimitOverrides => new()
    {
        ["RateLimiting:AuthPermitPerMinute"] = "500",
    };

    [Fact]
    public async Task DeleteAccountAsync_WhenRefreshHoldsUserShareLock_WaitsOnUsersForUpdateFirst_WithNoDeadlock()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"del-after-refresh-{Guid.NewGuid():N}@example.com";
        var (userId, _, refreshCookie) = await RegisterWithSessionAsync(setupClient, email);

        var refreshAcquiredShareLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshPauseInterceptor = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("FOR SHARE", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => refreshAcquiredShareLock.TrySetResult(),
            gate: releaseRefresh.Task);

        var deleteRecorder = new SqlRecordingInterceptor();

        await using var refreshDb = CreatePostgresDb(refreshPauseInterceptor);
        await using var deleteDb = CreatePostgresDb(deleteRecorder);

        var refreshService = CreateAuthService(factory.Services, refreshDb, factory.Clock);
        var deleteService = CreateAuthService(factory.Services, deleteDb, factory.Clock);

        var refreshTask = Task.Run(async () =>
        {
            try
            {
                return await refreshService.RefreshAsync(
                    refreshCookie,
                    new ClientInfo("127.0.0.1", "RefreshWorker"),
                    CancellationToken.None);
            }
            finally
            {
                refreshAcquiredShareLock.TrySetResult();
            }
        });

        await refreshAcquiredShareLock.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (refreshTask.IsFaulted)
        {
            await refreshTask;
        }

        Task? deleteTask = null;
        try
        {
            deleteTask = Task.Run(() =>
                deleteService.DeleteAccountAsync(userId, "Str0ngPass!23", CancellationToken.None));

            // Prove deterministically via PostgreSQL pg_stat_activity that DeleteAccountAsync is actively waiting
            // on the users FOR UPDATE lock while RefreshAsync holds users FOR SHARE, BEFORE touching refresh_tokens.
            await WaitUntilPostgresLockWaitAsync(
                postgres.ConnectionString,
                queryPattern: "%FOR UPDATE%",
                timeout: TimeSpan.FromSeconds(10));

            deleteTask.IsCompleted.Should().BeFalse("DeleteAccountAsync must block on users FOR UPDATE before proceeding");
            deleteRecorder.Commands.Should().Contain(c => c.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase));
            deleteRecorder.Commands.Should().NotContain(c =>
                c.Contains("refresh_tokens", StringComparison.OrdinalIgnoreCase) &&
                c.Contains("UPDATE", StringComparison.OrdinalIgnoreCase),
                "DeleteAccountAsync must acquire users FOR UPDATE before locking/updating refresh_tokens");
        }
        finally
        {
            releaseRefresh.TrySetResult();
        }

        var refreshResult = await refreshTask.WaitAsync(TimeSpan.FromSeconds(15));
        await deleteTask!.WaitAsync(TimeSpan.FromSeconds(15));

        var forUpdateIndex = deleteRecorder.Commands.FindIndex(c => c.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase));
        var revokeTokensIndex = deleteRecorder.Commands.FindIndex(c =>
            c.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("refresh_tokens", StringComparison.OrdinalIgnoreCase));
        var deleteUserIndex = deleteRecorder.Commands.FindIndex(c =>
            c.Contains("DELETE", StringComparison.OrdinalIgnoreCase) &&
            c.Contains("users", StringComparison.OrdinalIgnoreCase));

        forUpdateIndex.Should().BeGreaterThanOrEqualTo(0);
        revokeTokensIndex.Should().BeGreaterThan(forUpdateIndex,
            "DeleteAccountAsync must lock users before revoking refresh_tokens");
        deleteUserIndex.Should().BeGreaterThan(revokeTokensIndex);

        using (var scope = factory.Services.CreateScope())
        {
            var verifyDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await verifyDb.Users.CountAsync(u => u.Id == userId)).Should().Be(0);
            (await verifyDb.RefreshTokens.CountAsync(t => t.UserId == userId)).Should().Be(0);
        }

        // The refresh token minted before DeleteAccountAsync committed must no longer be usable.
        using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var replayReq = CreateRefreshRequest(refreshResult.Item2);
        (await replayClient.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RefreshAsync_WhenDeleteAccountHoldsUsersForUpdate_WaitsAndRejectsCleanlyWithNoDeadlock()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var email = $"refresh-after-del-{Guid.NewGuid():N}@example.com";
        var (userId, _, refreshCookie) = await RegisterWithSessionAsync(setupClient, email);

        var deleteAcquiredForUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletePauseInterceptor = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => deleteAcquiredForUpdate.TrySetResult(),
            gate: releaseDelete.Task);

        await using var deleteDb = CreatePostgresDb(deletePauseInterceptor);
        await using var refreshDb = CreatePostgresDb();

        var deleteService = CreateAuthService(factory.Services, deleteDb, factory.Clock);
        var refreshService = CreateAuthService(factory.Services, refreshDb, factory.Clock);

        var deleteTask = Task.Run(async () =>
        {
            try
            {
                await deleteService.DeleteAccountAsync(userId, "Str0ngPass!23", CancellationToken.None);
            }
            finally
            {
                deleteAcquiredForUpdate.TrySetResult();
            }
        });

        await deleteAcquiredForUpdate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (deleteTask.IsFaulted)
        {
            await deleteTask;
        }

        Task<(AuthResponse, string, DateTimeOffset)>? refreshTask = null;
        try
        {
            refreshTask = Task.Run(() =>
                refreshService.RefreshAsync(refreshCookie, new ClientInfo("127.0.0.1", "RefreshWorker"), CancellationToken.None));

            await WaitUntilPostgresLockWaitAsync(
                postgres.ConnectionString,
                queryPattern: "%FOR SHARE%",
                timeout: TimeSpan.FromSeconds(10));

            refreshTask.IsCompleted.Should().BeFalse("RefreshAsync must block on users FOR SHARE while DeleteAccountAsync holds FOR UPDATE");
        }
        finally
        {
            releaseDelete.TrySetResult();
        }

        await deleteTask.WaitAsync(TimeSpan.FromSeconds(15));
        var refreshAct = async () => await refreshTask!.WaitAsync(TimeSpan.FromSeconds(15));
        var ex = (await refreshAct.Should().ThrowAsync<UnauthorizedException>()).Which;
        ex.Code.Should().Be("invalid_refresh_token");

        using var scope = factory.Services.CreateScope();
        var verifyDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.Users.CountAsync(u => u.Id == userId)).Should().Be(0);
        (await verifyDb.RefreshTokens.CountAsync(t => t.UserId == userId)).Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentHttp_DeleteAccount_And_Refresh_NeverDeadlocksOrReturns500()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);

        for (var i = 0; i < 5; i++)
        {
            using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var email = $"http-del-refresh-{i}-{Guid.NewGuid():N}@example.com";
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(setupClient, email);

            using var barrier = new CountdownEvent(2);
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var deleteTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = new HttpRequestMessage(HttpMethod.Delete, "/api/users/me")
                {
                    Content = JsonContent.Create(new DeleteAccountRequest("Str0ngPass!23"), options: Json),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Headers.Add(AuthController.ClientHeader, "web");
                req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
                barrier.Signal();
                await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
                using var res = await c.SendAsync(req);
                return res.StatusCode;
            });

            var refreshTask = Task.Run(async () =>
            {
                using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateRefreshRequest(refreshCookie);
                barrier.Signal();
                await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
                using var res = await c.SendAsync(req);
                string? mintedCookie = null;
                string? mintedAccessToken = null;
                if (res.StatusCode == HttpStatusCode.OK)
                {
                    mintedCookie = TryExtractRefreshCookie(res);
                    var auth = await res.Content.ReadFromJsonAsync<AuthResponse>(Json);
                    mintedAccessToken = auth?.AccessToken;
                }
                return (res.StatusCode, mintedCookie, mintedAccessToken);
            });

            try
            {
                barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            finally
            {
                startGate.TrySetResult();
            }

            var deleteStatus = await deleteTask;
            var refreshResult = await refreshTask;

            deleteStatus.Should().Be(HttpStatusCode.NoContent);
            refreshResult.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.CountAsync(u => u.Id == userId)).Should().Be(0);
                (await db.RefreshTokens.CountAsync(t => t.UserId == userId)).Should().Be(0);
            }

            if (refreshResult.mintedCookie is not null)
            {
                using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var replayReq = CreateRefreshRequest(refreshResult.mintedCookie);
                (await replayClient.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            if (refreshResult.mintedAccessToken is not null)
            {
                using var meClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                meClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refreshResult.mintedAccessToken);
                (await meClient.GetAsync("/api/users/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
        }
    }

    [Fact]
    public async Task RegisterAsync_ForcedPostgres23505Race_CreatesSingleUser_RollsBackLoserTx_AndThrowsConflict()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var ensureMigratedClient = factory.CreateClient();

        var suffix = Guid.NewGuid().ToString("N");
        var lowerEmail = $"dup-race-{suffix}@example.com";
        var upperEmail = $"DUP-RACE-{suffix}@example.com";

        using var insertBarrier = new CountdownEvent(2);
        var releaseInserts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var interceptorA = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO users", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: false,
            onHit: () => insertBarrier.Signal(),
            gate: releaseInserts.Task);
        var interceptorB = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO users", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: false,
            onHit: () => insertBarrier.Signal(),
            gate: releaseInserts.Task);

        await using var dbA = CreatePostgresDb(interceptorA);
        await using var dbB = CreatePostgresDb(interceptorB);
        var authA = CreateAuthService(factory.Services, dbA, factory.Clock);
        var authB = CreateAuthService(factory.Services, dbB, factory.Clock);

        var clientInfo = new ClientInfo("127.0.0.1", "RegisterRace");
        var taskA = Task.Run(() => RunRegisterOutcomeAsync(authA, lowerEmail, clientInfo));
        var taskB = Task.Run(() => RunRegisterOutcomeAsync(authB, upperEmail, clientInfo));

        try
        {
            insertBarrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue(
                "both concurrent RegisterAsync calls must pass Identity pre-checks and reach INSERT INTO users simultaneously");
        }
        finally
        {
            releaseInserts.TrySetResult();
        }

        var outcomes = await Task.WhenAll(taskA, taskB);
        var winners = outcomes.Where(o => o.Succeeded).ToList();
        var losers = outcomes.Where(o => !o.Succeeded).ToList();

        winners.Should().ContainSingle();
        losers.Should().ContainSingle();

        var loser = losers[0];
        loser.Exception.Should().BeOfType<ConflictException>();
        var conflict = (ConflictException)loser.Exception!;
        conflict.Code.Should().Be("email_taken");
        conflict.Message.Should().Be("An account with this email already exists.");

        // Losing DbContext must have rolled back/disposed its transaction and detached the failed ApplicationUser.
        var losingDb = outcomes[0].Succeeded ? dbB : dbA;
        losingDb.Database.CurrentTransaction.Should().BeNull();
        losingDb.ChangeTracker.Entries<ApplicationUser>()
            .Should().NotContain(e => e.State == EntityState.Added);
        (await losingDb.Users.AsNoTracking().CountAsync(u => u.NormalizedEmail == lowerEmail.ToUpperInvariant())).Should().Be(1);

        var winnerUserId = winners[0].AuthResponse!.User.Id;
        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await verifyDb.Users.CountAsync(u => u.NormalizedEmail == lowerEmail.ToUpperInvariant())).Should().Be(1);
        (await verifyDb.UserPreferences.CountAsync(p => p.UserId == winnerUserId)).Should().Be(1);
        (await verifyDb.UserRegions.CountAsync(r => r.UserId == winnerUserId)).Should().Be(1);
        (await verifyDb.NotificationPreferences.CountAsync(p => p.UserId == winnerUserId)).Should().Be(1);
        (await verifyDb.ReminderRules.CountAsync(r => r.UserId == winnerUserId)).Should().Be(1);
        (await verifyDb.RefreshTokens.CountAsync(t => t.UserId == winnerUserId)).Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentHttp_DuplicateRegistration_CreatesOneAccount_Returns201And409_WithNo500OrLeak()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        // Ensure WebApplicationFactory host startup and EF migrations complete before starting the concurrency barrier.
        using var warmupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var suffix = Guid.NewGuid().ToString("N");
        var baseEmail = $"http-dup-{suffix}@example.com";

        const int concurrency = 6;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(i => Task.Run(async () =>
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var email = i % 2 == 0 ? baseEmail : baseEmail.ToUpperInvariant();
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = await client.PostAsJsonAsync(
                "/api/auth/register",
                new RegisterRequest(email, "Str0ngPass!23", $"Race User {i}", "en", "UTC", "US"),
                Json);
            var body = await res.Content.ReadAsStringAsync();
            var hasRefreshCookie = TryExtractRefreshCookie(res) is not null;
            return (res.StatusCode, body, hasRefreshCookie);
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
        created[0].hasRefreshCookie.Should().BeTrue();

        conflicts.Should().HaveCount(concurrency - 1);
        foreach (var conflict in conflicts)
        {
            conflict.hasRefreshCookie.Should().BeFalse();
            using var doc = JsonDocument.Parse(conflict.body);
            doc.RootElement.GetProperty("code").GetString().Should().Be("email_taken");
            doc.RootElement.GetProperty("detail").GetString().Should().Be("An account with this email already exists.");
            conflict.body.Should().NotContainEquivalentOf("EmailIndex");
            conflict.body.Should().NotContainEquivalentOf(baseEmail);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Users.CountAsync(u => u.NormalizedEmail == baseEmail.ToUpperInvariant())).Should().Be(1);
    }

    [Fact]
    public async Task MarkSeasonWatchedAsync_ForcedPostgres23505Race_ConvergesWithoutDuplicates_AndPreservesTimestamps()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var setupClient = factory.CreateClient();
        var (userId, _) = await RegisterAsync(setupClient, $"season-23505-{Guid.NewGuid():N}@example.com");

        var tSeed = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var tEarlier = tSeed.AddDays(-5);
        var tOtherSeason = tSeed.AddDays(-2);
        var tRequest = tSeed.AddHours(1);
        factory.Clock.SetUtcNow(tRequest);

        var (showId, s1Episodes, s2Episodes) = await SeedShowWithSeasonsAsync(factory, userId, tSeed);

        // Pre-mark S01E01 and S02E01 watched to ensure existing timestamps and other seasons are preserved.
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.UserEpisodeProgress.AddRange(
                new UserEpisodeProgress { UserId = userId, EpisodeId = s1Episodes[0], IsWatched = true, WatchedAt = tEarlier },
                new UserEpisodeProgress { UserId = userId, EpisodeId = s2Episodes[0], IsWatched = true, WatchedAt = tOtherSeason });
            await seedDb.SaveChangesAsync();
        }

        using var saveBarrier = new CountdownEvent(2);
        var releaseSaves = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var gateA = new FirstSaveGateInterceptor(saveBarrier, releaseSaves.Task);
        var gateB = new FirstSaveGateInterceptor(saveBarrier, releaseSaves.Task);

        await using var dbA = CreatePostgresDb(gateA);
        await using var dbB = CreatePostgresDb(gateB);
        var serviceA = CreateProgressService(dbA, userId, factory.Clock);
        var serviceB = CreateProgressService(dbB, userId, factory.Clock);

        var taskA = Task.Run(() => serviceA.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(tRequest), CancellationToken.None));
        var taskB = Task.Run(() => serviceB.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(tRequest), CancellationToken.None));

        try
        {
            saveBarrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue(
                "both MarkSeasonWatchedAsync instances must reach SaveChangesAsync simultaneously to collide on PostgreSQL 23505");
        }
        finally
        {
            releaseSaves.TrySetResult();
        }

        var results = await Task.WhenAll(taskA, taskB);

        results.Should().OnlyContain(r => r.ShowId == showId && r.SeasonNumber == 1 && r.WatchedCount == 4 && r.TotalCount == 4);
        results.Select(r => r.AffectedCount).OrderBy(x => x).Should().Equal(0, 3);

        dbA.Database.CurrentTransaction.Should().BeNull();
        dbB.Database.CurrentTransaction.Should().BeNull();
        dbA.ChangeTracker.Entries<UserEpisodeProgress>().Should().NotContain(e => e.State == EntityState.Added);
        dbB.ChangeTracker.Entries<UserEpisodeProgress>().Should().NotContain(e => e.State == EntityState.Added);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var allRows = await verifyDb.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId)
            .ToListAsync();

        allRows.Should().HaveCount(5);
        allRows.Select(r => r.EpisodeId).Should().OnlyHaveUniqueItems();
        allRows.Single(r => r.EpisodeId == s1Episodes[0]).WatchedAt.Should().BeCloseTo(tEarlier, TimeSpan.FromMilliseconds(1));
        allRows.Single(r => r.EpisodeId == s2Episodes[0]).WatchedAt.Should().BeCloseTo(tOtherSeason, TimeSpan.FromMilliseconds(1));
        foreach (var epId in s1Episodes.Skip(1))
        {
            allRows.Single(r => r.EpisodeId == epId).WatchedAt.Should().BeCloseTo(tRequest, TimeSpan.FromMilliseconds(1));
        }
    }

    [Fact]
    public async Task ConcurrentHttp_MarkSeasonWatched_AllReturnOk_NoDuplicates_AndConsistentCounts()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient();
        var (userId, accessToken) = await RegisterAsync(setupClient, $"http-season-race-{Guid.NewGuid():N}@example.com");
        var (showId, s1Episodes, _) = await SeedShowWithSeasonsAsync(factory, userId, now);

        const int concurrency = 6;
        using var ready = new CountdownEvent(concurrency);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            ready.Signal();
            await startGate.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var res = await client.PutAsJsonAsync(
                $"/api/shows/{showId}/seasons/1/progress",
                new UpdateProgressRequest(now),
                Json);
            SeasonProgressDto? dto = null;
            string? errorBody = null;
            if (res.StatusCode == HttpStatusCode.OK)
            {
                dto = await res.Content.ReadFromJsonAsync<SeasonProgressDto>(Json);
            }
            else
            {
                errorBody = await res.Content.ReadAsStringAsync();
            }
            return (res.StatusCode, dto, errorBody);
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
            string.Join("; ", results.Where(r => r.StatusCode != HttpStatusCode.OK).Select(r => $"{r.StatusCode}: {r.errorBody}")));
        results.Should().OnlyContain(r => r.dto != null && r.dto.WatchedCount == 4 && r.dto.TotalCount == 4);
        results.Sum(r => r.dto!.AffectedCount).Should().Be(s1Episodes.Count);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.UserEpisodeProgress.AsNoTracking()
            .Where(p => p.UserId == userId && s1Episodes.Contains(p.EpisodeId))
            .ToListAsync();
        rows.Should().HaveCount(4);
        rows.Should().OnlyContain(r => r.IsWatched);
    }

    [Fact]
    public async Task MarkSeasonWatchedAsync_RacingWithSingleEpisodeWatch_AndOuterTransactionSavepoint_ConvergesCleanly()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighAuthLimitOverrides);
        using var setupClient = factory.CreateClient();
        var (userId, _) = await RegisterAsync(setupClient, $"season-single-race-{Guid.NewGuid():N}@example.com");

        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var tSingle = t0.AddMinutes(-30);
        var tSeason = t0.AddMinutes(5);
        factory.Clock.SetUtcNow(tSeason);

        var (showId, s1Episodes, _) = await SeedShowWithSeasonsAsync(factory, userId, t0, season1Count: 3);

        // 1. Race MarkSeasonWatchedAsync against a single-episode MarkWatchedAsync committed right before SaveChanges.
        await using (var db = CreatePostgresDb())
        {
            var racingDb = new RacingSaveDbContext(db, async () =>
            {
                await using var singleDb = CreatePostgresDb();
                var singleService = CreateProgressService(singleDb, userId, new StaticTimeProvider(tSingle));
                await singleService.MarkWatchedAsync(s1Episodes[0], new UpdateProgressRequest(tSingle), CancellationToken.None);
            });

            var seasonService = CreateProgressService(racingDb, userId, factory.Clock);
            var dto = await seasonService.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(tSeason), CancellationToken.None);

            dto.AffectedCount.Should().Be(2);
            dto.WatchedCount.Should().Be(3);
            dto.TotalCount.Should().Be(3);
        }

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await verifyDb.UserEpisodeProgress.AsNoTracking()
                .Where(p => p.UserId == userId && s1Episodes.Contains(p.EpisodeId))
                .ToDictionaryAsync(p => p.EpisodeId);
            rows.Should().HaveCount(3);
            rows[s1Episodes[0]].WatchedAt.Should().BeCloseTo(tSingle, TimeSpan.FromMilliseconds(1),
                "episode already marked by concurrent single-episode watch must retain its WatchedAt");
            rows[s1Episodes[1]].WatchedAt.Should().BeCloseTo(tSeason, TimeSpan.FromMilliseconds(1));
            rows[s1Episodes[2]].WatchedAt.Should().BeCloseTo(tSeason, TimeSpan.FromMilliseconds(1));
        }

        // 2. Verify savepoint rollback inside an active outer transaction prevents PostgreSQL 25P02.
        var (show2Id, show2S1, _) = await SeedShowWithSeasonsAsync(factory, userId, t0, season1Count: 2);
        await using (var outerDb = CreatePostgresDb())
        {
            await using var outerTx = await outerDb.Database.BeginTransactionAsync();
            var racingOuterDb = new RacingSaveDbContext(outerDb, async () =>
            {
                await using var otherDb = CreatePostgresDb();
                otherDb.UserEpisodeProgress.Add(new UserEpisodeProgress
                {
                    UserId = userId,
                    EpisodeId = show2S1[0],
                    IsWatched = true,
                    WatchedAt = tSingle,
                });
                await otherDb.SaveChangesAsync();
            });

            var seasonService = CreateProgressService(racingOuterDb, userId, factory.Clock);
            var dto = await seasonService.MarkSeasonWatchedAsync(show2Id, 1, new UpdateProgressRequest(tSeason), CancellationToken.None);
            await outerTx.CommitAsync();

            dto.AffectedCount.Should().Be(1);
            dto.WatchedCount.Should().Be(2);
            dto.TotalCount.Should().Be(2);
        }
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

    private static AuthService CreateAuthService(IServiceProvider rootServices, AppDbContext db, TimeProvider clock)
    {
        using var scope = rootServices.CreateScope();
        var sp = scope.ServiceProvider;
        var store = new UserStore<ApplicationUser, IdentityRole<Guid>, AppDbContext, Guid>(db);
        var userManager = new UserManager<ApplicationUser>(
            store,
            sp.GetRequiredService<IOptions<IdentityOptions>>(),
            sp.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
            sp.GetServices<IUserValidator<ApplicationUser>>(),
            sp.GetServices<IPasswordValidator<ApplicationUser>>(),
            sp.GetRequiredService<ILookupNormalizer>(),
            sp.GetRequiredService<IdentityErrorDescriber>(),
            rootServices,
            sp.GetRequiredService<ILogger<UserManager<ApplicationUser>>>());

        return new AuthService(
            userManager,
            db,
            sp.GetRequiredService<IOptions<JwtOptions>>(),
            sp.GetRequiredService<IOptions<AppOptions>>(),
            sp.GetRequiredService<IEmailSender>(),
            clock,
            sp.GetRequiredService<ILogger<AuthService>>());
    }

    private static ProgressService CreateProgressService(IAppDbContext db, Guid userId, TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var reminders = new ReminderScheduler(db, contexts, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance);
        return new ProgressService(db, new FixedCurrentUser(userId), contexts, clock, reminders);
    }

    private static async Task WaitUntilPostgresLockWaitAsync(string connectionString, string queryPattern, TimeSpan timeout)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*)
                FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND state = 'active'
                  AND wait_event_type = 'Lock'
                  AND query ILIKE @pattern
                """;
            cmd.Parameters.AddWithValue("pattern", queryPattern);
            var count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            if (count > 0)
            {
                return;
            }

            await Task.Delay(15);
        }

        throw new TimeoutException($"Timed out after {timeout} waiting for PostgreSQL lock wait matching '{queryPattern}'.");
    }

    private static async Task<(bool Succeeded, AuthResponse? AuthResponse, Exception? Exception)> RunRegisterOutcomeAsync(
        AuthService auth,
        string email,
        ClientInfo client)
    {
        try
        {
            var (response, _, _) = await auth.RegisterAsync(
                new RegisterRequest(email, "Str0ngPass!23", "Race User", "en", "UTC", "US"),
                client,
                CancellationToken.None);
            return (true, response, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex);
        }
    }

    private static async Task<(Guid UserId, string AccessToken, string RefreshCookie)> RegisterWithSessionAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Concurrency User", "en", "UTC", "US"),
            Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        var cookie = TryExtractRefreshCookie(res);
        cookie.Should().NotBeNullOrWhiteSpace();
        return (auth.User.Id, auth.AccessToken, cookie!);
    }

    private static async Task<(Guid UserId, string AccessToken)> RegisterAsync(HttpClient client, string email)
    {
        var (userId, accessToken, _) = await RegisterWithSessionAsync(client, email);
        return (userId, accessToken);
    }

    private static async Task<(Guid ShowId, List<Guid> Season1EpisodeIds, List<Guid> Season2EpisodeIds)> SeedShowWithSeasonsAsync(
        EpisodeAlertApiFactory factory,
        Guid userId,
        DateTimeOffset now,
        int season1Count = 4)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (!await db.ReminderRules.AnyAsync(r => r.UserId == userId && r.IsEnabled))
        {
            db.ReminderRules.Add(new ReminderRule
            {
                UserId = userId,
                OffsetMinutes = 60,
                IsEnabled = true,
                NotificationChannel = NotificationChannel.InApp,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        var show = new Show
        {
            Title = $"Concurrency Show {Guid.NewGuid():N}",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var s2 = new Season { ShowId = show.Id, SeasonNumber = 2, Name = "Season 2" };
        show.Seasons.AddRange([s1, s2]);

        var s1Eps = Enumerable.Range(1, season1Count)
            .Select(n => new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = n, Name = $"S01E{n:00}" })
            .ToList();
        var s2Eps = Enumerable.Range(1, 2)
            .Select(n => new Episode { ShowId = show.Id, SeasonId = s2.Id, SeasonNumber = 2, EpisodeNumber = n, Name = $"S02E{n:00}" })
            .ToList();

        show.Episodes.AddRange(s1Eps);
        show.Episodes.AddRange(s2Eps);

        db.Shows.Add(show);
        await db.SaveChangesAsync();
        return (show.Id, s1Eps.Select(e => e.Id).ToList(), s2Eps.Select(e => e.Id).ToList());
    }

    private static HttpRequestMessage CreateRefreshRequest(string refreshCookieValue)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookieValue}");
        return req;
    }

    private static string? TryExtractRefreshCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return null;

        var prefix = $"{AuthController.RefreshCookieName}=";
        var match = setCookies.FirstOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal));
        if (match is null)
            return null;

        var start = prefix.Length;
        var end = match.IndexOf(';', start);
        var value = end >= 0 ? match[start..end] : match[start..];
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class StaticTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class SqlRecordingInterceptor : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _commands = new();
        public List<string> Commands => _commands.ToList();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            _commands.Enqueue(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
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

        public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            await MaybeGateBeforeAsync(command);
            return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<object?> ScalarExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            object? result,
            CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FirstSaveGateInterceptor(CountdownEvent barrier, Task gate) : SaveChangesInterceptor
    {
        private int _triggered;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                barrier.Signal();
                await gate.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class RacingSaveDbContext(AppDbContext inner, Func<Task> beforeFirstSave) : IAppDbContext
    {
        private bool _triggered;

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
        public Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade Database => inner.Database;
        public IQueryable<UserInfo> UserInfos => inner.UserInfos;

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!_triggered)
            {
                _triggered = true;
                await beforeFirstSave();
            }

            return await inner.SaveChangesAsync(cancellationToken);
        }

        public void Detach(object entity) => inner.Detach(entity);

        public void ClearChangeTracker() => inner.ClearChangeTracker();

        public bool IsUniqueConstraintViolation(DbUpdateException exception) =>
            inner.IsUniqueConstraintViolation(exception);

        public bool IsUniqueConstraintViolation(
            DbUpdateException exception,
            string constraintName,
            params string[] additionalConstraintNames) =>
            inner.IsUniqueConstraintViolation(exception, constraintName, additionalConstraintNames);

        public IQueryable<UserShow> FilterUserShowsByTitle(IQueryable<UserShow> query, string searchTerm) =>
            inner.FilterUserShowsByTitle(query, searchTerm);
    }
}
