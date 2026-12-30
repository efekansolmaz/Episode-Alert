using EpisodeAlert.Application;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.UnitTests;

public sealed class EmailNotificationPr3UnitTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void UnsubscribeTokenService_RoundTrips_RejectsTamperExpiryAndCrossPurpose()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dp = DataProtectionProvider.Create("EpisodeAlert.Tests.Unsub");
        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:ea_pr3_tok_{Guid.NewGuid():N}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:UnsubscribeTokenLifetimeDays"] = "14",
            })
            .Build();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(cfg, env);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IDataProtectionProvider>(dp);

        using var sp = services.BuildServiceProvider();
        var svc = sp.GetRequiredService<IEmailUnsubscribeTokenService>();
        var userId = Guid.CreateVersion7();

        var token = svc.CreateToken(userId, BaseNow);
        token.Should().NotBeNullOrWhiteSpace();
        svc.TryValidateToken(token, out var payload).Should().BeTrue();
        payload.Should().NotBeNull();
        payload!.UserId.Should().Be(userId);
        payload.IssuedAtUtc.Should().Be(BaseNow);
        payload.ExpiresAtUtc.Should().Be(BaseNow.AddDays(14));

        // Tampered token rejected.
        var tampered = token[..^2] + (token[^2] == 'a' ? "bb" : "aa");
        svc.TryValidateToken(tampered, out _).Should().BeFalse();

        // Cross-purpose token rejected.
        var otherProtector = dp.CreateProtector("EpisodeAlert.OtherPurpose.v1");
        var otherToken = Convert.ToBase64String(otherProtector.Protect("{\"v\":1}"u8.ToArray()))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        svc.TryValidateToken(otherToken, out _).Should().BeFalse();

        // Malformed / oversized tokens rejected.
        svc.TryValidateToken("", out _).Should().BeFalse();
        svc.TryValidateToken("not+valid/url=token", out _).Should().BeFalse();
        svc.TryValidateToken(new string('a', 2049), out _).Should().BeFalse();

        // Expired token rejected.
        clock.Advance(TimeSpan.FromDays(14).Add(TimeSpan.FromSeconds(1)));
        svc.TryValidateToken(token, out _).Should().BeFalse();
    }

    [Fact]
    public async Task EmailOutboxDispatcher_AlwaysIncludesUnsubscribeLinkAndRfc8058Headers_InClosedAndHalfOpenModes()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_pr3_disp_{Guid.NewGuid():N}";
        var transport = new CapturingTransport();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["App:PublicUrl"] = "https://episodealert.example.com",
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.unit.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            })
            .Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(cfg, env);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<INotificationEmailTransport>(transport);

        await using var provider = services.BuildServiceProvider();
        var userId = Guid.CreateVersion7();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "u@example.com", Email = "u@example.com", EmailConfirmed = true, DisplayName = "U", CreatedAt = BaseNow, UpdatedAt = BaseNow });
            db.NotificationOutbox.Add(new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"pr3_closed:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                NextAttemptAt = BaseNow.AddSeconds(-5),
                CreatedAt = BaseNow,
            });
            await db.SaveChangesAsync();
        }

        // Closed mode send.
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
        }

        // Half-open probe send.
        var breaker = provider.GetRequiredService<ISmtpCircuitBreaker>();
        var live = await breaker.GetLiveStateAsync(CancellationToken.None);
        await breaker.RecordClosedOperationalFailureAsync(live.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.NotificationOutbox.Add(new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("tr").Serialize(),
                IdempotencyKey = $"pr3_ho:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                NextAttemptAt = clock.GetUtcNow().AddSeconds(-5),
                CreatedAt = clock.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
        }

        transport.Sent.Should().HaveCount(2);
        var unsubTokens = provider.GetRequiredService<IEmailUnsubscribeTokenService>();
        foreach (var req in transport.Sent)
        {
            req.Headers.Should().NotBeNull();
            req.Headers!["List-Unsubscribe"].Should().StartWith("<https://episodealert.example.com/api/notifications/email/unsubscribe/one-click?token=").And.EndWith(">");
            req.Headers["List-Unsubscribe-Post"].Should().Be("List-Unsubscribe=One-Click");
            req.HtmlBody.Should().Contain("https://episodealert.example.com/unsubscribe?token=");
            req.TextBody.Should().Contain("https://episodealert.example.com/unsubscribe?token=");

            var rawUrl = req.Headers["List-Unsubscribe"].Trim('<', '>');
            var rawToken = Uri.UnescapeDataString(rawUrl[(rawUrl.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
            unsubTokens.TryValidateToken(rawToken, out var parsed).Should().BeTrue();
            parsed!.UserId.Should().Be(userId);
        }
    }

    [Fact]
    public async Task EmailOutboxDispatcher_RefusesToSend_WhenUnsubscribeTokenGenerationReturnsEmpty()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_pr3_notok_{Guid.NewGuid():N}";
        var transport = new CapturingTransport();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Smtp:Host"] = "smtp.unit.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            })
            .Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(cfg, env);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<INotificationEmailTransport>(transport);
        services.AddSingleton<IEmailUnsubscribeTokenService>(new EmptyTokenService());

        await using var provider = services.BuildServiceProvider();
        var userId = Guid.CreateVersion7();
        Guid outboxId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "nt@example.com", Email = "nt@example.com", EmailConfirmed = true, DisplayName = "NT", CreatedAt = BaseNow, UpdatedAt = BaseNow });
            var msg = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"pr3_empty:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                NextAttemptAt = BaseNow.AddSeconds(-5),
                CreatedAt = BaseNow,
            };
            db.NotificationOutbox.Add(msg);
            await db.SaveChangesAsync();
            outboxId = msg.Id;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
        }

        transport.Sent.Should().BeEmpty("emails must never be sent without a valid unsubscribe token");
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
            row.Status.Should().Be(OutboxStatus.Pending);
            row.RetryCount.Should().Be(1);
            row.LastError.Should().Contain("pre_send_error:");
        }
    }

    [Fact]
    public void Validators_ValidateVerifyAndUnsubscribeRequests()
    {
        var verifyValidator = new VerifyEmailRequestValidator();
        verifyValidator.Validate(new VerifyEmailRequest(Guid.Empty, "tok")).IsValid.Should().BeFalse();
        verifyValidator.Validate(new VerifyEmailRequest(Guid.CreateVersion7(), "")).IsValid.Should().BeFalse();
        verifyValidator.Validate(new VerifyEmailRequest(Guid.CreateVersion7(), new string('x', 2049))).IsValid.Should().BeFalse();
        verifyValidator.Validate(new VerifyEmailRequest(Guid.CreateVersion7(), "valid-token")).IsValid.Should().BeTrue();

        var unsubValidator = new UnsubscribeEmailRequestValidator();
        unsubValidator.Validate(new UnsubscribeEmailRequest("")).IsValid.Should().BeFalse();
        unsubValidator.Validate(new UnsubscribeEmailRequest(new string('x', 2049))).IsValid.Should().BeFalse();
        unsubValidator.Validate(new UnsubscribeEmailRequest("valid-token")).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task OperationalRecoveryService_FiltersAllowlist_RespectsDryRunAndIsIdempotent()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_pr3_rec_{Guid.NewGuid():N}";
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:Enabled"] = "true",
                ["Smtp:Host"] = "smtp.secret-host.internal",
                ["Smtp:Port"] = "587",
                ["Smtp:User"] = "secret-smtp-user",
                ["Smtp:Password"] = "secret-smtp-pass",
                ["Smtp:From"] = "noreply@example.com",
            })
            .Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(cfg, env);
        services.AddSingleton<TimeProvider>(clock);

        await using var provider = services.BuildServiceProvider();
        var userId = Guid.CreateVersion7();
        Guid eligibleAuthId, eligibleTransientId, permBounceId, poisonId, deliveredId, tooOldId;

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "ops@example.com", Email = "ops@example.com", EmailConfirmed = true, DisplayName = "Ops", CreatedAt = BaseNow, UpdatedAt = BaseNow });

            var payload = NotificationComposer.Test("en").Serialize();
            NotificationOutboxMessage Make(string key, string error, DateTimeOffset created) => new()
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = payload,
                IdempotencyKey = key,
                Status = OutboxStatus.Failed,
                RetryCount = NotificationOutboxMessage.MaxRetries,
                LastError = error,
                NextAttemptAt = created,
                CreatedAt = created,
                ProcessedAt = created,
            };

            var mAuth = Make("op_auth", "smtp_535_auth_failed", BaseNow.AddHours(-1));
            var mTransient = Make("op_trans", "smtp_transient_421", BaseNow.AddHours(-2));
            var mPerm = Make("op_perm", "smtp_recipient_permanent_550_5_1_1", BaseNow.AddHours(-1));
            var mPoison = Make("op_poison", "pre_send_error:JsonException", BaseNow.AddHours(-1));
            var mDelivered = Make("op_deliv", "smtp_timeout", BaseNow.AddHours(-1));
            var mOld = Make("op_old", "smtp_timeout", BaseNow.AddHours(-48));
            db.NotificationOutbox.AddRange(mAuth, mTransient, mPerm, mPoison, mDelivered, mOld);
            db.NotificationHistory.Add(new NotificationHistoryEntry
            {
                UserId = userId,
                OutboxId = mDelivered.Id,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                DeviceId = null,
                Title = "T",
                Body = "B",
                SentAt = BaseNow.AddHours(-1),
                DeliveryStatus = DeliveryStatus.Delivered,
                ReadAt = BaseNow.AddHours(-1),
            });
            await db.SaveChangesAsync();

            eligibleAuthId = mAuth.Id;
            eligibleTransientId = mTransient.Id;
            permBounceId = mPerm.Id;
            poisonId = mPoison.Id;
            deliveredId = mDelivered.Id;
            tooOldId = mOld.Id;
        }

        await using var opScope = provider.CreateAsyncScope();
        var recovery = opScope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();

        // Diagnostics must not leak credentials, hostnames, or emails.
        var diag = await recovery.GetDiagnosticsAsync(CancellationToken.None);
        var diagJson = System.Text.Json.JsonSerializer.Serialize(diag);
        diagJson.Should().NotContain("secret-host");
        diagJson.Should().NotContain("secret-smtp-user");
        diagJson.Should().NotContain("secret-smtp-pass");
        diagJson.Should().NotContain("ops@example.com");
        diag.Outbox.Failed.Should().Be(6);

        // Dry run creates zero rows.
        var dry = await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 100, dryRun: true, CancellationToken.None);
        dry.DryRun.Should().BeTrue();
        dry.Inspected.Should().Be(5);
        dry.Eligible.Should().Be(2);
        dry.Requeued.Should().Be(0);
        dry.SkippedPermanentOrPoison.Should().Be(2);
        dry.SkippedDelivered.Should().Be(1);

        // Real run requeues exactly the 2 eligible rows and leaves originals untouched.
        var first = await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 100, dryRun: false, CancellationToken.None);
        first.Requeued.Should().Be(2);
        first.SkippedAlreadyRequeued.Should().Be(0);

        // Second run is strictly idempotent.
        var second = await recovery.RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 100, dryRun: false, CancellationToken.None);
        second.Requeued.Should().Be(0);
        second.SkippedAlreadyRequeued.Should().Be(2);

        await using var verifyScope = provider.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var keys = await verifyDb.NotificationOutbox.Where(o => o.Status == OutboxStatus.Pending).Select(o => o.IdempotencyKey).ToListAsync();
        keys.Should().BeEquivalentTo(
        [
            EmailOperationalRecoveryService.BuildRequeueKey(eligibleAuthId),
            EmailOperationalRecoveryService.BuildRequeueKey(eligibleTransientId),
        ]);
        (await verifyDb.NotificationOutbox.SingleAsync(o => o.Id == permBounceId)).Status.Should().Be(OutboxStatus.Failed);
        (await verifyDb.NotificationOutbox.SingleAsync(o => o.Id == poisonId)).Status.Should().Be(OutboxStatus.Failed);
        (await verifyDb.NotificationOutbox.SingleAsync(o => o.Id == tooOldId)).Status.Should().Be(OutboxStatus.Failed);
        (await verifyDb.NotificationHistory.CountAsync(h => h.OutboxId == deliveredId)).Should().Be(1);
    }

    [Theory]
    [InlineData(new string[0], true, EmailCliCommandKind.None)]
    [InlineData(new[] { "migrate" }, true, EmailCliCommandKind.None)]
    [InlineData(new[] { "email-diagnostics" }, true, EmailCliCommandKind.EmailDiagnostics)]
    [InlineData(new[] { "email-breaker-reset" }, true, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-breaker-reset", "--reason", "maintenance_window" }, true, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-requeue-failed" }, true, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--dry-run" }, true, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--dry-run", "--since-hours", "48", "--max-rows", "25" }, true, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours", "1", "--max-rows", "500" }, true, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--dryrun" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--unknown" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--max-rows" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours", "abc" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--max-rows", "1.5" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours", "0" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours", "-3" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours", "169" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--max-rows", "0" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--max-rows", "-10" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--max-rows", "501" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--dry-run", "--dry-run" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--since-hours", "12", "--since-hours", "24" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "--max-rows", "10", "--max-rows", "20" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-requeue-failed", "extra-positional" }, false, EmailCliCommandKind.EmailRequeueFailed)]
    [InlineData(new[] { "email-breaker-reset", "--reason" }, false, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-breaker-reset", "--reason", "   " }, false, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-breaker-reset", "--reason", "--other" }, false, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-breaker-reset", "--reason", "a", "--reason", "b" }, false, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-breaker-reset", "--unknown" }, false, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-breaker-reset", "extra-positional" }, false, EmailCliCommandKind.EmailBreakerReset)]
    [InlineData(new[] { "email-diagnostics", "--unknown" }, false, EmailCliCommandKind.EmailDiagnostics)]
    [InlineData(new[] { "email-diagnostics", "unexpected" }, false, EmailCliCommandKind.EmailDiagnostics)]
    public void EmailOperationalCliParser_EnforcesStrictArguments(string[] args, bool expectedValid, EmailCliCommandKind expectedCommand)
    {
        var parsed = EmailOperationalCliParser.TryParse(args);
        parsed.IsValid.Should().Be(expectedValid);
        parsed.Command.Should().Be(expectedCommand);

        if (!expectedValid)
        {
            parsed.ErrorMessage.Should().NotBeNullOrWhiteSpace();
            parsed.Usage.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Fact]
    public void EmailOperationalCliParser_CapturesParsedValues()
    {
        var breakerDefault = EmailOperationalCliParser.TryParse(["email-breaker-reset"]);
        breakerDefault.IsValid.Should().BeTrue();
        breakerDefault.BreakerResetReason.Should().Be("operator_reset");

        var breakerReason = EmailOperationalCliParser.TryParse(["email-breaker-reset", "--reason", " post_rotate "]);
        breakerReason.IsValid.Should().BeTrue();
        breakerReason.BreakerResetReason.Should().Be("post_rotate");

        var requeue = EmailOperationalCliParser.TryParse(["email-requeue-failed", "--dry-run", "--since-hours", "48", "--max-rows", "25"]);
        requeue.IsValid.Should().BeTrue();
        requeue.RequeueDryRun.Should().BeTrue();
        requeue.RequeueSinceHours.Should().Be(48);
        requeue.RequeueMaxRows.Should().Be(25);
    }

    [Theory]
    [InlineData("smtp_transient_421", "smtp_recipient_permanent_550_5_1_1", false)]
    [InlineData("smtp_recipient_permanent_550_5_1_1", "smtp_transient_421", false)]
    [InlineData("pre_send_error:JsonException", "smtp_timeout", false)]
    [InlineData("smtp_timeout", "pre_send_error:JsonException", false)]
    [InlineData("smtp_ambiguous_550", "smtp_transient_421", false)]
    [InlineData("smtp_transient_421", "smtp_message_or_ambiguous_554", false)]
    [InlineData("smtp_timeout", "invalid_recipient_address", false)]
    [InlineData("permanent_bounce", "smtp_timeout", false)]
    [InlineData("smtp_timeout", "smtp_transient_421", true)]
    [InlineData("smtp_transient_421", null, true)]
    [InlineData("unrecognized_error_code", null, false)]
    [InlineData("smtp_transient_421", "unrecognized_error_code", false)]
    [InlineData(null, null, false)]
    public void OperationalRecovery_IsEligibleForRequeue_FailsClosedOnConflictingOrUnknownErrors(
        string? outboxError,
        string? historyError,
        bool expectedEligible)
    {
        EmailOperationalRecoveryService.IsEligibleForRequeue(outboxError, historyError)
            .Should().Be(expectedEligible);
    }

    [Fact]
    public async Task OperationalRecoveryService_RejectsConflictingOutboxAndHistoryErrors()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_pr3_recconf_{Guid.NewGuid():N}";
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:Enabled"] = "true",
                ["Smtp:Host"] = "smtp.unit.example.com",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "noreply@example.com",
            })
            .Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(cfg, env);
        services.AddSingleton<TimeProvider>(clock);

        await using var provider = services.BuildServiceProvider();
        var userId = Guid.CreateVersion7();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "conf@example.com", Email = "conf@example.com", EmailConfirmed = true, DisplayName = "Conf", CreatedAt = BaseNow, UpdatedAt = BaseNow });
            var payload = NotificationComposer.Test("en").Serialize();

            void AddPair(string key, string outboxErr, string historyErr)
            {
                var msg = new NotificationOutboxMessage
                {
                    UserId = userId,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    Payload = payload,
                    IdempotencyKey = key,
                    Status = OutboxStatus.Failed,
                    RetryCount = NotificationOutboxMessage.MaxRetries,
                    LastError = outboxErr,
                    NextAttemptAt = BaseNow.AddMinutes(-5),
                    CreatedAt = BaseNow.AddMinutes(-5),
                    ProcessedAt = BaseNow.AddMinutes(-5),
                };
                db.NotificationOutbox.Add(msg);
                db.NotificationHistory.Add(new NotificationHistoryEntry
                {
                    UserId = userId,
                    OutboxId = msg.Id,
                    NotificationType = NotificationType.Test,
                    Channel = NotificationChannel.Email,
                    DeviceId = null,
                    Title = "T",
                    Body = "B",
                    SentAt = BaseNow.AddMinutes(-5),
                    DeliveryStatus = DeliveryStatus.Failed,
                    Error = historyErr,
                    ReadAt = BaseNow.AddMinutes(-5),
                });
            }

            AddPair("cf_trans_perm", "smtp_transient_421", "smtp_recipient_permanent_550_5_1_1");
            AddPair("cf_perm_trans", "smtp_recipient_permanent_550_5_1_1", "smtp_transient_421");
            AddPair("cf_trans_poison", "smtp_timeout", "pre_send_error:JsonException");
            AddPair("cf_ok_pair", "smtp_timeout", "smtp_transient_421");
            await db.SaveChangesAsync();
        }

        await using var opScope = provider.CreateAsyncScope();
        var result = await opScope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>()
            .RequeueFailedOutboxAsync(TimeSpan.FromHours(24), 50, dryRun: false, CancellationToken.None);

        result.Inspected.Should().Be(4);
        result.Eligible.Should().Be(1);
        result.Requeued.Should().Be(1);
        result.SkippedPermanentOrPoison.Should().Be(3);
    }

    private sealed class CapturingTransport : INotificationEmailTransport
    {
        public List<EmailMessageRequest> Sent { get; } = [];

        public Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.FromResult(SmtpSendResult.Ok);
        }
    }

    private sealed class EmptyTokenService : IEmailUnsubscribeTokenService
    {
        public string CreateToken(Guid userId, DateTimeOffset issuedAtUtc) => string.Empty;
        public bool TryValidateToken(string? token, out UnsubscribeTokenPayload? payload)
        {
            payload = null;
            return false;
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
