using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class EmailNotificationPr1UnitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    // -----------------------------------------------------------------------
    // Scenario 1: Delayed bounce after newer acceptance (v6 §4 #1)
    // -----------------------------------------------------------------------
    [Fact]
    public void DelayedBounceAfterNewerAcceptance_DoesNotIncrementFailureCount()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        var msgACreated = T0;                          // 10:00:00
        var msgBCreated = T0.AddMinutes(5);            // 10:05:00
        var msgBBouncedAt = T0.AddMinutes(6);          // 10:06:00
        var msgCCreated = T0.AddMinutes(6).AddSeconds(30); // 10:06:30
        var msgCAcceptedAt = T0.AddMinutes(8);         // 10:08:00
        var msgABouncedAt = T0.AddMinutes(9);          // 10:09:00

        prefs.RecordRecipientPermanentBounce(msgBCreated, 3, msgBBouncedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(1);
        prefs.EmailLastPermanentFailureAt.Should().Be(msgBCreated);

        prefs.RecordEmailAccepted(msgCCreated, msgCAcceptedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(0);
        prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(msgCCreated);
        prefs.EmailLastDeliveredAt.Should().Be(msgCAcceptedAt);

        // Delayed permanent bounce for A (created 10:00 < last accepted 10:06:30) must be ignored.
        prefs.RecordRecipientPermanentBounce(msgACreated, 3, msgABouncedAt).Should().BeFalse();
        prefs.EmailFailureCount.Should().Be(0);
        prefs.EmailLastPermanentFailureAt.Should().Be(msgBCreated);
        prefs.EmailDeliverySuppressedAt.Should().BeNull();
        prefs.EmailDeliverySuppressionReason.Should().BeNull();
    }

    // -----------------------------------------------------------------------
    // Scenario 2: Delayed acceptance after newer bounce (v6 §4 #2)
    // -----------------------------------------------------------------------
    [Fact]
    public void DelayedAcceptanceAfterNewerBounce_DoesNotResetFailureCount_ButAdvancesAuditTimestamp()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        var msgACreated = T0;                  // 10:00:00
        var msgBCreated = T0.AddMinutes(5);    // 10:05:00
        var msgBBouncedAt = T0.AddMinutes(6);  // 10:06:00
        var msgAAcceptedAt = T0.AddMinutes(7); // 10:07:00

        prefs.RecordRecipientPermanentBounce(msgBCreated, 3, msgBBouncedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(1);
        prefs.EmailLastPermanentFailureAt.Should().Be(msgBCreated);

        // Older A gets SMTP 250 OK after B bounced: must NOT reset EmailFailureCount.
        prefs.RecordEmailAccepted(msgACreated, msgAAcceptedAt).Should().BeFalse();
        prefs.EmailFailureCount.Should().Be(1);
        prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(msgACreated);
        prefs.EmailLastDeliveredAt.Should().Be(msgAAcceptedAt);
    }

    // -----------------------------------------------------------------------
    // Scenario 3: Delayed bounce processed before newer acceptance (v6 §4 #3)
    // -----------------------------------------------------------------------
    [Fact]
    public void DelayedBounceProcessedBeforeNewerAcceptance_KeepsMessageCreatedAtWatermark_SoNewerAcceptanceResets()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        var msgACreated = T0;                              // 10:00:00
        var msgBCreated = T0.AddMinutes(5);                // 10:05:00
        var msgBBouncedAt = T0.AddMinutes(6);              // 10:06:00
        var msgCCreated = T0.AddMinutes(6).AddSeconds(30); // 10:06:30
        var msgABouncedAt = T0.AddMinutes(7);              // 10:07:00
        var msgCAcceptedAt = T0.AddMinutes(8);             // 10:08:00

        prefs.RecordRecipientPermanentBounce(msgBCreated, 3, msgBBouncedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(1);
        prefs.EmailLastPermanentFailureAt.Should().Be(msgBCreated);

        // A's delayed bounce is processed at 10:07, but EmailLastPermanentFailureAt must stay at 10:05 (NOT 10:07).
        prefs.RecordRecipientPermanentBounce(msgACreated, 3, msgABouncedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(2);
        prefs.EmailLastPermanentFailureAt.Should().Be(msgBCreated);

        // C created at 10:06:30 > 10:05 must reset failure count even though A was processed at 10:07.
        prefs.RecordEmailAccepted(msgCCreated, msgCAcceptedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(0);
        prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(msgCCreated);
        prefs.EmailLastDeliveredAt.Should().Be(msgCAcceptedAt);
    }

    // -----------------------------------------------------------------------
    // Scenario 4: Fresh post-acceptance bounce streak & suppression threshold (v6 §4 #4)
    // -----------------------------------------------------------------------
    [Fact]
    public void FreshPostAcceptanceBounceStreak_SuppressesAtThreshold_AndAcceptanceDoesNotAutoUnsuppress()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        var msgCCreated = T0.AddMinutes(6).AddSeconds(30);
        prefs.RecordEmailAccepted(msgCCreated, T0.AddMinutes(8)).Should().BeTrue();

        var d = T0.AddMinutes(10);
        var e = T0.AddMinutes(11);
        var f = T0.AddMinutes(12);
        var suppressedAt = T0.AddMinutes(12).AddSeconds(5);

        prefs.RecordRecipientPermanentBounce(d, 3, d.AddSeconds(1)).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(1);
        prefs.EmailDeliverySuppressedAt.Should().BeNull();

        prefs.RecordRecipientPermanentBounce(e, 3, e.AddSeconds(1)).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(2);
        prefs.EmailDeliverySuppressedAt.Should().BeNull();

        prefs.RecordRecipientPermanentBounce(f, 3, suppressedAt).Should().BeTrue();
        prefs.EmailFailureCount.Should().Be(3);
        prefs.EmailDeliverySuppressedAt.Should().Be(suppressedAt);
        prefs.EmailDeliverySuppressionReason.Should().Be(NotificationPreferences.ReasonPermanentBounce);

        // Later SMTP acceptance must NOT clear automated delivery suppression.
        var g = T0.AddMinutes(15);
        prefs.RecordEmailAccepted(g, g.AddSeconds(1)).Should().BeFalse();
        prefs.EmailDeliverySuppressedAt.Should().Be(suppressedAt);
        prefs.EmailDeliverySuppressionReason.Should().Be(NotificationPreferences.ReasonPermanentBounce);
        prefs.EmailFailureCount.Should().Be(3);
        prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(g);
        prefs.EmailLastDeliveredAt.Should().Be(g.AddSeconds(1));
    }

    // -----------------------------------------------------------------------
    // Scenario 5: Clear suppression & unsubscribe independence (v6 §4 #5)
    // -----------------------------------------------------------------------
    [Fact]
    public void ClearEmailDeliverySuppression_RejectsStaleEvents_PreservesAudit_AndNeverClearsUnsubscribe()
    {
        var consentAt = T0.AddMinutes(1);
        var unsubscribedAt = T0.AddMinutes(16);
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        prefs.RecordEmailConsentUpdated(consentAt);

        prefs.RecordRecipientPermanentBounce(T0.AddMinutes(10), 1, T0.AddMinutes(11)).Should().BeTrue();
        prefs.EmailDeliverySuppressedAt.Should().NotBeNull();
        prefs.RecordEmailAccepted(T0.AddMinutes(12), T0.AddMinutes(13)).Should().BeFalse();

        prefs.MarkEmailUnsubscribed(unsubscribedAt);
        prefs.EmailUnsubscribedAt.Should().Be(unsubscribedAt);
        prefs.EmailConsentUpdatedAt.Should().Be(unsubscribedAt);

        var clearedAt = T0.AddMinutes(20);
        prefs.ClearEmailDeliverySuppression(clearedAt);

        prefs.EmailDeliverySuppressionClearedAt.Should().Be(clearedAt);
        prefs.EmailFailureCount.Should().Be(0);
        prefs.EmailDeliverySuppressedAt.Should().BeNull();
        prefs.EmailDeliverySuppressionReason.Should().BeNull();
        // Unsubscribe & consent timestamps MUST remain untouched.
        prefs.EmailUnsubscribedAt.Should().Be(unsubscribedAt);
        prefs.EmailConsentUpdatedAt.Should().Be(unsubscribedAt);
        // Historical monotonic audit fields preserved.
        prefs.EmailLastPermanentFailureAt.Should().Be(T0.AddMinutes(10));
        prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(T0.AddMinutes(12));
        prefs.EmailLastDeliveredAt.Should().Be(T0.AddMinutes(13));

        // Pre-clear stale bounce and acceptance are ignored.
        prefs.RecordRecipientPermanentBounce(T0.AddMinutes(15), 1, T0.AddMinutes(21)).Should().BeFalse();
        prefs.EmailFailureCount.Should().Be(0);
        prefs.EmailDeliverySuppressedAt.Should().BeNull();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(15)).Should().BeFalse();

        // Explicit resubscribe clears EmailUnsubscribedAt and advances EmailConsentUpdatedAt without touching health.
        prefs.RecordRecipientPermanentBounce(T0.AddMinutes(22), 3, T0.AddMinutes(22)).Should().BeTrue();
        var resubAt = T0.AddMinutes(25);
        prefs.ResubscribeEmail(resubAt);
        prefs.EmailUnsubscribedAt.Should().BeNull();
        prefs.EmailConsentUpdatedAt.Should().Be(resubAt);
        prefs.EmailFailureCount.Should().Be(1);
    }

    [Fact]
    public void ClearEmailDeliverySuppression_AdvancesClearedAtAboveFutureSkewedWatermarks()
    {
        var prefs = new NotificationPreferences
        {
            UserId = Guid.NewGuid(),
            EmailFailureCount = 3,
            EmailDeliverySuppressedAt = T0,
            EmailDeliverySuppressionReason = NotificationPreferences.ReasonPermanentBounce,
            EmailLastPermanentFailureAt = T0.AddMinutes(30),
            EmailLastAcceptedMessageCreatedAt = T0.AddMinutes(45),
        };

        prefs.ClearEmailDeliverySuppression(T0.AddMinutes(10));

        prefs.EmailDeliverySuppressionClearedAt.Should().Be(T0.AddMinutes(45));
        prefs.IsPermanentBounceEligible(T0.AddMinutes(40)).Should().BeFalse();
        prefs.IsPermanentBounceEligible(T0.AddMinutes(45)).Should().BeFalse();
        prefs.IsPermanentBounceEligible(T0.AddMinutes(45).AddTicks(1)).Should().BeTrue();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(45)).Should().BeFalse();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(45).AddTicks(1)).Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // Scenario 6: Strict '>' equality & null watermark combinations (v6 §4 #6)
    // -----------------------------------------------------------------------
    [Fact]
    public void StrictGreaterThanAndNullWatermarks_BehaveAccuratelyAcrossAllCombinations()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };

        // All null -> both eligible.
        prefs.GetEmailResetWatermark().Should().BeNull();
        prefs.GetEmailBounceWatermark().Should().BeNull();
        prefs.GetEmailAcceptanceResetWatermark().Should().BeNull();
        prefs.IsPermanentBounceEligible(T0).Should().BeTrue();
        prefs.IsAcceptanceEligibleToResetFailures(T0).Should().BeTrue();

        // Only EmailConsentUpdatedAt set.
        prefs.EmailConsentUpdatedAt = T0.AddMinutes(5);
        prefs.IsPermanentBounceEligible(T0.AddMinutes(5)).Should().BeFalse();
        prefs.IsPermanentBounceEligible(T0.AddMinutes(5).AddTicks(1)).Should().BeTrue();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(5)).Should().BeFalse();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(5).AddTicks(1)).Should().BeTrue();

        // Only EmailDeliverySuppressionClearedAt set.
        prefs.EmailConsentUpdatedAt = null;
        prefs.EmailDeliverySuppressionClearedAt = T0.AddMinutes(10);
        prefs.IsPermanentBounceEligible(T0.AddMinutes(10)).Should().BeFalse();
        prefs.IsPermanentBounceEligible(T0.AddMinutes(10).AddTicks(1)).Should().BeTrue();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(10)).Should().BeFalse();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(10).AddTicks(1)).Should().BeTrue();

        // Both set + health watermarks set independently.
        prefs.EmailConsentUpdatedAt = T0.AddMinutes(12);
        prefs.EmailLastAcceptedMessageCreatedAt = T0.AddMinutes(15);
        prefs.EmailLastPermanentFailureAt = T0.AddMinutes(18);
        prefs.GetEmailResetWatermark().Should().Be(T0.AddMinutes(12));
        prefs.GetEmailBounceWatermark().Should().Be(T0.AddMinutes(15));
        prefs.GetEmailAcceptanceResetWatermark().Should().Be(T0.AddMinutes(18));
        prefs.IsPermanentBounceEligible(T0.AddMinutes(15)).Should().BeFalse();
        prefs.IsPermanentBounceEligible(T0.AddMinutes(15).AddTicks(1)).Should().BeTrue();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(18)).Should().BeFalse();
        prefs.IsAcceptanceEligibleToResetFailures(T0.AddMinutes(18).AddTicks(1)).Should().BeTrue();
    }

    [Fact]
    public void RecordRecipientPermanentBounce_ThrowsForNonPositiveThreshold()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        var act = () => prefs.RecordRecipientPermanentBounce(T0, 0, T0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    // -----------------------------------------------------------------------
    // Defaults, Enum conversion, NotificationKeys, ShowNotificationPolicy
    // -----------------------------------------------------------------------
    [Fact]
    public void NotificationPreferences_DefaultsAreSafeAndOptInDisabled()
    {
        var prefs = new NotificationPreferences { UserId = Guid.NewGuid() };
        prefs.PreferredChannels.Should().Equal(NotificationChannel.InApp);
        prefs.PreferredChannels.Should().NotContain(NotificationChannel.Email);
        prefs.EmailUnsubscribedAt.Should().BeNull();
        prefs.EmailConsentUpdatedAt.Should().BeNull();
        prefs.EmailFailureCount.Should().Be(0);
        prefs.EmailDeliverySuppressedAt.Should().BeNull();
        prefs.EmailDeliverySuppressionReason.Should().BeNull();
        prefs.EmailDeliverySuppressionClearedAt.Should().BeNull();
        prefs.EmailLastPermanentFailureAt.Should().BeNull();
        prefs.EmailLastAcceptedMessageCreatedAt.Should().BeNull();
        prefs.EmailLastDeliveredAt.Should().BeNull();
    }

    [Fact]
    public void NotificationChannel_SnakeCaseConverter_SupportsEmailWithoutRegressingExisting()
    {
        var converter = new SnakeCaseEnumConverter<NotificationChannel>();
        converter.ConvertToProvider(NotificationChannel.InApp).Should().Be("in_app");
        converter.ConvertToProvider(NotificationChannel.WebPush).Should().Be("web_push");
        converter.ConvertToProvider(NotificationChannel.Email).Should().Be("email");
        converter.ConvertFromProvider("in_app").Should().Be(NotificationChannel.InApp);
        converter.ConvertFromProvider("web_push").Should().Be(NotificationChannel.WebPush);
        converter.ConvertFromProvider("email").Should().Be(NotificationChannel.Email);
    }

    [Fact]
    public void NotificationKeys_And_ShowNotificationPolicy_SupportEmailCorrectly()
    {
        var u = Guid.NewGuid();
        var e = Guid.NewGuid();
        var r = Guid.NewGuid();
        var n = Guid.NewGuid();

        NotificationKeys.AiredEmail(u, e).Should().Be($"aired:{u:N}:{e:N}:email").And.HaveLength(77);
        NotificationKeys.ReleaseChangedEmail(u, r, T0).Should().Be($"chg:{u:N}:{r:N}:{T0.UtcTicks}:email");
        NotificationKeys.ReleaseChangedEmail(u, r, T0).Length.Should().BeLessThanOrEqualTo(200);
        NotificationKeys.TestEmail(u, n).Should().Be($"test:{u:N}:{n:N}:email");
        NotificationKeys.Aired(u, e).Should().Be($"aired:{u:N}:{e:N}");

        ShowNotificationPolicy.IsReversibleCancelReason(ShowNotificationPolicy.ReasonEmailDisabled).Should().BeTrue();
        ShowNotificationPolicy.IsReversibleCancelReason(ShowNotificationPolicy.ReasonEmailSuppressed).Should().BeTrue();
        ShowNotificationPolicy.IsReversibleCancelReason(ShowNotificationPolicy.ReasonEmailUnsubscribed).Should().BeFalse();
        ShowNotificationPolicy.IsReversibleCancelReason(ShowNotificationPolicy.ReasonEmailFeatureDisabled).Should().BeFalse();
        ShowNotificationPolicy.IsReversibleCancelReason(ShowNotificationPolicy.ReasonSmtpNotConfigured).Should().BeFalse();
        ShowNotificationPolicy.IsReversibleCancelReason(ShowNotificationPolicy.ReasonEmailUnverified).Should().BeFalse();
    }

    // -----------------------------------------------------------------------
    // Structural SMTP validation & operational config
    // -----------------------------------------------------------------------
    [Fact]
    public void NotificationSmtpOptions_ValidateConfiguration_CoversAllStructuralRules()
    {
        // Unconfigured default
        new NotificationSmtpOptions().ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.NotConfigured, null));

        // Credentials without host -> InvalidConfiguration
        new NotificationSmtpOptions { User = "u", Password = "p" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:Host"));

        // Invalid host
        new NotificationSmtpOptions { Host = "bad host!" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:Host"));

        // Invalid ports
        new NotificationSmtpOptions { Host = "smtp.example.com", Port = 0 }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:Port"));
        new NotificationSmtpOptions { Host = "smtp.example.com", Port = 65536 }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:Port"));

        // Invalid From / CRLF injection
        new NotificationSmtpOptions { Host = "smtp.example.com", From = "not-an-email" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:From"));
        new NotificationSmtpOptions { Host = "smtp.example.com", From = "a@example.com\r\nBcc: evil@example.com" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:From"));

        // Auth symmetry
        new NotificationSmtpOptions { Host = "smtp.example.com", User = "only-user" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:Password"));
        new NotificationSmtpOptions { Host = "smtp.example.com", Password = "only-password" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:User"));
        new NotificationSmtpOptions { Host = "smtp.example.com", UseAuthentication = true }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:User"));

        // Security modes
        new NotificationSmtpOptions { Host = "smtp.example.com", SecurityMode = "999" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));
        new NotificationSmtpOptions { Host = "smtp.example.com", Port = 25, SecurityMode = "SslOnConnect" }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));

        // Production plaintext-auth prohibition
        new NotificationSmtpOptions
        {
            Host = "smtp.example.com",
            Port = 587,
            User = "u",
            Password = "p",
            From = "EpisodeAlert <no-reply@episodealert.app>",
            SecurityMode = "None",
        }.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));

        // Non-production plaintext-auth allowed for local dev relays
        new NotificationSmtpOptions
        {
            Host = "localhost",
            Port = 1025,
            User = "u",
            Password = "p",
            SecurityMode = "None",
        }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));

        // Valid Production config
        new NotificationSmtpOptions
        {
            Host = "smtp.example.com",
            Port = 465,
            User = "u",
            Password = "p",
            From = "EpisodeAlert <no-reply@episodealert.app>",
            SecurityMode = "SslOnConnect",
        }.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));

        // Unauthenticated plaintext relay rejected in Production, allowed in non-Production
        new NotificationSmtpOptions
        {
            Host = "relay.internal",
            Port = 25,
            From = "EpisodeAlert <no-reply@episodealert.app>",
            EnableSsl = false,
        }.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));

        new NotificationSmtpOptions
        {
            Host = "relay.internal",
            Port = 25,
            From = "EpisodeAlert <no-reply@episodealert.app>",
            EnableSsl = false,
        }.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
    }

    [Fact]
    public void EmailNotificationConfig_EnforcesProductionDefaults_Clamping_AndZeroSecretLogging()
    {
        var logger = new CapturingLogger<EmailNotificationConfig>();
        var emailMonitor = new StaticOptionsMonitor<EmailNotificationOptions>(new EmailNotificationOptions
        {
            Enabled = true,
            RequireVerifiedEmail = null,
            MaxUnavailableDeferralHours = 200,
            MaxConsecutivePermanentFailures = 0,
            ConfigFailureCooldownSeconds = 5,
        });
        var smtpMonitor = new StaticOptionsMonitor<NotificationSmtpOptions>(new NotificationSmtpOptions
        {
            Host = "secret-smtp.internal.example",
            Port = 587,
            User = "secret-user",
            Password = "super-secret-password",
            From = "EpisodeAlert <no-reply@episodealert.app>",
            SecurityMode = "None",
        });

        var config = new EmailNotificationConfig(
            emailMonitor,
            smtpMonitor,
            new StubHostEnvironment(Environments.Production),
            logger);

        config.Enabled.Should().BeTrue();
        config.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
        config.IsConfigured.Should().BeFalse();
        config.CanDeliver.Should().BeFalse();
        config.AvailabilityReason.Should().Be("smtp_invalid_configuration");
        config.RequireVerifiedEmail.Should().BeTrue();
        config.MaxUnavailableDeferralWindow.Should().Be(TimeSpan.FromHours(72));
        config.MaxConsecutivePermanentFailures.Should().Be(1);
        config.ConfigFailureCooldown.Should().Be(TimeSpan.FromSeconds(30));

        // Warning must log only the setting key, never hostname/user/password.
        logger.Messages.Should().ContainSingle();
        logger.Messages[0].Should().Contain("Smtp:SecurityMode");
        logger.Messages[0].Should().NotContain("secret-smtp.internal.example");
        logger.Messages[0].Should().NotContain("secret-user");
        logger.Messages[0].Should().NotContain("super-secret-password");

        // Feature disabled takes precedence in AvailabilityReason.
        emailMonitor.Set(new EmailNotificationOptions { Enabled = false });
        config.Enabled.Should().BeFalse();
        config.CanDeliver.Should().BeFalse();
        config.AvailabilityReason.Should().Be("feature_disabled");
    }

    // -----------------------------------------------------------------------
    // PR 3 API validator unlock & password-reset independence
    // -----------------------------------------------------------------------
    [Fact]
    public void Validators_AllowInAppWebPushAndEmail_AndRejectUndefinedEnumValues()
    {
        var ruleValidator = new ReminderRuleRequestValidator();
        ruleValidator.Validate(new ReminderRuleRequest(60, true, NotificationChannel.InApp)).IsValid.Should().BeTrue();
        ruleValidator.Validate(new ReminderRuleRequest(60, true, NotificationChannel.WebPush)).IsValid.Should().BeTrue();
        ruleValidator.Validate(new ReminderRuleRequest(60, true, NotificationChannel.Email)).IsValid.Should().BeTrue();
        ruleValidator.Validate(new ReminderRuleRequest(60, true, (NotificationChannel)999)).IsValid.Should().BeFalse();

        var prefsValidator = new NotificationPreferencesDtoValidator();
        prefsValidator.Validate(new NotificationPreferencesDto(true, [NotificationChannel.InApp, NotificationChannel.WebPush], true, true, false, "22:00", "08:00"))
            .IsValid.Should().BeTrue();
        prefsValidator.Validate(new NotificationPreferencesDto(true, [NotificationChannel.InApp, NotificationChannel.Email], true, true, false, "22:00", "08:00"))
            .IsValid.Should().BeTrue();
        prefsValidator.Validate(new NotificationPreferencesDto(true, [(NotificationChannel)999], true, true, false, "22:00", "08:00"))
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public void NotificationSmtpOptions_OverlayBinding_LegacyOnly_CompleteDedicated_AndPartialOverlay()
    {
        // 1. Legacy-only Smtp section configures notification SMTP cleanly.
        var legacyCfg = BuildConfig(new()
        {
            ["Smtp:Host"] = "smtp.legacy.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-pass",
            ["Smtp:From"] = "Legacy <legacy@episodealert.app>",
        });
        var legacyOpts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(legacyCfg, legacyOpts);
        legacyOpts.Host.Should().Be("smtp.legacy.example.com");
        legacyOpts.Port.Should().Be(587);
        legacyOpts.User.Should().Be("legacy-user");
        legacyOpts.Password.Should().Be("legacy-pass");
        legacyOpts.From.Should().Be("Legacy <legacy@episodealert.app>");
        legacyOpts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));

        // 2. Complete dedicated Notifications:Email:Smtp section takes full precedence.
        var dedicatedCfg = BuildConfig(new()
        {
            ["Smtp:Host"] = "smtp.legacy.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-pass",
            ["Smtp:From"] = "Legacy <legacy@episodealert.app>",
            ["Notifications:Email:Smtp:Host"] = "smtp.notif.example.com",
            ["Notifications:Email:Smtp:Port"] = "465",
            ["Notifications:Email:Smtp:User"] = "notif-user",
            ["Notifications:Email:Smtp:Password"] = "notif-pass",
            ["Notifications:Email:Smtp:From"] = "Alerts <alerts@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "SslOnConnect",
        });
        var dedicatedOpts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(dedicatedCfg, dedicatedOpts);
        dedicatedOpts.Host.Should().Be("smtp.notif.example.com");
        dedicatedOpts.Port.Should().Be(465);
        dedicatedOpts.User.Should().Be("notif-user");
        dedicatedOpts.Password.Should().Be("notif-pass");
        dedicatedOpts.From.Should().Be("Alerts <alerts@episodealert.app>");
        dedicatedOpts.SecurityMode.Should().Be("SslOnConnect");
        dedicatedOpts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));

        // 3. Partial dedicated section overlays legacy values (unspecified inherit legacy).
        var partialCfg = BuildConfig(new()
        {
            ["Smtp:Host"] = "smtp.legacy.example.com",
            ["Smtp:Port"] = "2525",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-pass",
            ["Notifications:Email:Smtp:From"] = "Alerts <alerts@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
        });
        var partialOpts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(partialCfg, partialOpts);
        partialOpts.Host.Should().Be("smtp.legacy.example.com");
        partialOpts.Port.Should().Be(2525);
        partialOpts.User.Should().Be("legacy-user");
        partialOpts.Password.Should().Be("legacy-pass");
        partialOpts.From.Should().Be("Alerts <alerts@episodealert.app>");
        partialOpts.SecurityMode.Should().Be("StartTls");
        partialOpts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));

        // 4. Partial dedicated section with missing Host and no legacy Host reports InvalidConfiguration.
        var missingHostCfg = BuildConfig(new()
        {
            ["Notifications:Email:Smtp:From"] = "Alerts <alerts@episodealert.app>",
        });
        var missingHostOpts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(missingHostCfg, missingHostOpts);
        missingHostOpts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:Host"));
    }

    [Fact]
    public void NotificationSmtpOptions_OverlayBinding_InvalidDedicatedValueNeverFallsBackToLegacy()
    {
        var baseLegacy = new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "smtp.legacy.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-pass",
            ["Smtp:From"] = "Legacy <legacy@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
        };

        var cases = new (string Key, string? BadValue, string ExpectedInvalidKey)[]
        {
            ("Notifications:Email:Smtp:Host", "   ", "Notifications:Email:Smtp:Host"),
            ("Notifications:Email:Smtp:Host", "bad host!", "Notifications:Email:Smtp:Host"),
            ("Notifications:Email:Smtp:Port", "0", "Notifications:Email:Smtp:Port"),
            ("Notifications:Email:Smtp:Port", "not-a-port", "Notifications:Email:Smtp:Port"),
            ("Notifications:Email:Smtp:From", "   ", "Notifications:Email:Smtp:From"),
            ("Notifications:Email:Smtp:From", "invalid-address", "Notifications:Email:Smtp:From"),
            ("Notifications:Email:Smtp:EnableSsl", "maybe", "Notifications:Email:Smtp:EnableSsl"),
            ("Notifications:Email:Smtp:UseAuthentication", "maybe", "Notifications:Email:Smtp:UseAuthentication"),
            ("Notifications:Email:Smtp:SecurityMode", "   ", "Notifications:Email:Smtp:SecurityMode"),
            ("Notifications:Email:Smtp:SecurityMode", "None", "Notifications:Email:Smtp:SecurityMode"),
        };

        foreach (var (key, badValue, expectedInvalidKey) in cases)
        {
            var dict = new Dictionary<string, string?>(baseLegacy) { [key] = badValue };
            var cfg = BuildConfig(dict);
            var opts = new NotificationSmtpOptions();
            NotificationSmtpOptions.BindFromConfiguration(cfg, opts);

            opts.ValidateConfiguration(isProduction: true)
                .Should().Be(
                    new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, expectedInvalidKey),
                    because: $"{key}={badValue} must remain invalid and never fall back to legacy Smtp");
        }

        // Clearing dedicated User with whitespace while inheriting legacy Password fails auth symmetry (no silent fallback).
        var clearedUser = new Dictionary<string, string?>(baseLegacy) { ["Notifications:Email:Smtp:User"] = "   " };
        var clearedUserOpts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(BuildConfig(clearedUser), clearedUserOpts);
        clearedUserOpts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:User"));
    }

    [Fact]
    public void AddInfrastructure_DedicatedNotificationSmtp_DoesNotMutatePasswordResetSmtpOptions()
    {
        var cfg = BuildConfig(new()
        {
            ["ConnectionStrings:Default"] = "InMemory:smtp_isolation_test",
            ["Smtp:Host"] = "smtp.reset.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "reset-user",
            ["Smtp:Password"] = "reset-pass",
            ["Smtp:From"] = "Reset <reset@example.com>",
            ["Smtp:EnableSsl"] = "true",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:Smtp:Host"] = "smtp.notif.example.com",
            ["Notifications:Email:Smtp:Port"] = "465",
            ["Notifications:Email:Smtp:User"] = "notif-user",
            ["Notifications:Email:Smtp:Password"] = "notif-pass",
            ["Notifications:Email:Smtp:From"] = "Alerts <alerts@example.com>",
            ["Notifications:Email:Smtp:SecurityMode"] = "SslOnConnect",
        });

        var env = new StubHostEnvironment(Environments.Development);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddInfrastructure(cfg, env);

        using var provider = services.BuildServiceProvider();
        var authSmtp = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
        var notifSmtp = provider.GetRequiredService<IOptions<NotificationSmtpOptions>>().Value;
        var emailConfig = provider.GetRequiredService<IEmailNotificationConfig>();

        // Password-reset SmtpOptions remains strictly bound to legacy Smtp.
        authSmtp.Host.Should().Be("smtp.reset.example.com");
        authSmtp.Port.Should().Be(587);
        authSmtp.User.Should().Be("reset-user");
        authSmtp.Password.Should().Be("reset-pass");
        authSmtp.From.Should().Be("Reset <reset@example.com>");

        // Notification SMTP resolves dedicated section independently.
        notifSmtp.Host.Should().Be("smtp.notif.example.com");
        notifSmtp.Port.Should().Be(465);
        notifSmtp.User.Should().Be("notif-user");
        notifSmtp.Password.Should().Be("notif-pass");
        notifSmtp.From.Should().Be("Alerts <alerts@example.com>");
        emailConfig.IsConfigured.Should().BeTrue();
        emailConfig.CanDeliver.Should().BeTrue();
        emailConfig.AvailabilityReason.Should().BeNull();
    }

    [Fact]
    public void AddInfrastructure_ConfigurationReload_UpdatesNotificationSmtpOptionsMonitor_WithoutAlteringPasswordResetSmtp()
    {
        var backingValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ConnectionStrings:Default"] = "InMemory:smtp_reload_test",
            ["Smtp:Host"] = "smtp.reset.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "reset-user",
            ["Smtp:Password"] = "reset-pass",
            ["Smtp:From"] = "Reset <reset@example.com>",
            ["Smtp:EnableSsl"] = "true",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:Smtp:Host"] = "smtp.notif-initial.example.com",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:User"] = "notif-user",
            ["Notifications:Email:Smtp:Password"] = "notif-pass",
            ["Notifications:Email:Smtp:From"] = "Alerts <alerts@example.com>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
        };

        var configRoot = new ConfigurationBuilder()
            .Add(new ReloadableDictionaryConfigurationSource(backingValues))
            .Build();
        using var disposableConfig = configRoot as IDisposable;

        var env = new StubHostEnvironment(Environments.Development);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddInfrastructure(configRoot, env);

        using var provider = services.BuildServiceProvider();
        var notifMonitor = provider.GetRequiredService<IOptionsMonitor<NotificationSmtpOptions>>();
        var emailConfig = provider.GetRequiredService<IEmailNotificationConfig>();
        var authSmtp = provider.GetRequiredService<IOptions<SmtpOptions>>();
        var authSmtpMonitor = provider.GetRequiredService<IOptionsMonitor<SmtpOptions>>();

        var changeCount = 0;
        using var onChangeSub = notifMonitor.OnChange((_, _) => changeCount++);

        // Initial effective configuration.
        notifMonitor.CurrentValue.Host.Should().Be("smtp.notif-initial.example.com");
        notifMonitor.CurrentValue.Port.Should().Be(587);
        notifMonitor.CurrentValue.SecurityMode.Should().Be("StartTls");
        notifMonitor.CurrentValue.From.Should().Be("Alerts <alerts@example.com>");
        emailConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.Configured);
        emailConfig.IsConfigured.Should().BeTrue();
        emailConfig.CanDeliver.Should().BeTrue();
        emailConfig.AvailabilityReason.Should().BeNull();

        authSmtp.Value.Host.Should().Be("smtp.reset.example.com");
        authSmtp.Value.Port.Should().Be(587);
        authSmtp.Value.User.Should().Be("reset-user");
        authSmtp.Value.Password.Should().Be("reset-pass");
        authSmtp.Value.From.Should().Be("Reset <reset@example.com>");
        authSmtpMonitor.CurrentValue.Host.Should().Be("smtp.reset.example.com");
        authSmtpMonitor.CurrentValue.Port.Should().Be(587);
        authSmtpMonitor.CurrentValue.User.Should().Be("reset-user");
        authSmtpMonitor.CurrentValue.Password.Should().Be("reset-pass");
        authSmtpMonitor.CurrentValue.From.Should().Be("Reset <reset@example.com>");

        // Reload with updated valid dedicated notification SMTP settings.
        backingValues["Notifications:Email:Smtp:Host"] = "smtp.notif-reloaded.example.com";
        backingValues["Notifications:Email:Smtp:Port"] = "465";
        backingValues["Notifications:Email:Smtp:SecurityMode"] = "SslOnConnect";
        configRoot.Reload();

        changeCount.Should().BeGreaterThan(0);
        notifMonitor.CurrentValue.Host.Should().Be("smtp.notif-reloaded.example.com");
        notifMonitor.CurrentValue.Port.Should().Be(465);
        notifMonitor.CurrentValue.SecurityMode.Should().Be("SslOnConnect");
        emailConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.Configured);
        emailConfig.IsConfigured.Should().BeTrue();
        emailConfig.CanDeliver.Should().BeTrue();
        emailConfig.AvailabilityReason.Should().BeNull();

        authSmtp.Value.Host.Should().Be("smtp.reset.example.com");
        authSmtp.Value.Port.Should().Be(587);
        authSmtp.Value.User.Should().Be("reset-user");
        authSmtp.Value.Password.Should().Be("reset-pass");
        authSmtp.Value.From.Should().Be("Reset <reset@example.com>");
        authSmtpMonitor.CurrentValue.Host.Should().Be("smtp.reset.example.com");
        authSmtpMonitor.CurrentValue.Port.Should().Be(587);
        authSmtpMonitor.CurrentValue.User.Should().Be("reset-user");
        authSmtpMonitor.CurrentValue.Password.Should().Be("reset-pass");
        authSmtpMonitor.CurrentValue.From.Should().Be("Reset <reset@example.com>");

        // Reload with an invalid dedicated port (must not fall back to legacy Smtp:Port = 587).
        var previousChangeCount = changeCount;
        backingValues["Notifications:Email:Smtp:Port"] = "invalid-port";
        configRoot.Reload();

        changeCount.Should().BeGreaterThan(previousChangeCount);
        notifMonitor.CurrentValue.Host.Should().Be("smtp.notif-reloaded.example.com");
        emailConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
        emailConfig.IsConfigured.Should().BeFalse();
        emailConfig.CanDeliver.Should().BeFalse();
        emailConfig.AvailabilityReason.Should().Be("smtp_invalid_configuration");

        authSmtp.Value.Host.Should().Be("smtp.reset.example.com");
        authSmtp.Value.Port.Should().Be(587);
        authSmtp.Value.User.Should().Be("reset-user");
        authSmtp.Value.Password.Should().Be("reset-pass");
        authSmtp.Value.From.Should().Be("Reset <reset@example.com>");
        authSmtpMonitor.CurrentValue.Host.Should().Be("smtp.reset.example.com");
        authSmtpMonitor.CurrentValue.Port.Should().Be(587);
        authSmtpMonitor.CurrentValue.User.Should().Be("reset-user");
        authSmtpMonitor.CurrentValue.Password.Should().Be("reset-pass");
        authSmtpMonitor.CurrentValue.From.Should().Be("Reset <reset@example.com>");
    }

    [Fact]
    public async Task PasswordResetEmailSender_IsUnaffectedByNotificationEmailOptions()
    {
        var logger = new CapturingLogger<EmailSender>();
        var sender = new EmailSender(
            Options.Create(new SmtpOptions { Host = null }),
            new StubHostEnvironment(Environments.Production),
            logger);

        await sender.SendAsync("user@example.com", "Reset password", "<p>Body</p>", CancellationToken.None);
        logger.Messages.Should().ContainSingle(m => m.Contains("SMTP not configured"));
        logger.Messages[0].Should().NotContain("user@example.com");
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class StaticOptionsMonitor<T>(T initial) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; private set; } = initial;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
        public void Set(T value) => CurrentValue = value;
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class ReloadableDictionaryConfigurationSource(Dictionary<string, string?> values) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) =>
            new ReloadableDictionaryConfigurationProvider(values);
    }

    private sealed class ReloadableDictionaryConfigurationProvider(Dictionary<string, string?> values) : ConfigurationProvider
    {
        public override void Load() =>
            Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
    }
}
