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
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Serilog.Events;
using Serilog.Parsing;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.IntegrationTests;

public sealed class EmailNotificationPr3IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for PR 3 email notification integration tests.");
    }

    [Fact]
    public async Task EmailVerification_Lifecycle_ReplayRejection_AndConcurrentConfirmation_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, accessToken, _) = await RegisterAndAuthAsync(client, "verify@example.com");

            // 1. Send verification email (202 Accepted) via MailKit transport port.
            var sendResp = await client.PostAsync("/api/notifications/email/verification/send", content: null);
            sendResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
            transport.Sent.Should().ContainSingle();
            var verifyUrl = ExtractFirstHref(transport.Sent[0].HtmlBody, "/verify-email?");
            var token = ExtractQueryValue(verifyUrl, "token");
            token.Should().NotBeNullOrWhiteSpace();

            // 2. Enumeration resistance: unknown user, bogus token, and password-reset token all return 400 invalid_token.
            foreach (var bad in new[]
            {
                new VerifyEmailRequest(Guid.CreateVersion7(), token!),
                new VerifyEmailRequest(userId, "not-a-valid-token"),
            })
            {
                var r = await client.PostAsJsonAsync("/api/auth/verify-email", bad);
                r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await ReadCodeAsync(r)).Should().Be("invalid_token");
            }

            using (var scope = factory.Services.CreateScope())
            {
                var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var u = await um.FindByIdAsync(userId.ToString("D"));
                var resetTok = await um.GeneratePasswordResetTokenAsync(u!);
                var crossResp = await client.PostAsJsonAsync("/api/auth/verify-email", new VerifyEmailRequest(userId, resetTok));
                crossResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await ReadCodeAsync(crossResp)).Should().Be("invalid_token");
            }

            // 3. Concurrent valid confirmations serialize on Tier 1 users FOR UPDATE (exactly one 204, one 400 invalid_token).
            using var c1 = factory.CreateClient();
            using var c2 = factory.CreateClient();
            var req = new VerifyEmailRequest(userId, token!);
            var concurrent = await Task.WhenAll(
                c1.PostAsJsonAsync("/api/auth/verify-email", req),
                c2.PostAsJsonAsync("/api/auth/verify-email", req));
            concurrent.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.NoContent, HttpStatusCode.BadRequest]);
            var loser = concurrent.Single(r => r.StatusCode == HttpStatusCode.BadRequest);
            (await ReadCodeAsync(loser)).Should().Be("invalid_token");

            // 4. Q2: replay after verified returns 400 invalid_token and does NOT invalidate caller's active JWT session.
            var replayResp = await client.PostAsJsonAsync("/api/auth/verify-email", req);
            replayResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadCodeAsync(replayResp)).Should().Be("invalid_token");

            var cfgResp = await client.GetAsync("/api/notifications/email/config");
            cfgResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var cfg = await cfgResp.Content.ReadFromJsonAsync<EmailConfigDto>(JsonOpts);
            cfg!.EmailConfirmed.Should().BeTrue();

            var alreadyResp = await client.PostAsync("/api/notifications/email/verification/send", content: null);
            alreadyResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var alreadyDto = await alreadyResp.Content.ReadFromJsonAsync<EmailVerificationSendResponseDto>(JsonOpts);
            alreadyDto!.Status.Should().Be("already_verified");

            // 5. Expired token check on second unverified user:
            //    ASP.NET Core Identity's DataProtectorTokenProvider validates creationTime against wall-clock UtcNow.
            //    Build a real 25h-old confirmation token under the production EmailVerification protector so the
            //    production 24h lifespan check rejects it as expired (and prove a 1h-old token of the same format works).
            using var client2 = factory.CreateClockAwareCookieClient();
            var (user2Id, _, _) = await RegisterAndAuthAsync(client2, "expired@example.com");
            (await client2.PostAsync("/api/notifications/email/verification/send", content: null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            string expiredTok, validFormatTok;
            using (var scope = factory.Services.CreateScope())
            {
                var dp = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var u2 = await um.FindByIdAsync(user2Id.ToString("D"));
                var stamp = await um.GetSecurityStampAsync(u2!);
                expiredTok = CreateAgedIdentityConfirmToken(dp, user2Id, stamp, DateTimeOffset.UtcNow.AddHours(-25));
                validFormatTok = CreateAgedIdentityConfirmToken(dp, user2Id, stamp, DateTimeOffset.UtcNow.AddHours(-1));
            }

            var expResp = await client2.PostAsJsonAsync("/api/auth/verify-email", new VerifyEmailRequest(user2Id, expiredTok));
            expResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadCodeAsync(expResp)).Should().Be("invalid_token");

            var validAgedResp = await client2.PostAsJsonAsync("/api/auth/verify-email", new VerifyEmailRequest(user2Id, validFormatTok));
            validAgedResp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task PreferencesAndRules_Q3EnforcesVerifiedEmail_WhileAllowingSaveWhenSmtpUnavailable_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            // SMTP intentionally unconfigured, RequireVerifiedEmail = true.
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "q3@example.com");

            // GET email/config reports unconfigured honestly without exposing host/user/password.
            var cfgText = await client.GetStringAsync("/api/notifications/email/config");
            cfgText.Should().Contain("smtp_not_configured");
            cfgText.Should().NotContain("password");

            // Unverified user cannot enable Email in preferences (409 email_not_verified).
            var unverifiedPrefs = new NotificationPreferencesDto(
                true, [NotificationChannel.InApp, NotificationChannel.Email], true, true, false, "22:00", "08:00");
            var r1 = await client.PutAsJsonAsync("/api/notifications/preferences", unverifiedPrefs, JsonOpts);
            r1.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadCodeAsync(r1)).Should().Be("email_not_verified");

            // Unverified user cannot create enabled Email reminder rule (409 email_not_verified), but CAN update InApp/WebPush or create disabled rule.
            var rRule = await client.PostAsJsonAsync("/api/notifications/rules", new ReminderRuleRequest(60, true, NotificationChannel.Email), JsonOpts);
            rRule.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadCodeAsync(rRule)).Should().Be("email_not_verified");

            var rInApp = await client.PutAsJsonAsync("/api/notifications/preferences",
                new NotificationPreferencesDto(true, [NotificationChannel.InApp, NotificationChannel.WebPush], true, true, false, "22:00", "08:00"), JsonOpts);
            rInApp.StatusCode.Should().Be(HttpStatusCode.OK);

            // Mark user verified; saving Email preferences & Email rules MUST succeed even while SMTP is unconfigured!
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var u = await db.Users.SingleAsync(x => x.Id == userId);
                u.EmailConfirmed = true;
                await db.SaveChangesAsync();
            }

            var okPrefs = await client.PutAsJsonAsync("/api/notifications/preferences", unverifiedPrefs, JsonOpts);
            okPrefs.StatusCode.Should().Be(HttpStatusCode.OK);
            var okRule = await client.PostAsJsonAsync("/api/notifications/rules", new ReminderRuleRequest(60, true, NotificationChannel.Email), JsonOpts);
            okRule.StatusCode.Should().Be(HttpStatusCode.Created);

            // Disabling Email remains allowed.
            var disableEmail = await client.PutAsJsonAsync("/api/notifications/preferences",
                new NotificationPreferencesDto(true, [NotificationChannel.InApp], true, true, false, "22:00", "08:00"), JsonOpts);
            disableEmail.StatusCode.Should().Be(HttpStatusCode.OK);

            // POST /api/notifications/email/test returns 503 email_unavailable while SMTP is unconfigured.
            var testEmailResp = await client.PostAsync("/api/notifications/email/test", content: null);
            testEmailResp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ReadCodeAsync(testEmailResp)).Should().Be("email_unavailable");

            // Existing InApp/WebPush POST /api/notifications/test remains unaffected (202).
            (await client.PostAsync("/api/notifications/test", content: null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task Unsubscribe_OneClickRfc8058_Resubscribe_AndSuppressionClear_PreserveBoundaries_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "unsub@example.com");

            string oldToken;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var u = await db.Users.SingleAsync(x => x.Id == userId);
                u.EmailConfirmed = true;
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.Enabled = true;
                prefs.PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email];
                prefs.EmailFailureCount = 3;
                prefs.EmailDeliverySuppressedAt = factory.Clock.GetUtcNow().AddMinutes(-10);
                prefs.EmailDeliverySuppressionReason = NotificationPreferences.ReasonPermanentBounce;
                await db.SaveChangesAsync();

                oldToken = scope.ServiceProvider.GetRequiredService<IEmailUnsubscribeTokenService>()
                    .CreateToken(userId, factory.Clock.GetUtcNow());
            }

            // GET must never mutate subscription state.
            var getResp = await client.GetAsync($"/api/notifications/email/unsubscribe/one-click?token={Uri.EscapeDataString(oldToken)}");
            getResp.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);

            // RFC 8058 rejects wrong or missing form body.
            var badForm = await client.PostAsync(
                $"/api/notifications/email/unsubscribe/one-click?token={Uri.EscapeDataString(oldToken)}",
                new FormUrlEncodedContent([new("List-Unsubscribe", "Wrong-Value")]));
            badForm.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadCodeAsync(badForm)).Should().Be("invalid_one_click_request");

            // Valid RFC 8058 one-click POST succeeds.
            var okOneClick = await client.PostAsync(
                $"/api/notifications/email/unsubscribe/one-click?token={Uri.EscapeDataString(oldToken)}",
                new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]));
            okOneClick.StatusCode.Should().Be(HttpStatusCode.OK);
            var r1 = await okOneClick.Content.ReadFromJsonAsync<EmailUnsubscribeResultDto>(JsonOpts);
            r1.Should().Be(new EmailUnsubscribeResultDto(true, false));

            // Repeated unsubscribe via SPA JSON POST is idempotent.
            var repeatResp = await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(oldToken));
            repeatResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await repeatResp.Content.ReadFromJsonAsync<EmailUnsubscribeResultDto>(JsonOpts))
                .Should().Be(new EmailUnsubscribeResultDto(true, true));

            // Resubscribe clears EmailUnsubscribedAt but MUST NOT clear EmailDeliverySuppressedAt.
            factory.Clock.Advance(TimeSpan.FromMinutes(5));
            var resubResp = await client.PostAsync("/api/notifications/email/resubscribe", content: null);
            resubResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var resubDto = await resubResp.Content.ReadFromJsonAsync<EmailConfigDto>(JsonOpts);
            resubDto!.UnsubscribedAt.Should().BeNull();
            resubDto.DeliverySuppressedAt.Should().NotBeNull();

            // Pre-resubscribe token must now be rejected (consent-epoch replay protection).
            var staleReplay = await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(oldToken));
            staleReplay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadCodeAsync(staleReplay)).Should().Be("invalid_token");

            // Test email returns 409 email_delivery_suppressed while suppressed.
            var supTest = await client.PostAsync("/api/notifications/email/test", content: null);
            supTest.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadCodeAsync(supTest)).Should().Be("email_delivery_suppressed");

            // Unsubscribe again with a fresh token, then clear suppression: EmailUnsubscribedAt MUST remain set!
            string freshToken;
            using (var scope = factory.Services.CreateScope())
            {
                freshToken = scope.ServiceProvider.GetRequiredService<IEmailUnsubscribeTokenService>()
                    .CreateToken(userId, factory.Clock.GetUtcNow());
            }
            (await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(freshToken)))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            factory.Clock.Advance(TimeSpan.FromMinutes(2));
            var clearResp = await client.PostAsync("/api/notifications/email/suppression/clear", content: null);
            clearResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var clearedDto = await clearResp.Content.ReadFromJsonAsync<EmailConfigDto>(JsonOpts);
            clearedDto!.DeliverySuppressedAt.Should().BeNull();
            clearedDto.FailureCount.Should().Be(0);
            clearedDto.UnsubscribedAt.Should().NotBeNull("clearing delivery suppression must never implicitly resubscribe");
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task RateLimits_Enforced_AndPasswordResetIsolationPreserved_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
                ["RateLimiting:EmailVerificationSendPermitPerWindow"] = "2",
                ["RateLimiting:EmailVerificationSendWindowMinutes"] = "15",
                ["RateLimiting:NotificationsEmailTestPermitPerMinute"] = "1",
                ["RateLimiting:EmailUnsubscribePermitPerMinute"] = "2",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "rl@example.com");

            // Verification send rate limit: 2 allowed, 3rd returns 429 rate_limited.
            (await client.PostAsync("/api/notifications/email/verification/send", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await client.PostAsync("/api/notifications/email/verification/send", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            var rlVerify = await client.PostAsync("/api/notifications/email/verification/send", null);
            rlVerify.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await ReadCodeAsync(rlVerify)).Should().Be("rate_limited");

            // Unsubscribe rate limit: 2 attempts allowed, 3rd returns 429.
            (await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest("bad1"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest("bad2"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest("bad3"))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            // Password-reset isolation: ForgotPasswordAsync still uses legacy IEmailSender, NOT INotificationEmailTransport.
            var beforeNotifSends = transport.Sent.Count;
            (await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest("rl@example.com")))
                .StatusCode.Should().Be(HttpStatusCode.Accepted);
            legacyEmail.Sent.Should().ContainSingle();
            transport.Sent.Count.Should().Be(beforeNotifSends);

            // Verify user and test email rate limit (1 allowed, 2nd returns 429).
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                await db.SaveChangesAsync();
            }
            (await client.PostAsync("/api/notifications/email/test", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await client.PostAsync("/api/notifications/email/test", null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task OperationalRecovery_RequeuesOperationalFailure_PreservesHistory_AndDispatches_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "recover@example.com");

            Guid oldOutboxId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                var failed = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"old_op:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Failed,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    LastError = "smtp_535_auth_failed",
                    NextAttemptAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                    CreatedAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                    ProcessedAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                };
                db.NotificationOutbox.Add(failed);
                db.NotificationHistory.Add(new NotificationHistoryEntry
                {
                    UserId = userId,
                    OutboxId = failed.Id,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    DeviceId = null,
                    Title = "Original Failed",
                    Body = "Body",
                    SentAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                    DeliveryStatus = DeliveryStatus.Failed,
                    Error = "smtp_535_auth_failed",
                    ReadAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                });
                await db.SaveChangesAsync();
                oldOutboxId = failed.Id;
            }

            using (var scope = factory.Services.CreateScope())
            {
                var recovery = scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();
                var res = await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 50, dryRun: false, CancellationToken.None);
                res.Requeued.Should().Be(1);

                var res2 = await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 50, dryRun: false, CancellationToken.None);
                res2.Requeued.Should().Be(0);
                res2.SkippedAlreadyRequeued.Should().Be(1);

                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await disp.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                // Original failed row & history stay immutable.
                (await db.NotificationOutbox.SingleAsync(o => o.Id == oldOutboxId)).Status.Should().Be(OutboxStatus.Failed);
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == oldOutboxId)).DeliveryStatus.Should().Be(DeliveryStatus.Failed);

                var requeueKey = EmailOperationalRecoveryService.BuildRequeueKey(oldOutboxId);
                var newRow = await db.NotificationOutbox.SingleAsync(o => o.IdempotencyKey == requeueKey);
                newRow.Status.Should().Be(OutboxStatus.Processed);
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == newRow.Id)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task UpdatePreferences_And_EmailFinalization_SerializeOnTier3c_WithoutLostUpdates_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport
        {
            NextResult = new SmtpSendResult(false, SmtpFailureKind.RecipientPermanentFailure, "smtp_recipient_permanent_550_5_1_1", "user_unknown"),
        };
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "raceprefs@example.com");

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.Enabled = true;
                prefs.PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email];
                prefs.EmailConsentUpdatedAt = factory.Clock.GetUtcNow().AddMinutes(-10);
                db.NotificationOutbox.Add(new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"pr3_race:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Pending,
                    NextAttemptAt = factory.Clock.GetUtcNow().AddMinutes(-1),
                    CreatedAt = factory.Clock.GetUtcNow().AddMinutes(-1),
                });
                await db.SaveChangesAsync();
            }

            var beforeSaveLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFinalizer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            DateTimeOffset outboxCreatedAt;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                outboxCreatedAt = await db.NotificationOutbox.Where(o => o.UserId == userId).Select(o => o.CreatedAt).SingleAsync();
            }

            var tFinalize = Task.Run(async () =>
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.BeforeFinalizeTerminalSaveAsync = async _ =>
                {
                    beforeSaveLocked.TrySetResult();
                    await releaseFinalizer.Task;
                };
                await disp.DispatchOnceAsync(CancellationToken.None);
            });

            await beforeSaveLocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Concurrent preference update MUST block on tFinalize's actively held Tier 3c FOR UPDATE lock.
            var tUpdate = client.PutAsJsonAsync(
                "/api/notifications/preferences",
                new NotificationPreferencesDto(true, [NotificationChannel.InApp], true, true, false, "22:00", "08:00"),
                JsonOpts);

            var dbName = new NpgsqlConnectionStringBuilder(isolatedCs).Database;
            var observedBlocked = false;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            await using (var pollConn = new NpgsqlConnection(isolatedCs))
            {
                await pollConn.OpenAsync();
                while (DateTimeOffset.UtcNow < deadline && !tUpdate.IsCompleted)
                {
                    await using var cmd = new NpgsqlCommand(
                        """
                        SELECT count(*)
                        FROM pg_stat_activity
                        WHERE datname = @dbName
                          AND pid <> pg_backend_pid()
                          AND wait_event_type = 'Lock'
                          AND query ILIKE '%notification_preferences%'
                        """,
                        pollConn);
                    cmd.Parameters.AddWithValue("dbName", dbName!);
                    var count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                    if (count > 0 && !tUpdate.IsCompleted)
                    {
                        observedBlocked = true;
                        break;
                    }

                    await Task.Delay(25);
                }
            }

            observedBlocked.Should().BeTrue("UpdatePreferencesAsync must block on Tier 3c notification_preferences FOR UPDATE while EmailOutboxDispatcher is paused inside BeforeFinalizeTerminalSaveAsync");
            tUpdate.IsCompleted.Should().BeFalse();

            releaseFinalizer.TrySetResult();
            var updateResp = await tUpdate;
            await tFinalize;

            updateResp.StatusCode.Should().Be(HttpStatusCode.OK);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.PreferredChannels.Should().BeEquivalentTo([NotificationChannel.InApp]);
                prefs.EmailConsentUpdatedAt.Should().Be(factory.Clock.GetUtcNow());
                // Both updates must be preserved: tFinalize's permanent bounce was committed before tUpdate ran.
                prefs.EmailFailureCount.Should().Be(1);
                prefs.EmailLastPermanentFailureAt.Should().Be(outboxCreatedAt);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task OneClickUnsubscribe_StrictlyValidatesQueryFormContentTypeAndMalformedBody_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
                ["RateLimiting:EmailUnsubscribePermitPerMinute"] = "100",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "strict8058@example.com");

            string token;
            using (var scope = factory.Services.CreateScope())
            {
                token = scope.ServiceProvider.GetRequiredService<IEmailUnsubscribeTokenService>()
                    .CreateToken(userId, factory.Clock.GetUtcNow());
            }

            var enc = Uri.EscapeDataString(token);

            // GET must never mutate state.
            var getResp = await client.GetAsync($"/api/notifications/email/unsubscribe/one-click?token={enc}");
            getResp.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);

            // Missing, empty, duplicate, non-exact casing, extra form fields, wrong value, wrong media type.
            var invalidForms = new HttpContent[]
            {
                new FormUrlEncodedContent([]),
                new FormUrlEncodedContent([new("Other-Field", "One-Click")]),
                new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click"), new("List-Unsubscribe", "One-Click")]),
                new FormUrlEncodedContent([new("list-unsubscribe", "One-Click")]),
                new FormUrlEncodedContent([new("LIST-UNSUBSCRIBE", "One-Click")]),
                new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click"), new("list-unsubscribe", "One-Click")]),
                new FormUrlEncodedContent([new("list-unsubscribe", "One-Click"), new("List-Unsubscribe", "One-Click")]),
                new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click"), new("extra", "1")]),
                new FormUrlEncodedContent([new("List-Unsubscribe", "Yes")]),
                new StringContent("{\"List-Unsubscribe\":\"One-Click\"}", System.Text.Encoding.UTF8, "application/json"),
            };

            foreach (var content in invalidForms)
            {
                using (content)
                {
                    var r = await client.PostAsync($"/api/notifications/email/unsubscribe/one-click?token={enc}", content);
                    r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                    (await ReadCodeAsync(r)).Should().Be("invalid_one_click_request");
                }
            }

            // Missing, duplicate, non-exact casing, and extra query parameters.
            foreach (var badUrl in new[]
            {
                "/api/notifications/email/unsubscribe/one-click",
                $"/api/notifications/email/unsubscribe/one-click?TOKEN={enc}",
                $"/api/notifications/email/unsubscribe/one-click?Token={enc}",
                $"/api/notifications/email/unsubscribe/one-click?token={enc}&TOKEN={enc}",
                $"/api/notifications/email/unsubscribe/one-click?TOKEN={enc}&token={enc}",
                $"/api/notifications/email/unsubscribe/one-click?token={enc}&token={enc}",
                $"/api/notifications/email/unsubscribe/one-click?token={enc}&extra=1",
            })
            {
                var r = await client.PostAsync(badUrl, new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]));
                r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await ReadCodeAsync(r)).Should().Be("invalid_token");
            }

            // Malformed form body exceeding FormOptions.ValueCountLimit (triggers InvalidDataException in ReadFormAsync) -> 400, NOT 500.
            var tooManyPairs = string.Join("&", Enumerable.Range(0, 1100).Select(i => $"k{i}=v"));
            using (var malformed = new StringContent(tooManyPairs, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"))
            {
                var r = await client.PostAsync($"/api/notifications/email/unsubscribe/one-click?token={enc}", malformed);
                r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await ReadCodeAsync(r)).Should().Be("invalid_one_click_request");
            }

            // Verify none of the rejected requests mutated subscription state.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.NotificationPreferences.SingleAsync(p => p.UserId == userId)).EmailUnsubscribedAt.Should().BeNull();
            }

            // Valid RFC 8058 request succeeds.
            var ok = await client.PostAsync(
                $"/api/notifications/email/unsubscribe/one-click?token={enc}",
                new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]));
            ok.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ok.Content.ReadFromJsonAsync<EmailUnsubscribeResultDto>(JsonOpts))
                .Should().Be(new EmailUnsubscribeResultDto(true, false));
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task SendTestEmail_MissingUserThrowsNotFound_AndConcurrentDeleteHasZero500s_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
                ["RateLimiting:NotificationsEmailTestPermitPerMinute"] = "100",
            });

            // 1. Missing user directly at service level throws NotFoundException.
            using (var scope = factory.Services.CreateScope())
            {
                var sp = scope.ServiceProvider;
                var svc = ActivatorUtilities.CreateInstance<EmailNotificationApiService>(
                    sp,
                    new FixedCurrentUser(Guid.CreateVersion7()));
                var act = () => svc.SendTestEmailAsync(CancellationToken.None);
                await act.Should().ThrowAsync<NotFoundException>();
            }

            // 2. Normal enqueue succeeds.
            using var normalClient = factory.CreateClockAwareCookieClient();
            var (normalUserId, _, _) = await RegisterAndAuthAsync(normalClient, "testok@example.com");
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == normalUserId)).EmailConfirmed = true;
                await db.SaveChangesAsync();
            }
            (await normalClient.PostAsync("/api/notifications/email/test", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.NotificationOutbox.CountAsync(o => o.UserId == normalUserId && o.Channel == NotificationChannel.Email)).Should().Be(1);
            }

            // 3. Concurrent POST /api/notifications/email/test vs DELETE /api/users/me produces zero HTTP 500s.
            for (var i = 0; i < 6; i++)
            {
                using var testClient = factory.CreateClockAwareCookieClient();
                var (userId, accessToken, _) = await RegisterAndAuthAsync(testClient, $"delrace{i}@example.com");
                using (var scope = factory.Services.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                    await db.SaveChangesAsync();
                }

                using var deleteClient = factory.CreateClient();
                using var delReq = new HttpRequestMessage(HttpMethod.Delete, "/api/users/me")
                {
                    Content = JsonContent.Create(new DeleteAccountRequest("Str0ngPass!23"), options: JsonOpts),
                };
                delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                delReq.Headers.Add(AuthController.ClientHeader, "web");

                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var tSend = Task.Run(async () =>
                {
                    await gate.Task;
                    return await testClient.PostAsync("/api/notifications/email/test", null);
                });
                var tDelete = Task.Run(async () =>
                {
                    await gate.Task;
                    return await deleteClient.SendAsync(delReq);
                });

                gate.TrySetResult();
                var responses = await Task.WhenAll(tSend, tDelete);
                responses[0].StatusCode.Should().BeOneOf(HttpStatusCode.Accepted, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound);
                responses[1].StatusCode.Should().Be(HttpStatusCode.NoContent);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task Unsubscribe_And_Resubscribe_ConcurrentRequests_RemainConsistent_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
                ["RateLimiting:EmailUnsubscribePermitPerMinute"] = "100",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, accessToken, _) = await RegisterAndAuthAsync(client, "unsubresub@example.com");

            string token;
            using (var scope = factory.Services.CreateScope())
            {
                token = scope.ServiceProvider.GetRequiredService<IEmailUnsubscribeTokenService>()
                    .CreateToken(userId, factory.Clock.GetUtcNow());
            }

            factory.Clock.Advance(TimeSpan.FromMinutes(1));
            using var c1 = factory.CreateClient();
            using var c2 = factory.CreateClient();
            c2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tUnsub = Task.Run(async () =>
            {
                await gate.Task;
                return await c1.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(token));
            });
            var tResub = Task.Run(async () =>
            {
                await gate.Task;
                return await c2.PostAsync("/api/notifications/email/resubscribe", null);
            });

            gate.TrySetResult();
            var results = await Task.WhenAll(tUnsub, tResub);
            results[0].StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
            results[1].StatusCode.Should().Be(HttpStatusCode.OK);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.EmailConsentUpdatedAt.Should().NotBeNull();
                if (prefs.EmailUnsubscribedAt is null)
                {
                    // If resubscribe won, pre-resubscribe token MUST now be rejected.
                    var replay = await c1.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(token));
                    replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                    (await ReadCodeAsync(replay)).Should().Be("invalid_token");
                }
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task CrossUser_UnsubscribeAndVerificationTokens_AreIsolated_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var clientA = factory.CreateClockAwareCookieClient();
            using var clientB = factory.CreateClockAwareCookieClient();
            var (userA, _, _) = await RegisterAndAuthAsync(clientA, "crossa@example.com");
            var (userB, _, _) = await RegisterAndAuthAsync(clientB, "crossb@example.com");

            // User A's unsubscribe token unsubscribes A only and leaves B untouched.
            string tokenA;
            using (var scope = factory.Services.CreateScope())
            {
                tokenA = scope.ServiceProvider.GetRequiredService<IEmailUnsubscribeTokenService>()
                    .CreateToken(userA, factory.Clock.GetUtcNow());
            }

            (await clientA.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(tokenA)))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.NotificationPreferences.SingleAsync(p => p.UserId == userA)).EmailUnsubscribedAt.Should().NotBeNull();
                (await db.NotificationPreferences.SingleAsync(p => p.UserId == userB)).EmailUnsubscribedAt.Should().BeNull();
            }

            // User A's verification token submitted with User B's ID returns 400 invalid_token.
            (await clientA.PostAsync("/api/notifications/email/verification/send", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            var verifyUrl = ExtractFirstHref(transport.Sent[0].HtmlBody, "/verify-email?");
            var verifyTokenA = ExtractQueryValue(verifyUrl, "token")!;

            var crossVerify = await clientB.PostAsJsonAsync("/api/auth/verify-email", new VerifyEmailRequest(userB, verifyTokenA));
            crossVerify.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ReadCodeAsync(crossVerify)).Should().Be("invalid_token");

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userB)).EmailConfirmed.Should().BeFalse();
                (await db.Users.SingleAsync(u => u.Id == userA)).EmailConfirmed.Should().BeFalse();
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task ReminderRule_UpdateEnablingEmail_EnforcesQ3VerifiedEmail_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "q3ruleput@example.com");

            // Creating a disabled Email rule is allowed while unverified.
            var createDisabled = await client.PostAsJsonAsync(
                "/api/notifications/rules",
                new ReminderRuleRequest(120, false, NotificationChannel.Email),
                JsonOpts);
            createDisabled.StatusCode.Should().Be(HttpStatusCode.Created);
            var created = await createDisabled.Content.ReadFromJsonAsync<ReminderRuleDto>(JsonOpts);

            // Enabling via PUT while unverified MUST return 409 email_not_verified.
            var enableDenied = await client.PutAsJsonAsync(
                $"/api/notifications/rules/{created!.Id}",
                new ReminderRuleRequest(120, true, NotificationChannel.Email),
                JsonOpts);
            enableDenied.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadCodeAsync(enableDenied)).Should().Be("email_not_verified");

            // Verify user -> enabling and disabling both succeed.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                await db.SaveChangesAsync();
            }

            (await client.PutAsJsonAsync(
                $"/api/notifications/rules/{created.Id}",
                new ReminderRuleRequest(120, true, NotificationChannel.Email),
                JsonOpts)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.PutAsJsonAsync(
                $"/api/notifications/rules/{created.Id}",
                new ReminderRuleRequest(120, false, NotificationChannel.Email),
                JsonOpts)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task OperationalRecovery_ConcurrentRequeue_CreatesSingleReplacementRow_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "concreq@example.com");

            Guid oldOutboxId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var failed = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"conc_old:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Failed,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    LastError = "smtp_535_auth_failed",
                    NextAttemptAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                    CreatedAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                    ProcessedAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                };
                db.NotificationOutbox.Add(failed);
                db.NotificationHistory.Add(new NotificationHistoryEntry
                {
                    UserId = userId,
                    OutboxId = failed.Id,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    DeviceId = null,
                    Title = "Orig Failed",
                    Body = "Orig",
                    SentAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                    DeliveryStatus = DeliveryStatus.Failed,
                    Error = "smtp_535_auth_failed",
                    ReadAt = factory.Clock.GetUtcNow().AddMinutes(-30),
                });
                await db.SaveChangesAsync();
                oldOutboxId = failed.Id;
            }

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<EmailRequeueResult> RunAsync()
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var recovery = scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();
                await gate.Task;
                return await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 50, dryRun: false, CancellationToken.None);
            }

            var t1 = Task.Run(RunAsync);
            var t2 = Task.Run(RunAsync);
            gate.TrySetResult();
            var results = await Task.WhenAll(t1, t2);

            results.Sum(r => r.Requeued).Should().Be(1);
            results.Sum(r => r.SkippedAlreadyRequeued).Should().Be(1);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var requeueKey = EmailOperationalRecoveryService.BuildRequeueKey(oldOutboxId);
                (await db.NotificationOutbox.CountAsync(o => o.IdempotencyKey == requeueKey)).Should().Be(1);
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == oldOutboxId)).DeliveryStatus.Should().Be(DeliveryStatus.Failed);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task Unsubscribe_SuppressesEmail_WhileInAppAndWebPushStillDeliver_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        var pushSender = new FakeWebPushSender();
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
                ["Push:VapidPublicKey"] = "BL5k9fK9m7s-1G8lD0rJ6L9nV7X2wQ1zA8pC4vB6nM2kL0jH5gF3dS9aP8oI7uY6tR5eW4qA3sD2fG1hJ0kL9mN",
                ["Push:VapidPrivateKey"] = "aBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789_-abcde",
                ["Push:Subject"] = "mailto:test@example.com",
            }, pushSender);
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "channeliso@example.com");

            Guid emailOutboxId, inAppOutboxId, pushOutboxId;
            string token;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.Enabled = true;
                prefs.PreferredChannels = [NotificationChannel.InApp, NotificationChannel.WebPush, NotificationChannel.Email];

                db.NotificationDevices.Add(new NotificationDevice
                {
                    UserId = userId,
                    DeviceType = DeviceType.WebPush,
                    PushEndpoint = "https://push.example.com/sub/iso-1",
                    PublicKey = "p256dh-key",
                    AuthKey = "auth-key",
                    CreatedAt = factory.Clock.GetUtcNow(),
                });

                var now = factory.Clock.GetUtcNow();
                var payload = NotificationComposer.Test("en").Serialize();
                var emailMsg = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = payload, IdempotencyKey = $"iso_e:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = now.AddSeconds(-5), CreatedAt = now.AddSeconds(-5) };
                var inAppMsg = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.InApp, Payload = payload, IdempotencyKey = $"iso_i:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = now.AddSeconds(-5), CreatedAt = now.AddSeconds(-5) };
                var pushMsg = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.WebPush, Payload = payload, IdempotencyKey = $"iso_p:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = now.AddSeconds(-5), CreatedAt = now.AddSeconds(-5) };
                db.NotificationOutbox.AddRange(emailMsg, inAppMsg, pushMsg);
                await db.SaveChangesAsync();

                emailOutboxId = emailMsg.Id;
                inAppOutboxId = inAppMsg.Id;
                pushOutboxId = pushMsg.Id;

                token = scope.ServiceProvider.GetRequiredService<IEmailUnsubscribeTokenService>().CreateToken(userId, now);
            }

            (await client.PostAsJsonAsync("/api/notifications/email/unsubscribe", new UnsubscribeEmailRequest(token)))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            using (var scope = factory.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(20, null, CancellationToken.None);
            }

            transport.Sent.Should().BeEmpty();
            pushSender.Sent.Should().ContainSingle();

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var eRow = await db.NotificationOutbox.SingleAsync(o => o.Id == emailOutboxId);
                eRow.Status.Should().Be(OutboxStatus.Processed);
                eRow.LastError.Should().Contain(EpisodeAlert.Domain.Services.ShowNotificationPolicy.ReasonEmailUnsubscribed);

                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == inAppOutboxId && h.Channel == NotificationChannel.InApp)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == pushOutboxId && h.Channel == NotificationChannel.WebPush)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task PreSendTransientFailure_RequeuesConcurrentlyIdempotently_WhilePoisonAndHistoricalStayBlocked_OnPg17()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        var transport = new CapturingNotificationTransport();
        var legacyEmail = new CapturingLegacyEmailSender();
        const string secretMarker = "Password=SUPER_SECRET_PG_PASS;Host=internal.db";
        try
        {
            await using var factory = CreateFactory(isolatedCs, transport, legacyEmail, new Dictionary<string, string?>
            {
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.pr3.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            });
            using var client = factory.CreateClockAwareCookieClient();
            var (userId, _, _) = await RegisterAndAuthAsync(client, "presend@example.com");

            Guid transientId, poisonId, historicalId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Users.SingleAsync(u => u.Id == userId)).EmailConfirmed = true;
                var now = factory.Clock.GetUtcNow();

                var mTransient = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"ps_pg_tr:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Pending,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    NextAttemptAt = now.AddMinutes(-5),
                    CreatedAt = now.AddMinutes(-5),
                };
                var mPoison = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = "{\"title\":\"   \",\"body\":\"missing-title\",\"url\":null,\"tag\":\"t\",\"locale\":\"en\"}",
                    IdempotencyKey = $"ps_pg_po:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Pending,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    NextAttemptAt = now.AddMinutes(-4),
                    CreatedAt = now.AddMinutes(-4),
                };
                var mHistorical = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = NotificationComposer.Test("en").Serialize(),
                    IdempotencyKey = $"ps_pg_hist:{Guid.NewGuid():N}",
                    Status = OutboxStatus.Failed,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    LastError = "pre_send_error:NpgsqlException",
                    NextAttemptAt = now.AddMinutes(-3),
                    CreatedAt = now.AddMinutes(-3),
                    ProcessedAt = now.AddMinutes(-3),
                };
                db.NotificationOutbox.AddRange(mTransient, mPoison, mHistorical);
                db.NotificationHistory.Add(new NotificationHistoryEntry
                {
                    UserId = userId,
                    OutboxId = mHistorical.Id,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    DeviceId = null,
                    Title = "Legacy",
                    Body = "Legacy",
                    SentAt = now.AddMinutes(-3),
                    DeliveryStatus = DeliveryStatus.Failed,
                    Error = "pre_send_error:NpgsqlException",
                    ReadAt = now.AddMinutes(-3),
                });
                await db.SaveChangesAsync();

                transientId = mTransient.Id;
                poisonId = mPoison.Id;
                historicalId = mHistorical.Id;
            }

            // 1. Dispatch exhausts transient NpgsqlException and poison JSON without calling SMTP.
            using (var scope = factory.Services.CreateScope())
            {
                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                disp.BeforePreSendEvaluationAsync = id =>
                {
                    if (id == transientId)
                    {
                        throw new NpgsqlException(secretMarker, new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
                    }

                    return Task.CompletedTask;
                };
                await disp.DispatchOnceAsync(CancellationToken.None);
            }

            transport.Sent.Should().BeEmpty();

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var tRow = await db.NotificationOutbox.SingleAsync(o => o.Id == transientId);
                tRow.Status.Should().Be(OutboxStatus.Failed);
                tRow.LastError.Should().Be(EmailPreSendFailureClassifier.CodeTransientDb);
                tRow.LastError.Should().NotContain("SUPER_SECRET_PG_PASS");

                var pRow = await db.NotificationOutbox.SingleAsync(o => o.Id == poisonId);
                pRow.Status.Should().Be(OutboxStatus.Failed);
                pRow.LastError.Should().Be(EmailPreSendFailureClassifier.CodeInvalidPayloadFields);

                var diagJson = JsonSerializer.Serialize(await scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>().GetDiagnosticsAsync(CancellationToken.None));
                diagJson.Should().NotContain("SUPER_SECRET_PG_PASS").And.NotContain("presend@example.com");
            }

            // 2. Two concurrent requeues recover ONLY the transient row once; poison and historical remain skipped.
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<EmailRequeueResult> RunRequeueAsync()
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var recovery = scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();
                await gate.Task;
                return await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 50, dryRun: false, CancellationToken.None);
            }

            var t1 = Task.Run(RunRequeueAsync);
            var t2 = Task.Run(RunRequeueAsync);
            gate.TrySetResult();
            var requeueResults = await Task.WhenAll(t1, t2);

            requeueResults.Sum(r => r.Requeued).Should().Be(1);
            requeueResults.Sum(r => r.SkippedAlreadyRequeued).Should().Be(1);
            requeueResults.Should().OnlyContain(r => r.SkippedPermanentOrPoison == 2);

            // 3. Deliver the requeued message while proving zero active DB transactions are open during SMTP I/O.
            var idleInTxDuringSmtp = -1L;
            var dbName = new NpgsqlConnectionStringBuilder(isolatedCs).Database!;
            transport.OnSendAsync = async () =>
            {
                await using var checkConn = new NpgsqlConnection(isolatedCs);
                await checkConn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT count(*)
                    FROM pg_stat_activity
                    WHERE datname = @dbName
                      AND pid <> pg_backend_pid()
                      AND state IN ('idle in transaction', 'idle in transaction (aborted)')
                    """,
                    checkConn);
                cmd.Parameters.AddWithValue("dbName", dbName);
                idleInTxDuringSmtp = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            };

            Guid requeuedId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var key = EmailOperationalRecoveryService.BuildRequeueKey(transientId);
                var newRow = await db.NotificationOutbox.SingleAsync(o => o.IdempotencyKey == key);
                requeuedId = newRow.Id;
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == transientId)).DeliveryStatus.Should().Be(DeliveryStatus.Failed);
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == historicalId)).Error.Should().Be("pre_send_error:NpgsqlException");
                (await db.NotificationOutbox.SingleAsync(o => o.Id == poisonId)).Status.Should().Be(OutboxStatus.Failed);

                var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await disp.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            transport.Sent.Should().ContainSingle();
            idleInTxDuringSmtp.Should().Be(0, "no PostgreSQL transaction may remain open during SMTP I/O");

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.NotificationOutbox.SingleAsync(o => o.Id == requeuedId)).Status.Should().Be(OutboxStatus.Processed);
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == requeuedId)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
                // Original failed history stays immutable.
                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == transientId)).DeliveryStatus.Should().Be(DeliveryStatus.Failed);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    private static Pr3ApiFactory CreateFactory(
        string connectionString,
        CapturingNotificationTransport transport,
        CapturingLegacyEmailSender legacyEmail,
        Dictionary<string, string?> extraOverrides,
        IWebPushSender? pushSender = null) =>
        new(connectionString, transport, legacyEmail, extraOverrides, pushSender);

    private sealed class Pr3ApiFactory(
        string connectionString,
        CapturingNotificationTransport transport,
        CapturingLegacyEmailSender legacyEmail,
        Dictionary<string, string?> overrides,
        IWebPushSender? pushSender) : WebApplicationFactory<EpisodeAlert.API.Controllers.AuthController>
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = connectionString,
                    ["Database:MigrateOnStartup"] = "true",
                    ["Jwt:SigningKey"] = "integration-test-jwt-signing-key-32-chars-minimum!",
                    ["Providers:Mode"] = "Fixtures",
                    ["Seed:DevData"] = "false",
                    ["RateLimiting:AuthPermitPerMinute"] = "1000",
                    ["RateLimiting:GlobalPermitPerMinute"] = "5000",
                };
                foreach (var (k, v) in overrides)
                {
                    settings[k] = v;
                }

                cfg.AddInMemoryCollection(settings);
            });
            builder.ConfigureServices(services =>
            {
                foreach (var d in services.Where(s => s.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                                                      s.ServiceType == typeof(DbContextOptions) ||
                                                      s.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") == true).ToList())
                {
                    services.Remove(d);
                }

                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                           .UseSnakeCaseNamingConvention());
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.RemoveAll<INotificationEmailTransport>();
                services.AddSingleton<INotificationEmailTransport>(transport);
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(legacyEmail);
                if (pushSender is not null)
                {
                    services.RemoveAll<IWebPushSender>();
                    services.AddSingleton(pushSender);
                }
            });
        }

        public HttpClient CreateClockAwareCookieClient() =>
            CreateDefaultClient(new RedirectHandler(7), new ClockAwareCookieHandler(Clock));
    }

    private static async Task<(Guid UserId, string AccessToken, string Email)> RegisterAndAuthAsync(HttpClient client, string email)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(email, "Str0ngPass!23", "Tester", "en", "UTC", "US"));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>(JsonOpts);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return (auth.User.Id, auth.AccessToken, auth.User.Email);
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var prop) ? prop.GetString() : null;
    }

    private static string ExtractFirstHref(string html, string contains)
    {
        var idx = html.IndexOf(contains, StringComparison.Ordinal);
        idx.Should().BeGreaterThan(-1);
        var start = html.LastIndexOf("href=\"", idx, StringComparison.Ordinal) + 6;
        var end = html.IndexOf('"', start);
        return WebUtility.HtmlDecode(html[start..end]);
    }

    private static string? ExtractQueryValue(string url, string key)
    {
        var uri = new Uri(url);
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pair in query)
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0], key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(kv[1]);
            }
        }

        return null;
    }

    private static string CreateAgedIdentityConfirmToken(
        Microsoft.AspNetCore.DataProtection.IDataProtectionProvider dataProtection,
        Guid userId,
        string securityStamp,
        DateTimeOffset createdUtc)
    {
        var protector = dataProtection.CreateProtector(EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName);
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(createdUtc.UtcTicks);
            writer.Write(userId.ToString("D"));
            writer.Write(UserManager<ApplicationUser>.ConfirmEmailTokenPurpose);
            writer.Write(securityStamp);
        }

        return Convert.ToBase64String(protector.Protect(ms.ToArray()));
    }

    private async Task<string> CreateIsolatedDatabaseAsync()
    {
        RequireRealPostgres();
        var builder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString);
        var dbName = $"ea_pr3_{Guid.NewGuid():N}";
        await using var conn = new NpgsqlConnection(builder.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\"", conn);
        await cmd.ExecuteNonQueryAsync();
        builder.Database = dbName;
        return builder.ConnectionString;
    }

    private async Task DropIsolatedDatabaseAsync(string isolatedCs)
    {
        var target = new NpgsqlConnectionStringBuilder(isolatedCs);
        var admin = new NpgsqlConnectionStringBuilder(postgres.ConnectionString);
        await using var conn = new NpgsqlConnection(admin.ConnectionString);
        await conn.OpenAsync();
        await using var terminate = new NpgsqlCommand(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{target.Database}' AND pid <> pg_backend_pid();", conn);
        await terminate.ExecuteNonQueryAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{target.Database}\"", conn);
        await drop.ExecuteNonQueryAsync();
    }

    [Fact]
    public void RequestPathRedactor_AndEnricher_RedactUnsubscribeTokensAndQueryTokens()
    {
        RequestPathRedactor.Redact("/api/notifications/email/unsubscribe/secret-token-value")
            .Should().Be("/api/notifications/email/unsubscribe/[redacted]");
        RequestPathRedactor.Redact("/api/notifications/email/unsubscribe/one-click?token=secret123&foo=bar")
            .Should().Be("/api/notifications/email/unsubscribe/one-click?token=[redacted]&foo=bar");
        RequestPathRedactor.RedactQueryString("token=secret")
            .Should().Be("token=[redacted]");
        RequestPathRedactor.RedactQueryString("?token=secret")
            .Should().Be("?token=[redacted]");
        RequestPathRedactor.RedactQueryString("?a=1&token=secret")
            .Should().Be("?a=1&token=[redacted]");
        RequestPathRedactor.RedactQueryString("token=secret&a=1")
            .Should().Be("token=[redacted]&a=1");
        RequestPathRedactor.RedactQueryString("?token=first&token=second")
            .Should().Be("?token=[redacted]&token=[redacted]");
        RequestPathRedactor.RedactQueryString("?token=abc%2Fdef%3D%3D&foo=bar")
            .Should().Be("?token=[redacted]&foo=bar");
        RequestPathRedactor.RedactQueryString("?foo=1&TOKEN=secret")
            .Should().Be("?foo=1&TOKEN=[redacted]");
        RequestPathRedactor.RedactQueryString("?Token=secret")
            .Should().Be("?Token=[redacted]");
        RequestPathRedactor.RedactQueryString("?%74oken=secret")
            .Should().Be("?%74oken=[redacted]");
        RequestPathRedactor.RedactQueryString("a=1&%74oken=secret#frag")
            .Should().Be("a=1&%74oken=[redacted]#frag");
        RequestPathRedactor.RedactQueryString("?%54%6f%6b%65%6e=secret&keep=1")
            .Should().Be("?%54%6f%6b%65%6e=[redacted]&keep=1");
        RequestPathRedactor.RedactQueryString("?t%6fk%65n=secret")
            .Should().Be("?t%6fk%65n=[redacted]");
        RequestPathRedactor.RedactQueryString("?%74oken=first&token=second&keep=yes")
            .Should().Be("?%74oken=[redacted]&token=[redacted]&keep=yes");
        RequestPathRedactor.RedactQueryString("?t%ZZken=secret&keep=1")
            .Should().Be("?t%ZZken=[redacted]&keep=1");
        RequestPathRedactor.RedactQueryString("?%7=secret")
            .Should().Be("?%7=[redacted]");
        RequestPathRedactor.RedactQueryString("?a=1&b=2")
            .Should().Be("?a=1&b=2");
        RequestPathRedactor.RedactQueryString("?mytoken=keep1&tokenized=keep2&access_token=keep3&my%20key=keep4")
            .Should().Be("?mytoken=keep1&tokenized=keep2&access_token=keep3&my%20key=keep4");

        var enricher = new SensitivePathRedactionEnricher();
        var factory = new SimplePropertyFactory();
        var evt = new LogEvent(
            new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero),
            LogEventLevel.Information,
            exception: null,
            new MessageTemplate([]),
            [
                new LogEventProperty("Path", new ScalarValue("/api/notifications/email/unsubscribe/pathsecret")),
                new LogEventProperty("RequestPath", new ScalarValue("/api/notifications/email/unsubscribe/one-click?token=topsecret")),
                new LogEventProperty("QueryString", new ScalarValue("?%74oken=encsecret&keep=q")),
                new LogEventProperty("PathAndQuery", new ScalarValue("/api/notifications/email/unsubscribe/one-click?%74oken=pqsecret&keep=1")),
                new LogEventProperty("RawTarget", new ScalarValue("/api/notifications/email/unsubscribe/rawpathsecret?%74oken=rawqsecret")),
            ]);
        enricher.Enrich(evt, factory);

        evt.Properties["Path"].ToString().Should().NotContain("pathsecret").And.Contain("[redacted]");
        evt.Properties["RequestPath"].ToString().Should().NotContain("topsecret").And.Contain("[redacted]");
        evt.Properties["QueryString"].ToString().Should().NotContain("encsecret").And.Contain("[redacted]").And.Contain("keep=q");
        evt.Properties["PathAndQuery"].ToString().Should().NotContain("pqsecret").And.Contain("[redacted]").And.Contain("keep=1");
        evt.Properties["RawTarget"].ToString().Should().NotContain("rawpathsecret").And.NotContain("rawqsecret").And.Contain("[redacted]");
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserIdOrNull => userId;
        public Guid UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class SimplePropertyFactory : Serilog.Core.ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new ScalarValue(value));
    }

    private sealed class CapturingNotificationTransport : INotificationEmailTransport
    {
        public SmtpSendResult NextResult { get; set; } = SmtpSendResult.Ok;
        public Func<Task>? OnSendAsync { get; set; }
        public List<EmailMessageRequest> Sent { get; } = [];

        public async Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct)
        {
            if (OnSendAsync is { } hook)
            {
                await hook();
            }

            Sent.Add(message);
            return NextResult;
        }
    }

    private sealed class CapturingLegacyEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string HtmlBody)> Sent { get; } = [];

        public Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct)
        {
            Sent.Add((to, subject, htmlBody));
            return Task.CompletedTask;
        }
    }
}
