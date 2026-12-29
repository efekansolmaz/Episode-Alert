using System.Net.Sockets;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.UnitTests;

public sealed class EmailNotificationPr2UnitTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.1.1 User unknown secret@example.com", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.1.2 Bad host", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 553, "5.1.3 Invalid syntax", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.1.6 Mailbox moved", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.1.10 Null MX", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.2.1 Mailbox disabled", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "No such user", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Mailbox unavailable", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Recipient address rejected: Greylisted", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Recipient address rejected: Relay access denied", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Recipient address rejected: Server configuration policy rejection", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Recipient address rejected: User unknown in virtual mailbox table", SmtpFailureKind.RecipientPermanentFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Relay access denied", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Client host blocked by Spamhaus", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "IP reputation policy rejection", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Blocked IP 5.1.1.2", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Host 5.1.1.2 rejected", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "Rejected", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.7.1 Relay access denied", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 554, "5.7.1 Client host blocked by DNSBL", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 550, "5.2.2 Mailbox full", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 554, "Ambiguous rejection", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.SenderNotAccepted, 550, "5.1.7 Bad sender", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.SenderNotAccepted, 550, "5.1.8 Bad sender domain", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, 552, "5.3.4 Message size exceeds limit", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, 554, "5.6.0 Content rejected", SmtpFailureKind.MessageOrAmbiguous5xx)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 535, "5.7.8 Authentication credentials invalid secret-password", SmtpFailureKind.OperationalAuthFailure)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 534, "5.7.9 Application-specific password required", SmtpFailureKind.OperationalAuthFailure)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 530, "5.7.0 Must issue a STARTTLS command first", SmtpFailureKind.OperationalTlsFailure)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 530, "Authentication required", SmtpFailureKind.OperationalAuthFailure)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, 421, "4.7.0 Try again later", SmtpFailureKind.TransientSmtpFailure)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, 450, "4.2.1 Temporarily deferred", SmtpFailureKind.TransientSmtpFailure)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, 451, "Temporary local problem", SmtpFailureKind.TransientSmtpFailure)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, 550, "Policy rejection", SmtpFailureKind.OperationalSenderOrRelayPolicyFailure)]
    public void SmtpFailureClassifier_ClassifiesCommandsSafelyWithoutLeakingRawText(
        SmtpErrorCode errorCode,
        int statusCode,
        string responseMessage,
        SmtpFailureKind expectedKind)
    {
        var result = SmtpFailureClassifier.ClassifySmtpCommand(errorCode, statusCode, responseMessage);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(expectedKind);
        result.SafeErrorCode.Should().NotBeNullOrWhiteSpace();
        result.SafeErrorCode.Should().NotContain("secret@example.com");
        result.SafeErrorCode.Should().NotContain("secret-password");
        result.SafeSummary.Should().NotContain("secret@example.com");
        result.SafeSummary.Should().NotContain("secret-password");
    }

    [Fact]
    public void SmtpFailureClassifier_ClassifiesProtocolTlsNetworkTimeoutAndCancellation()
    {
        SmtpFailureClassifier.ClassifyException(new AuthenticationException("bad pass"), false)
            .FailureKind.Should().Be(SmtpFailureKind.OperationalAuthFailure);
        SmtpFailureClassifier.ClassifyException(new SslHandshakeException("bad cert"), false)
            .FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
        SmtpFailureClassifier.ClassifyException(new System.Security.Authentication.AuthenticationException("tls"), false)
            .FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
        SmtpFailureClassifier.ClassifyException(new SmtpProtocolException("bad greeting"), false)
            .FailureKind.Should().Be(SmtpFailureKind.TransientSmtpFailure);
        SmtpFailureClassifier.ClassifyException(new SocketException((int)SocketError.ConnectionRefused), false)
            .FailureKind.Should().Be(SmtpFailureKind.TransientNetworkFailure);
        SmtpFailureClassifier.ClassifyException(new IOException("reset"), false)
            .FailureKind.Should().Be(SmtpFailureKind.TransientNetworkFailure);
        SmtpFailureClassifier.ClassifyException(new TimeoutException("timeout"), false)
            .FailureKind.Should().Be(SmtpFailureKind.TransientTimeout);
        SmtpFailureClassifier.ClassifyException(new OperationCanceledException(), callerCancelled: false)
            .FailureKind.Should().Be(SmtpFailureKind.TransientTimeout);
        SmtpFailureClassifier.ClassifyException(new OperationCanceledException(), callerCancelled: true)
            .FailureKind.Should().Be(SmtpFailureKind.CallerCancelled);
    }

    [Fact]
    public void TemplateRenderer_RendersEnglishAndTurkishWithHtmlEncodingAndSafeUrls()
    {
        var renderer = new NotificationEmailTemplateRenderer();
        var baseUrl = new Uri("https://episodealert.example.com");
        var payload = new NotificationPayload(
            "<script>alert(1)</script> Show — S01E02",
            "Body with & <b>bold</b>",
            "/shows/abc",
            "ep-1",
            "en");

        var en = renderer.RenderNotification(NotificationType.Aired, payload, "en", baseUrl, "https://episodealert.example.com/unsubscribe");
        en.Subject.Should().StartWith("Now Aired:");
        en.HtmlBody.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
        en.HtmlBody.Should().NotContain("<script>");
        en.HtmlBody.Should().Contain("https://episodealert.example.com/shows/abc");
        en.TextBody.Should().Contain("View in EpisodeAlert: https://episodealert.example.com/shows/abc");
        en.TextBody.Should().Contain("Unsubscribe from email notifications");

        var tr = renderer.RenderNotification(NotificationType.UpcomingReminder, payload, "tr", baseUrl);
        tr.Subject.Should().StartWith("Yaklaşan Bölüm:");
        tr.TextBody.Should().Contain("EpisodeAlert'te Görüntüle");

        var dangerousUrlPayload = payload with { Url = "javascript:alert(1)" };
        var safe = renderer.RenderNotification(NotificationType.Test, dangerousUrlPayload, "en", baseUrl);
        safe.HtmlBody.Should().NotContain("javascript:");
        safe.TextBody.Should().NotContain("javascript:");

        var verifyTr = renderer.RenderVerificationEmail(
            "Ada <Lovelace>",
            "tr",
            new Uri("https://episodealert.example.com/verify-email?userId=1&token=abc"),
            TimeSpan.FromHours(24));
        verifyTr.Subject.Should().Contain("doğrulayın");
        verifyTr.HtmlBody.Should().Contain("Ada &lt;Lovelace&gt;");
        verifyTr.TextBody.Should().Contain("24 saat");
    }

    [Fact]
    public async Task EmailVerificationTokenProvider_Has24HourLifespan_WhilePasswordResetRemains1Hour()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_tok_{Guid.NewGuid():N}";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:EmailVerificationTokenLifetimeHours"] = "24",
            })
            .Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(config, env);
        services.AddSingleton<TimeProvider>(clock);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var defaultOpts = scope.ServiceProvider.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value;
        defaultOpts.TokenLifespan.Should().Be(TimeSpan.FromHours(1));

        var emailOpts = scope.ServiceProvider.GetRequiredService<IOptions<EmailVerificationTokenProviderOptions>>().Value;
        emailOpts.TokenLifespan.Should().Be(TimeSpan.FromHours(24));

        var identityOpts = scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        identityOpts.Tokens.EmailConfirmationTokenProvider.Should().Be(EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName);
        identityOpts.Tokens.PasswordResetTokenProvider.Should().Be(TokenOptions.DefaultProvider);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = Guid.CreateVersion7(),
            UserName = "tok@example.com",
            Email = "tok@example.com",
            DisplayName = "Token User",
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow,
        };
        (await userManager.CreateAsync(user, "Str0ngPass!23")).Succeeded.Should().BeTrue();

        var confirmToken = await userManager.GenerateEmailConfirmationTokenAsync(user);
        var resetToken = await userManager.GeneratePasswordResetTokenAsync(user);
        confirmToken.Should().NotBeNullOrWhiteSpace();
        resetToken.Should().NotBeNullOrWhiteSpace();
        (await userManager.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, resetToken))
            .Should().BeTrue();
        (await userManager.VerifyUserTokenAsync(user, EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName, UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, confirmToken))
            .Should().BeTrue();
        // Cross-provider negative checks (L3): tokens must not verify under the opposite provider/purpose.
        (await userManager.VerifyUserTokenAsync(user, EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName, UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, resetToken))
            .Should().BeFalse();
        (await userManager.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, confirmToken))
            .Should().BeFalse();
    }

    [Fact]
    public async Task Breaker_T1_T2_StaleClosedFailureAfterOpenHalfOpenClosed_IsRejected()
    {
        foreach (var isOperational in new[] { true, false })
        {
            await using var harness = CreateBreakerHarness(transientThreshold: 5);
            var initial = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
            var staleOpA = initial.CreateClosedAdmission();

            // Op B transitions Closed(0) -> Open(1) while reset_epoch stays 0.
            var opB = (await harness.Breaker.GetLiveStateAsync(CancellationToken.None)).CreateClosedAdmission();
            var opened = await harness.Breaker.RecordClosedOperationalFailureAsync(opB, "smtp_535_auth_failed", CancellationToken.None);
            opened.Applied.Should().BeTrue();
            opened.TransitionedToOpen.Should().BeTrue();
            opened.Snapshot!.StateGeneration.Should().Be(initial.StateGeneration + 1);

            // Advance past cooldown; Probe P transitions Open(1) -> HalfOpen(2) -> Closed(3).
            harness.Clock.Advance(TimeSpan.FromMinutes(6));
            var afterCooldown = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
            var lease = await harness.Breaker.TryAcquireHalfOpenProbeAsync("probe-p", afterCooldown.ResetEpoch, afterCooldown.StateGeneration, CancellationToken.None);
            lease.Should().NotBeNull();
            var closed = await harness.Breaker.RecordProbeSuccessAsync(lease!, CancellationToken.None);
            closed.Applied.Should().BeTrue();
            closed.TransitionedToClosed.Should().BeTrue();
            closed.Snapshot!.ResetEpoch.Should().Be(initial.ResetEpoch);
            closed.Snapshot.StateGeneration.Should().Be(initial.StateGeneration + 3);

            // Stale Op A reports delayed failure with unchanged reset_epoch but old state_generation.
            var staleResult = isOperational
                ? await harness.Breaker.RecordClosedOperationalFailureAsync(staleOpA, "smtp_535_auth_failed", CancellationToken.None)
                : await harness.Breaker.RecordClosedTransientFailureAsync(staleOpA, "smtp_timeout", CancellationToken.None);

            staleResult.Applied.Should().BeFalse();
            var finalState = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
            finalState.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
            finalState.ConsecutiveFailures.Should().Be(0);
            finalState.StateGeneration.Should().Be(closed.Snapshot.StateGeneration);
        }
    }

    [Fact]
    public async Task Breaker_T3_ConcurrentFailuresInSameClosedGeneration_AreBothCounted()
    {
        await using var harness = CreateBreakerHarness(transientThreshold: 5);
        var initial = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        var opA = initial.CreateClosedAdmission();
        var opB = initial.CreateClosedAdmission();

        var rA = await harness.Breaker.RecordClosedTransientFailureAsync(opA, "smtp_421", CancellationToken.None);
        var rB = await harness.Breaker.RecordClosedTransientFailureAsync(opB, "smtp_421", CancellationToken.None);

        rA.Applied.Should().BeTrue();
        rB.Applied.Should().BeTrue();
        rB.Snapshot!.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
        rB.Snapshot.ConsecutiveFailures.Should().Be(2);
        rB.Snapshot.StateGeneration.Should().Be(initial.StateGeneration);
        rB.Snapshot.Version.Should().Be(initial.Version + 2);
    }

    [Fact]
    public async Task Breaker_T5_StaleSuccessCannotEraseNewerFailures()
    {
        await using var harness = CreateBreakerHarness(transientThreshold: 5);
        var s0 = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        var opAtZero = s0.CreateClosedAdmission();

        var fail1 = await harness.Breaker.RecordClosedTransientFailureAsync(opAtZero, "smtp_421", CancellationToken.None);
        fail1.Snapshot!.ConsecutiveFailures.Should().Be(1);

        // T5a: op admitted at cf=0 is a provable no-op.
        var rZero = await harness.Breaker.RecordClosedSuccessAsync(opAtZero, CancellationToken.None);
        rZero.Applied.Should().BeFalse();
        (await harness.Breaker.GetLiveStateAsync(CancellationToken.None)).ConsecutiveFailures.Should().Be(1);

        // T5b: op D and C admitted at cf=1; C fails first (cf=2, V+2), then D reports success -> rejected.
        var opD = fail1.Snapshot.CreateClosedAdmission();
        var opC = fail1.Snapshot.CreateClosedAdmission();
        var fail2 = await harness.Breaker.RecordClosedTransientFailureAsync(opC, "smtp_421", CancellationToken.None);
        fail2.Snapshot!.ConsecutiveFailures.Should().Be(2);

        var staleSuccess = await harness.Breaker.RecordClosedSuccessAsync(opD, CancellationToken.None);
        staleSuccess.Applied.Should().BeFalse();
        (await harness.Breaker.GetLiveStateAsync(CancellationToken.None)).ConsecutiveFailures.Should().Be(2);

        // T5c: fresh op E admitted at V+2 succeeds -> resets cf to 0 while keeping state_generation unchanged.
        var opE = fail2.Snapshot.CreateClosedAdmission();
        var freshSuccess = await harness.Breaker.RecordClosedSuccessAsync(opE, CancellationToken.None);
        freshSuccess.Applied.Should().BeTrue();
        freshSuccess.Snapshot!.ConsecutiveFailures.Should().Be(0);
        freshSuccess.Snapshot.StateGeneration.Should().Be(s0.StateGeneration);
    }

    [Fact]
    public async Task Breaker_T6_SuccessCommittedBeforeConcurrentFailure_PreservesFailure()
    {
        await using var harness = CreateBreakerHarness(transientThreshold: 5);
        var s0 = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        var failInit = await harness.Breaker.RecordClosedTransientFailureAsync(s0.CreateClosedAdmission(), "smtp_421", CancellationToken.None);

        var opD = failInit.Snapshot!.CreateClosedAdmission();
        var opC = failInit.Snapshot.CreateClosedAdmission();

        var successRes = await harness.Breaker.RecordClosedSuccessAsync(opD, CancellationToken.None);
        successRes.Applied.Should().BeTrue();
        successRes.Snapshot!.ConsecutiveFailures.Should().Be(0);

        var failureRes = await harness.Breaker.RecordClosedTransientFailureAsync(opC, "smtp_421", CancellationToken.None);
        failureRes.Applied.Should().BeTrue();
        failureRes.Snapshot!.ConsecutiveFailures.Should().Be(1);
        failureRes.Snapshot.StateGeneration.Should().Be(s0.StateGeneration);
    }

    [Fact]
    public async Task Breaker_T8_And_T9_ProbeReleaseAndRecipientPermanentFailureRecovery()
    {
        await using var harness = CreateBreakerHarness(transientThreshold: 5);
        var s0 = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        await harness.Breaker.RecordClosedOperationalFailureAsync(s0.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromMinutes(6));

        // T8: release returns to Open with immediate cooldown expiry and preserves cf=1.
        var openSnap = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        var lease1 = (await harness.Breaker.TryAcquireHalfOpenProbeAsync("p1", openSnap.ResetEpoch, openSnap.StateGeneration, CancellationToken.None))!;
        var released = await harness.Breaker.ReleaseHalfOpenProbeAsync(lease1, CancellationToken.None);
        released.Applied.Should().BeTrue();
        released.Snapshot!.State.Should().Be(SmtpCircuitBreakerStateKind.Open);
        released.Snapshot.ConsecutiveFailures.Should().Be(1);
        released.Snapshot.IsCooldownExpired(harness.Clock.GetUtcNow()).Should().BeTrue();

        // Stale lease1 rejected.
        (await harness.Breaker.RecordProbeSuccessAsync(lease1, CancellationToken.None)).Applied.Should().BeFalse();

        // T9: new lease2 can acquire immediately; recipient permanent failure proves SMTP healthy -> closes breaker.
        var lease2 = (await harness.Breaker.TryAcquireHalfOpenProbeAsync("p2", released.Snapshot.ResetEpoch, released.Snapshot.StateGeneration, CancellationToken.None))!;
        var closed = await harness.Breaker.RecordProbeSuccessAsync(lease2, CancellationToken.None);
        closed.Applied.Should().BeTrue();
        closed.Snapshot!.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
        closed.Snapshot.ConsecutiveFailures.Should().Be(0);
    }

    [Fact]
    public async Task Breaker_T10_ResetFencesAllOldOperationsAndProbes()
    {
        await using var harness = CreateBreakerHarness(transientThreshold: 5);
        var s0 = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        var oldClosed = s0.CreateClosedAdmission();
        await harness.Breaker.RecordClosedOperationalFailureAsync(oldClosed, "smtp_535_auth_failed", CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromMinutes(6));
        var openSnap = await harness.Breaker.GetLiveStateAsync(CancellationToken.None);
        var oldProbe = (await harness.Breaker.TryAcquireHalfOpenProbeAsync("p-old", openSnap.ResetEpoch, openSnap.StateGeneration, CancellationToken.None))!;

        var resetSnap = await harness.Breaker.ResetAsync("admin_reset", CancellationToken.None);
        resetSnap.State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
        resetSnap.ResetEpoch.Should().Be(s0.ResetEpoch + 1);
        resetSnap.StateGeneration.Should().BeGreaterThan(oldProbe.StateGeneration);

        (await harness.Breaker.RecordClosedOperationalFailureAsync(oldClosed, "smtp_535_auth_failed", CancellationToken.None)).Applied.Should().BeFalse();
        (await harness.Breaker.RecordProbeSuccessAsync(oldProbe, CancellationToken.None)).Applied.Should().BeFalse();
        (await harness.Breaker.RecordProbeFailureAsync(oldProbe, "smtp_535_auth_failed", true, CancellationToken.None)).Applied.Should().BeFalse();
    }

    [Fact]
    public async Task Breaker_T11a_T11b_T11c_T11d_CachePublicationSemantics()
    {
        // T11a: post-commit cancellation still publishes snapshot to cache.
        await using (var h = CreateBreakerHarness(transientThreshold: 5))
        {
            var s0 = await h.Breaker.GetLiveStateAsync(CancellationToken.None);
            using var cts = new CancellationTokenSource();
            h.Breaker.AfterDatabaseMutationCommitted = _ => cts.Cancel();
            var r = await h.Breaker.RecordClosedOperationalFailureAsync(s0.CreateClosedAdmission(), "smtp_535_auth_failed", cts.Token);
            r.Applied.Should().BeTrue();
            var cached = await h.Breaker.GetCachedStateAsync(CancellationToken.None);
            cached.State.Should().Be(SmtpCircuitBreakerStateKind.Open);
        }

        // T11b: throwing IMemoryCache does not fail committed DB mutation and evicts safely.
        var throwingCache = new ThrowingMemoryCache();
        await using (var h = CreateBreakerHarness(transientThreshold: 5, cache: throwingCache))
        {
            var s0 = await h.Breaker.GetLiveStateAsync(CancellationToken.None);
            var r = await h.Breaker.RecordClosedOperationalFailureAsync(s0.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
            r.Applied.Should().BeTrue();
            throwingCache.RemoveCount.Should().BeGreaterThan(0);
        }

        // T11c: stale read racing with OnChange/config reload is discarded and reset executes.
        await using (var h = CreateBreakerHarness(transientThreshold: 5))
        {
            var enteredRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = true;
            h.Breaker.BeforeDatabaseReadAsync = async () =>
            {
                if (first)
                {
                    first = false;
                    enteredRead.TrySetResult();
                    await releaseRead.Task;
                }
            };

            var readTask = h.Breaker.GetLiveStateAsync(CancellationToken.None);
            await enteredRead.Task;
            h.ReloadConfig("smtp.reloaded.example.com");
            releaseRead.TrySetResult();

            var snapAfterReload = await readTask;
            snapAfterReload.ResetEpoch.Should().Be(1);
        }

        // T11d: out-of-order local publish cannot regress (ResetEpoch, StateGeneration, Version).
        await using (var h = CreateBreakerHarness(transientThreshold: 5))
        {
            var s0 = await h.Breaker.GetLiveStateAsync(CancellationToken.None);
            var currentGen = h.Breaker.CurrentConfigGeneration;
            var newer = s0 with { Version = 12, ConsecutiveFailures = 2 };
            var older = s0 with { Version = 11, ConsecutiveFailures = 1 };
            h.Breaker.TryPublishSnapshot(currentGen, newer, isConfigResetApplied: false);
            h.Breaker.TryPublishSnapshot(currentGen, older, isConfigResetApplied: false);

            var cached = await h.Breaker.GetCachedStateAsync(CancellationToken.None);
            cached.Version.Should().Be(12);
            cached.ConsecutiveFailures.Should().Be(2);
        }
    }

    [Fact]
    public async Task EmailOutboxDispatcher_EnforcesSevenAttemptBoundary_AndDeferralWithoutBurningRetry()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_disp_{Guid.NewGuid():N}";
        var services = BuildTestServices(dbName, clock, out var transport);
        await using var provider = services.BuildServiceProvider();

        var userId = Guid.CreateVersion7();
        Guid msgOperational;
        Guid msgTransient7;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser
            {
                Id = userId,
                UserName = "u@example.com",
                Email = "u@example.com",
                EmailConfirmed = true,
                DisplayName = "User",
                CreatedAt = BaseNow,
                UpdatedAt = BaseNow,
            });
            db.NotificationPreferences.Add(new NotificationPreferences
            {
                UserId = userId,
                Enabled = true,
                PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email],
            });

            var op = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"test:op:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = 0,
                NextAttemptAt = BaseNow,
                CreatedAt = BaseNow,
            };
            msgOperational = op.Id;

            var tr = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"test:tr:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = 6, // Attempt #7 (0 initial + 6 retries)
                NextAttemptAt = BaseNow.AddSeconds(10),
                CreatedAt = BaseNow,
            };
            msgTransient7 = tr.Id;

            db.NotificationOutbox.AddRange(op, tr);
            await db.SaveChangesAsync();
        }

        // First: operational failure defers without burning RetryCount.
        transport.NextResult = new SmtpSendResult(false, SmtpFailureKind.OperationalAuthFailure, "smtp_535_auth_failed", "smtp_535_auth_failed");
        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            (await disp.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.NotificationOutbox.SingleAsync(o => o.Id == msgOperational);
            row.Status.Should().Be(OutboxStatus.Pending);
            row.RetryCount.Should().Be(0);
            row.NextAttemptAt.Should().BeAfter(BaseNow);
            (await db.NotificationHistory.CountAsync(h => h.OutboxId == msgOperational)).Should().Be(0);
        }

        // Reset breaker; advance clock so Attempt #7 runs and fails transiently -> terminal Failed (NEVER RetryCount = 7 Pending).
        await provider.GetRequiredService<ISmtpCircuitBreaker>().ResetAsync("test_reset", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(15));
        transport.NextResult = new SmtpSendResult(false, SmtpFailureKind.TransientSmtpFailure, "smtp_transient_421", "smtp_transient_421");
        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            (await disp.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.NotificationOutbox.SingleAsync(o => o.Id == msgTransient7);
            row.Status.Should().Be(OutboxStatus.Failed);
            row.RetryCount.Should().Be(6);
            var hist = await db.NotificationHistory.SingleAsync(h => h.OutboxId == msgTransient7);
            hist.DeliveryStatus.Should().Be(DeliveryStatus.Failed);
        }
    }

    [Fact]
    public async Task EmailOutboxDispatcher_PreSmtpDedup_SkipsSmtpAndConvergesExistingHistory()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_dedup_{Guid.NewGuid():N}";
        var services = BuildTestServices(dbName, clock, out var transport);
        await using var provider = services.BuildServiceProvider();

        var userId = Guid.CreateVersion7();
        var msgId = Guid.CreateVersion7();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser
            {
                Id = userId,
                UserName = "d@example.com",
                Email = "d@example.com",
                EmailConfirmed = true,
                DisplayName = "Dup",
                CreatedAt = BaseNow,
                UpdatedAt = BaseNow,
            });
            var outbox = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"test:dup:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                NextAttemptAt = BaseNow,
                CreatedAt = BaseNow,
            };
            db.NotificationOutbox.Add(outbox);
            db.NotificationHistory.Add(new NotificationHistoryEntry
            {
                UserId = userId,
                OutboxId = outbox.Id,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Title = "EpisodeAlert",
                Body = "Already sent",
                SentAt = BaseNow,
                DeliveryStatus = DeliveryStatus.Delivered,
                ReadAt = BaseNow,
            });
            await db.SaveChangesAsync();
            msgId = outbox.Id;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            (await disp.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
        }

        transport.SendCount.Should().Be(0);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.NotificationOutbox.SingleAsync(o => o.Id == msgId)).Status.Should().Be(OutboxStatus.Processed);
        }
    }

    [Fact]
    public async Task ReleaseEventNotifier_And_DueNotificationProcessor_HandleEmailEligibilityIndependently()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_rel_{Guid.NewGuid():N}";
        var services = BuildTestServices(dbName, clock, out _);
        await using var provider = services.BuildServiceProvider();

        var verifiedUser = Guid.CreateVersion7();
        var unverifiedUser = Guid.CreateVersion7();
        EpisodeRelease release;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Dark", ShowType = ShowType.Tv };
            var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
            var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
            release = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddMinutes(-5), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
            release.Episode = ep;
            db.Shows.Add(show);
            db.Seasons.Add(season);
            db.Episodes.Add(ep);
            db.EpisodeReleases.Add(release);

            foreach (var (id, confirmed, email) in new[] { (verifiedUser, true, "v@example.com"), (unverifiedUser, false, "u@example.com") })
            {
                db.Users.Add(new ApplicationUser { Id = id, UserName = email, Email = email, EmailConfirmed = confirmed, DisplayName = email, CreatedAt = BaseNow, UpdatedAt = BaseNow });
                db.UserPreferences.Add(new UserPreferences { UserId = id, DefaultCountryCode = "US", Language = "en", TimeZone = "UTC", UpdatedAt = BaseNow });
                db.UserShows.Add(new UserShow { UserId = id, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = BaseNow });
                db.NotificationPreferences.Add(new NotificationPreferences
                {
                    UserId = id,
                    Enabled = true,
                    AiredNotificationsEnabled = true,
                    PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email],
                });
            }

            await db.SaveChangesAsync();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var notifier = scope.ServiceProvider.GetRequiredService<ReleaseEventNotifier>();
            var inserted = await notifier.OnReleaseAiredAsync(release, CancellationToken.None);
            inserted.Should().Be(4); // 2 users * (InApp + Email)

            var due = scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>();
            var enqueued = await due.ProcessAsync(20, CancellationToken.None);
            enqueued.Should().Be(3); // InApp x2 + Email x1 (unverified cancelled)
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var unverifiedEmail = await db.ScheduledNotifications
                .SingleAsync(s => s.UserId == unverifiedUser && s.Channel == NotificationChannel.Email);
            unverifiedEmail.Status.Should().Be(ScheduledNotificationStatus.Cancelled);
            unverifiedEmail.CancelReason.Should().Be(ShowNotificationPolicy.ReasonEmailUnverified);
        }
    }

    [Fact]
    public async Task EmailVerificationSender_CoversClosedSend_AlreadyVerified_Unavailable_AndHalfOpenProbeRecovery()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_verify_{Guid.NewGuid():N}";
        var services = BuildTestServices(dbName, clock, out var transport);
        var logger = new CapturingLogger<EmailVerificationSender>();
        services.AddSingleton<ILogger<EmailVerificationSender>>(logger);
        await using var provider = services.BuildServiceProvider();

        var unverifiedId = Guid.CreateVersion7();
        var verifiedId = Guid.CreateVersion7();
        await using (var scope = provider.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var u1 = new ApplicationUser
            {
                Id = unverifiedId,
                UserName = "verify-secret@example.com",
                Email = "verify-secret@example.com",
                EmailConfirmed = false,
                DisplayName = "Ada",
                CreatedAt = BaseNow,
                UpdatedAt = BaseNow,
            };
            var u2 = new ApplicationUser
            {
                Id = verifiedId,
                UserName = "done@example.com",
                Email = "done@example.com",
                EmailConfirmed = true,
                DisplayName = "Grace",
                CreatedAt = BaseNow,
                UpdatedAt = BaseNow,
            };
            (await userManager.CreateAsync(u1, "Str0ngPass!23")).Succeeded.Should().BeTrue();
            (await userManager.CreateAsync(u2, "Str0ngPass!23")).Succeeded.Should().BeTrue();
        }

        // 1. Closed send succeeds; link targets /verify-email with userId and token; no PII/token logged.
        await using (var scope = provider.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<IEmailVerificationSender>();
            var r = await sender.SendVerificationEmailAsync(unverifiedId, "en", CancellationToken.None);
            r.Status.Should().Be(EmailVerificationSendStatus.Sent);
            transport.LastRequest.Should().NotBeNull();
            transport.LastRequest!.TextBody.Should().Contain($"/verify-email?userId={unverifiedId:D}&token=");
            foreach (var msg in logger.Messages)
            {
                msg.Should().NotContain("verify-secret@example.com");
            }
        }

        // 2. AlreadyVerified short-circuits without sending.
        var sendsBefore = transport.SendCount;
        await using (var scope = provider.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<IEmailVerificationSender>();
            var r = await sender.SendVerificationEmailAsync(verifiedId, "en", CancellationToken.None);
            r.Status.Should().Be(EmailVerificationSendStatus.AlreadyVerified);
            transport.SendCount.Should().Be(sendsBefore);
        }

        // 3. Operational failure opens breaker; subsequent send returns Unavailable during cooldown.
        transport.NextResult = new SmtpSendResult(false, SmtpFailureKind.OperationalAuthFailure, "smtp_535_auth_failed", "smtp_535_auth_failed");
        await using (var scope = provider.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<IEmailVerificationSender>();
            (await sender.SendVerificationEmailAsync(unverifiedId, "en", CancellationToken.None)).Status.Should().Be(EmailVerificationSendStatus.Unavailable);
            var sendsWhileOpen = transport.SendCount;
            (await sender.SendVerificationEmailAsync(unverifiedId, "en", CancellationToken.None)).Status.Should().Be(EmailVerificationSendStatus.Unavailable);
            transport.SendCount.Should().Be(sendsWhileOpen);
        }

        // 4. Advance past cooldown; verification sender acquires HalfOpen probe and recovers breaker to Closed.
        clock.Advance(TimeSpan.FromMinutes(6));
        transport.NextResult = SmtpSendResult.Ok;
        await using (var scope = provider.CreateAsyncScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<IEmailVerificationSender>();
            (await sender.SendVerificationEmailAsync(unverifiedId, "en", CancellationToken.None)).Status.Should().Be(EmailVerificationSendStatus.Sent);
        }
        (await provider.GetRequiredService<ISmtpCircuitBreaker>().GetLiveStateAsync(CancellationToken.None)).State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
    }

    [Fact]
    public async Task EmailDeliveryAvailabilityService_ReportsAllConfigAndBreakerStates()
    {
        var clock = new FakeTimeProvider(BaseNow);

        async Task<EmailDeliveryAvailability> CheckAsync(Dictionary<string, string?> extra, Func<ISmtpCircuitBreaker, Task>? mutate = null)
        {
            var dbName = $"ea_avail_{Guid.NewGuid():N}";
            var dict = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
            };
            foreach (var (k, v) in extra) dict[k] = v;
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
            var sc = new ServiceCollection();
            var env = new StubHostEnvironment(Environments.Development);
            sc.AddLogging();
            sc.AddSingleton<IHostEnvironment>(env);
            sc.AddApplication();
            sc.AddInfrastructure(cfg, env);
            sc.AddSingleton<TimeProvider>(clock);
            await using var sp = sc.BuildServiceProvider();
            var brk = sp.GetRequiredService<ISmtpCircuitBreaker>();
            if (mutate is not null) await mutate(brk);
            return await sp.GetRequiredService<IEmailDeliveryAvailabilityService>().GetAvailabilityAsync(CancellationToken.None);
        }

        (await CheckAsync(new() { ["Notifications:Email:Enabled"] = "false" })).Reason.Should().Be("feature_disabled");
        (await CheckAsync(new() { ["Notifications:Email:Enabled"] = "true" })).Reason.Should().Be("smtp_not_configured");
        (await CheckAsync(new() { ["Notifications:Email:Enabled"] = "true", ["Smtp:Host"] = "bad host!" })).Reason.Should().Be("smtp_invalid_configuration");

        var valid = new Dictionary<string, string?> { ["Notifications:Email:Enabled"] = "true", ["Smtp:Host"] = "smtp.ok.example.com", ["Smtp:Port"] = "587", ["Smtp:From"] = "noreply@example.com" };
        var closed = await CheckAsync(valid);
        closed.CanDeliver.Should().BeTrue();
        closed.BreakerState.Should().Be(SmtpCircuitBreakerStateKind.Closed);

        var open = await CheckAsync(valid, async b =>
        {
            var s = await b.GetLiveStateAsync(CancellationToken.None);
            await b.RecordClosedOperationalFailureAsync(s.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
        });
        open.CanDeliver.Should().BeFalse();
        open.Reason.Should().Be("smtp_circuit_open");
        open.CooldownUntil.Should().NotBeNull();

        var halfOpen = await CheckAsync(valid, async b =>
        {
            var s = await b.GetLiveStateAsync(CancellationToken.None);
            var o = (await b.RecordClosedOperationalFailureAsync(s.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None)).Snapshot!;
            clock.Advance(TimeSpan.FromMinutes(6));
            await b.TryAcquireHalfOpenProbeAsync("p1", o.ResetEpoch, o.StateGeneration, CancellationToken.None);
        });
        halfOpen.CanDeliver.Should().BeFalse();
        halfOpen.Reason.Should().Be("smtp_circuit_half_open");
    }

    [Fact]
    public async Task EmailOutboxDispatcher_AdmissionBudgetReleasesUnstartedRows_AndFreshnessExpiryWorksWhileUnavailable()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_budget_{Guid.NewGuid():N}";
        var services = BuildTestServices(dbName, clock, out var transport, admissionBudgetSeconds: 5);
        await using var provider = services.BuildServiceProvider();

        var userId = Guid.CreateVersion7();
        Guid id1, id2, staleId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "b@example.com", Email = "b@example.com", EmailConfirmed = true, DisplayName = "B", CreatedAt = BaseNow, UpdatedAt = BaseNow });
            var m1 = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"b1:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-2), CreatedAt = BaseNow };
            var m2 = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"b2:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-1), CreatedAt = BaseNow };
            var stale = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Aired, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"bs:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddHours(-30), CreatedAt = BaseNow.AddHours(-30) };
            db.NotificationOutbox.AddRange(m1, m2, stale);
            await db.SaveChangesAsync();
            id1 = m1.Id;
            id2 = m2.Id;
            staleId = stale.Id;
        }

        // First message completes cleanly while advancing clock past admission budget; m2 must be released back to Pending without SMTP send.
        transport.OnSend = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            return SmtpSendResult.Ok;
        };
        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            await disp.DispatchOnceAsync(CancellationToken.None);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.NotificationOutbox.SingleAsync(o => o.Id == staleId)).Status.Should().Be(OutboxStatus.Processed);
            (await db.NotificationOutbox.SingleAsync(o => o.Id == staleId)).LastError.Should().Contain("email_expired_while_unavailable");
            (await db.NotificationOutbox.SingleAsync(o => o.Id == id1)).Status.Should().Be(OutboxStatus.Processed);
            var second = await db.NotificationOutbox.SingleAsync(o => o.Id == id2);
            second.Status.Should().Be(OutboxStatus.Pending);
            second.RetryCount.Should().Be(0);
        }

        transport.SendCount.Should().Be(1);
    }

    [Fact]
    public async Task EmailOutboxDispatcher_M3_RechecksReleaseEventPreferencesBeforeSmtp_WhileUpcomingRemainsRuleGated()
    {
        static async Task<(ServiceProvider Provider, FakeTransport Transport, Guid UserId, Guid ShowId, Guid ReleaseId)> SeedEnabledUserAsync(
            string prefix,
            FakeTimeProvider clock,
            bool addEmailReminderRule = false)
        {
            var services = BuildTestServices($"ea_m3_{prefix}_{Guid.NewGuid():N}", clock, out var transport);
            var provider = services.BuildServiceProvider();
            var userId = Guid.CreateVersion7();

            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Severance", ShowType = ShowType.Tv };
            var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 2 };
            var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 2, EpisodeNumber = 1 };
            var futureRel = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, BaseNow);
            futureRel.Episode = ep;
            db.Shows.Add(show);
            db.Seasons.Add(season);
            db.Episodes.Add(ep);
            db.EpisodeReleases.Add(futureRel);
            db.Users.Add(new ApplicationUser
            {
                Id = userId,
                UserName = $"{prefix}@example.com",
                Email = $"{prefix}@example.com",
                EmailConfirmed = true,
                DisplayName = "M3",
                CreatedAt = BaseNow,
                UpdatedAt = BaseNow,
            });
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = BaseNow });
            // Initial state permits all relevant email notifications at enqueue time.
            db.NotificationPreferences.Add(new NotificationPreferences
            {
                UserId = userId,
                Enabled = true,
                PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email],
                AiredNotificationsEnabled = true,
                ReleaseChangeNotificationsEnabled = true,
            });
            if (addEmailReminderRule)
            {
                db.ReminderRules.Add(new ReminderRule
                {
                    UserId = userId,
                    OffsetMinutes = 180,
                    IsEnabled = true,
                    NotificationChannel = NotificationChannel.Email,
                    CreatedAt = BaseNow,
                });
            }

            await db.SaveChangesAsync();
            return (provider, transport, userId, show.Id, futureRel.Id);
        }

        // Case A: PreferredChannels drops Email after enqueue while both toggles remain true.
        // Aired & ReleaseChanged -> ReasonEmailDisabled; UpcomingReminder stays rule-gated and sends.
        {
            var clock = new FakeTimeProvider(BaseNow);
            var (provider, transport, userId, showId, relId) = await SeedEnabledUserAsync("casea", clock, addEmailReminderRule: true);
            await using var _ = provider;
            var sentIds = new List<string>();
            transport.OnSend = req =>
            {
                sentIds.Add(req.MessageId);
                return SmtpSendResult.Ok;
            };

            Guid airedId, changedId, upcomingId;
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var aired = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.Aired, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Aired Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3a_a:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-3), CreatedAt = BaseNow };
                var changed = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.ReleaseChanged, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Changed Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3a_c:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-2), CreatedAt = BaseNow };
                var upcoming = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.UpcomingReminder, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Upcoming Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3a_u:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-1), CreatedAt = BaseNow };
                db.NotificationOutbox.AddRange(aired, changed, upcoming);
                await db.SaveChangesAsync();
                airedId = aired.Id;
                changedId = changed.Id;
                upcomingId = upcoming.Id;
            }

            // Mutate preferences post-enqueue, pre-dispatch.
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.PreferredChannels = [NotificationChannel.InApp];
                await db.SaveChangesAsync();
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
            }

            transport.SendCount.Should().Be(1);
            sentIds.Should().ContainSingle().Which.Should().Contain(upcomingId.ToString("N"));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var airedOb = await db.NotificationOutbox.SingleAsync(o => o.Id == airedId);
                airedOb.Status.Should().Be(OutboxStatus.Processed);
                airedOb.LastError.Should().Contain(ShowNotificationPolicy.ReasonEmailDisabled);
                (await db.NotificationHistory.AnyAsync(h => h.OutboxId == airedId)).Should().BeFalse();

                var changedOb = await db.NotificationOutbox.SingleAsync(o => o.Id == changedId);
                changedOb.Status.Should().Be(OutboxStatus.Processed);
                changedOb.LastError.Should().Contain(ShowNotificationPolicy.ReasonEmailDisabled);
                (await db.NotificationHistory.AnyAsync(h => h.OutboxId == changedId)).Should().BeFalse();

                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == upcomingId)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
            }
        }

        // Case B: PreferredChannels keeps Email; AiredNotificationsEnabled is mutated to false after enqueue.
        // Aired -> ReasonNotificationsDisabled (not ReasonEmailDisabled); ReleaseChanged sends.
        {
            var clock = new FakeTimeProvider(BaseNow);
            var (provider, transport, userId, showId, relId) = await SeedEnabledUserAsync("caseb", clock);
            await using var _ = provider;
            var sentIds = new List<string>();
            transport.OnSend = req =>
            {
                sentIds.Add(req.MessageId);
                return SmtpSendResult.Ok;
            };

            Guid airedId, changedId;
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var aired = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.Aired, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Aired Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3b_a:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-2), CreatedAt = BaseNow };
                var changed = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.ReleaseChanged, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Changed Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3b_c:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-1), CreatedAt = BaseNow };
                db.NotificationOutbox.AddRange(aired, changed);
                await db.SaveChangesAsync();
                airedId = aired.Id;
                changedId = changed.Id;
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.AiredNotificationsEnabled = false;
                await db.SaveChangesAsync();
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
            }

            transport.SendCount.Should().Be(1);
            sentIds.Should().ContainSingle().Which.Should().Contain(changedId.ToString("N"));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var airedOb = await db.NotificationOutbox.SingleAsync(o => o.Id == airedId);
                airedOb.Status.Should().Be(OutboxStatus.Processed);
                airedOb.LastError.Should().Contain(ShowNotificationPolicy.ReasonNotificationsDisabled);
                airedOb.LastError.Should().NotContain(ShowNotificationPolicy.ReasonEmailDisabled);
                (await db.NotificationHistory.AnyAsync(h => h.OutboxId == airedId)).Should().BeFalse();

                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == changedId)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
            }
        }

        // Case C: PreferredChannels keeps Email; ReleaseChangeNotificationsEnabled is mutated to false after enqueue.
        // ReleaseChanged -> ReasonNotificationsDisabled (not ReasonEmailDisabled); Aired sends.
        {
            var clock = new FakeTimeProvider(BaseNow);
            var (provider, transport, userId, showId, relId) = await SeedEnabledUserAsync("casec", clock);
            await using var _ = provider;
            var sentIds = new List<string>();
            transport.OnSend = req =>
            {
                sentIds.Add(req.MessageId);
                return SmtpSendResult.Ok;
            };

            Guid airedId, changedId;
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var aired = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.Aired, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Aired Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3c_a:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-2), CreatedAt = BaseNow };
                var changed = new NotificationOutboxMessage { UserId = userId, ShowId = showId, EpisodeReleaseId = relId, NotificationType = NotificationType.ReleaseChanged, Channel = NotificationChannel.Email, Payload = new NotificationPayload("Changed Title", "Body", null, "ep", "en").Serialize(), IdempotencyKey = $"m3c_c:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-1), CreatedAt = BaseNow };
                db.NotificationOutbox.AddRange(aired, changed);
                await db.SaveChangesAsync();
                airedId = aired.Id;
                changedId = changed.Id;
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.ReleaseChangeNotificationsEnabled = false;
                await db.SaveChangesAsync();
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
            }

            transport.SendCount.Should().Be(1);
            sentIds.Should().ContainSingle().Which.Should().Contain(airedId.ToString("N"));
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var changedOb = await db.NotificationOutbox.SingleAsync(o => o.Id == changedId);
                changedOb.Status.Should().Be(OutboxStatus.Processed);
                changedOb.LastError.Should().Contain(ShowNotificationPolicy.ReasonNotificationsDisabled);
                changedOb.LastError.Should().NotContain(ShowNotificationPolicy.ReasonEmailDisabled);
                (await db.NotificationHistory.AnyAsync(h => h.OutboxId == changedId)).Should().BeFalse();

                (await db.NotificationHistory.SingleAsync(h => h.OutboxId == airedId)).DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
            }
        }
    }

    [Fact]
    public async Task EmailOutboxDispatcher_H2_PostSmtpFailureAndCancelPreserveLease_PoisonItemIsolated_AndL1DefersWithoutOpeningBreaker()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_h2_{Guid.NewGuid():N}";
        var services = BuildTestServices(dbName, clock, out var transport);
        await using var provider = services.BuildServiceProvider();

        var userId = Guid.CreateVersion7();
        Guid sentThenFailDbId, poisonId, validAfterPoisonId, cancelledDuringSmtpId, halfOpenPostFailId, configUnavailId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "h2@example.com", Email = "h2@example.com", EmailConfirmed = true, DisplayName = "H2", CreatedAt = BaseNow, UpdatedAt = BaseNow });

            var m1 = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h2_1:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-3), CreatedAt = BaseNow };
            var mPoison = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = "{not-valid-json", IdempotencyKey = $"h2_p:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-2), CreatedAt = BaseNow };
            var mValid = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h2_v:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-1), CreatedAt = BaseNow };
            db.NotificationOutbox.AddRange(m1, mPoison, mValid);
            await db.SaveChangesAsync();
            sentThenFailDbId = m1.Id;
            poisonId = mPoison.Id;
            validAfterPoisonId = mValid.Id;
        }

        // 1. Closed batch: m1 gets 250 OK then DB finalization throws (must stay Processing, NOT Pending!),
        //    mPoison throws JsonException (must increment RetryCount to 1, NOT starve mValid), mValid delivers cleanly!
        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            disp.BeforeFinalizeTerminalSaveAsync = id => id == sentThenFailDbId
                ? throw new InvalidOperationException("Simulated DB blip after 250 OK.")
                : Task.CompletedTask;
            await disp.DispatchOnceAsync(CancellationToken.None);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var postFail = await db.NotificationOutbox.SingleAsync(o => o.Id == sentThenFailDbId);
            postFail.Status.Should().Be(OutboxStatus.Processing);
            postFail.RetryCount.Should().Be(0);

            var poison = await db.NotificationOutbox.SingleAsync(o => o.Id == poisonId);
            poison.Status.Should().Be(OutboxStatus.Pending);
            poison.RetryCount.Should().Be(1);
            poison.LastError.Should().Contain("pre_send_error:");

            var valid = await db.NotificationOutbox.SingleAsync(o => o.Id == validAfterPoisonId);
            valid.Status.Should().Be(OutboxStatus.Processed);
        }

        // 2. Cancellation during SMTP I/O leaves row in Processing (never released as unstarted).
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var mCancel = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h2_c:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-1), CreatedAt = BaseNow };
            db.NotificationOutbox.Add(mCancel);
            await db.SaveChangesAsync();
            cancelledDuringSmtpId = mCancel.Id;
        }

        using (var cts = new CancellationTokenSource())
        {
            transport.OnSend = _ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            };
            await using var scope = provider.CreateAsyncScope();
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            var act = async () => await disp.DispatchOnceAsync(cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.NotificationOutbox.SingleAsync(o => o.Id == cancelledDuringSmtpId)).Status.Should().Be(OutboxStatus.Processing);
        }

        // 3. HalfOpen probe: post-SMTP DB failure preserves Processing lease (never immediately released to Pending).
        var breaker = provider.GetRequiredService<ISmtpCircuitBreaker>();
        var liveSnap = await breaker.GetLiveStateAsync(CancellationToken.None);
        await breaker.RecordClosedOperationalFailureAsync(liveSnap.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var mHo = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h2_ho:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-10), CreatedAt = clock.GetUtcNow() };
            db.NotificationOutbox.Add(mHo);
            await db.SaveChangesAsync();
            halfOpenPostFailId = mHo.Id;
        }

        transport.OnSend = null;
        transport.NextResult = SmtpSendResult.Ok;
        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            disp.BeforeFinalizeTerminalSaveAsync = id => id == halfOpenPostFailId
                ? throw new InvalidOperationException("Simulated DB blip after probe 250 OK.")
                : Task.CompletedTask;
            await disp.DispatchOnceAsync(CancellationToken.None);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.NotificationOutbox.SingleAsync(o => o.Id == halfOpenPostFailId)).Status.Should().Be(OutboxStatus.Processing);
            (await breaker.GetLiveStateAsync(CancellationToken.None)).State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
        }

        // 4. L1: ConfigurationUnavailable defers without burning RetryCount or opening breaker.
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var mCfg = new NotificationOutboxMessage { UserId = userId, NotificationType = NotificationType.Test, Channel = NotificationChannel.Email, Payload = NotificationComposer.Test("en").Serialize(), IdempotencyKey = $"h2_cfg:{Guid.NewGuid():N}", Status = OutboxStatus.Pending, NextAttemptAt = BaseNow.AddSeconds(-20), CreatedAt = clock.GetUtcNow() };
            db.NotificationOutbox.Add(mCfg);
            await db.SaveChangesAsync();
            configUnavailId = mCfg.Id;
        }

        transport.NextResult = new SmtpSendResult(false, SmtpFailureKind.ConfigurationUnavailable, "smtp_not_configured", "smtp_not_configured");
        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            await disp.DispatchOnceAsync(CancellationToken.None);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cfgRow = await db.NotificationOutbox.SingleAsync(o => o.Id == configUnavailId);
            cfgRow.Status.Should().Be(OutboxStatus.Pending);
            cfgRow.RetryCount.Should().Be(0);
            (await breaker.GetLiveStateAsync(CancellationToken.None)).State.Should().Be(SmtpCircuitBreakerStateKind.Closed);
        }
    }

    [Fact]
    public async Task EmailOutboxDispatcher_H2_HalfOpenCancellationDuringSmtp_ReleasesProbeAndPreservesProcessingLease()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var services = BuildTestServices($"ea_h2_hocancel_{Guid.NewGuid():N}", clock, out var transport);
        await using var provider = services.BuildServiceProvider();

        var breaker = provider.GetRequiredService<ISmtpCircuitBreaker>();
        var initial = await breaker.GetLiveStateAsync(CancellationToken.None);
        var opened = await breaker.RecordClosedOperationalFailureAsync(initial.CreateClosedAdmission(), "smtp_535_auth_failed", CancellationToken.None);
        opened.TransitionedToOpen.Should().BeTrue();
        clock.Advance(TimeSpan.FromMinutes(6));

        var userId = Guid.CreateVersion7();
        Guid outboxId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "hoc@example.com", Email = "hoc@example.com", EmailConfirmed = true, DisplayName = "HOC", CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() });
            var msg = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"h2_hoc:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                NextAttemptAt = clock.GetUtcNow().AddSeconds(-5),
                CreatedAt = clock.GetUtcNow(),
            };
            db.NotificationOutbox.Add(msg);
            await db.SaveChangesAsync();
            outboxId = msg.Id;
        }

        var sawHalfOpenDuringSmtp = false;
        using (var cts = new CancellationTokenSource())
        {
            transport.OnSend = _ =>
            {
                var duringState = breaker.GetLiveStateAsync(CancellationToken.None).GetAwaiter().GetResult();
                sawHalfOpenDuringSmtp = duringState.State == SmtpCircuitBreakerStateKind.HalfOpen;
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            };

            await using var scope = provider.CreateAsyncScope();
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            var act = async () => await disp.DispatchOnceAsync(cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        sawHalfOpenDuringSmtp.Should().BeTrue("the dispatcher must acquire a HalfOpen probe before invoking SMTP transport");

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
            row.Status.Should().Be(OutboxStatus.Processing);
            (await db.NotificationHistory.AnyAsync(h => h.OutboxId == outboxId)).Should().BeFalse();
        }

        var after = await breaker.GetLiveStateAsync(CancellationToken.None);
        after.State.Should().Be(SmtpCircuitBreakerStateKind.Open);
        after.HalfOpenProbeOwner.Should().BeNull();
    }

    [Fact]
    public async Task EmailOutboxDispatcher_H2_PoisonPayloadAtMaxRetries_ConvergesToTerminalFailedWithoutStarvingBatch()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var services = BuildTestServices($"ea_h2_poisonmax_{Guid.NewGuid():N}", clock, out var transport);
        await using var provider = services.BuildServiceProvider();

        var userId = Guid.CreateVersion7();
        Guid poisonId, snId, validId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var show = new Show { Title = "Dark", ShowType = ShowType.Tv };
            var season = new Season { Show = show, ShowId = show.Id, SeasonNumber = 1 };
            var ep = new Episode { Show = show, ShowId = show.Id, Season = season, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1 };
            var rel = EpisodeRelease.Create(ep.Id, "US", BaseNow.AddMinutes(-10), true, ProviderKind.Tvmaze, Confidence.High, BaseNow.AddDays(-1));
            rel.Episode = ep;
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "pm@example.com", Email = "pm@example.com", EmailConfirmed = true, DisplayName = "PM", CreatedAt = BaseNow, UpdatedAt = BaseNow });
            db.Shows.Add(show);
            db.Seasons.Add(season);
            db.Episodes.Add(ep);
            db.EpisodeReleases.Add(rel);

            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.Aired,
                Channel = NotificationChannel.Email,
                DueAtUtc = BaseNow.AddMinutes(-5),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                Status = ScheduledNotificationStatus.Enqueued,
                IdempotencyKey = $"h2_pmsn:{Guid.NewGuid():N}",
                CreatedAt = BaseNow.AddMinutes(-5),
                UpdatedAt = BaseNow.AddMinutes(-5),
            };
            var poison = new NotificationOutboxMessage
            {
                UserId = userId,
                ScheduledNotificationId = sn.Id,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = "{not-valid-json",
                IdempotencyKey = $"h2_pmax:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = NotificationOutboxMessage.MaxRetries,
                NextAttemptAt = BaseNow.AddSeconds(-2),
                CreatedAt = BaseNow.AddMinutes(-5),
            };
            var valid = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"h2_v2:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = 0,
                NextAttemptAt = BaseNow.AddSeconds(-1),
                CreatedAt = BaseNow.AddMinutes(-1),
            };
            db.ScheduledNotifications.Add(sn);
            db.NotificationOutbox.AddRange(poison, valid);
            await db.SaveChangesAsync();
            poisonId = poison.Id;
            snId = sn.Id;
            validId = valid.Id;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>().DispatchOnceAsync(CancellationToken.None);
        }

        transport.SendCount.Should().Be(1);
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var poisonRow = await db.NotificationOutbox.SingleAsync(o => o.Id == poisonId);
            poisonRow.Status.Should().Be(OutboxStatus.Failed);
            poisonRow.RetryCount.Should().Be(NotificationOutboxMessage.MaxRetries);
            poisonRow.LastError.Should().Contain("pre_send_error:");

            var poisonHistory = await db.NotificationHistory.Where(h => h.OutboxId == poisonId).ToListAsync();
            poisonHistory.Should().ContainSingle();
            poisonHistory[0].DeliveryStatus.Should().Be(DeliveryStatus.Failed);

            var snRow = await db.ScheduledNotifications.SingleAsync(s => s.Id == snId);
            snRow.Status.Should().Be(ScheduledNotificationStatus.Failed);

            var validRow = await db.NotificationOutbox.SingleAsync(o => o.Id == validId);
            validRow.Status.Should().Be(OutboxStatus.Processed);
            var validHistory = await db.NotificationHistory.Where(h => h.OutboxId == validId).ToListAsync();
            validHistory.Should().ContainSingle();
            validHistory[0].DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
        }
    }

    private static BreakerHarness CreateBreakerHarness(int transientThreshold, IMemoryCache? cache = null)
    {
        var clock = new FakeTimeProvider(BaseNow);
        var dbName = $"ea_brk_{Guid.NewGuid():N}";
        var dict = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
            ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:TransientCircuitBreakerThreshold"] = transientThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Notifications:Email:ConfigFailureCooldownSeconds"] = "300",
            ["Smtp:Host"] = "smtp.unit.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "noreply@example.com",
        };
        var cfgSource = new ReloadableConfigSource(dict);
        var config = new ConfigurationBuilder().Add(cfgSource).Build();

        var services = new ServiceCollection();
        var env = new StubHostEnvironment(Environments.Development);
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(config, env);
        services.AddSingleton<TimeProvider>(clock);
        if (cache is not null)
        {
            services.AddSingleton(cache);
        }

        var provider = services.BuildServiceProvider();
        var breaker = (PostgresSmtpCircuitBreaker)provider.GetRequiredService<ISmtpCircuitBreaker>();
        return new BreakerHarness(provider, breaker, clock, dict, config);
    }

    private static ServiceCollection BuildTestServices(
        string dbName,
        FakeTimeProvider clock,
        out FakeTransport transport,
        int admissionBudgetSeconds = 15)
    {
        transport = new FakeTransport();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
                ["Notifications:Email:EmailWorkerAdmissionBudgetSeconds"] = admissionBudgetSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Notifications:Email:PerMessageTimeoutSeconds"] = "4",
                ["Notifications:Email:SmtpOperationTimeoutSeconds"] = "2",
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
        services.AddInfrastructure(config, env);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<INotificationEmailTransport>(transport);
        return services;
    }

    private sealed class BreakerHarness(
        ServiceProvider provider,
        PostgresSmtpCircuitBreaker breaker,
        FakeTimeProvider clock,
        Dictionary<string, string?> values,
        IConfigurationRoot config) : IAsyncDisposable
    {
        public PostgresSmtpCircuitBreaker Breaker { get; } = breaker;
        public FakeTimeProvider Clock { get; } = clock;

        public void ReloadConfig(string newHost)
        {
            values["Smtp:Host"] = newHost;
            config.Reload();
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
        }
    }

    private sealed class FakeTransport : INotificationEmailTransport
    {
        public SmtpSendResult NextResult { get; set; } = SmtpSendResult.Ok;
        public Func<EmailMessageRequest, SmtpSendResult>? OnSend { get; set; }
        public EmailMessageRequest? LastRequest { get; private set; }
        public int SendCount { get; private set; }

        public Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct)
        {
            SendCount++;
            LastRequest = message;
            return Task.FromResult(OnSend is not null ? OnSend(message) : NextResult);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class ThrowingMemoryCache : IMemoryCache
    {
        public int RemoveCount { get; private set; }

        public ICacheEntry CreateEntry(object key) => throw new InvalidOperationException("Simulated cache failure.");
        public void Dispose() { }
        public void Remove(object key) => RemoveCount++;
        public bool TryGetValue(object key, out object? value)
        {
            value = null;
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

    private sealed class ReloadableConfigSource(Dictionary<string, string?> values) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new ReloadableConfigProvider(values);
    }

    private sealed class ReloadableConfigProvider(Dictionary<string, string?> values) : ConfigurationProvider
    {
        public override void Load() => Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
    }
}
