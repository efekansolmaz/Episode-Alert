using System.Text;
using System.Text.RegularExpressions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Notifications;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace EpisodeAlert.UnitTests;

public sealed class ComposeEmailConfigParityTests : IDisposable
{
    private static readonly string[] RequiredSharedEmailKeys =
    [
        "App__PublicUrl",
        "Notifications__Email__Enabled",
        "Notifications__Email__RequireVerifiedEmail",
        "Notifications__Email__RequireConfiguredInProduction",
        "Notifications__Email__MaxUnavailableDeferralHours",
        "Notifications__Email__EmailVerificationTokenLifetimeHours",
        "Notifications__Email__UnsubscribeTokenLifetimeDays",
        "Smtp__Host",
        "Smtp__Port",
        "Smtp__User",
        "Smtp__Password",
        "Smtp__PasswordFile",
        "Smtp__From",
        "Smtp__EnableSsl",
        "Smtp__UseAuthentication",
        "Smtp__SecurityMode",
        "Notifications__Email__Smtp__Host",
        "Notifications__Email__Smtp__Port",
        "Notifications__Email__Smtp__User",
        "Notifications__Email__Smtp__Password",
        "Notifications__Email__Smtp__PasswordFile",
        "Notifications__Email__Smtp__From",
        "Notifications__Email__Smtp__EnableSsl",
        "Notifications__Email__Smtp__UseAuthentication",
        "Notifications__Email__Smtp__SecurityMode",
    ];

    private readonly string _tempDir;
    private readonly string _repoRoot;

    public ComposeEmailConfigParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ea-compose-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _repoRoot = ResolveRepoRoot();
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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData("docker-compose.yml")]
    [InlineData("docker-compose.prod.yml")]
    public void ComposeFiles_ApiAndWorker_ShareSingleEmailEnvAnchorWithExactKeyParity(string fileName)
    {
        var yaml = ReadRepoFile(fileName);
        var sharedAnchor = ParseTopLevelMapping(yaml, "x-email-env");

        sharedAnchor.Keys.Should().BeEquivalentTo(RequiredSharedEmailKeys);

        var apiEnv = ParseServiceEnvironment(yaml, "api", sharedAnchor);
        var workerEnv = ParseServiceEnvironment(yaml, "worker", sharedAnchor);

        var apiEmailEnv = apiEnv.Where(kv => RequiredSharedEmailKeys.Contains(kv.Key, StringComparer.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var workerEmailEnv = workerEnv.Where(kv => RequiredSharedEmailKeys.Contains(kv.Key, StringComparer.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        apiEmailEnv.Should().Equal(workerEmailEnv);

        // Both services must reference the shared anchor directly (no copy/paste drift).
        var apiBlock = ExtractServiceBlock(yaml, "api");
        var workerBlock = ExtractServiceBlock(yaml, "worker");
        apiBlock.Should().Contain("<<: *shared-email-env");
        workerBlock.Should().Contain("<<: *shared-email-env");

        // Ensure no hardcoded SMTP password or secret value appears in the shared anchor.
        sharedAnchor["Smtp__Password"].Should().Be("${SMTP_PASSWORD:-}");
        sharedAnchor["Notifications__Email__Smtp__Password"].Should().Be("${NOTIFICATIONS_EMAIL_SMTP_PASSWORD:-}");
        sharedAnchor["Smtp__PasswordFile"].Should().Be("${SMTP_PASSWORD_FILE:-}");
        sharedAnchor["Notifications__Email__Smtp__PasswordFile"].Should().Be("${NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE:-}");

        // Default Compose config must never silently redirect SMTP to Mailpit.
        sharedAnchor["Smtp__Host"].Should().Be("${SMTP_HOST:-}");
        sharedAnchor["Notifications__Email__Smtp__Host"].Should().Be("${NOTIFICATIONS_EMAIL_SMTP_HOST:-}");
    }

    [Fact]
    public void ProductionCompose_EnforcesSafeEmailAndSecurityDefaults_WithoutPlaceholderSenderOrMailpit()
    {
        var yaml = ReadRepoFile("docker-compose.prod.yml");
        var sharedAnchor = ParseTopLevelMapping(yaml, "x-email-env");
        var apiEnv = ParseServiceEnvironment(yaml, "api", sharedAnchor);
        var workerEnv = ParseServiceEnvironment(yaml, "worker", sharedAnchor);

        apiEnv["ASPNETCORE_ENVIRONMENT"].Should().Be("Production");
        workerEnv["ASPNETCORE_ENVIRONMENT"].Should().Be("Production");
        apiEnv["Database__MigrateOnStartup"].Should().Be("\"false\"");
        apiEnv["Seed__DevData"].Should().Be("\"false\"");
        workerEnv["Hangfire__DashboardEnabled"].Should().Be("\"false\"");

        // Must never default From to example.com or any placeholder domain.
        sharedAnchor["Smtp__From"].Should().Be("${SMTP_FROM:-}");
        sharedAnchor["Notifications__Email__Smtp__From"].Should().Be("${NOTIFICATIONS_EMAIL_SMTP_FROM:-}");
        sharedAnchor["Notifications__Email__RequireVerifiedEmail"].Should().Be("${NOTIFICATIONS_EMAIL_REQUIRE_VERIFIED_EMAIL:-true}");
        sharedAnchor["Notifications__Email__RequireConfiguredInProduction"].Should().Be("${NOTIFICATIONS_EMAIL_REQUIRE_CONFIGURED_IN_PRODUCTION:-false}");

        // Mailpit must NEVER be present in Production Compose.
        yaml.Should().NotContain("mailpit");
    }

    [Fact]
    public void DevCompose_MailpitProfile_IsOptInAndLoopbackOnly()
    {
        var yaml = ReadRepoFile("docker-compose.yml");
        var mailpitBlock = ExtractServiceBlock(yaml, "mailpit");

        mailpitBlock.Should().Contain("profiles: [\"mailpit\"]");
        mailpitBlock.Should().Contain("\"127.0.0.1:1025:1025\"");
        mailpitBlock.Should().Contain("\"127.0.0.1:8025:8025\"");

        // Ensure no bare 0.0.0.0 / non-loopback host port mappings exist on mailpit.
        var portsSection = Regex.Matches(mailpitBlock, @"^\s*-\s*""?([^""\r\n]+:[^""\r\n]+)""?\s*$", RegexOptions.Multiline);
        portsSection.Should().HaveCount(2);
        foreach (Match match in portsSection)
        {
            match.Groups[1].Value.Should().StartWith("127.0.0.1:");
        }

        // Mailpit configuration must work in Development and fail in Production.
        var devResolved = ResolveComposeEnvironment(yaml, "api", new()
        {
            ["NOTIFICATIONS_EMAIL_SMTP_HOST"] = "mailpit",
            ["NOTIFICATIONS_EMAIL_SMTP_PORT"] = "1025",
            ["NOTIFICATIONS_EMAIL_SMTP_SECURITY_MODE"] = "None",
            ["NOTIFICATIONS_EMAIL_SMTP_USE_AUTHENTICATION"] = "false",
            ["NOTIFICATIONS_EMAIL_SMTP_FROM"] = "EpisodeAlert <no-reply@episodealert.local>",
        });

        var devOpts = BindFromEnv(devResolved);
        devOpts.ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.Configured, null));
        devOpts.ValidateConfiguration(isProduction: true).Status
            .Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
    }

    [Fact]
    public void SecretsOverlay_MountsIdenticalReadOnlyPathsOnApiAndWorker_AndGitIgnoresLocalSecrets()
    {
        var secretsYaml = ReadRepoFile("docker-compose.secrets.yml");
        secretsYaml.Should().Contain("target: /run/secrets/smtp_password");
        secretsYaml.Should().Contain("target: /run/secrets/notifications_email_smtp_password");
        secretsYaml.Should().Contain("mode: 0440");

        var apiBlock = ExtractServiceBlock(secretsYaml, "api");
        var workerBlock = ExtractServiceBlock(secretsYaml, "worker");
        apiBlock.Should().Contain("secrets: *smtp-secret-mounts");
        workerBlock.Should().Contain("secrets: *smtp-secret-mounts");

        // Must never put secret contents into environment variables.
        secretsYaml.Should().NotContain("environment:");
        secretsYaml.Should().NotContain("Smtp__Password:");
        secretsYaml.Should().NotContain("Notifications__Email__Smtp__Password:");

        // Base Compose files must NOT automatically mount or declare secret files.
        ReadRepoFile("docker-compose.yml").Should().NotContain("\nsecrets:");
        ReadRepoFile("docker-compose.prod.yml").Should().NotContain("\nsecrets:");
        ReadRepoFile("docker-compose.yml").Should().NotContain("/run/secrets/");
        ReadRepoFile("docker-compose.prod.yml").Should().NotContain("/run/secrets/");

        var gitIgnore = ReadRepoFile(".gitignore");
        gitIgnore.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Should().Contain("secrets/");
    }

    [Fact]
    public void ConfigurationPrecedenceMatrix_CoversAllSixDedicatedOverLegacyCases()
    {
        var legacyFile = WriteTempSecretFile("matrix-legacy-secret", "matrix-legacy-file-pass\n");
        var dedicatedFile = WriteTempSecretFile("matrix-dedicated-secret", "matrix-dedicated-file-pass\n");
        var missingFile = Path.Combine(_tempDir, "matrix-missing-secret");
        var lockedFile = WriteTempSecretFile("matrix-locked-secret", "matrix-locked-secret-value\n");

        var legacyBase = new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "smtp.legacy.test",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-inline-pass",
            ["Smtp:From"] = "Legacy <legacy@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
        };

        // Case 1: Dedicated unset -> legacy fallback.
        var unsetOpts = BindFromConfig(BuildConfigFromEnv(new(legacyBase)));
        unsetOpts.Host.Should().Be("smtp.legacy.test");
        unsetOpts.Port.Should().Be(587);
        unsetOpts.User.Should().Be("legacy-user");
        unsetOpts.Password.Should().Be("legacy-inline-pass");
        unsetOpts.From.Should().Be("Legacy <legacy@episodealert.app>");
        unsetOpts.SecurityMode.Should().Be("StartTls");
        unsetOpts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);

        // Case 2: Dedicated empty string (as emitted by Compose ${VAR:-}) -> legacy fallback.
        var emptyDedicated = new Dictionary<string, string?>(legacyBase)
        {
            ["Notifications:Email:Smtp:Host"] = "",
            ["Notifications:Email:Smtp:Port"] = "",
            ["Notifications:Email:Smtp:User"] = "",
            ["Notifications:Email:Smtp:Password"] = "",
            ["Notifications:Email:Smtp:PasswordFile"] = "",
            ["Notifications:Email:Smtp:From"] = "",
            ["Notifications:Email:Smtp:EnableSsl"] = "",
            ["Notifications:Email:Smtp:UseAuthentication"] = "",
            ["Notifications:Email:Smtp:SecurityMode"] = "",
        };
        var emptyOpts = BindFromConfig(BuildConfigFromEnv(emptyDedicated));
        emptyOpts.Host.Should().Be("smtp.legacy.test");
        emptyOpts.Port.Should().Be(587);
        emptyOpts.User.Should().Be("legacy-user");
        emptyOpts.Password.Should().Be("legacy-inline-pass");
        emptyOpts.From.Should().Be("Legacy <legacy@episodealert.app>");
        emptyOpts.SecurityMode.Should().Be("StartTls");
        emptyOpts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);

        // Case 3: Dedicated whitespace-only -> no fallback; validation failure on exact key.
        foreach (var (key, expectedKey) in new (string Key, string Expected)[]
        {
            ("Notifications:Email:Smtp:Host", "Notifications:Email:Smtp:Host"),
            ("Notifications:Email:Smtp:Port", "Notifications:Email:Smtp:Port"),
            ("Notifications:Email:Smtp:From", "Notifications:Email:Smtp:From"),
            ("Notifications:Email:Smtp:SecurityMode", "Notifications:Email:Smtp:SecurityMode"),
            ("Notifications:Email:Smtp:User", "Notifications:Email:Smtp:User"),
            ("Notifications:Email:Smtp:Password", "Notifications:Email:Smtp:Password"),
            ("Notifications:Email:Smtp:PasswordFile", "Notifications:Email:Smtp:PasswordFile"),
        })
        {
            var dict = new Dictionary<string, string?>(legacyBase) { [key] = "   " };
            var opts = BindFromConfig(BuildConfigFromEnv(dict));
            opts.ValidateConfiguration(isProduction: true)
                .Should().Be(
                    new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, expectedKey),
                    because: $"whitespace-only {key} must fail without falling back to legacy");
        }

        // Case 4: Dedicated valid value -> dedicated wins (inline Password and PasswordFile).
        var validInline = new Dictionary<string, string?>(legacyBase)
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.dedicated.test",
            ["Notifications:Email:Smtp:Port"] = "465",
            ["Notifications:Email:Smtp:User"] = "dedicated-user",
            ["Notifications:Email:Smtp:Password"] = "dedicated-inline-pass",
            ["Notifications:Email:Smtp:From"] = "Dedicated <alerts@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "SslOnConnect",
        };
        var validInlineOpts = BindFromConfig(BuildConfigFromEnv(validInline));
        validInlineOpts.Host.Should().Be("smtp.dedicated.test");
        validInlineOpts.Port.Should().Be(465);
        validInlineOpts.User.Should().Be("dedicated-user");
        validInlineOpts.Password.Should().Be("dedicated-inline-pass");
        validInlineOpts.From.Should().Be("Dedicated <alerts@episodealert.app>");
        validInlineOpts.SecurityMode.Should().Be("SslOnConnect");
        validInlineOpts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);

        var validFile = new Dictionary<string, string?>(legacyBase)
        {
            ["Smtp:Password"] = "",
            ["Smtp:PasswordFile"] = legacyFile,
            ["Notifications:Email:Smtp:PasswordFile"] = dedicatedFile,
        };
        var validFileOpts = BindFromConfig(BuildConfigFromEnv(validFile));
        validFileOpts.Password.Should().Be("matrix-dedicated-file-pass");
        validFileOpts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);

        // Case 5: Dedicated invalid non-empty value -> no fallback.
        foreach (var (key, badVal, expectedKey) in new (string Key, string Val, string Expected)[]
        {
            ("Notifications:Email:Smtp:Host", "bad host!", "Notifications:Email:Smtp:Host"),
            ("Notifications:Email:Smtp:Port", "abc", "Notifications:Email:Smtp:Port"),
            ("Notifications:Email:Smtp:From", "bad-from", "Notifications:Email:Smtp:From"),
            ("Notifications:Email:Smtp:SecurityMode", "None", "Notifications:Email:Smtp:SecurityMode"),
            ("Notifications:Email:Smtp:EnableSsl", "maybe", "Notifications:Email:Smtp:EnableSsl"),
            ("Notifications:Email:Smtp:UseAuthentication", "maybe", "Notifications:Email:Smtp:UseAuthentication"),
        })
        {
            var dict = new Dictionary<string, string?>(legacyBase) { [key] = badVal };
            var opts = BindFromConfig(BuildConfigFromEnv(dict));
            opts.ValidateConfiguration(isProduction: true)
                .Should().Be(
                    new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, expectedKey),
                    because: $"invalid dedicated {key}={badVal} must not fall back to legacy");
        }

        // Case 6: Dedicated PasswordFile missing or unreadable -> no legacy password fallback and no secret/path leakage.
        var missingOpts = BindFromConfig(BuildConfigFromEnv(new(legacyBase)
        {
            ["Smtp:Password"] = "",
            ["Smtp:PasswordFile"] = legacyFile,
            ["Notifications:Email:Smtp:PasswordFile"] = missingFile,
        }));
        missingOpts.ValidateConfiguration(isProduction: true)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
        missingOpts.Password.Should().NotBe("matrix-legacy-file-pass");

        using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var lockedCfg = BuildConfigFromEnv(new(legacyBase)
            {
                ["Notifications:Email:Smtp:PasswordFile"] = lockedFile,
            });
            var lockedOpts = BindFromConfig(lockedCfg);
            lockedOpts.ValidateConfiguration(isProduction: true)
                .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.InvalidConfiguration, "Notifications:Email:Smtp:PasswordFile"));
            lockedOpts.Password.Should().NotBe("legacy-inline-pass");

            var act = () => EmailNotificationStartupValidator.ValidateForStartup(lockedCfg, new StubHostEnvironment(Environments.Production));
            act.Should().Throw<InvalidOperationException>()
                .Which.Message.Should().Contain("Notifications:Email:Smtp:PasswordFile")
                .And.NotContain(lockedFile)
                .And.NotContain("matrix-locked-secret-value")
                .And.NotContain("legacy-inline-pass");
        }
    }

    [Fact]
    public void ComposeUnconfiguredDefaults_BootSafelyInDevAndProd_AndRespectRequireConfiguredFlag()
    {
        var devYaml = ReadRepoFile("docker-compose.yml");
        var devCfg = BuildConfigFromEnv(ResolveComposeEnvironment(devYaml, "api", new()));
        var devWorkerCfg = BuildConfigFromEnv(ResolveComposeEnvironment(devYaml, "worker", new()));

        BindFromConfig(devCfg).ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.NotConfigured, null));
        BindFromConfig(devWorkerCfg).ValidateConfiguration(isProduction: false)
            .Should().Be(new SmtpConfigurationValidationResult(SmtpConfigurationStatus.NotConfigured, null));

        var prodYaml = ReadRepoFile("docker-compose.prod.yml");
        var baseProdVars = new Dictionary<string, string?>
        {
            ["APP_DOMAIN"] = "app.episodealert.app",
            ["POSTGRES_DB"] = "episodealert",
            ["POSTGRES_USER"] = "episodealert",
            ["POSTGRES_PASSWORD"] = "placeholder-test-db-password",
            ["JWT_SIGNING_KEY"] = "placeholder-test-jwt-signing-key-at-least-32-chars",
            ["DATAPROTECTION_CERTS_DIR"] = "/srv/episodealert/certs",
            ["DATAPROTECTION_CERTIFICATE_PASSWORD"] = "placeholder-test-pfx-password",
            ["WEBPUSH_SUBJECT"] = "mailto:ops@episodealert.app",
        };

        var prodApiCfg = BuildConfigFromEnv(ResolveComposeEnvironment(prodYaml, "api", baseProdVars));
        var prodWorkerCfg = BuildConfigFromEnv(ResolveComposeEnvironment(prodYaml, "worker", baseProdVars));

        var prodEnv = new StubHostEnvironment(Environments.Production);
        var actApi = () => EmailNotificationStartupValidator.ValidateForStartup(prodApiCfg, prodEnv);
        var actWorker = () => EmailNotificationStartupValidator.ValidateForStartup(prodWorkerCfg, prodEnv);
        actApi.Should().NotThrow();
        actWorker.Should().NotThrow();

        var requiredVars = new Dictionary<string, string?>(baseProdVars)
        {
            ["NOTIFICATIONS_EMAIL_REQUIRE_CONFIGURED_IN_PRODUCTION"] = "true",
        };
        var requiredApiCfg = BuildConfigFromEnv(ResolveComposeEnvironment(prodYaml, "api", requiredVars));
        var requiredWorkerCfg = BuildConfigFromEnv(ResolveComposeEnvironment(prodYaml, "worker", requiredVars));

        var actReqApi = () => EmailNotificationStartupValidator.ValidateForStartup(requiredApiCfg, prodEnv);
        var actReqWorker = () => EmailNotificationStartupValidator.ValidateForStartup(requiredWorkerCfg, prodEnv);
        actReqApi.Should().Throw<InvalidOperationException>().WithMessage("*RequireConfiguredInProduction=true*");
        actReqWorker.Should().Throw<InvalidOperationException>().WithMessage("*RequireConfiguredInProduction=true*");
    }

    [Fact]
    public void ComposePasswordFileMapping_AndDedicatedPrecedence_BehaveIdenticallyForApiAndWorker()
    {
        var legacySecretPath = WriteTempSecretFile("legacy-compose-secret", "legacy-compose-pass\n");
        var dedicatedSecretPath = WriteTempSecretFile("dedicated-compose-secret", "dedicated-compose-pass\n");
        var missingSecretPath = Path.Combine(_tempDir, "missing-secret");
        var prodYaml = ReadRepoFile("docker-compose.prod.yml");

        var baseProdVars = new Dictionary<string, string?>
        {
            ["APP_DOMAIN"] = "app.episodealert.app",
            ["POSTGRES_DB"] = "episodealert",
            ["POSTGRES_USER"] = "episodealert",
            ["POSTGRES_PASSWORD"] = "placeholder-test-db-password",
            ["JWT_SIGNING_KEY"] = "placeholder-test-jwt-signing-key-at-least-32-chars",
            ["DATAPROTECTION_CERTS_DIR"] = "/srv/episodealert/certs",
            ["DATAPROTECTION_CERTIFICATE_PASSWORD"] = "placeholder-test-pfx-password",
            ["WEBPUSH_SUBJECT"] = "mailto:ops@episodealert.app",
        };

        // 1. Legacy SMTP_PASSWORD_FILE resolves identically on api and worker.
        var legacyVars = new Dictionary<string, string?>(baseProdVars)
        {
            ["SMTP_HOST"] = "smtp.legacy.test",
            ["SMTP_PORT"] = "587",
            ["SMTP_USER"] = "legacy-user",
            ["SMTP_PASSWORD_FILE"] = legacySecretPath,
            ["SMTP_FROM"] = "EpisodeAlert <no-reply@episodealert.app>",
            ["SMTP_SECURITY_MODE"] = "StartTls",
        };
        var legacyApi = BindFromEnv(ResolveComposeEnvironment(prodYaml, "api", legacyVars));
        var legacyWorker = BindFromEnv(ResolveComposeEnvironment(prodYaml, "worker", legacyVars));
        legacyApi.Password.Should().Be("legacy-compose-pass");
        legacyWorker.Password.Should().Be("legacy-compose-pass");
        legacyApi.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        legacyWorker.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);

        // 2. Dedicated NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE overrides legacy PasswordFile identically on api and worker.
        var dedicatedVars = new Dictionary<string, string?>(legacyVars)
        {
            ["NOTIFICATIONS_EMAIL_SMTP_HOST"] = "smtp.dedicated.test",
            ["NOTIFICATIONS_EMAIL_SMTP_PORT"] = "465",
            ["NOTIFICATIONS_EMAIL_SMTP_USER"] = "dedicated-user",
            ["NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE"] = dedicatedSecretPath,
            ["NOTIFICATIONS_EMAIL_SMTP_FROM"] = "Alerts <alerts@episodealert.app>",
            ["NOTIFICATIONS_EMAIL_SMTP_SECURITY_MODE"] = "SslOnConnect",
        };
        var dedicatedApi = BindFromEnv(ResolveComposeEnvironment(prodYaml, "api", dedicatedVars));
        var dedicatedWorker = BindFromEnv(ResolveComposeEnvironment(prodYaml, "worker", dedicatedVars));
        dedicatedApi.Host.Should().Be("smtp.dedicated.test");
        dedicatedWorker.Host.Should().Be("smtp.dedicated.test");
        dedicatedApi.Password.Should().Be("dedicated-compose-pass");
        dedicatedWorker.Password.Should().Be("dedicated-compose-pass");
        dedicatedApi.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        dedicatedWorker.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);

        // 3. Broken dedicated PasswordFile fails safely without falling back to legacy secret or leaking path/secret.
        var brokenVars = new Dictionary<string, string?>(dedicatedVars)
        {
            ["NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE"] = missingSecretPath,
        };
        var prodEnv = new StubHostEnvironment(Environments.Production);
        var brokenApiCfg = BuildConfigFromEnv(ResolveComposeEnvironment(prodYaml, "api", brokenVars));
        var brokenWorkerCfg = BuildConfigFromEnv(ResolveComposeEnvironment(prodYaml, "worker", brokenVars));

        var actApi = () => EmailNotificationStartupValidator.ValidateForStartup(brokenApiCfg, prodEnv);
        var actWorker = () => EmailNotificationStartupValidator.ValidateForStartup(brokenWorkerCfg, prodEnv);
        actApi.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Notifications:Email:Smtp:PasswordFile")
            .And.NotContain(missingSecretPath)
            .And.NotContain("legacy-compose-pass");
        actWorker.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Notifications:Email:Smtp:PasswordFile")
            .And.NotContain(missingSecretPath)
            .And.NotContain("legacy-compose-pass");
    }

    [Fact]
    public void EnvTemplates_DocumentAllNewKeysWithPlaceholdersOnly()
    {
        var devTemplate = ReadRepoFile(".env.example");
        var prodTemplate = ReadRepoFile(".env.prod.example");

        foreach (var key in new[]
        {
            "SMTP_PASSWORD_FILE",
            "SMTP_USE_AUTHENTICATION",
            "SMTP_SECURITY_MODE",
            "NOTIFICATIONS_EMAIL_ENABLED",
            "NOTIFICATIONS_EMAIL_REQUIRE_VERIFIED_EMAIL",
            "NOTIFICATIONS_EMAIL_REQUIRE_CONFIGURED_IN_PRODUCTION",
            "NOTIFICATIONS_EMAIL_SMTP_HOST",
            "NOTIFICATIONS_EMAIL_SMTP_PORT",
            "NOTIFICATIONS_EMAIL_SMTP_USER",
            "NOTIFICATIONS_EMAIL_SMTP_PASSWORD",
            "NOTIFICATIONS_EMAIL_SMTP_PASSWORD_FILE",
            "NOTIFICATIONS_EMAIL_SMTP_FROM",
            "NOTIFICATIONS_EMAIL_SMTP_ENABLE_SSL",
            "NOTIFICATIONS_EMAIL_SMTP_USE_AUTHENTICATION",
            "NOTIFICATIONS_EMAIL_SMTP_SECURITY_MODE",
        })
        {
            devTemplate.Should().Contain(key);
            prodTemplate.Should().Contain(key);
        }

        // Production template must not prefill a placeholder example.com SMTP_FROM address.
        prodTemplate.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Should().Contain("SMTP_FROM=");
    }

    private string WriteTempSecretFile(string name, string content)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private string ReadRepoFile(string relativePath) =>
        File.ReadAllText(Path.Combine(_repoRoot, relativePath));

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "docker-compose.yml")) &&
                File.Exists(Path.Combine(dir.FullName, "docker-compose.prod.yml")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing docker-compose.yml.");
    }

    private static Dictionary<string, string> ParseTopLevelMapping(string yaml, string sectionKey)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = yaml.Split(["\r\n", "\n"], StringSplitOptions.None);
        var inSection = false;

        foreach (var line in lines)
        {
            if (!inSection)
            {
                if (line.StartsWith($"{sectionKey}:", StringComparison.Ordinal))
                {
                    inSection = true;
                }

                continue;
            }

            if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var trimmed = line.Trim();
            var colon = trimmed.IndexOf(':');
            if (colon > 0)
            {
                result[trimmed[..colon].Trim()] = trimmed[(colon + 1)..].Trim();
            }
        }

        result.Should().NotBeEmpty($"section '{sectionKey}' should be parsed from YAML");
        return result;
    }

    private static string ExtractServiceBlock(string yaml, string serviceName)
    {
        var lines = yaml.Split(["\r\n", "\n"], StringSplitOptions.None);
        var sb = new StringBuilder();
        var inServices = false;
        var inTarget = false;

        foreach (var line in lines)
        {
            if (!inServices)
            {
                if (line.StartsWith("services:", StringComparison.Ordinal))
                {
                    inServices = true;
                }

                continue;
            }

            if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
            {
                break;
            }

            if (Regex.IsMatch(line, $@"^  {Regex.Escape(serviceName)}:\s*$"))
            {
                inTarget = true;
                sb.AppendLine(line);
                continue;
            }

            if (inTarget)
            {
                if (Regex.IsMatch(line, @"^  [A-Za-z0-9_-]+:\s*$"))
                {
                    break;
                }

                sb.AppendLine(line);
            }
        }

        sb.Length.Should().BeGreaterThan(0, $"service '{serviceName}' must exist in Compose file");
        return sb.ToString();
    }

    private static Dictionary<string, string> ParseServiceEnvironment(
        string yaml,
        string serviceName,
        IReadOnlyDictionary<string, string> sharedAnchor)
    {
        var block = ExtractServiceBlock(yaml, serviceName);
        var lines = block.Split(["\r\n", "\n"], StringSplitOptions.None);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var inEnv = false;

        foreach (var line in lines)
        {
            if (!inEnv)
            {
                if (Regex.IsMatch(line, @"^    environment:\s*$"))
                {
                    inEnv = true;
                }

                continue;
            }

            if (Regex.IsMatch(line, @"^    [A-Za-z0-9_-]+:"))
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed == "<<: *shared-email-env")
            {
                foreach (var (k, v) in sharedAnchor)
                {
                    env[k] = v;
                }

                continue;
            }

            var colon = trimmed.IndexOf(':');
            if (colon > 0)
            {
                env[trimmed[..colon].Trim()] = trimmed[(colon + 1)..].Trim();
            }
        }

        return env;
    }

    private static Dictionary<string, string?> ResolveComposeEnvironment(
        string yaml,
        string serviceName,
        Dictionary<string, string?> vars)
    {
        var sharedAnchor = ParseTopLevelMapping(yaml, "x-email-env");
        var rawEnv = ParseServiceEnvironment(yaml, serviceName, sharedAnchor);
        var resolved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, rawValue) in rawEnv)
        {
            var unquoted = rawValue.Trim();
            if (unquoted.Length >= 2 && unquoted[0] == '"' && unquoted[^1] == '"')
            {
                unquoted = unquoted[1..^1];
            }

            var interpolated = Regex.Replace(unquoted, @"\$\{([A-Za-z0-9_]+)(?::-(.*?)|:\?(.*?))?\}", match =>
            {
                var varName = match.Groups[1].Value;
                if (vars.TryGetValue(varName, out var supplied) && !string.IsNullOrEmpty(supplied))
                {
                    return supplied;
                }

                if (match.Groups[3].Success)
                {
                    throw new InvalidOperationException($"Required Compose variable {varName} is unset.");
                }

                return match.Groups[2].Value;
            });

            resolved[key.Replace("__", ":", StringComparison.Ordinal)] = interpolated;
        }

        return resolved;
    }

    private static IConfiguration BuildConfigFromEnv(Dictionary<string, string?> env) =>
        new ConfigurationBuilder().AddInMemoryCollection(env).Build();

    private static NotificationSmtpOptions BindFromEnv(Dictionary<string, string?> env) =>
        BindFromConfig(BuildConfigFromEnv(env));

    private static NotificationSmtpOptions BindFromConfig(IConfiguration config)
    {
        var opts = new NotificationSmtpOptions();
        NotificationSmtpOptions.BindFromConfiguration(config, opts);
        return opts;
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
