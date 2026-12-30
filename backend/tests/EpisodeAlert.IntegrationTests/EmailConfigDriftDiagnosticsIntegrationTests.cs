using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Tests.Helpers;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EpisodeAlert.IntegrationTests;

public sealed partial class EmailConfigDriftDiagnosticsIntegrationTests
{
    private static readonly TimeSpan SubprocessTimeout = TimeSpan.FromSeconds(30);

    [GeneratedRegex("^v1:[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintRegex();

    [Fact]
    public async Task ApiHttpEmailConfig_IncludesSanitizedDiagnosticsFields_AndRedactsSecrets()
    {
        const string secretHost = "http-api-secret-smtp.internal";
        const string secretUser = "http-api-secret-user";
        const string secretPass = "http-api-secret-password";
        const string secretFrom = "alerts@episodealert.app";

        await using var factory = new WebApplicationFactory<AuthController>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = $"InMemory:email_diag_http_{Guid.NewGuid():N}",
                    ["Database:MigrateOnStartup"] = "false",
                    ["Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
                    ["Providers:Mode"] = "Fixtures",
                    ["App:PublicUrl"] = "https://app.episodealert.app/",
                    ["Notifications:Email:Enabled"] = "true",
                    ["Notifications:Email:Smtp:Host"] = secretHost,
                    ["Notifications:Email:Smtp:Port"] = "587",
                    ["Notifications:Email:Smtp:From"] = secretFrom,
                    ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                    ["Notifications:Email:Smtp:User"] = secretUser,
                    ["Notifications:Email:Smtp:Password"] = secretPass,
                };
                foreach (var (k, v) in settings)
                {
                    builder.UseSetting(k, v);
                }
            });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        using var client = factory.CreateClient();
        var regResp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("diag-user@example.com", "Password123!", "Diag User", "en", "UTC", "US"));
        regResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = await regResp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        var resp = await client.GetAsync("/api/notifications/email/config");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rawBody = await resp.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        root.GetProperty("enabled").GetBoolean().Should().BeTrue();
        root.GetProperty("configured").GetBoolean().Should().BeTrue();
        root.GetProperty("canDeliver").GetBoolean().Should().BeTrue();
        root.GetProperty("configFingerprint").GetString().Should().MatchRegex(FingerprintRegex());
        root.GetProperty("configSource").GetString().Should().Be("dedicated_email_smtp");
        root.GetProperty("effectiveSecurityMode").GetString().Should().Be("starttls");
        root.GetProperty("credentialMode").GetString().Should().Be("inline_password");
        root.GetProperty("invalidSettingKey").ValueKind.Should().Be(JsonValueKind.Null);

        rawBody.Should().NotContain(secretHost)
            .And.NotContain(secretUser)
            .And.NotContain(secretPass)
            .And.NotContain(secretFrom);
    }

    [Fact]
    public async Task ApiHttpEmailConfig_InvalidConfiguration_ReturnsSanitizedInvalidDiagnostics_AndRedactsSecrets()
    {
        const string secretHost = "http-invalid-secret-smtp.internal";
        const string secretUser = "http-invalid-secret-user";
        const string secretPass = "http-invalid-secret-password";
        const string secretFrom = "alerts@example.com";

        await using var factory = new WebApplicationFactory<AuthController>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = $"InMemory:email_diag_http_invalid_{Guid.NewGuid():N}",
                    ["Database:MigrateOnStartup"] = "false",
                    ["Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
                    ["Providers:Mode"] = "Fixtures",
                    ["App:PublicUrl"] = "https://app.episodealert.app/",
                    ["Notifications:Email:Enabled"] = "true",
                    ["Notifications:Email:Smtp:Host"] = secretHost,
                    ["Notifications:Email:Smtp:Port"] = "not-a-port",
                    ["Notifications:Email:Smtp:From"] = secretFrom,
                    ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                    ["Notifications:Email:Smtp:User"] = secretUser,
                    ["Notifications:Email:Smtp:Password"] = secretPass,
                };
                foreach (var (k, v) in settings)
                {
                    builder.UseSetting(k, v);
                }
            });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        using var client = factory.CreateClient();
        var regResp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("diag-invalid@example.com", "Password123!", "Diag Invalid", "en", "UTC", "US"));
        regResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = await regResp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        var resp = await client.GetAsync("/api/notifications/email/config");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rawBody = await resp.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        root.GetProperty("configured").GetBoolean().Should().BeFalse();
        root.GetProperty("configFingerprint").GetString().Should().MatchRegex(FingerprintRegex());
        root.GetProperty("configSource").GetString().Should().Be("dedicated_email_smtp");
        root.GetProperty("invalidSettingKey").GetString().Should().Be("Notifications:Email:Smtp:Port");

        rawBody.Should().NotContain(secretHost)
            .And.NotContain(secretUser)
            .And.NotContain(secretPass)
            .And.NotContain(secretFrom)
            .And.NotContain("not-a-port");
    }

    [Fact]
    public async Task WorkerEmailConfigCheck_ValidProductionConfig_ExitsZeroWithoutDbHangfireOrSmtp_AndMatchesApiCliFingerprint()
    {
        const string secretHost = "valid-worker-parity-smtp.internal";
        const string secretUser = "parity-secret-user";
        const string secretPass = "parity-secret-password";
        const string secretFrom = "EpisodeAlert <no-reply@episodealert.app>";
        var closedPort = LoopbackFakeSmtpServer.GetClosedLoopbackPort();
        var (certBase64, certPassword) = CreateEphemeralPfxCertificate();

        var workerDll = ResolveAssemblyPath("EpisodeAlert.Worker.dll");
        var apiDll = ResolveAssemblyPath("EpisodeAlert.API.dll");

        var sharedEnv = new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["App__PublicUrl"] = "https://app.episodealert.app/",
            ["Notifications__Email__Enabled"] = "true",
            ["Notifications__Email__RequireVerifiedEmail"] = "true",
            ["Notifications__Email__Smtp__Host"] = secretHost,
            ["Notifications__Email__Smtp__Port"] = closedPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Notifications__Email__Smtp__From"] = secretFrom,
            ["Notifications__Email__Smtp__SecurityMode"] = "StartTls",
            ["Notifications__Email__Smtp__User"] = secretUser,
            ["Notifications__Email__Smtp__Password"] = secretPass,
        };

        // Worker email-config-check MUST succeed with ConnectionStrings:Default unset and Hangfire enabled (proves neither initializes).
        var workerEnv = new Dictionary<string, string?>(sharedEnv)
        {
            ["Hangfire__Enabled"] = "true",
            ["ConnectionStrings__Default"] = "",
        };
        var workerResult = await RunDotnetAsync(workerDll, ["email-config-check"], workerEnv);

        workerResult.ExitCode.Should().Be(0, because: $"StdErr: {workerResult.StdErr}");
        workerResult.StdOut.Should().NotContain(secretHost)
            .And.NotContain(secretUser)
            .And.NotContain(secretPass)
            .And.NotContain("no-reply@episodealert.app")
            .And.NotContain("Hangfire");
        workerResult.StdErr.Should().NotContain(secretHost).And.NotContain(secretUser).And.NotContain(secretPass);

        var workerJson = ExtractJsonObject(workerResult.StdOut);
        using var workerDoc = JsonDocument.Parse(workerJson);
        var wr = workerDoc.RootElement;
        wr.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo([
            "service",
            "status",
            "configSource",
            "effectiveSecurityMode",
            "credentialMode",
            "configFingerprint",
            "invalidSettingKey",
        ]);
        wr.GetProperty("service").GetString().Should().Be("worker");
        wr.GetProperty("status").GetString().Should().Be("Configured");
        wr.GetProperty("configSource").GetString().Should().Be("dedicated_email_smtp");
        wr.GetProperty("effectiveSecurityMode").GetString().Should().Be("starttls");
        wr.GetProperty("credentialMode").GetString().Should().Be("inline_password");
        wr.GetProperty("invalidSettingKey").ValueKind.Should().Be(JsonValueKind.Null);
        var workerFingerprint = wr.GetProperty("configFingerprint").GetString();
        workerFingerprint.Should().MatchRegex(FingerprintRegex());

        // Compare against real API email-diagnostics CLI subprocess with identical effective settings.
        var apiEnv = new Dictionary<string, string?>(sharedEnv)
        {
            ["ConnectionStrings__Default"] = $"InMemory:cli_parity_{Guid.NewGuid():N}",
            ["DataProtection__CertificateBase64"] = certBase64,
            ["DataProtection__CertificatePassword"] = certPassword,
            ["Database__MigrateOnStartup"] = "false",
            ["Jwt__SigningKey"] = "",
        };
        var apiResult = await RunDotnetAsync(apiDll, ["email-diagnostics"], apiEnv);

        apiResult.ExitCode.Should().Be(0, because: $"StdErr: {apiResult.StdErr}");
        var apiJson = ExtractJsonObject(apiResult.StdOut);
        using var apiDoc = JsonDocument.Parse(apiJson);
        var ar = apiDoc.RootElement;
        ar.GetProperty("Service").GetString().Should().Be("api");
        ar.GetProperty("Status").GetString().Should().Be("Configured");
        ar.GetProperty("ConfigSource").GetString().Should().Be("dedicated_email_smtp");
        ar.GetProperty("EffectiveSecurityMode").GetString().Should().Be("starttls");
        ar.GetProperty("CredentialMode").GetString().Should().Be("inline_password");
        ar.GetProperty("ConfigFingerprint").GetString().Should().Be(workerFingerprint);
    }

    [Fact]
    public async Task WorkerEmailConfigCheck_InvalidProductionConfig_StillExitsZeroAndRedactsSecrets()
    {
        const string secretHost = "invalid-worker-secret-smtp.internal";
        const string secretUser = "invalid-worker-secret-user";
        const string secretPass = "invalid-worker-secret-pass";
        const string secretFrom = "no-reply@example.com";
        var workerDll = ResolveAssemblyPath("EpisodeAlert.Worker.dll");

        var result = await RunDotnetAsync(workerDll, ["email-config-check"], new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Default"] = "",
            ["Smtp__Host"] = secretHost,
            ["Smtp__Port"] = "587",
            ["Smtp__From"] = secretFrom,
            ["Smtp__SecurityMode"] = "None",
            ["Smtp__User"] = secretUser,
            ["Smtp__Password"] = secretPass,
        });

        result.ExitCode.Should().Be(0, because: $"email-config-check must exit 0 even for InvalidConfiguration. StdErr: {result.StdErr}");
        result.StdOut.Should().NotContain(secretHost)
            .And.NotContain(secretUser)
            .And.NotContain(secretPass)
            .And.NotContain(secretFrom);
        result.StdErr.Should().NotContain(secretHost)
            .And.NotContain(secretUser)
            .And.NotContain(secretPass);

        using var doc = JsonDocument.Parse(ExtractJsonObject(result.StdOut));
        var root = doc.RootElement;
        root.GetProperty("service").GetString().Should().Be("worker");
        root.GetProperty("status").GetString().Should().Be("InvalidConfiguration");
        root.GetProperty("invalidSettingKey").GetString().Should().Be("Smtp:From");
        root.GetProperty("configFingerprint").GetString().Should().MatchRegex(FingerprintRegex());
    }

    [Fact]
    public async Task WorkerEmailConfigCheck_ExtraArgument_ExitsWithCode2()
    {
        var workerDll = ResolveAssemblyPath("EpisodeAlert.Worker.dll");
        var result = await RunDotnetAsync(workerDll, ["email-config-check", "--unexpected"], new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
        });

        result.ExitCode.Should().Be(2);
        result.StdErr.Should().Contain("Usage: email-config-check");
    }

    [Fact]
    public async Task ApiHttpEmailConfig_MalformedEmailOption_FailsClosedAndMatchesSafeKey()
    {
        const string secretHost = "http-binding-error-smtp.internal";
        const string secretPass = "http-binding-error-password";
        const string badBool = "tru";

        await using var factory = new WebApplicationFactory<AuthController>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = $"InMemory:email_diag_http_binding_{Guid.NewGuid():N}",
                    ["Database:MigrateOnStartup"] = "false",
                    ["Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
                    ["Providers:Mode"] = "Fixtures",
                    ["App:PublicUrl"] = "https://app.episodealert.app/",
                    ["Notifications:Email:RequireVerifiedEmail"] = badBool,
                    ["Notifications:Email:Smtp:Host"] = secretHost,
                    ["Notifications:Email:Smtp:Port"] = "587",
                    ["Notifications:Email:Smtp:From"] = "Alerts <no-reply@episodealert.app>",
                    ["Notifications:Email:Smtp:SecurityMode"] = "StartTls",
                    ["Notifications:Email:Smtp:User"] = "svc-user",
                    ["Notifications:Email:Smtp:Password"] = secretPass,
                };
                foreach (var (k, v) in settings)
                {
                    builder.UseSetting(k, v);
                }
            });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        using var client = factory.CreateClient();
        var regResp = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest("diag-binding@example.com", "Password123!", "Diag Binding", "en", "UTC", "US"));
        regResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = await regResp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        var resp = await client.GetAsync("/api/notifications/email/config");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rawBody = await resp.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        root.GetProperty("configured").GetBoolean().Should().BeFalse();
        root.GetProperty("canDeliver").GetBoolean().Should().BeFalse();
        root.GetProperty("invalidSettingKey").GetString().Should().Be("Notifications:Email:RequireVerifiedEmail");
        root.GetProperty("configFingerprint").GetString().Should().MatchRegex(FingerprintRegex());

        rawBody.Should().NotContain(secretHost)
            .And.NotContain(secretPass)
            .And.NotContain("svc-user")
            .And.NotContain($"\"{badBool}\"");
    }

    [Fact]
    public async Task WorkerAndApiCli_MalformedEmailOption_FailClosedWithParity_AndWorkerExitsZero()
    {
        const string secretHost = "cli-binding-error-smtp.internal";
        const string secretPass = "cli-binding-error-password";
        const string badBool = "fals_sentinel_bad_bool";
        var (certBase64, certPassword) = CreateEphemeralPfxCertificate();
        var workerDll = ResolveAssemblyPath("EpisodeAlert.Worker.dll");
        var apiDll = ResolveAssemblyPath("EpisodeAlert.API.dll");

        var sharedEnv = new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["App__PublicUrl"] = "https://app.episodealert.app/",
            ["Notifications__Email__Enabled"] = badBool,
            ["Notifications__Email__Smtp__Host"] = secretHost,
            ["Notifications__Email__Smtp__Port"] = "587",
            ["Notifications__Email__Smtp__From"] = "Alerts <no-reply@episodealert.app>",
            ["Notifications__Email__Smtp__SecurityMode"] = "StartTls",
            ["Notifications__Email__Smtp__User"] = "svc-user",
            ["Notifications__Email__Smtp__Password"] = secretPass,
        };

        var workerResult = await RunDotnetAsync(workerDll, ["email-config-check"], new Dictionary<string, string?>(sharedEnv)
        {
            ["ConnectionStrings__Default"] = "",
            ["Hangfire__Enabled"] = "true",
        });

        workerResult.ExitCode.Should().Be(0, because: $"StdErr: {workerResult.StdErr}");
        workerResult.StdOut.Should().NotContain(badBool).And.NotContain(secretHost).And.NotContain(secretPass);
        workerResult.StdErr.Should().NotContain(badBool).And.NotContain(secretHost).And.NotContain(secretPass);

        using var workerDoc = JsonDocument.Parse(ExtractJsonObject(workerResult.StdOut));
        var wr = workerDoc.RootElement;
        wr.GetProperty("service").GetString().Should().Be("worker");
        wr.GetProperty("status").GetString().Should().Be("InvalidConfiguration");
        wr.GetProperty("invalidSettingKey").GetString().Should().Be("Notifications:Email:Enabled");
        var workerFingerprint = wr.GetProperty("configFingerprint").GetString();
        workerFingerprint.Should().MatchRegex(FingerprintRegex());

        var apiResult = await RunDotnetAsync(apiDll, ["email-diagnostics"], new Dictionary<string, string?>(sharedEnv)
        {
            ["ConnectionStrings__Default"] = $"InMemory:cli_binding_parity_{Guid.NewGuid():N}",
            ["DataProtection__CertificateBase64"] = certBase64,
            ["DataProtection__CertificatePassword"] = certPassword,
            ["Database__MigrateOnStartup"] = "false",
            ["Jwt__SigningKey"] = "",
        });

        apiResult.ExitCode.Should().Be(0, because: $"StdErr: {apiResult.StdErr}");
        apiResult.StdOut.Should().NotContain(badBool).And.NotContain(secretHost).And.NotContain(secretPass);
        using var apiDoc = JsonDocument.Parse(ExtractJsonObject(apiResult.StdOut));
        var ar = apiDoc.RootElement;
        ar.GetProperty("Status").GetString().Should().Be("InvalidConfiguration");
        ar.GetProperty("InvalidSettingKey").GetString().Should().Be("Notifications:Email:Enabled");
        ar.GetProperty("ConfigFingerprint").GetString().Should().Be(workerFingerprint);
    }

    [Fact]
    public async Task WorkerEmailConfigCheck_MalformedAppSettingsJson_ExitsNonZeroWithoutLeakingRawJson()
    {
        const string sentinelSecret = "MALFORMED_JSON_SENTINEL_SECRET_77";
        var tempDir = Directory.CreateTempSubdirectory("ea_prc2_badjson_");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir.FullName, "appsettings.json"),
                $"{{ \"Smtp\": {{ \"Password\": \"{sentinelSecret}\", BROKEN");

            var workerDll = ResolveAssemblyPath("EpisodeAlert.Worker.dll");
            var result = await RunDotnetAsync(
                workerDll,
                ["email-config-check"],
                new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["ASPNETCORE_CONTENTROOT"] = tempDir.FullName,
                },
                workingDirectory: tempDir.FullName);

            result.ExitCode.Should().Be(1);
            result.StdOut.Should().NotContain(sentinelSecret).And.NotContain("BROKEN");
            result.StdErr.Should().Contain("Failed to generate sanitized email configuration diagnostics.");
            result.StdErr.Should().NotContain(sentinelSecret).And.NotContain("BROKEN").And.NotContain("appsettings");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ScrubEmailEnvironment_RemovesAllSmtpAndNotificationsEmailKeys_CaseInsensitive_AndPreservesOthers()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SMTP__HOST"] = "leak.internal",
            ["smtp__custom_key"] = "leak",
            ["Notifications__Email__EmailWorkerBatchSize"] = "99",
            ["notifications__email__smtp__password"] = "secret",
            ["App__PublicUrl"] = "https://stale.example",
            ["ConnectionStrings__Default"] = "stale-cs",
            ["DOTNET_ROOT"] = @"C:\dotnet",
            ["PATH"] = @"C:\Windows",
        };

        ScrubEmailEnvironment(env);

        env.Keys.Should().BeEquivalentTo(["DOTNET_ROOT", "PATH"]);
    }

    private static string ResolveAssemblyPath(string assemblyFileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, assemblyFileName);
        File.Exists(path).Should().BeTrue($"{assemblyFileName} must be present in {AppContext.BaseDirectory}");
        return path;
    }

    private static (string CertBase64, string CertPassword) CreateEphemeralPfxCertificate()
    {
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=EpisodeAlertTestDpCert",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        return (Convert.ToBase64String(cert.Export(X509ContentType.Pfx, password)), password);
    }

    private static void ScrubEmailEnvironment(IDictionary<string, string?> environment)
    {
        var keysToRemove = environment.Keys
            .Where(k =>
                k.StartsWith("Smtp__", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("Notifications__Email__", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "App__PublicUrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "ConnectionStrings__Default", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var key in keysToRemove)
        {
            environment.Remove(key);
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunDotnetAsync(
        string assemblyPath,
        string[] args,
        Dictionary<string, string?> environment,
        string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo(ResolveDotnetHostPath())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }
        psi.ArgumentList.Add(assemblyPath);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        ScrubEmailEnvironment(psi.Environment);

        foreach (var (key, value) in environment)
        {
            psi.Environment[key] = value;
        }

        using var process = Process.Start(psi);
        process.Should().NotBeNull();
        var stdOutTask = process!.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = new CancellationTokenSource(SubprocessTimeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw new TimeoutException($"Subprocess {Path.GetFileName(assemblyPath)} did not exit within {SubprocessTimeout.TotalSeconds}s.");
        }

        return (process.ExitCode, await stdOutTask, await stdErrTask);
    }

    private static string ExtractJsonObject(string stdout)
    {
        var start = stdout.StartsWith('{')
            ? 0
            : stdout.IndexOf("\n{", StringComparison.Ordinal) is var idx && idx >= 0
                ? idx + 1
                : -1;
        start.Should().BeGreaterThanOrEqualTo(0, because: $"stdout should contain a JSON object payload. Actual stdout:\n{stdout}");
        return stdout[start..].Trim();
    }

    private static string ResolveDotnetHostPath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        return "dotnet";
    }
}
