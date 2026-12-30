using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Notifications;
using FluentAssertions;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class EmailSmtpSecurityHardeningUnitTests : IDisposable
{
    private readonly string _tempDir;

    public EmailSmtpSecurityHardeningUnitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ea-smtp-hardening-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup for OS temp files.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // -----------------------------------------------------------------------
    // 1. Strict Production TLS rules & port-based secure default resolution
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("None", true, 587)]
    [InlineData("None", false, 25)]
    [InlineData("none", false, 587)]
    [InlineData("Auto", true, 587)]
    [InlineData("auto", false, 587)]
    [InlineData("Auto", true, 465)]
    public void ValidateConfiguration_Production_RejectsAutoAndNone(string securityMode, bool useAuth, int port)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = port,
            From = "Alerts <no-reply@episodealert.app>",
            SecurityMode = securityMode,
            UseAuthentication = useAuth,
            User = useAuth ? "smtp-user" : null,
            Password = useAuth ? "smtp-pass" : null,
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));
    }

    [Fact]
    public void ValidateConfiguration_Production_RejectsEnableSslFalseWhenSecurityModeOmitted()
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "relay.internal",
            Port = 25,
            From = "Alerts <no-reply@episodealert.app>",
            EnableSsl = false,
            UseAuthentication = false,
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));
    }

    [Theory]
    [InlineData("StartTls", 587)]
    [InlineData("starttls", 2525)]
    [InlineData("StartTls", 25)]
    [InlineData("SslOnConnect", 465)]
    [InlineData("sslonconnect", 2465)]
    public void ValidateConfiguration_Production_AcceptsStartTlsAndSslOnConnect(string securityMode, int port)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = port,
            From = "Alerts <no-reply@episodealert.app>",
            SecurityMode = securityMode,
            User = "smtp-user",
            Password = "smtp-password",
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
    }

    [Theory]
    [InlineData("None", false, 1025)]
    [InlineData("None", true, 1025)]
    [InlineData("Auto", true, 587)]
    [InlineData(null, false, 25)]
    public void ValidateConfiguration_Development_PreservesFlexibleModes(string? securityMode, bool enableSsl, int port)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "localhost",
            Port = port,
            From = "EpisodeAlert <no-reply@episodealert.local>",
            SecurityMode = securityMode,
            EnableSsl = enableSsl,
        };

        opts.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
    }

    [Theory]
    [InlineData(465, SecureSocketOptions.SslOnConnect)]
    [InlineData(587, SecureSocketOptions.StartTls)]
    [InlineData(2525, SecureSocketOptions.StartTls)]
    [InlineData(25, SecureSocketOptions.StartTls)]
    [InlineData(1025, SecureSocketOptions.StartTls)]
    public void ResolveSecureSocketOptions_OmittedSecurityModeWithEnableSslTrue_ResolvesByPort(int port, SecureSocketOptions expected)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = port,
            EnableSsl = true,
            SecurityMode = null,
        };

        MailKitNotificationEmailTransport.ResolveSecureSocketOptions(opts, isProduction: true)
            .Should().Be(expected);
        MailKitNotificationEmailTransport.ResolveSecureSocketOptions(opts, isProduction: false)
            .Should().Be(expected);
    }

    [Fact]
    public void ResolveSecureSocketOptions_ProductionDefenseInDepth_ThrowsForAutoAndNone()
    {
        var noneOpts = new NotificationSmtpOptions { Host = "smtp.provider.test", Port = 587, SecurityMode = "None" };
        var autoOpts = new NotificationSmtpOptions { Host = "smtp.provider.test", Port = 587, SecurityMode = "Auto" };

        var actNone = () => MailKitNotificationEmailTransport.ResolveSecureSocketOptions(noneOpts, isProduction: true);
        var actAuto = () => MailKitNotificationEmailTransport.ResolveSecureSocketOptions(autoOpts, isProduction: true);

        actNone.Should().Throw<InvalidOperationException>()
            .WithMessage("*prohibited in Production*");
        actAuto.Should().Throw<InvalidOperationException>()
            .WithMessage("*prohibited in Production*");

        MailKitNotificationEmailTransport.ResolveSecureSocketOptions(noneOpts, isProduction: false)
            .Should().Be(SecureSocketOptions.None);
        MailKitNotificationEmailTransport.ResolveSecureSocketOptions(autoOpts, isProduction: false)
            .Should().Be(SecureSocketOptions.Auto);
    }

    // -----------------------------------------------------------------------
    // 2. Placeholder sender domain rejection
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("no-reply@example.com")]
    [InlineData("EpisodeAlert <no-reply@sub.example.com>")]
    [InlineData("no-reply@EXAMPLE.COM.")]
    [InlineData("alerts@example.org")]
    [InlineData("alerts@mail.example.org")]
    [InlineData("alerts@example.net")]
    [InlineData("alerts@mail.example.net")]
    [InlineData("alerts@test.example")]
    [InlineData("alerts@service.invalid")]
    [InlineData("alerts@localhost")]
    [InlineData("alerts@app.localhost")]
    [InlineData("no-reply@episodealert.local")]
    [InlineData("alerts@mail.local.")]
    public void ValidateConfiguration_Production_RejectsPlaceholderSenderDomains(string from)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 587,
            From = from,
            SecurityMode = "StartTls",
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:From"));
    }

    [Fact]
    public void ValidateConfiguration_Production_RejectsDefaultFromAddress()
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 587,
            SecurityMode = "StartTls",
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:From"));
    }

    [Theory]
    [InlineData("EpisodeAlert <no-reply@episodealert.app>")]
    [InlineData("alerts@myexample.com")]
    [InlineData("alerts@example-corp.io")]
    [InlineData("alerts@localized.org")]
    public void ValidateConfiguration_Production_AcceptsRealSenderDomains(string from)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 587,
            From = from,
            SecurityMode = "StartTls",
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
    }

    [Fact]
    public void ValidateConfiguration_Development_AllowsPlaceholderSenderDomains()
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "localhost",
            Port = 1025,
            From = "EpisodeAlert <no-reply@episodealert.local>",
            SecurityMode = "None",
        };

        opts.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
    }

    // -----------------------------------------------------------------------
    // 3. File-backed SMTP password support (PasswordFile)
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("plain-secret-value", false, "plain-secret-value")]
    [InlineData("secret-with-lf\n", false, "secret-with-lf")]
    [InlineData("secret-with-crlf\r\n", false, "secret-with-crlf")]
    [InlineData("bom-secret-value\n", true, "bom-secret-value")]
    [InlineData("şifre-çğıöü-🔐\n", false, "şifre-çğıöü-🔐")]
    public void PasswordFile_ValidUtf8SecretFiles_LoadCorrectly(string fileContent, bool withBom, string expectedSecret)
    {
        var path = WriteTempSecretFile($"valid-{Guid.NewGuid():N}.txt", new UTF8Encoding(encoderShouldEmitUTF8Identifier: withBom).GetBytes(fileContent));

        var cfg = BuildConfig(new()
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user",
            ["Notifications:Email:Smtp:PasswordFile"] = path,
        });

        var opts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(cfg, opts);

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
        opts.Password.Should().Be(expectedSecret);
    }

    [Fact]
    public void PasswordFile_Precedence_DedicatedOverridesLegacy_AndNeverFallsBackOnError()
    {
        var legacyFile = WriteTempSecretFile("legacy.txt", Encoding.UTF8.GetBytes("legacy-file-secret\n"));
        var dedicatedFile = WriteTempSecretFile("dedicated.txt", Encoding.UTF8.GetBytes("dedicated-file-secret\n"));
        var missingFile = Path.Combine(_tempDir, "does-not-exist.txt");

        // 1. Dedicated PasswordFile overrides legacy inline Password and legacy PasswordFile.
        var opts1 = BindOptions(new()
        {
            ["Smtp:Host"] = "smtp.legacy.test",
            ["Smtp:From"] = "Legacy <no-reply@episodealert.app>",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-inline-secret",
            ["Notifications:Email:Smtp:PasswordFile"] = dedicatedFile,
        });
        opts1.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        opts1.Password.Should().Be("dedicated-file-secret");

        // 2. Dedicated inline Password overrides legacy PasswordFile.
        var opts2 = BindOptions(new()
        {
            ["Smtp:Host"] = "smtp.legacy.test",
            ["Smtp:From"] = "Legacy <no-reply@episodealert.app>",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:PasswordFile"] = legacyFile,
            ["Notifications:Email:Smtp:Password"] = "dedicated-inline-secret",
        });
        opts2.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        opts2.Password.Should().Be("dedicated-inline-secret");

        // 3. Broken dedicated PasswordFile MUST NOT fall back to valid legacy Password.
        var opts3 = BindOptions(new()
        {
            ["Smtp:Host"] = "smtp.legacy.test",
            ["Smtp:From"] = "Legacy <no-reply@episodealert.app>",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-inline-secret",
            ["Notifications:Email:Smtp:PasswordFile"] = missingFile,
        });
        opts3.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));

        // 4. Dedicated whitespace-only PasswordFile MUST NOT fall back to legacy Password.
        var opts4 = BindOptions(new()
        {
            ["Smtp:Host"] = "smtp.legacy.test",
            ["Smtp:From"] = "Legacy <no-reply@episodealert.app>",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-inline-secret",
            ["Notifications:Email:Smtp:PasswordFile"] = "   ",
        });
        opts4.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
    }

    [Fact]
    public void PasswordFile_LegacyPasswordFile_WorksWhenDedicatedUnset()
    {
        var legacyFile = WriteTempSecretFile("legacy-only.txt", Encoding.UTF8.GetBytes("legacy-only-secret\n"));
        var opts = BindOptions(new()
        {
            ["Smtp:Host"] = "smtp.legacy.test",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "Legacy <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:PasswordFile"] = legacyFile,
        });

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
        opts.Password.Should().Be("legacy-only-secret");
    }

    [Fact]
    public void PasswordFile_ConflictingInlineAndFile_RejectedWithoutLeakingValues()
    {
        var path = WriteTempSecretFile("conflict.txt", Encoding.UTF8.GetBytes("FILE_SECRET_VALUE\n"));
        var opts = BindOptions(new()
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user",
            ["Notifications:Email:Smtp:Password"] = "INLINE_SECRET_VALUE",
            ["Notifications:Email:Smtp:PasswordFile"] = path,
        });

        var result = opts.ValidateConfiguration(isProduction: true);
        result.Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
        result.InvalidSettingKey.Should().NotContain("INLINE_SECRET_VALUE").And.NotContain("FILE_SECRET_VALUE").And.NotContain(path);
    }

    [Fact]
    public void PasswordFile_EmptyInlineWithValidFile_LoadsFromFile()
    {
        var path = WriteTempSecretFile("compose-default.txt", Encoding.UTF8.GetBytes("compose-secret\n"));
        var opts = BindOptions(new()
        {
            ["Smtp:Host"] = "smtp.provider.test",
            ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
            ["Smtp:User"] = "smtp-user",
            ["Smtp:Password"] = "",
            ["Smtp:PasswordFile"] = path,
        });

        opts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        opts.Password.Should().Be("compose-secret");
    }

    [Fact]
    public void PasswordFile_MissingDirectoryEmptyWhitespaceMultilineOversizedInvalidUtf8_AllFailSafely()
    {
        var missingPath = Path.Combine(_tempDir, "missing-secret.txt");
        var subDir = Path.Combine(_tempDir, "secret-dir");
        Directory.CreateDirectory(subDir);
        var emptyPath = WriteTempSecretFile("empty.txt", []);
        var whitespacePath = WriteTempSecretFile("ws.txt", Encoding.UTF8.GetBytes("   \t  \r\n"));
        var multilinePath = WriteTempSecretFile("multiline.txt", Encoding.UTF8.GetBytes("line1\nline2\n"));
        var oversizedPath = WriteTempSecretFile("oversized.txt", Encoding.UTF8.GetBytes(new string('A', 16 * 1024 + 1)));
        var invalidUtf8Path = WriteTempSecretFile("badutf8.txt", [0xFF, 0xFE, 0xFD]);

        foreach (var badPath in new[] { missingPath, subDir, emptyPath, whitespacePath, multilinePath, oversizedPath, invalidUtf8Path, "   " })
        {
            var opts = BindOptions(new()
            {
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "smtp-user",
                ["Notifications:Email:Smtp:PasswordFile"] = badPath,
            });

            var result = opts.ValidateConfiguration(isProduction: true);
            result.Should().Be(
                new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"),
                because: $"invalid secret path/content '{badPath}' must fail safely");
        }
    }

    [Fact]
    public void PasswordFile_UnreadableLockedFile_FailsSafelyWithoutLeakingSecretOrPath()
    {
        const string secret = "LOCKED_SUPER_SECRET_PASSWORD_999";
        var path = WriteTempSecretFile("locked.txt", Encoding.UTF8.GetBytes(secret));

        using var exclusiveLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var cfg = BuildConfig(new()
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user",
            ["Notifications:Email:Smtp:PasswordFile"] = path,
        });

        var logger = new CapturingLogger<EmailNotificationConfig>();
        var emailConfig = new EmailNotificationConfig(
            new StaticOptionsMonitor<EmailNotificationOptions>(new EmailNotificationOptions()),
            new StaticOptionsMonitor<NotificationSmtpOptions>(BindOptionsFromConfig(cfg)),
            new StubHostEnvironment(Environments.Production),
            logger);

        emailConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
        emailConfig.AvailabilityReason.Should().Be("smtp_invalid_configuration");
        logger.Messages.Should().ContainSingle();
        logger.Messages[0].Should().Contain("Notifications:Email:Smtp:PasswordFile");
        logger.Messages[0].Should().NotContain(secret);
        logger.Messages[0].Should().NotContain(path);
        logger.Messages[0].Should().NotContain("smtp-user");
        logger.Messages[0].Should().NotContain("smtp.provider.test");

        var act = () => EmailNotificationStartupValidator.ValidateForStartup(cfg, new StubHostEnvironment(Environments.Production));
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Notifications:Email:Smtp:PasswordFile")
            .And.NotContain(secret)
            .And.NotContain(path)
            .And.NotContain("smtp-user")
            .And.NotContain("smtp.provider.test");
    }

    [Fact]
    public void PasswordFile_InvalidWhenHostUnset_StillReportsInvalidPasswordFile()
    {
        var missingPath = Path.Combine(_tempDir, "no-host-missing.txt");
        var opts = BindOptions(new()
        {
            ["Smtp:PasswordFile"] = missingPath,
        });

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:PasswordFile"));
    }

    [Fact]
    public async Task MailKitTransport_AuthenticatesUsingDirectPasswordFileProperty()
    {
        const string expectedSecret = "FILE_BASED_AUTH_SECRET_42";
        var secretPath = WriteTempSecretFile("auth-secret.txt", Encoding.UTF8.GetBytes($"{expectedSecret}\r\n"));
        string? capturedAuthPayload = null;

        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250-fake.local");
                    await writer.WriteLineAsync("250 AUTH PLAIN");
                }
                else if (line.StartsWith("AUTH PLAIN ", StringComparison.OrdinalIgnoreCase))
                {
                    capturedAuthPayload = line["AUTH PLAIN ".Length..].Trim();
                    await writer.WriteLineAsync("235 2.7.0 Authentication successful");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 2.1.0 OK");
                }
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 Start mail input");
                    while (await reader.ReadLineAsync(ct) is { } dataLine && dataLine != ".")
                    {
                    }
                    await writer.WriteLineAsync("250 2.0.0 Ok");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var opts = new NotificationSmtpOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            From = "EpisodeAlert <no-reply@episodealert.local>",
            SecurityMode = "None",
            UseAuthentication = true,
            User = "smtp-user",
            PasswordFile = secretPath,
        };

        var transport = new MailKitNotificationEmailTransport(
            new StaticOptionsMonitor<NotificationSmtpOptions>(opts),
            new StubRuntimeOptions(),
            new StubHostEnvironment(Environments.Development),
            new MailKitSmtpClientFactory(),
            TimeProvider.System,
            logger);

        var result = await transport.SendAsync(
            new EmailMessageRequest("recipient@example.com", "User", "Subject", "Body", "<p>Body</p>", "ea-test@episodealert.local"),
            CancellationToken.None);

        result.Accepted.Should().BeTrue();
        capturedAuthPayload.Should().NotBeNullOrEmpty();
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(capturedAuthPayload!));
        decoded.Should().Be($"\0smtp-user\0{expectedSecret}");
        logger.Messages.Should().BeEmpty();
    }

    // -----------------------------------------------------------------------
    // 4. Production startup validation (API & Worker shared guard)
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("Auto", "no-reply@episodealert.app", "587", "Smtp:SecurityMode")]
    [InlineData("None", "no-reply@episodealert.app", "587", "Smtp:SecurityMode")]
    [InlineData("StartTls", "no-reply@example.com", "587", "Smtp:From")]
    [InlineData("StartTls", "no-reply@episodealert.app", "99999", "Smtp:Port")]
    public void StartupValidator_ProductionMisconfigured_ThrowsWithoutSecrets(string mode, string from, string port, string expectedKey)
    {
        var cfg = BuildConfig(new()
        {
            ["Smtp:Host"] = "secret-host.internal",
            ["Smtp:Port"] = port,
            ["Smtp:From"] = from,
            ["Smtp:SecurityMode"] = mode,
            ["Smtp:User"] = "secret-user",
            ["Smtp:Password"] = "secret-password-value",
        });

        var act = () => EmailNotificationStartupValidator.ValidateForStartup(cfg, new StubHostEnvironment(Environments.Production));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(expectedKey)
            .And.NotContain("secret-host.internal")
            .And.NotContain("secret-user")
            .And.NotContain("secret-password-value")
            .And.NotContain(from);
    }

    [Fact]
    public void StartupValidator_ProductionNotConfigured_AllowedByDefault_RejectedWhenRequired()
    {
        var optionalCfg = BuildConfig(new());
        var optionalAct = () => EmailNotificationStartupValidator.ValidateForStartup(optionalCfg, new StubHostEnvironment(Environments.Production));
        optionalAct.Should().NotThrow();

        var requiredCfg = BuildConfig(new()
        {
            ["Notifications:Email:RequireConfiguredInProduction"] = "true",
        });
        var requiredAct = () => EmailNotificationStartupValidator.ValidateForStartup(requiredCfg, new StubHostEnvironment(Environments.Production));
        requiredAct.Should().Throw<InvalidOperationException>()
            .WithMessage("*RequireConfiguredInProduction=true*");

        var disabledRequiredCfg = BuildConfig(new()
        {
            ["Notifications:Email:Enabled"] = "false",
            ["Notifications:Email:RequireConfiguredInProduction"] = "true",
        });
        var disabledRequiredAct = () => EmailNotificationStartupValidator.ValidateForStartup(disabledRequiredCfg, new StubHostEnvironment(Environments.Production));
        disabledRequiredAct.Should().Throw<InvalidOperationException>()
            .WithMessage("*cannot be true while Notifications:Email:Enabled is false*");
    }

    [Fact]
    public void StartupValidator_ProductionConfigured_Succeeds_AndDevelopmentIgnoresMisconfiguration()
    {
        var validProdCfg = BuildConfig(new()
        {
            ["Notifications:Email:RequireConfiguredInProduction"] = "true",
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user",
            ["Notifications:Email:Smtp:Password"] = "smtp-pass",
        });
        var validProdAct = () => EmailNotificationStartupValidator.ValidateForStartup(validProdCfg, new StubHostEnvironment(Environments.Production));
        validProdAct.Should().NotThrow();

        var brokenDevCfg = BuildConfig(new()
        {
            ["Notifications:Email:RequireConfiguredInProduction"] = "true",
            ["Smtp:Host"] = "bad host!",
            ["Smtp:SecurityMode"] = "None",
        });
        var devAct = () => EmailNotificationStartupValidator.ValidateForStartup(brokenDevCfg, new StubHostEnvironment(Environments.Development));
        devAct.Should().NotThrow();
    }

    [Theory]
    [InlineData("StartTls, StartTls")]
    [InlineData("Auto, Auto")]
    [InlineData("StartTls, SslOnConnect")]
    [InlineData("None, StartTls")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("999")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("\r\n")]
    [InlineData("Start Tls")]
    [InlineData("StartTls\n")]
    [InlineData("Start\tTls")]
    [InlineData("Tls")]
    [InlineData("Ssl")]
    public void ValidateConfiguration_RejectsAmbiguousDuplicateCombinedNumericAndMalformedSecurityModes(string securityMode)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 587,
            From = "Alerts <no-reply@episodealert.app>",
            SecurityMode = securityMode,
        };

        opts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));
        opts.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Smtp:SecurityMode"));
    }

    [Theory]
    [InlineData("StartTls", 587, true, true)]
    [InlineData("starttls", 2525, true, true)]
    [InlineData("  StartTls  ", 587, true, true)]
    [InlineData("SslOnConnect", 465, true, true)]
    [InlineData("sslonconnect", 2465, true, true)]
    [InlineData("Auto", 587, false, true)]
    [InlineData("None", 1025, false, true)]
    public void ValidateConfiguration_AcceptsSingleExplicitSupportedSecurityMode(
        string securityMode,
        int port,
        bool isProduction,
        bool expectConfigured)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = port,
            From = "Alerts <no-reply@episodealert.app>",
            SecurityMode = securityMode,
        };

        var result = opts.ValidateConfiguration(isProduction);
        result.Status.Should().Be(expectConfigured ? SmtpConfigurationStatus.Configured : SmtpConfigurationStatus.InvalidConfiguration);
    }

    [Fact]
    public void PasswordFile_UnixDomainSocket_RejectedSafely()
    {
        var socketPath = Path.Combine(_tempDir, "smtp.sock");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(socketPath));

        var opts = BindOptions(new()
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user",
            ["Notifications:Email:Smtp:PasswordFile"] = socketPath,
        });

        var result = opts.ValidateConfiguration(isProduction: true);
        result.Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
        result.InvalidSettingKey.Should().NotContain(socketPath);
    }

    [Fact]
    public void PasswordFile_PlatformNamedPipeOrFifo_RejectedSafelyWithoutBlocking()
    {
        if (OperatingSystem.IsWindows())
        {
            var pipeName = $"ea-smtp-pipe-{Guid.NewGuid():N}";
            var pipePath = $@"\\.\pipe\{pipeName}";
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1);

            var opts = BindOptions(new()
            {
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "smtp-user",
                ["Notifications:Email:Smtp:PasswordFile"] = pipePath,
            });

            var result = opts.ValidateConfiguration(isProduction: true);
            result.Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
            result.InvalidSettingKey.Should().NotContain(pipePath);
        }
        else
        {
            var fifoPath = Path.Combine(_tempDir, "smtp.fifo");
            var psi = new ProcessStartInfo("mkfifo", fifoPath)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using (var proc = Process.Start(psi))
            {
                proc.Should().NotBeNull();
                proc!.WaitForExit();
                proc.ExitCode.Should().Be(0);
            }

            var opts = BindOptions(new()
            {
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "smtp-user",
                ["Notifications:Email:Smtp:PasswordFile"] = fifoPath,
            });

            var result = opts.ValidateConfiguration(isProduction: true);
            result.Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
            result.InvalidSettingKey.Should().NotContain(fifoPath);
        }
    }

    [Fact]
    public void PasswordFile_SymlinkToRegularFileSupported_AndSymlinkToDirectoryOrDanglingRejected()
    {
        var realFile = WriteTempSecretFile("symlink-target.txt", Encoding.UTF8.GetBytes("symlink-secret\n"));
        var targetDir = Path.Combine(_tempDir, "symlink-dir-target");
        Directory.CreateDirectory(targetDir);

        var fileLink = Path.Combine(_tempDir, "secret-link.txt");
        var dirLink = Path.Combine(_tempDir, "dir-link");
        var danglingLink = Path.Combine(_tempDir, "dangling-link.txt");

        try
        {
            File.CreateSymbolicLink(fileLink, realFile);
            File.CreateSymbolicLink(dirLink, targetDir);
            File.CreateSymbolicLink(danglingLink, Path.Combine(_tempDir, "nonexistent.txt"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege cannot create symlinks; skip gracefully.
            return;
        }

        var validOpts = BindOptions(new()
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user",
            ["Notifications:Email:Smtp:PasswordFile"] = fileLink,
        });
        validOpts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        validOpts.Password.Should().Be("symlink-secret");

        foreach (var badLink in new[] { dirLink, danglingLink })
        {
            var badOpts = BindOptions(new()
            {
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "smtp-user",
                ["Notifications:Email:Smtp:PasswordFile"] = badLink,
            });
            badOpts.ValidateConfiguration(isProduction: true)
                .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
        }
    }

    // -----------------------------------------------------------------------
    // 5. Helpers
    // -----------------------------------------------------------------------

    private string WriteTempSecretFile(string fileName, byte[] bytes)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static NotificationSmtpOptions BindOptions(Dictionary<string, string?> values) =>
        BindOptionsFromConfig(BuildConfig(values));

    private static NotificationSmtpOptions BindOptionsFromConfig(IConfiguration config)
    {
        var opts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(config, opts);
        return opts;
    }

    private sealed class FakeSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }

        private FakeSmtpServer(TcpListener listener, Func<StreamReader, StreamWriter, CancellationToken, Task> handler)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
                    await handler(reader, writer, _cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (SocketException) { }
            });
        }

        public static Task<FakeSmtpServer> StartAsync(Func<StreamReader, StreamWriter, CancellationToken, Task> handler)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new FakeSmtpServer(listener, handler));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await _loop;
            _cts.Dispose();
        }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubRuntimeOptions : IEmailNotificationRuntimeOptions
    {
        public int TransientCircuitBreakerThreshold => 5;
        public TimeSpan SmtpOperationTimeout => TimeSpan.FromSeconds(5);
        public TimeSpan PerMessageTimeout => TimeSpan.FromSeconds(5);
        public TimeSpan HalfOpenProbeLeaseDuration => TimeSpan.FromSeconds(60);
        public TimeSpan EmailWorkerPollInterval => TimeSpan.FromSeconds(5);
        public TimeSpan EmailWorkerAdmissionBudget => TimeSpan.FromSeconds(15);
        public int EmailWorkerBatchSize => 20;
        public TimeSpan EmailVerificationTokenLifetime => TimeSpan.FromHours(24);
        public TimeSpan UnsubscribeTokenLifetime => TimeSpan.FromDays(30);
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
}
