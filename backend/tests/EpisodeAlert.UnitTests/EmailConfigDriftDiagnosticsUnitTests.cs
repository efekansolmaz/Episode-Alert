using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.RegularExpressions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Worker;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed partial class EmailConfigDriftDiagnosticsUnitTests
{
    [GeneratedRegex("^v1:[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintRegex();

    [Fact]
    public void Fingerprint_HasExactV1Format_AndIsDeterministic()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["App:PublicUrl"] = "https://app.episodealert.app",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "EpisodeAlert <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "smtp-user-alpha",
            ["Notifications:Email:Smtp:Password"] = "smtp-secret-alpha",
        });

        var first = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration(
            EmailConfigDiagnosticValues.Services.Api, config, Env(Environments.Production));
        var second = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration(
            EmailConfigDiagnosticValues.Services.Api, config, Env(Environments.Production));

        first.ConfigFingerprint.Should().MatchRegex(FingerprintRegex());
        second.Should().Be(first);
        first.Service.Should().Be("api");
        first.Status.Should().Be("Configured");
        first.ConfigSource.Should().Be("dedicated_email_smtp");
        first.EffectiveSecurityMode.Should().Be("starttls");
        first.CredentialMode.Should().Be("inline_password");
        first.InvalidSettingKey.Should().BeNull();
    }

    [Fact]
    public void Fingerprint_ApiAndWorkerParity_IdenticalForEquivalentConfig()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["App:PublicUrl"] = "https://app.episodealert.app/",
            ["Smtp:Host"] = "smtp.provider.test",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "EpisodeAlert <no-reply@episodealert.app>",
            ["Smtp:EnableSsl"] = "true",
            ["Smtp:User"] = "shared-user",
            ["Smtp:Password"] = "shared-pass",
        });

        var api = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration(
            EmailConfigDiagnosticValues.Services.Api, config, Env(Environments.Production));
        var worker = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration(
            EmailConfigDiagnosticValues.Services.Worker, config, Env(Environments.Production));

        api.Service.Should().Be("api");
        worker.Service.Should().Be("worker");
        api.ConfigFingerprint.Should().Be(worker.ConfigFingerprint);
        api.Status.Should().Be(worker.Status);
        api.ConfigSource.Should().Be(worker.ConfigSource);
        api.EffectiveSecurityMode.Should().Be(worker.EffectiveSecurityMode);
        api.CredentialMode.Should().Be(worker.CredentialMode);
        api.InvalidSettingKey.Should().Be(worker.InvalidSettingKey);
    }

    [Fact]
    public void Fingerprint_NormalizesHostFromPublicUrlSecurityModeOverlayFallbackAndClampedOps()
    {
        var canonical = BuildConfig(new Dictionary<string, string?>
        {
            ["App:PublicUrl"] = "https://app.episodealert.app",
            ["Smtp:Host"] = "smtp.provider.test",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "EpisodeAlert <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
            ["Smtp:UseAuthentication"] = "true",
            ["Smtp:User"] = "user-a",
            ["Smtp:Password"] = "pass-a",
            ["Notifications:Email:MaxUnavailableDeferralHours"] = "72",
            ["Notifications:Email:EmailWorkerBatchSize"] = "100",
        });

        var equivalent = BuildConfig(new Dictionary<string, string?>
        {
            ["App:PublicUrl"] = "  HTTPS://APP.EPISODEALERT.APP:443/  ",
            ["Smtp:Host"] = "  SMTP.PROVIDER.TEST  ",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "  EpisodeAlert   <NO-REPLY@EPISODEALERT.APP>  ",
            ["Smtp:EnableSsl"] = "true",
            // Empty dedicated overlays fall back to legacy Smtp:* cleanly.
            ["Notifications:Email:Smtp:Host"] = "",
            ["Notifications:Email:Smtp:SecurityMode"] = "",
            ["Notifications:Email:Smtp:Password"] = "",
            ["Smtp:User"] = "different-user-name",
            ["Smtp:Password"] = "rotated-password",
            // Out-of-range values clamp to identical effective bounds.
            ["Notifications:Email:MaxUnavailableDeferralHours"] = "999",
            ["Notifications:Email:EmailWorkerBatchSize"] = "500",
        });

        var a = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", canonical, Env(Environments.Production));
        var b = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("worker", equivalent, Env(Environments.Production));

        a.ConfigSource.Should().Be("legacy_smtp");
        b.ConfigSource.Should().Be("legacy_smtp");
        a.EffectiveSecurityMode.Should().Be("starttls");
        b.EffectiveSecurityMode.Should().Be("starttls");
        a.ConfigFingerprint.Should().Be(b.ConfigFingerprint);
    }

    [Fact]
    public void Fingerprint_Port465OmittedSecurityMode_MatchesExplicitSslOnConnect()
    {
        var omitted = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "smtp.provider.test",
            ["Smtp:Port"] = "465",
            ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Smtp:EnableSsl"] = "true",
        });
        var explicitMode = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "smtp.provider.test",
            ["Smtp:Port"] = "465",
            ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "SslOnConnect",
        });

        var a = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", omitted, Env(Environments.Production));
        var b = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", explicitMode, Env(Environments.Production));

        a.EffectiveSecurityMode.Should().Be("ssl_on_connect");
        b.EffectiveSecurityMode.Should().Be("ssl_on_connect");
        a.ConfigFingerprint.Should().Be(b.ConfigFingerprint);
    }

    [Fact]
    public void Fingerprint_PasswordOnlyRotation_AndPasswordFilePathChange_DoNotChangeFingerprint()
    {
        var inline1 = BuildConfig(new Dictionary<string, string?>
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "svc-user",
            ["Notifications:Email:Smtp:Password"] = "password-version-1",
        });
        var inline2 = BuildConfig(new Dictionary<string, string?>
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "svc-user",
            ["Notifications:Email:Smtp:Password"] = "password-version-2-rotated",
        });

        var i1 = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", inline1, Env(Environments.Production));
        var i2 = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", inline2, Env(Environments.Production));
        i1.ConfigFingerprint.Should().Be(i2.ConfigFingerprint);

        var tempDir = Directory.CreateTempSubdirectory("ea_prc2_fp_");
        try
        {
            var file1 = Path.Combine(tempDir.FullName, "secret_v1.txt");
            var file2 = Path.Combine(tempDir.FullName, "secret_v2.txt");
            File.WriteAllText(file1, "FILE_SECRET_VALUE_ONE\n");
            File.WriteAllText(file2, "FILE_SECRET_VALUE_TWO_ROTATED\n");

            var f1Config = BuildConfig(new Dictionary<string, string?>
            {
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:Port"] = "587",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "svc-user",
                ["Notifications:Email:Smtp:PasswordFile"] = file1,
            });
            var f2Config = BuildConfig(new Dictionary<string, string?>
            {
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:Port"] = "587",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "svc-user",
                ["Notifications:Email:Smtp:PasswordFile"] = file2,
            });

            var f1 = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", f1Config, Env(Environments.Production));
            var f2 = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("worker", f2Config, Env(Environments.Production));

            f1.CredentialMode.Should().Be("password_file");
            f2.CredentialMode.Should().Be("password_file");
            f1.ConfigFingerprint.Should().Be(f2.ConfigFingerprint);
            // Switching credential mode from inline_password to password_file MUST change the fingerprint.
            f1.ConfigFingerprint.Should().NotBe(i1.ConfigFingerprint);

            var json = EmailConfigDiagnosticsEvaluator.SerializeSanitizedJson(f1);
            json.Should().NotContain("FILE_SECRET_VALUE_ONE");
            json.Should().NotContain(file1);
            json.Should().NotContain("svc-user");
            json.Should().NotContain("smtp.provider.test");
            json.Should().NotContain("no-reply@episodealert.app");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Notifications:Email:Smtp:Host", "other.provider.test")]
    [InlineData("Notifications:Email:Smtp:Port", "2525")]
    [InlineData("Notifications:Email:Smtp:From", "Other <other@episodealert.app>")]
    [InlineData("Notifications:Email:Smtp:SecurityMode", "SslOnConnect")]
    [InlineData("Notifications:Email:Smtp:UseAuthentication", "false")]
    [InlineData("Notifications:Email:Enabled", "false")]
    [InlineData("Notifications:Email:RequireVerifiedEmail", "false")]
    [InlineData("App:PublicUrl", "https://other.episodealert.app")]
    [InlineData("Notifications:Email:EmailWorkerBatchSize", "42")]
    public void Fingerprint_RelevantEffectiveChange_ChangesFingerprint(string key, string newValue)
    {
        var baseDict = new Dictionary<string, string?>
        {
            ["App:PublicUrl"] = "https://app.episodealert.app",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:RequireVerifiedEmail"] = "true",
            ["Notifications:Email:EmailWorkerBatchSize"] = "20",
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:UseAuthentication"] = "true",
            ["Notifications:Email:Smtp:User"] = "svc-user",
            ["Notifications:Email:Smtp:Password"] = "svc-pass",
        };
        var changedDict = new Dictionary<string, string?>(baseDict) { [key] = newValue };

        var baseline = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", BuildConfig(baseDict), Env(Environments.Production));
        var changed = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", BuildConfig(changedDict), Env(Environments.Production));

        changed.ConfigFingerprint.Should().NotBe(baseline.ConfigFingerprint);
    }

    [Fact]
    public void Fingerprint_EnvironmentAndInvalidSettingKey_ChangeFingerprintAndReportSanitizedJson()
    {
        const string secretHost = "ultra-secret-smtp.internal";
        const string secretUser = "ultra-secret-user";
        const string secretPassword = "ultra-secret-password";
        const string secretFrom = "alerts@ultra-secret-domain.invalid";
        const string secretConnStr = "Host=db;Username=pg;Password=pg-secret";
        const string secretJwt = "jwt-signing-secret-material";
        const string secretDp = "dp-pfx-secret-material";

        var dict = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = secretConnStr,
            ["Jwt:SigningKey"] = secretJwt,
            ["DataProtection:CertificatePassword"] = secretDp,
            ["Smtp:Host"] = secretHost,
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = secretFrom,
            ["Smtp:SecurityMode"] = "None",
            ["Smtp:User"] = secretUser,
            ["Smtp:Password"] = secretPassword,
        };

        var prod = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", BuildConfig(dict), Env(Environments.Production));
        var dev = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", BuildConfig(dict), Env(Environments.Development));

        prod.Status.Should().Be("InvalidConfiguration");
        prod.InvalidSettingKey.Should().Be("Smtp:From");
        prod.ConfigFingerprint.Should().MatchRegex(FingerprintRegex());
        prod.ConfigFingerprint.Should().NotBe(dev.ConfigFingerprint);

        var json = EmailConfigDiagnosticsEvaluator.SerializeSanitizedJson(prod);
        using var doc = JsonDocument.Parse(json);
        var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        props.Should().BeEquivalentTo([
            "service",
            "status",
            "configSource",
            "effectiveSecurityMode",
            "credentialMode",
            "configFingerprint",
            "invalidSettingKey",
        ]);

        foreach (var forbidden in new[] { secretHost, secretUser, secretPassword, secretFrom, secretConnStr, secretJwt, secretDp })
        {
            json.Should().NotContain(forbidden);
        }
    }

    [Fact]
    public async Task StartupAndReloadMonitor_LogsStartup_ReloadsOnEffectiveChange_SuppressesUnchangedAndPasswordRotation_AndRedactsSecrets()
    {
        const string secretHost = "reload-secret-host.internal";
        const string secretUser = "reload-secret-user";
        const string secretPass1 = "reload-secret-pass-1";
        const string secretPass2 = "reload-secret-pass-2";
        const string secretFrom = "alerts@episodealert.app";

        var source = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:diag_reload",
                ["App:PublicUrl"] = "https://app.episodealert.app",
                ["Notifications:Email:Smtp:Host"] = secretHost,
                ["Notifications:Email:Smtp:Port"] = "587",
                ["Notifications:Email:Smtp:From"] = secretFrom,
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = secretUser,
                ["Notifications:Email:Smtp:Password"] = secretPass1,
            },
        };
        var root = new ConfigurationBuilder().Add(source).Build();
        var logger = new CapturingLogger<EmailConfigDiagnosticsMonitor>();
        var services = new ServiceCollection();
        var env = Env(Environments.Development);
        services.AddSingleton<ILogger<EmailConfigDiagnosticsMonitor>>(logger);
        services.AddSingleton(env);
        services.AddLogging();
        services.AddInfrastructure(root, env);
        services.AddEmailConfigDiagnosticsMonitoring(EmailConfigDiagnosticValues.Services.Api);

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<EmailConfigDiagnosticsMonitor>().Single();

        await hosted.StartAsync(CancellationToken.None);
        logger.Messages.Should().ContainSingle();
        logger.Messages[0].Should().Contain("startup").And.Contain("v1:");

        // Unchanged reload -> zero new log entries.
        root.Reload();
        logger.Messages.Should().ContainSingle();

        // Password-only rotation -> fingerprint unchanged -> zero new log entries.
        root["Notifications:Email:Smtp:Password"] = secretPass2;
        root.Reload();
        logger.Messages.Should().ContainSingle();

        // Effective change (Port 587 -> 465 + SslOnConnect) -> exactly ONE reload log entry.
        root["Notifications:Email:Smtp:Port"] = "465";
        root["Notifications:Email:Smtp:SecurityMode"] = "SslOnConnect";
        root.Reload();
        logger.Messages.Should().HaveCount(2);
        logger.Messages[1].Should().Contain("reload").And.Contain("ssl_on_connect");

        await hosted.StopAsync(CancellationToken.None);

        // No secrets, hosts, usernames, or From values in any log line.
        foreach (var line in logger.Messages)
        {
            line.Should().NotContain(secretHost)
                .And.NotContain(secretUser)
                .And.NotContain(secretPass1)
                .And.NotContain(secretPass2)
                .And.NotContain(secretFrom);
        }
    }

    [Fact]
    public async Task WorkerEmailConfigCheckRunner_RejectsExtraArgs_AndReturnsNonZeroOnOutputFailure()
    {
        var invalidParse = WorkerEmailConfigCheckRunner.TryParseCli(["email-config-check", "--extra"]);
        invalidParse.IsValid.Should().BeFalse();
        invalidParse.IsEmailConfigCheck.Should().BeTrue();
        invalidParse.Usage.Should().Contain("email-config-check");

        var validParse = WorkerEmailConfigCheckRunner.TryParseCli(["email-config-check"]);
        validParse.IsValid.Should().BeTrue();
        validParse.IsEmailConfigCheck.Should().BeTrue();

        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "secret-failing-host.internal",
            ["Smtp:Password"] = "secret-failing-password",
        });

        using var errWriter = new StringWriter();
        var exitCode = await WorkerEmailConfigCheckRunner.RunAsync(config, Env(Environments.Production), new ThrowingTextWriter(), errWriter);
        exitCode.Should().Be(1);
        errWriter.ToString().Should().NotContain("secret-failing-host.internal");
        errWriter.ToString().Should().NotContain("secret-failing-password");
    }

    [Fact]
    public async Task EmailOutboxWorkerService_RecordsPollDurationAndBoundedOutcome_ForOkErrorAndCancelled()
    {
        var recorded = new List<(string Outcome, double DurationMs, string[] TagKeys)>();
        using var metrics = new EpisodeAlertMetrics();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter == metrics.Meter && instrument.Name == EpisodeAlertMetrics.EmailWorkerPollDurationMsName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, tags, _) =>
        {
            string? outcome = null;
            var keys = new List<string>();
            foreach (var tag in tags)
            {
                keys.Add(tag.Key);
                if (tag.Key == "outcome")
                {
                    outcome = tag.Value?.ToString();
                }
            }

            recorded.Add((outcome ?? "", measurement, [.. keys]));
        });
        listener.Start();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        var mode = StoreMode.Ok;
        using var cancelCts = new CancellationTokenSource();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(metrics);
        services.AddSingleton<IEmailNotificationConfig>(new StubEmailConfig());
        services.AddSingleton<IEmailNotificationRuntimeOptions>(new StubEmailRuntimeOptions());
        services.AddSingleton<ISmtpCircuitBreaker>(new StubBreaker());
        services.AddSingleton<INotificationEmailTransport>(new StubTransport());
        services.AddSingleton<NotificationEmailTemplateRenderer>();
        services.AddSingleton<IAppPublicUrlProvider>(new StubPublicUrlProvider());
        services.AddSingleton<IEmailUnsubscribeTokenService>(new StubUnsubscribeTokens());
        services.AddScoped<IEmailOutboxStore>(_ => new StubOutboxStore(clock, () => mode, cancelCts));
        services.AddScoped<EmailOutboxDispatcher>();
        await using var provider = services.BuildServiceProvider();

        var worker = new EmailOutboxWorkerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new StubEmailRuntimeOptions(),
            new CapturingLogger<EmailOutboxWorkerService>(),
            clock,
            metrics);

        // 1. Success path.
        mode = StoreMode.Ok;
        await worker.RunPollIterationAsync(CancellationToken.None);

        // 2. Failure path (must record error metric and NOT throw).
        mode = StoreMode.ThrowError;
        await worker.RunPollIterationAsync(CancellationToken.None);

        // 3. Cancellation path (must record cancelled metric and rethrow OperationCanceledException).
        mode = StoreMode.ThrowCancelled;
        var act = async () => await worker.RunPollIterationAsync(cancelCts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        recorded.Should().HaveCount(3);
        recorded[0].Outcome.Should().Be("ok");
        recorded[0].DurationMs.Should().BeApproximately(125, 1);
        recorded[0].TagKeys.Should().Equal(["outcome"]);

        recorded[1].Outcome.Should().Be("error");
        recorded[1].DurationMs.Should().BeApproximately(250, 1);
        recorded[1].TagKeys.Should().Equal(["outcome"]);

        recorded[2].Outcome.Should().Be("cancelled");
        recorded[2].DurationMs.Should().BeApproximately(50, 1);
        recorded[2].TagKeys.Should().Equal(["outcome"]);
    }

    private enum StoreMode
    {
        Ok,
        ThrowError,
        ThrowCancelled,
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static IHostEnvironment Env(string name) => new StubHostEnvironment(name);

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ThrowingTextWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override Task WriteLineAsync(string? value) => throw new IOException("simulated stdout failure");
    }

    [Fact]
    public async Task AppPublicUrlProvider_AndDiagnostics_ReloadConsistently_AndSuppressUnchangedReload()
    {
        var source = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:public_url_reload",
                ["App:PublicUrl"] = "https://initial.episodealert.app/",
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:Port"] = "587",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            },
        };
        var root = new ConfigurationBuilder().Add(source).Build();
        var env = Env(Environments.Development);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(env);
        services.AddInfrastructure(root, env);

        await using var provider = services.BuildServiceProvider();
        var urlProvider = provider.GetRequiredService<IAppPublicUrlProvider>();
        var diagnosticsProvider = provider.GetRequiredService<IEmailConfigDiagnosticsProvider>();

        var initialUrl = urlProvider.GetPublicBaseUrl();
        var initialDiag = diagnosticsProvider.GetDiagnostics(EmailConfigDiagnosticValues.Services.Api);
        initialUrl.Should().Be(new Uri("https://initial.episodealert.app/"));

        // Unchanged reload must keep URL and fingerprint identical.
        root.Reload();
        urlProvider.GetPublicBaseUrl().Should().Be(initialUrl);
        diagnosticsProvider.GetDiagnostics(EmailConfigDiagnosticValues.Services.Api).ConfigFingerprint
            .Should().Be(initialDiag.ConfigFingerprint);

        // Reload App:PublicUrl -> both IAppPublicUrlProvider and diagnostics fingerprint must update together.
        root["App:PublicUrl"] = "https://reloaded.episodealert.app/";
        root.Reload();

        urlProvider.GetPublicBaseUrl().Should().Be(new Uri("https://reloaded.episodealert.app/"));
        var reloadedDiag = diagnosticsProvider.GetDiagnostics(EmailConfigDiagnosticValues.Services.Api);
        reloadedDiag.ConfigFingerprint.Should().NotBe(initialDiag.ConfigFingerprint);
    }

    [Theory]
    [InlineData("::1", "::1")]
    [InlineData("0:0:0:0:0:0:0:1", "::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("  SMTP.Provider.Test  ", "smtp.provider.test")]
    [InlineData("bad\nsmtp_port=587", "<invalid>")]
    [InlineData("bad\r\nsmtp_port=587", "<invalid>")]
    [InlineData("host=value:extra", "<invalid>")]
    public void NormalizeHost_HandlesDnsIpv4Ipv6AndRejectsControlOrDelimiterInjection(string rawHost, string expected)
    {
        EmailConfigDiagnosticsEvaluator.NormalizeHost(rawHost).Should().Be(expected);
    }

    [Fact]
    public void Fingerprint_MalformedHostsAndUtf8DisplayNames_AreInjectiveAndRedacted()
    {
        const string injectedHost = "fake.test\nsmtp_port=465\neffective_security_mode=ssl_on_connect";
        var withInjectedNewline = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = injectedHost,
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "Bölüm Uyarı <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
        });
        var withInjectedCr = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "fake.test\r\nsmtp_port=465",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "Bölüm Uyarı <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
        });
        var withValidPort465 = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "fake.test",
            ["Smtp:Port"] = "465",
            ["Smtp:From"] = "Bölüm Uyarı <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "SslOnConnect",
        });
        var withIpv6Full = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "0:0:0:0:0:0:0:1",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "Bölüm Uyarı <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
        });
        var withIpv6Bracketed = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "[::1]",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "Bölüm Uyarı <no-reply@episodealert.app>",
            ["Smtp:SecurityMode"] = "StartTls",
        });

        var dNewline = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", withInjectedNewline, Env(Environments.Production));
        var dCr = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", withInjectedCr, Env(Environments.Production));
        var dValid465 = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", withValidPort465, Env(Environments.Production));
        var dIpv6Full = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", withIpv6Full, Env(Environments.Production));
        var dIpv6Bracketed = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", withIpv6Bracketed, Env(Environments.Production));

        dNewline.Status.Should().Be("InvalidConfiguration");
        dNewline.InvalidSettingKey.Should().Be("Smtp:Host");
        dNewline.ConfigFingerprint.Should().Be(dCr.ConfigFingerprint); // Both normalize host -> "<invalid>"
        dNewline.ConfigFingerprint.Should().NotBe(dValid465.ConfigFingerprint);
        dIpv6Full.ConfigFingerprint.Should().Be(dIpv6Bracketed.ConfigFingerprint);

        var json = EmailConfigDiagnosticsEvaluator.SerializeSanitizedJson(dNewline);
        json.Should().NotContain("fake.test")
            .And.NotContain("smtp_port=465")
            .And.NotContain("Bölüm Uyarı")
            .And.NotContain("no-reply@episodealert.app");
    }

    [Fact]
    public void CredentialMode_ReportsInvalid_WhenInvalidPortPrecedesConflictingPasswordAndPasswordFile()
    {
        var tempDir = Directory.CreateTempSubdirectory("ea_prc2_cred_");
        try
        {
            var secretFile = Path.Combine(tempDir.FullName, "valid_secret.txt");
            File.WriteAllText(secretFile, "VALID_FILE_SECRET_VALUE\n");

            var conflicting = BuildConfig(new Dictionary<string, string?>
            {
                ["Smtp:Host"] = "smtp.provider.test",
                ["Smtp:Port"] = "not-a-port",
                ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Smtp:SecurityMode"] = "StartTls",
                ["Smtp:User"] = "svc-user",
                ["Smtp:Password"] = "inline-secret-value",
                ["Smtp:PasswordFile"] = secretFile,
            });

            var conflictDiag = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", conflicting, Env(Environments.Production));
            conflictDiag.Status.Should().Be("InvalidConfiguration");
            conflictDiag.InvalidSettingKey.Should().Be("Smtp:Port");
            conflictDiag.CredentialMode.Should().Be("invalid");

            var inlineOnly = BuildConfig(new Dictionary<string, string?>
            {
                ["Smtp:Host"] = "smtp.provider.test",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Smtp:SecurityMode"] = "StartTls",
                ["Smtp:User"] = "svc-user",
                ["Smtp:Password"] = "inline-secret-value",
            });
            EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", inlineOnly, Env(Environments.Production))
                .CredentialMode.Should().Be("inline_password");

            var fileOnly = BuildConfig(new Dictionary<string, string?>
            {
                ["Smtp:Host"] = "smtp.provider.test",
                ["Smtp:Port"] = "587",
                ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Smtp:SecurityMode"] = "StartTls",
                ["Smtp:User"] = "svc-user",
                ["Smtp:PasswordFile"] = secretFile,
            });
            EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", fileOnly, Env(Environments.Production))
                .CredentialMode.Should().Be("password_file");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ConfigSource_ReportsMixedDedicatedOverlay_WhenDedicatedAndLegacyKeysBothApply()
    {
        var mixed = BuildConfig(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "legacy.provider.test",
            ["Smtp:Port"] = "587",
            ["Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
        });

        var diag = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", mixed, Env(Environments.Production));
        diag.Status.Should().Be("Configured");
        diag.ConfigSource.Should().Be("mixed_dedicated_overlay");
    }

    [Fact]
    public async Task StartupAndReloadMonitor_LogsWarningForInvalidStartup_HandlesMalformedReloadSafely_AndRecovers()
    {
        const string badBoolValue = "notabool";
        const string badIntValue = "abc";
        var source = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:diag_malformed_reload",
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:EmailWorkerBatchSize"] = "20",
                ["Notifications:Email:Smtp:Host"] = "secret-invalid-startup.internal",
                ["Notifications:Email:Smtp:Port"] = "587",
                ["Notifications:Email:Smtp:From"] = "no-reply@example.com",
                ["Notifications:Email:Smtp:SecurityMode"] = "None",
            },
        };
        var root = new ConfigurationBuilder().Add(source).Build();
        var logger = new CapturingLogger<EmailConfigDiagnosticsMonitor>();
        var services = new ServiceCollection();
        var env = Env(Environments.Production);
        var (dpCert, dpPassword) = CreateEphemeralDpCert();
        root["DataProtection:CertificateBase64"] = dpCert;
        root["DataProtection:CertificatePassword"] = dpPassword;

        services.AddSingleton<ILogger<EmailConfigDiagnosticsMonitor>>(logger);
        services.AddSingleton(env);
        services.AddLogging();
        services.AddInfrastructure(root, env);
        services.AddEmailConfigDiagnosticsMonitoring(EmailConfigDiagnosticValues.Services.Worker);

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().OfType<EmailConfigDiagnosticsMonitor>().Single();

        // InvalidConfiguration startup must emit at LogLevel.Warning.
        await hosted.StartAsync(CancellationToken.None);
        logger.Entries.Should().ContainSingle();
        logger.Entries[0].Level.Should().Be(LogLevel.Warning);
        logger.Entries[0].Message.Should().Contain("InvalidConfiguration");
        logger.Entries[0].Message.Should().NotContain("secret-invalid-startup.internal");

        // Malformed EmailNotificationOptions:Enabled reload must fail closed, log unified Warning + safe key, deduplicate, and never leak raw value.
        root["Notifications:Email:Enabled"] = badBoolValue;
        var reloadBool = () => root.Reload();
        reloadBool.Should().NotThrow();
        logger.Entries.Should().HaveCount(2);
        logger.Entries[1].Level.Should().Be(LogLevel.Warning);
        logger.Entries[1].Message.Should().Contain("InvalidConfiguration")
            .And.Contain("Notifications:Email:Enabled");
        logger.Entries[1].Message.Should().NotContain(badBoolValue);

        // Recover to valid intermediate SMTP-invalid state first, then test malformed EmailWorkerBatchSize reload.
        root["Notifications:Email:Enabled"] = "true";
        root.Reload();
        var countBeforeBadInt = logger.Entries.Count;
        logger.Entries[^1].Level.Should().Be(LogLevel.Warning);
        logger.Entries[^1].Message.Should().Contain("InvalidConfiguration")
            .And.Contain("Notifications:Email:Smtp:From");

        // Malformed EmailNotificationOptions:EmailWorkerBatchSize reload must also fail closed, log safe key, deduplicate, and never leak raw value.
        root["Notifications:Email:EmailWorkerBatchSize"] = badIntValue;
        var reloadInt = () => root.Reload();
        reloadInt.Should().NotThrow();
        logger.Entries.Should().HaveCount(countBeforeBadInt + 1);
        logger.Entries[^1].Level.Should().Be(LogLevel.Warning);
        logger.Entries[^1].Message.Should().Contain("InvalidConfiguration")
            .And.Contain("Notifications:Email:EmailWorkerBatchSize");
        logger.Entries[^1].Message.Should().NotContain(badIntValue);

        // Subsequent valid reload (even returning to valid previous config) must log cleanly.
        root["Notifications:Email:EmailWorkerBatchSize"] = "20";
        root["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>";
        root["Notifications:Email:Smtp:SecurityMode"] = "StartTls";
        root.Reload();
        logger.Entries[^1].Level.Should().Be(LogLevel.Information);
        logger.Entries[^1].Message.Should().Contain("Configured").And.Contain("reload");

        await hosted.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("Notifications:Email:Enabled", "fals")]
    [InlineData("Notifications:Email:RequireVerifiedEmail", "tru")]
    [InlineData("Notifications:Email:EmailWorkerBatchSize", "abc")]
    [InlineData("Notifications:Email:Enabled", "   ")]
    public void EmailOptionsBindingError_FailsClosedInDiagnosticsEvaluator_AndPreservesParity(string key, string badValue)
    {
        var validDict = new Dictionary<string, string?>
        {
            ["App:PublicUrl"] = "https://app.episodealert.app",
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            ["Notifications:Email:Smtp:User"] = "svc-user",
            ["Notifications:Email:Smtp:Password"] = "svc-secret",
        };
        var invalidDict = new Dictionary<string, string?>(validDict) { [key] = badValue };

        var validDiag = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", BuildConfig(validDict), Env(Environments.Production));
        var apiBad = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", BuildConfig(invalidDict), Env(Environments.Production));
        var workerBad = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("worker", BuildConfig(invalidDict), Env(Environments.Production));

        validDiag.Status.Should().Be("Configured");
        apiBad.Status.Should().Be("InvalidConfiguration");
        apiBad.InvalidSettingKey.Should().Be(key);
        apiBad.ConfigFingerprint.Should().NotBe(validDiag.ConfigFingerprint);
        workerBad.ConfigFingerprint.Should().Be(apiBad.ConfigFingerprint);
        workerBad.Status.Should().Be("InvalidConfiguration");
        workerBad.InvalidSettingKey.Should().Be(key);

        var json = EmailConfigDiagnosticsEvaluator.SerializeSanitizedJson(apiBad);
        json.Should().NotContain("svc-secret").And.NotContain("svc-user").And.NotContain("smtp.provider.test");
        if (!string.IsNullOrWhiteSpace(badValue))
        {
            json.Should().NotContain(badValue);
        }
    }

    [Fact]
    public void EmailOptionsBindingError_ReportsDeterministicFirstInvalidKey()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Notifications:Email:Enabled"] = "fals",
            ["Notifications:Email:EmailWorkerBatchSize"] = "abc",
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
        });

        var diag = EmailConfigDiagnosticsEvaluator.EvaluateFromConfiguration("api", config, Env(Environments.Production));
        diag.Status.Should().Be("InvalidConfiguration");
        diag.InvalidSettingKey.Should().Be("Notifications:Email:Enabled");
    }

    [Fact]
    public async Task EmailNotificationConfig_FailsClosedOnBindingError_AndRecoversOnValidReload()
    {
        var source = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:h1_runtime_fail_closed",
                ["Notifications:Email:Enabled"] = "fals",
                ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
                ["Notifications:Email:Smtp:Port"] = "587",
                ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                ["Notifications:Email:Smtp:User"] = "svc-user",
                ["Notifications:Email:Smtp:Password"] = "svc-secret",
            },
        };
        var root = new ConfigurationBuilder().Add(source).Build();
        var env = Env(Environments.Development);
        var logger = new CapturingLogger<EmailConfigDiagnosticsMonitor>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(env);
        services.AddSingleton<ILogger<EmailConfigDiagnosticsMonitor>>(logger);
        services.AddInfrastructure(root, env);
        services.AddEmailConfigDiagnosticsMonitoring(EmailConfigDiagnosticValues.Services.Api);

        await using var provider = services.BuildServiceProvider();
        var runtimeConfig = provider.GetRequiredService<IEmailNotificationConfig>();
        var hosted = provider.GetServices<IHostedService>().OfType<EmailConfigDiagnosticsMonitor>().Single();

        // Malformed initial config must fail closed at runtime AND log Warning (never Configured/Information).
        await hosted.StartAsync(CancellationToken.None);
        runtimeConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
        runtimeConfig.IsConfigured.Should().BeFalse();
        runtimeConfig.CanDeliver.Should().BeFalse();
        runtimeConfig.AvailabilityReason.Should().Be("smtp_invalid_configuration");
        logger.Entries.Should().ContainSingle();
        logger.Entries[0].Level.Should().Be(LogLevel.Warning);
        logger.Entries[0].Message.Should().Contain("InvalidConfiguration")
            .And.Contain("Notifications:Email:Enabled")
            .And.NotContain("Configured")
            .And.NotContain("fals");

        // Reload to valid config restores normal delivery.
        root["Notifications:Email:Enabled"] = "true";
        root.Reload();
        runtimeConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.Configured);
        runtimeConfig.IsConfigured.Should().BeTrue();
        runtimeConfig.CanDeliver.Should().BeTrue();
        runtimeConfig.AvailabilityReason.Should().BeNull();
        logger.Entries[^1].Level.Should().Be(LogLevel.Information);
        logger.Entries[^1].Message.Should().Contain("Configured");

        // Reload valid -> malformed numeric disables delivery again without leaking raw value.
        root["Notifications:Email:EmailWorkerBatchSize"] = "abc";
        root.Reload();
        runtimeConfig.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
        runtimeConfig.IsConfigured.Should().BeFalse();
        runtimeConfig.CanDeliver.Should().BeFalse();
        logger.Entries[^1].Level.Should().Be(LogLevel.Warning);
        logger.Entries[^1].Message.Should().Contain("Notifications:Email:EmailWorkerBatchSize")
            .And.NotContain("abc");

        await hosted.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("Notifications:Email:Enabled", "fals")]
    [InlineData("Notifications:Email:RequireVerifiedEmail", "tru")]
    [InlineData("Notifications:Email:EmailWorkerBatchSize", "abc")]
    public void StartupValidator_ProductionMalformedEmailOptions_ThrowsSanitizedErrorWithSafeKey(string key, string badValue)
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
            [key] = badValue,
        });

        var act = () => EmailNotificationStartupValidator.ValidateForStartup(config, Env(Environments.Production));
        var ex = act.Should().Throw<InvalidOperationException>().Which;
        ex.Message.Should().Contain(key);
        ex.Message.Should().NotContain(badValue);
    }

    [Fact]
    public void StartupValidator_ProductionValidEmailOptions_Passes()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:RequireVerifiedEmail"] = "true",
            ["Notifications:Email:EmailWorkerBatchSize"] = "25",
            ["Notifications:Email:Smtp:Host"] = "smtp.provider.test",
            ["Notifications:Email:Smtp:Port"] = "587",
            ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
        });

        var act = () => EmailNotificationStartupValidator.ValidateForStartup(config, Env(Environments.Production));
        act.Should().NotThrow();
    }

    private static (string CertBase64, string CertPassword) CreateEphemeralDpCert()
    {
        var password = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=EpisodeAlertUnitTestDp",
            rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return (Convert.ToBase64String(cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, password)), password);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public List<string> Messages => Entries.Select(e => e.Message).ToList();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubEmailConfig : IEmailNotificationConfig
    {
        public bool Enabled => true;
        public SmtpConfigurationStatus ConfigurationStatus => SmtpConfigurationStatus.Configured;
        public bool IsConfigured => true;
        public bool CanDeliver => true;
        public string? AvailabilityReason => null;
        public bool RequireVerifiedEmail => true;
        public TimeSpan MaxUnavailableDeferralWindow => TimeSpan.FromHours(24);
        public int MaxConsecutivePermanentFailures => 3;
        public TimeSpan ConfigFailureCooldown => TimeSpan.FromMinutes(5);
    }

    private sealed class StubEmailRuntimeOptions : IEmailNotificationRuntimeOptions
    {
        public int TransientCircuitBreakerThreshold => 5;
        public TimeSpan SmtpOperationTimeout => TimeSpan.FromSeconds(5);
        public TimeSpan PerMessageTimeout => TimeSpan.FromSeconds(10);
        public TimeSpan HalfOpenProbeLeaseDuration => TimeSpan.FromSeconds(60);
        public TimeSpan EmailWorkerPollInterval => TimeSpan.FromSeconds(5);
        public TimeSpan EmailWorkerAdmissionBudget => TimeSpan.FromSeconds(15);
        public int EmailWorkerBatchSize => 20;
        public TimeSpan EmailVerificationTokenLifetime => TimeSpan.FromHours(24);
        public TimeSpan UnsubscribeTokenLifetime => TimeSpan.FromDays(30);
    }

    private sealed class StubBreaker : ISmtpCircuitBreaker
    {
        private static readonly SmtpCircuitBreakerSnapshot Closed = new(
            SmtpCircuitBreakerStateKind.Closed, 0, null, null, null, null, null, 0, 0, 0, DateTimeOffset.UnixEpoch);

        private static readonly SmtpBreakerMutationResult Applied = new(
            Applied: true,
            TransitionedToOpen: false,
            TransitionedToClosed: false,
            Closed);

        public Task<SmtpCircuitBreakerSnapshot> GetLiveStateAsync(CancellationToken ct) => Task.FromResult(Closed);
        public Task<SmtpCircuitBreakerSnapshot> GetCachedStateAsync(CancellationToken ct) => Task.FromResult(Closed);
        public Task<SmtpProbeLease?> TryAcquireHalfOpenProbeAsync(string owner, long expectedResetEpoch, long expectedStateGeneration, CancellationToken ct) =>
            Task.FromResult<SmtpProbeLease?>(null);
        public Task<SmtpBreakerMutationResult> RecordClosedSuccessAsync(SmtpClosedAdmission admission, CancellationToken ct) => Task.FromResult(Applied);
        public Task<SmtpBreakerMutationResult> RecordClosedTransientFailureAsync(SmtpClosedAdmission admission, string failureCategory, CancellationToken ct) => Task.FromResult(Applied);
        public Task<SmtpBreakerMutationResult> RecordClosedOperationalFailureAsync(SmtpClosedAdmission admission, string failureCategory, CancellationToken ct) => Task.FromResult(Applied);
        public Task<SmtpBreakerMutationResult> RecordProbeSuccessAsync(SmtpProbeLease lease, CancellationToken ct) => Task.FromResult(Applied);
        public Task<SmtpBreakerMutationResult> RecordProbeFailureAsync(SmtpProbeLease lease, string failureCategory, bool isOperational, CancellationToken ct) => Task.FromResult(Applied);
        public Task<SmtpBreakerMutationResult> ReleaseHalfOpenProbeAsync(SmtpProbeLease lease, CancellationToken ct) => Task.FromResult(Applied);
        public Task<SmtpCircuitBreakerSnapshot> ResetAsync(string reason, CancellationToken ct) => Task.FromResult(Closed);
    }

    private sealed class StubTransport : INotificationEmailTransport
    {
        public Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct) => Task.FromResult(SmtpSendResult.Ok);
    }

    private sealed class StubPublicUrlProvider : IAppPublicUrlProvider
    {
        public Uri GetPublicBaseUrl() => new("https://app.episodealert.app");
    }

    private sealed class StubUnsubscribeTokens : IEmailUnsubscribeTokenService
    {
        public string CreateToken(Guid userId, DateTimeOffset issuedAtUtc) => "tok";
        public bool TryValidateToken(string? token, out UnsubscribeTokenPayload? payload)
        {
            payload = null;
            return false;
        }
    }

    private sealed class StubOutboxStore(FakeTimeProvider clock, Func<StoreMode> getMode, CancellationTokenSource cancelCts) : IEmailOutboxStore
    {
        public Task<bool> HasDueEmailOutboxAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<IReadOnlyList<ClaimedEmailOutboxItem>> ClaimEmailBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct)
        {
            switch (getMode())
            {
                case StoreMode.Ok:
                    clock.Advance(TimeSpan.FromMilliseconds(125));
                    return Task.FromResult<IReadOnlyList<ClaimedEmailOutboxItem>>([]);
                case StoreMode.ThrowError:
                    clock.Advance(TimeSpan.FromMilliseconds(250));
                    throw new InvalidOperationException("simulated db outage");
                case StoreMode.ThrowCancelled:
                    clock.Advance(TimeSpan.FromMilliseconds(50));
                    cancelCts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult<IReadOnlyList<ClaimedEmailOutboxItem>>([]);
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        public Task DeferClaimedEmailAsync(Guid id, DateTimeOffset expectedLeaseExpiry, DateTimeOffset nextAttemptAt, string reason, CancellationToken ct) => Task.CompletedTask;

        public Task ReleaseClaimedEmailAsync(IReadOnlyList<Guid> ids, DateTimeOffset maxExpectedLeaseExpiry, CancellationToken ct) => Task.CompletedTask;

        public Task<int> ExpireStalePendingEmailOutboxAsync(TimeSpan maxUnavailableDeferralWindow, int batchSize, CancellationToken ct) => Task.FromResult(0);
    }
}
