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
using FluentAssertions;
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

public sealed class Cycle11AccountConcurrencyIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string DefaultPassword = "Str0ngPass!23";
    private const string NewPassword = "N3wStr0ngPass!45";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private static Dictionary<string, string?> HighRateLimitOverrides => new()
    {
        ["RateLimiting:GlobalPermitPerMinute"] = "5000",
        ["RateLimiting:AuthPermitPerMinute"] = "500",
        ["RateLimiting:UserImportPermitPerMinute"] = "500",
        ["RateLimiting:NotificationsDevicesPermitPerMinute"] = "500",
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("real PostgreSQL 17 is required for Cycle 11 Task 3.1 concurrency verification");
    }

    [Fact]
    public async Task C10NewH4_1_DeleteAccount_Vs_PreferenceUpdates_DeterministicLockOrderAndHttpBarriers_ProduceZeroDeadlocksAndZeroOrphans()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        // A. Deterministic gate: pause UpdatePreferences after Tier 1 FOR SHARE while updating child rows,
        // proving DeleteAccount waits on Tier 1 FOR UPDATE in pg_stat_activity with zero 40P01 deadlocks.
        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (gatedUserId, _, _) = await RegisterWithSessionAsync(setupClient, $"del-prefs-gate-{Guid.NewGuid():N}@example.com");

        var childWriteDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrefs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefsGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("UPDATE user_preferences", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => childWriteDone.TrySetResult(),
            gate: releasePrefs.Task);

        await using var prefsDb = CreatePostgresDb(prefsGate);
        await using var deleteDb = CreatePostgresDb();
        var prefsService = CreateUserProfileService(prefsDb, gatedUserId, factory.Clock);
        var deleteService = CreateAuthService(factory.Services, deleteDb, factory.Clock);

        var prefsTask = Task.Run(async () =>
        {
            try
            {
                return await prefsService.UpdatePreferencesAsync(
                    new PreferencesDto("tr", "Europe/Istanbul", "TR", ThemePreference.Dark, true, "22:00", "07:00"),
                    CancellationToken.None);
            }
            finally
            {
                childWriteDone.TrySetResult();
            }
        });

        await childWriteDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (prefsTask.IsFaulted) await prefsTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => deleteService.DeleteAccountAsync(gatedUserId, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
            delTask.IsCompleted.Should().BeFalse("DeleteAccount must wait on users FOR UPDATE until FOR SHARE commits");
        }
        finally
        {
            releasePrefs.TrySetResult();
        }

        try
        {
            await prefsTask.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (NotFoundException)
        {
            // Expected if DeleteAccountAsync committed right after UpdatePreferencesAsync committed and before post-commit GetAsync(ct).
        }
        await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        await AssertNoOrphanedUserDataAsync(factory, gatedUserId);

        // B. Coordinated multi-round HTTP barrier race
        for (var i = 0; i < 4; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-prefs-http-{i}-{Guid.NewGuid():N}@example.com");

            using var barrier = new CountdownEvent(2);
            var delHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var prefsHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(
                    HttpMethod.Put,
                    "/api/users/me/preferences",
                    new PreferencesDto("tr", "Europe/Istanbul", "TR", ThemePreference.Dark, false, "23:00", "07:00"),
                    accessToken,
                    refreshCookie,
                    includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delHttp, prefsHttp);
            results[0].StatusCode.Should().Be(HttpStatusCode.NoContent);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C10NewH4_2_DeleteAccount_Vs_RegionUpdates_DeterministicDeletePauseAndBarriers_ProduceZeroDeadlocksAndZeroOrphans()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        // Deterministic gate: pause UpdateRegions right AFTER DELETE FROM user_regions (historically inverted FK lock window).
        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (gatedUserId, _, _) = await RegisterWithSessionAsync(setupClient, $"del-reg-gate-{Guid.NewGuid():N}@example.com");

        var deleteRegionsHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRegions = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var regionsGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("DELETE FROM user_regions", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => deleteRegionsHit.TrySetResult(),
            gate: releaseRegions.Task);

        await using var regDb = CreatePostgresDb(regionsGate);
        await using var delDb = CreatePostgresDb();
        var regService = CreateUserProfileService(regDb, gatedUserId, factory.Clock);
        var delService = CreateAuthService(factory.Services, delDb, factory.Clock);

        var regTask = Task.Run(async () =>
        {
            try
            {
                return await regService.UpdateRegionsAsync(new UpdateRegionsRequest("GB", ["TR", "JP"]), CancellationToken.None);
            }
            finally
            {
                deleteRegionsHit.TrySetResult();
            }
        });

        await deleteRegionsHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (regTask.IsFaulted) await regTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => delService.DeleteAccountAsync(gatedUserId, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
            delTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseRegions.TrySetResult();
        }

        try
        {
            await regTask.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (NotFoundException)
        {
        }
        await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        await AssertNoOrphanedUserDataAsync(factory, gatedUserId);

        for (var i = 0; i < 4; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-reg-http-{i}-{Guid.NewGuid():N}@example.com");

            using var barrier = new CountdownEvent(2);
            var delHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var regHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(
                    HttpMethod.Put,
                    "/api/users/me/regions",
                    new UpdateRegionsRequest("DE", ["FR"]),
                    accessToken,
                    refreshCookie,
                    includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delHttp, regHttp);
            results[0].StatusCode.Should().Be(HttpStatusCode.NoContent);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C10NewH4_3_DeleteAccount_Vs_MarkSeasonWatched_ProducesZeroDeadlocksAndZeroOrphans()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (gatedUserId, _, _) = await RegisterWithSessionAsync(setupClient, $"del-season-gate-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithEpisodesAsync(factory, gatedUserId, now);

        var progressLockHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO user_episode_progress", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => progressLockHit.TrySetResult(),
            gate: releaseProgress.Task);

        await using var progDb = CreatePostgresDb(progressGate);
        await using var delDb = CreatePostgresDb();
        var progService = CreateProgressService(progDb, gatedUserId, factory.Clock);
        var delService = CreateAuthService(factory.Services, delDb, factory.Clock);

        var progTask = Task.Run(async () =>
        {
            try
            {
                return await progService.MarkSeasonWatchedAsync(showId, 1, new UpdateProgressRequest(now), CancellationToken.None);
            }
            finally
            {
                progressLockHit.TrySetResult();
            }
        });

        await progressLockHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (progTask.IsFaulted) await progTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => delService.DeleteAccountAsync(gatedUserId, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
            delTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseProgress.TrySetResult();
        }

        try
        {
            await progTask.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (NotFoundException)
        {
        }
        await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        await AssertNoOrphanedUserDataAsync(factory, gatedUserId);

        for (var i = 0; i < 4; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-season-http-{i}-{Guid.NewGuid():N}@example.com");
            var loopShowId = await SeedShowWithEpisodesAsync(factory, userId, now);

            using var barrier = new CountdownEvent(2);
            var delHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var markHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(
                    HttpMethod.Put,
                    $"/api/shows/{loopShowId}/seasons/1/progress",
                    new UpdateProgressRequest(now),
                    accessToken,
                    refreshCookie,
                    includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delHttp, markHttp);
            results[0].StatusCode.Should().Be(HttpStatusCode.NoContent);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C10NewH4_4_DeleteAccount_Vs_UserImport_ProducesZeroDeadlocksAndZeroOrphans()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (gatedUserId, _, _) = await RegisterWithSessionAsync(setupClient, $"del-import-gate-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithEpisodesAsync(factory, gatedUserId, now);

        var importWriteHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseImport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var importGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO user_episode_progress", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => importWriteHit.TrySetResult(),
            gate: releaseImport.Task);

        await using var importDb = CreatePostgresDb(importGate);
        await using var delDb = CreatePostgresDb();
        var importService = CreateUserImportService(importDb, gatedUserId, factory.Clock);
        var delService = CreateAuthService(factory.Services, delDb, factory.Clock);

        var importReq = new UserImportRequest(
            1,
            [new ImportShowItemDto(showId, null, TrackingStatus.Watching, true, false, now, null)],
            [
                new ImportWatchedEpisodeDto(null, showId, 1, 1, now),
                new ImportWatchedEpisodeDto(null, showId, 1, 2, now),
            ]);

        var importTask = Task.Run(async () =>
        {
            try
            {
                return await importService.ImportAsync(importReq, dryRun: false, CancellationToken.None);
            }
            finally
            {
                importWriteHit.TrySetResult();
            }
        });

        await importWriteHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (importTask.IsFaulted) await importTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => delService.DeleteAccountAsync(gatedUserId, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
            delTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseImport.TrySetResult();
        }

        try
        {
            await importTask.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (NotFoundException)
        {
        }
        await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        await AssertNoOrphanedUserDataAsync(factory, gatedUserId);

        for (var i = 0; i < 4; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-import-http-{i}-{Guid.NewGuid():N}@example.com");
            var loopShowId = await SeedShowWithEpisodesAsync(factory, userId, now);
            var loopImport = new UserImportRequest(
                1,
                [new ImportShowItemDto(loopShowId, null, TrackingStatus.Watching, false, false, now, null)],
                [new ImportWatchedEpisodeDto(null, loopShowId, 1, 1, now)]);

            using var barrier = new CountdownEvent(2);
            var delHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var importHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(HttpMethod.Post, "/api/users/me/import", loopImport, accessToken, refreshCookie, includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delHttp, importHttp);
            results[0].StatusCode.Should().Be(HttpStatusCode.NoContent);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C10NewH4_5_DeleteAccount_Vs_Refresh_RevokesTokensAndRejectsReplay()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        for (var i = 0; i < 6; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-refresh-c11-{i}-{Guid.NewGuid():N}@example.com");

            using var barrier = new CountdownEvent(2);
            var delTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var refreshTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateRefreshRequest(refreshCookie);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delTask, refreshTask);
            results[0].StatusCode.Should().Be(HttpStatusCode.NoContent);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized);
            await AssertNoOrphanedUserDataAsync(factory, userId);

            if (TryExtractRefreshCookie(results[1]) is { } rotated)
            {
                using var replayClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var replayReq = CreateRefreshRequest(rotated);
                (await replayClient.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }
        }
    }

    [Fact]
    public async Task C10NewH4_6_DeleteAccount_Vs_LogoutAll_AvoidsConcurrency500AndLeavesNoOrphans()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        // Deterministic gate: pause LogoutAll holding users FOR UPDATE, forcing DeleteAccount to wait and observe already-deleted or live cleanly.
        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (gatedUserId, _, _) = await RegisterWithSessionAsync(setupClient, $"del-logout-gate-{Guid.NewGuid():N}@example.com");

        var lockHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logoutGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => lockHit.TrySetResult(),
            gate: releaseLock.Task);

        await using var logoutDb = CreatePostgresDb(logoutGate);
        await using var delDb = CreatePostgresDb();
        var logoutService = CreateAuthService(factory.Services, logoutDb, factory.Clock);
        var delService = CreateAuthService(factory.Services, delDb, factory.Clock);

        var logoutTask = Task.Run(async () =>
        {
            try
            {
                await logoutService.LogoutAllAsync(gatedUserId, CancellationToken.None);
            }
            finally
            {
                lockHit.TrySetResult();
            }
        });

        await lockHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (logoutTask.IsFaulted) await logoutTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => delService.DeleteAccountAsync(gatedUserId, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
            delTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseLock.TrySetResult();
        }

        await logoutTask.WaitAsync(TimeSpan.FromSeconds(15));
        await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        await AssertNoOrphanedUserDataAsync(factory, gatedUserId);

        for (var i = 0; i < 6; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-logout-http-{i}-{Guid.NewGuid():N}@example.com");

            using var barrier = new CountdownEvent(2);
            var delHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var logoutAllHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout-all");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Headers.Add(AuthController.ClientHeader, "web");
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delHttp, logoutAllHttp);
            results[0].StatusCode.Should().Be(HttpStatusCode.NoContent);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C10NewH4_7_DeleteAccount_Vs_ChangePassword_ReverifiesPasswordAfterLockAndAvoids500()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        // A. Deterministic gate: ChangePassword commits new password while DeleteAccount waits with OLD password.
        // DeleteAccount must re-check PasswordHash inside tx and reject stale password with 400 (not delete!).
        using var setupClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (gatedUserId, _, _) = await RegisterWithSessionAsync(setupClient, $"del-chgpwd-gate-{Guid.NewGuid():N}@example.com");

        var chgLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chgGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => chgLocked.TrySetResult(),
            gate: releaseChg.Task);

        await using var chgDb = CreatePostgresDb(chgGate);
        await using var delDb = CreatePostgresDb();
        var chgService = CreateAuthService(factory.Services, chgDb, factory.Clock);
        var delService = CreateAuthService(factory.Services, delDb, factory.Clock);

        var chgTask = Task.Run(async () =>
        {
            try
            {
                return await chgService.ChangePasswordAsync(
                    gatedUserId,
                    new ChangePasswordRequest(DefaultPassword, NewPassword),
                    new ClientInfo("127.0.0.1", "ChgWorker"),
                    CancellationToken.None);
            }
            finally
            {
                chgLocked.TrySetResult();
            }
        });

        await chgLocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (chgTask.IsFaulted) await chgTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => delService.DeleteAccountAsync(gatedUserId, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseChg.TrySetResult();
        }

        await chgTask.WaitAsync(TimeSpan.FromSeconds(15));
        var delAct = async () => await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        var valEx = (await delAct.Should().ThrowAsync<AppValidationException>()).Which;
        valEx.Errors.Should().ContainKey("currentPassword");

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await verifyDb.Users.CountAsync(u => u.Id == gatedUserId)).Should().Be(1,
                "account must NOT be deleted with an obsolete password after ChangePassword committed");
        }

        // B. Coordinated HTTP race: DeleteAccount (old password) vs ChangePassword
        for (var i = 0; i < 6; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-chgpwd-http-{i}-{Guid.NewGuid():N}@example.com");

            using var barrier = new CountdownEvent(2);
            var delHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var chgHttp = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = CreateAuthedJsonRequest(
                    HttpMethod.Post,
                    "/api/auth/change-password",
                    new ChangePasswordRequest(DefaultPassword, NewPassword),
                    accessToken,
                    refreshCookie,
                    includeCsrf: true);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(delHttp, chgHttp);
            results[0].StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.BadRequest);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);

            if (results[0].StatusCode == HttpStatusCode.NoContent)
            {
                await AssertNoOrphanedUserDataAsync(factory, userId);
            }
        }
    }

    [Fact]
    public async Task C10NewH4_8_SimultaneousDeleteAccount_IsIdempotentAndProducesZero500sAndZeroOrphans()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        for (var i = 0; i < 6; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(c, $"del-twice-{i}-{Guid.NewGuid():N}@example.com");

            using var barrier = new CountdownEvent(2);
            var t1 = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });
            var t2 = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                SignalAndWait(barrier);
                return await SendDeleteAccountAsync(hc, accessToken, refreshCookie);
            });

            var results = await Task.WhenAll(t1, t2);
            results.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.NoContent || r.StatusCode == HttpStatusCode.Unauthorized);
            results.Should().Contain(r => r.StatusCode == HttpStatusCode.NoContent);
            await AssertNoOrphanedUserDataAsync(factory, userId);
        }
    }

    [Fact]
    public async Task C10NewM2_9_ConcurrentIdentityMutations_AndRevokeVsRefresh_NeverThrowConcurrency500OrSurviveRevocation()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);

        // A. Concurrent Identity mutations (UpdateDisplayName + LogoutAll + UpdateDisplayName) on the same user
        for (var i = 0; i < 5; i++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, _, refreshCookie) = await RegisterWithSessionAsync(setup, $"id-conc-{i}-{Guid.NewGuid():N}@example.com");

            await using var db1 = CreatePostgresDb();
            await using var db2 = CreatePostgresDb();
            await using var db3 = CreatePostgresDb();
            var auth1 = CreateAuthService(factory.Services, db1, factory.Clock);
            var auth2 = CreateAuthService(factory.Services, db2, factory.Clock);
            var auth3 = CreateAuthService(factory.Services, db3, factory.Clock);

            using var barrier = new CountdownEvent(3);
            var rename1 = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await auth1.UpdateDisplayNameAsync(userId, "Updated Name A", CancellationToken.None);
            });
            var rename2 = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                return await auth2.UpdateDisplayNameAsync(userId, "Updated Name B", CancellationToken.None);
            });
            var logoutAll = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth3.LogoutAllAsync(userId, CancellationToken.None);
            });

            await Task.WhenAll(rename1, rename2, logoutAll);

            using var replay = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var replayReq = CreateRefreshRequest(refreshCookie);
            (await replay.SendAsync(replayReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // B. Concurrent RefreshAsync vs RevokeSessionAsync (C10-NEW-M2): revoked family must never survive
        for (var i = 0; i < 6; i++)
        {
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, accessToken, refreshCookie) = await RegisterWithSessionAsync(setup, $"rev-vs-ref-{i}-{Guid.NewGuid():N}@example.com");

            Guid familyId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                familyId = await db.RefreshTokens.Where(t => t.UserId == userId).Select(t => t.FamilyId).SingleAsync();
            }

            using var barrier = new CountdownEvent(2);
            var refreshTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                using var req = CreateRefreshRequest(refreshCookie);
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });
            var revokeTask = Task.Run(async () =>
            {
                using var hc = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/auth/sessions/{familyId}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Headers.Add(AuthController.ClientHeader, "web");
                SignalAndWait(barrier);
                return await hc.SendAsync(req);
            });

            var results = await Task.WhenAll(refreshTask, revokeTask);
            results[0].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Unauthorized);
            results[1].StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.NotFound);

            using var checkScope = factory.Services.CreateScope();
            var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var activeFamilyTokens = await checkDb.RefreshTokens.AsNoTracking()
                .CountAsync(t => t.UserId == userId && t.FamilyId == familyId && t.RevokedAt == null);
            activeFamilyTokens.Should().Be(0, "a revoked session family must have zero active tokens regardless of race outcome");
        }

        // C. Concurrent failed/succeeded LoginAsync + ChangePasswordAsync (validates no FOR SHARE -> FOR UPDATE upgrade deadlock)
        for (var i = 0; i < 4; i++)
        {
            var raceEmail = $"login-upgrade-{i}-{Guid.NewGuid():N}@example.com";
            using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (userId, _, _) = await RegisterWithSessionAsync(setup, raceEmail);

            await using var db1 = CreatePostgresDb();
            await using var db2 = CreatePostgresDb();
            await using var db3 = CreatePostgresDb();
            var auth1 = CreateAuthService(factory.Services, db1, factory.Clock);
            var auth2 = CreateAuthService(factory.Services, db2, factory.Clock);
            var auth3 = CreateAuthService(factory.Services, db3, factory.Clock);

            using var barrier = new CountdownEvent(3);
            var loginOk1 = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                try
                {
                    await auth1.LoginAsync(new LoginRequest(raceEmail, DefaultPassword), new ClientInfo("127.0.0.1", "T1"), CancellationToken.None);
                    return (int)HttpStatusCode.OK;
                }
                catch (UnauthorizedException)
                {
                    return (int)HttpStatusCode.Unauthorized;
                }
            });
            var loginWrong = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                try
                {
                    await auth2.LoginAsync(new LoginRequest(raceEmail, "WrongPass!99"), new ClientInfo("127.0.0.1", "T2"), CancellationToken.None);
                    return (int)HttpStatusCode.OK;
                }
                catch (UnauthorizedException)
                {
                    return (int)HttpStatusCode.Unauthorized;
                }
            });
            var changePwd = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await auth3.ChangePasswordAsync(userId, new ChangePasswordRequest(DefaultPassword, NewPassword), new ClientInfo("127.0.0.1", "T3"), CancellationToken.None);
                return (int)HttpStatusCode.NoContent;
            });

            var outcomes = await Task.WhenAll(loginOk1, loginWrong, changePwd);
            outcomes[0].Should().BeOneOf((int)HttpStatusCode.OK, (int)HttpStatusCode.Unauthorized);
            outcomes[1].Should().Be((int)HttpStatusCode.Unauthorized);
            outcomes[2].Should().Be((int)HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task C10NewH4_10_ConcurrentSameEndpoint_RegisterDevice_AndDeleteAccount_UseSavepointSafelyWithout25P02OrDeadlocks()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        using var c1 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var c2 = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (userA, _, _) = await RegisterWithSessionAsync(c1, $"dev-a-{Guid.NewGuid():N}@example.com");
        var (userB, _, _) = await RegisterWithSessionAsync(c2, $"dev-b-{Guid.NewGuid():N}@example.com");

        const string validP256dh = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U";
        const string validAuth = "tBHItJI5svbpez7KI4CCXg";
        var sharedEndpoint = $"https://push.example.test/c11-shared/{Guid.NewGuid():N}";
        var reqDto = new RegisterDeviceRequest(DeviceType.WebPush, sharedEndpoint, new PushKeysDto(validP256dh, validAuth), "SavepointTest/1.0");

        // A. Force both different users past SELECT notification_devices == null BEFORE either executes INSERT,
        // deterministically triggering PostgreSQL 23505 inside the explicit RegisterDeviceAsync transaction (proving savepoint avoids 25P02).
        using var insertBarrier = new CountdownEvent(2);
        var interceptorA = new BarrierBeforePredicateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO notification_devices", StringComparison.OrdinalIgnoreCase),
            insertBarrier);
        var interceptorB = new BarrierBeforePredicateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO notification_devices", StringComparison.OrdinalIgnoreCase),
            insertBarrier);

        await using var dbA = CreatePostgresDb(interceptorA);
        await using var dbB = CreatePostgresDb(interceptorB);
        var svcA = CreateNotificationSettingsService(factory.Services, dbA, userA, factory.Clock);
        var svcB = CreateNotificationSettingsService(factory.Services, dbB, userB, factory.Clock);

        var tA = Task.Run(() => svcA.RegisterDeviceAsync(reqDto, CancellationToken.None));
        var tB = Task.Run(() => svcB.RegisterDeviceAsync(reqDto, CancellationToken.None));
        var devices = await Task.WhenAll(tA, tB);
        devices.Should().HaveCount(2);
        devices[0].Id.Should().Be(devices[1].Id, "savepoint recovery must resolve the winning NotificationDevice row without 25P02");

        // B. Deterministic DeleteAccount vs RegisterDevice serialization + zero orphans
        var prefsUpdateHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var regGate = new SqlGateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO notification_devices", StringComparison.OrdinalIgnoreCase),
            pauseAfterExecution: true,
            onHit: () => prefsUpdateHit.TrySetResult(),
            gate: releaseReg.Task);

        await using var gateDb = CreatePostgresDb(regGate);
        await using var delDb = CreatePostgresDb();
        var gateSvc = CreateNotificationSettingsService(factory.Services, gateDb, userA, factory.Clock);
        var delSvc = CreateAuthService(factory.Services, delDb, factory.Clock);

        var regTask = Task.Run(async () =>
        {
            try
            {
                return await gateSvc.RegisterDeviceAsync(
                    new RegisterDeviceRequest(DeviceType.WebPush, $"https://push.example.test/c11-del/{Guid.NewGuid():N}",
                        new PushKeysDto(validP256dh, validAuth), "DelRace/1.0"),
                    CancellationToken.None);
            }
            finally
            {
                prefsUpdateHit.TrySetResult();
            }
        });

        await prefsUpdateHit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (regTask.IsFaulted) await regTask;

        Task? delTask = null;
        try
        {
            delTask = Task.Run(() => delSvc.DeleteAccountAsync(userA, DefaultPassword, CancellationToken.None));
            await WaitUntilPostgresLockWaitAsync(postgres.ConnectionString, "%FOR UPDATE%", TimeSpan.FromSeconds(10));
            delTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            releaseReg.TrySetResult();
        }

        try { await regTask.WaitAsync(TimeSpan.FromSeconds(15)); } catch (NotFoundException) { }
        await delTask!.WaitAsync(TimeSpan.FromSeconds(15));
        await AssertNoOrphanedUserDataAsync(factory, userA);
    }

    [Fact]
    public async Task C10NewH4_11_ConcurrentSameEpisode_MarkWatched_Unmark_AndDeleteAccount_UseSavepointSafelyWithout25P02()
    {
        RequireRealPostgres();
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, HighRateLimitOverrides);
        var now = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        factory.Clock.SetUtcNow(now);

        using var setup = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var (userId, _, _) = await RegisterWithSessionAsync(setup, $"ep-savepoint-{Guid.NewGuid():N}@example.com");
        var showId = await SeedShowWithEpisodesAsync(factory, userId, now);
        Guid episodeId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            episodeId = await db.Episodes.Where(e => e.ShowId == showId).Select(e => e.Id).FirstAsync();
        }

        // A. Two concurrent MarkWatchedAsync for SAME user + SAME episode colliding on 23505 inside tx -> savepoint avoids 25P02
        using var insertBarrier = new CountdownEvent(2);
        var int1 = new BarrierBeforePredicateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO user_episode_progress", StringComparison.OrdinalIgnoreCase),
            insertBarrier);
        var int2 = new BarrierBeforePredicateInterceptor(
            cmd => cmd.CommandText.Contains("INSERT INTO user_episode_progress", StringComparison.OrdinalIgnoreCase),
            insertBarrier);

        await using var db1 = CreatePostgresDb(int1);
        await using var db2 = CreatePostgresDb(int2);
        var svc1 = CreateProgressService(db1, userId, factory.Clock);
        var svc2 = CreateProgressService(db2, userId, factory.Clock);

        var w1 = Task.Run(() => svc1.MarkWatchedAsync(episodeId, new UpdateProgressRequest(now), CancellationToken.None));
        var w2 = Task.Run(() => svc2.MarkWatchedAsync(episodeId, new UpdateProgressRequest(now.AddMinutes(5)), CancellationToken.None));
        var results = await Task.WhenAll(w1, w2);
        results.Should().HaveCount(2);

        // B. Coordinated race: MarkWatchedAsync + UnmarkAsync + DeleteAccountAsync -> zero 25P02, zero 40P01, zero orphans
        for (var i = 0; i < 4; i++)
        {
            using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var (raceUserId, _, _) = await RegisterWithSessionAsync(c, $"ep-del-race-{i}-{Guid.NewGuid():N}@example.com");
            var raceShowId = await SeedShowWithEpisodesAsync(factory, raceUserId, now);
            Guid raceEpId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                raceEpId = await db.Episodes.Where(e => e.ShowId == raceShowId).Select(e => e.Id).FirstAsync();
            }

            await using var mDb = CreatePostgresDb();
            await using var uDb = CreatePostgresDb();
            await using var dDb = CreatePostgresDb();
            var mSvc = CreateProgressService(mDb, raceUserId, factory.Clock);
            var uSvc = CreateProgressService(uDb, raceUserId, factory.Clock);
            var dSvc = CreateAuthService(factory.Services, dDb, factory.Clock);

            using var barrier = new CountdownEvent(3);
            var markTask = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                try
                {
                    await mSvc.MarkWatchedAsync(raceEpId, new UpdateProgressRequest(now), CancellationToken.None);
                }
                catch (NotFoundException) { }
            });
            var unmarkTask = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await uSvc.UnmarkAsync(raceEpId, CancellationToken.None);
            });
            var delTask = Task.Run(async () =>
            {
                SignalAndWait(barrier);
                await dSvc.DeleteAccountAsync(raceUserId, DefaultPassword, CancellationToken.None);
            });

            await Task.WhenAll(markTask, unmarkTask, delTask);
            await AssertNoOrphanedUserDataAsync(factory, raceUserId);
        }
    }

    private static void SignalAndWait(CountdownEvent barrier)
    {
        barrier.Signal();
        barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("worker threads should align cleanly on barrier");
    }

    private AppDbContext CreatePostgresDb(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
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

    private static UserProfileService CreateUserProfileService(IAppDbContext db, Guid userId, TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance);
        return new UserProfileService(db, new FixedCurrentUser(userId), clock, scheduler);
    }

    private static ProgressService CreateProgressService(IAppDbContext db, Guid userId, TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance);
        return new ProgressService(db, new FixedCurrentUser(userId), contexts, clock, scheduler);
    }

    private static UserImportService CreateUserImportService(IAppDbContext db, Guid userId, TimeProvider clock)
    {
        var contexts = new UserContextLoader(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance);
        return new UserImportService(db, new FixedCurrentUser(userId), scheduler, clock);
    }

    private static NotificationSettingsService CreateNotificationSettingsService(
        IServiceProvider rootServices,
        IAppDbContext db,
        Guid userId,
        TimeProvider clock)
    {
        using var scope = rootServices.CreateScope();
        var contexts = new UserContextLoader(db);
        var scheduler = new ReminderScheduler(db, contexts, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<ReminderScheduler>.Instance);
        var pushConfig = scope.ServiceProvider.GetRequiredService<IPushConfiguration>();
        return new NotificationSettingsService(db, new FixedCurrentUser(userId), clock, scheduler, pushConfig);
    }

    private static async Task<Guid> SeedShowWithEpisodesAsync(EpisodeAlertApiFactory factory, Guid userId, DateTimeOffset now)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var show = new Show
        {
            Title = $"DelRaceShow-{Guid.NewGuid():N}",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            DataOrigin = DataOrigin.Provider,
            LastSyncedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var ep1 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
        var ep2 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 2, Name = "Ep 2" };
        show.Seasons.Add(s1);
        show.Episodes.AddRange([ep1, ep2]);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow
        {
            UserId = userId,
            ShowId = show.Id,
            TrackingStatus = TrackingStatus.Watching,
            AddedAt = now,
        });
        await db.SaveChangesAsync();
        return show.Id;
    }

    private static async Task AssertNoOrphanedUserDataAsync(EpisodeAlertApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Users.CountAsync(u => u.Id == userId)).Should().Be(0);
        (await db.UserPreferences.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserRegions.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserShows.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserEpisodeProgress.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.RefreshTokens.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.UserCalendarFeeds.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationPreferences.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.ReminderRules.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.ScheduledNotifications.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationDevices.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationOutbox.CountAsync(x => x.UserId == userId)).Should().Be(0);
        (await db.NotificationHistory.CountAsync(x => x.UserId == userId)).Should().Be(0);
    }

    private static async Task<(Guid UserId, string AccessToken, string RefreshCookie)> RegisterWithSessionAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, DefaultPassword, "Task31Tester", "en", "UTC", "US"),
            Json);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        var cookie = TryExtractRefreshCookie(res);
        cookie.Should().NotBeNullOrWhiteSpace();
        return (auth.User.Id, auth.AccessToken, cookie!);
    }

    private static Task<HttpResponseMessage> SendDeleteAccountAsync(HttpClient client, string accessToken, string refreshCookie)
    {
        var req = CreateAuthedJsonRequest(
            HttpMethod.Delete,
            "/api/users/me",
            new DeleteAccountRequest(DefaultPassword),
            accessToken,
            refreshCookie,
            includeCsrf: true);
        return client.SendAsync(req);
    }

    private static HttpRequestMessage CreateAuthedJsonRequest<T>(
        HttpMethod method,
        string url,
        T body,
        string accessToken,
        string refreshCookie,
        bool includeCsrf)
    {
        var req = new HttpRequestMessage(method, url)
        {
            Content = JsonContent.Create(body, options: Json),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
        if (includeCsrf)
        {
            req.Headers.Add(AuthController.ClientHeader, "web");
        }
        return req;
    }

    private static HttpRequestMessage CreateRefreshRequest(string refreshCookie)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        req.Headers.Add(AuthController.ClientHeader, "web");
        req.Headers.Add("Cookie", $"{AuthController.RefreshCookieName}={refreshCookie}");
        return req;
    }

    private static string? TryExtractRefreshCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return null;

        var prefix = $"{AuthController.RefreshCookieName}=";
        var match = setCookies.FirstOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal));
        if (match is null) return null;

        var start = prefix.Length;
        var end = match.IndexOf(';', start);
        var value = end >= 0 ? match[start..end] : match[start..];
        return string.IsNullOrEmpty(value) ? null : value;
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
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0)
            {
                return;
            }
            await Task.Delay(15);
        }

        throw new TimeoutException($"Timed out after {timeout} waiting for PostgreSQL lock wait matching '{queryPattern}'.");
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
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await MaybeGateBeforeAsync(command);
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await MaybeGateBeforeAsync(command);
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await MaybeGateAfterAsync(command);
            return await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class BarrierBeforePredicateInterceptor(
        Func<DbCommand, bool> predicate,
        CountdownEvent barrier) : DbCommandInterceptor
    {
        private int _triggered;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            MaybeWait(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            MaybeWait(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void MaybeWait(DbCommand command)
        {
            if (predicate(command) && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                barrier.Signal();
                barrier.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("concurrent barrier waiters must align cleanly");
            }
        }
    }
}
