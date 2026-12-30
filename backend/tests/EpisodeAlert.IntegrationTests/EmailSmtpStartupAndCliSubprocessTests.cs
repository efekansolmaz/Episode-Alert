using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FluentAssertions;

namespace EpisodeAlert.IntegrationTests;

public sealed class EmailSmtpStartupAndCliSubprocessTests
{
    private static readonly TimeSpan SubprocessTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task ApiSubprocess_InvalidEmailCliFlag_ExitsWithCode2BeforeProductionStartupValidation()
    {
        var apiDll = ResolveAssemblyPath("EpisodeAlert.API.dll");
        var result = await RunDotnetAsync(apiDll, ["email-requeue-failed", "--dryrun"], new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Jwt__SigningKey"] = "",
            ["Smtp__Host"] = "smtp.provider.test",
            ["Smtp__SecurityMode"] = "None",
        });

        result.ExitCode.Should().Be(2);
        result.StdErr.Should().Contain("--dryrun");
        result.StdErr.Should().Contain("Usage:");
        result.StdErr.Should().NotContain("Jwt");
        result.StdErr.Should().NotContain("SecurityMode");
    }

    [Fact]
    public async Task ApiSubprocess_EmailDiagnosticsCli_SucceedsInProductionEvenWhenSmtpMisconfigured()
    {
        const string secretPassword = "TOP_SECRET_DIAG_SMTP_PASSWORD";
        const string secretHost = "secret-diag-smtp.internal";
        var (certBase64, certPassword) = CreateEphemeralPfxCertificate();
        var apiDll = ResolveAssemblyPath("EpisodeAlert.API.dll");

        var result = await RunDotnetAsync(apiDll, ["email-diagnostics"], new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Default"] = $"InMemory:cli_diag_{Guid.NewGuid():N}",
            ["DataProtection__CertificateBase64"] = certBase64,
            ["DataProtection__CertificatePassword"] = certPassword,
            ["Database__MigrateOnStartup"] = "false",
            ["Jwt__SigningKey"] = "",
            ["Notifications__Email__RequireConfiguredInProduction"] = "true",
            ["Smtp__Host"] = secretHost,
            ["Smtp__Port"] = "587",
            ["Smtp__From"] = "no-reply@example.com",
            ["Smtp__SecurityMode"] = "None",
            ["Smtp__User"] = "secret-diag-user",
            ["Smtp__Password"] = secretPassword,
        });

        result.ExitCode.Should().Be(0, because: $"email-diagnostics must not be blocked by Production SMTP/JWT startup validation. StdErr: {result.StdErr}");
        result.StdOut.Should().NotContain(secretPassword);
        result.StdOut.Should().NotContain(secretHost);
        result.StdOut.Should().NotContain("secret-diag-user");
        result.StdErr.Should().NotContain(secretPassword);
        result.StdErr.Should().NotContain(secretHost);

        var jsonPayload = ExtractJsonObject(result.StdOut);
        using var doc = JsonDocument.Parse(jsonPayload);
        doc.RootElement.GetProperty("IsConfigured").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("AvailabilityReason").GetString().Should().Be("smtp_invalid_configuration");
    }

    [Fact]
    public async Task ApiSubprocess_NormalStartup_FailsFastInProductionWhenSmtpMisconfigured()
    {
        const string secretPassword = "TOP_SECRET_API_SMTP_PASSWORD";
        const string secretUser = "secret-api-smtp-user";
        const string secretHost = "secret-api-smtp.internal";
        var (certBase64, certPassword) = CreateEphemeralPfxCertificate();
        var apiDll = ResolveAssemblyPath("EpisodeAlert.API.dll");

        var result = await RunDotnetAsync(apiDll, [], new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Default"] = $"InMemory:api_failfast_{Guid.NewGuid():N}",
            ["DataProtection__CertificateBase64"] = certBase64,
            ["DataProtection__CertificatePassword"] = certPassword,
            ["Database__MigrateOnStartup"] = "false",
            ["Jwt__SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
            ["Smtp__Host"] = secretHost,
            ["Smtp__Port"] = "587",
            ["Smtp__From"] = "Alerts <no-reply@episodealert.app>",
            ["Smtp__SecurityMode"] = "Auto",
            ["Smtp__User"] = secretUser,
            ["Smtp__Password"] = secretPassword,
        });

        result.ExitCode.Should().NotBe(0);
        var combined = result.StdOut + "\n" + result.StdErr;
        combined.Should().Contain("Notification email SMTP configuration is invalid in Production");
        combined.Should().Contain("Smtp:SecurityMode");
        combined.Should().NotContain(secretPassword);
        combined.Should().NotContain(secretUser);
        combined.Should().NotContain(secretHost);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("email-diagnostics")]
    public async Task WorkerSubprocess_ProductionMisconfiguredSmtp_FailsFastEvenWithApiCliArgs(string? cliArg)
    {
        var args = cliArg is null ? Array.Empty<string>() : [cliArg];
        const string secretPassword = "TOP_SECRET_WORKER_SMTP_PASSWORD";
        const string secretUser = "secret-worker-smtp-user";
        const string secretHost = "secret-worker-smtp.internal";
        var (certBase64, certPassword) = CreateEphemeralPfxCertificate();
        var workerDll = ResolveAssemblyPath("EpisodeAlert.Worker.dll");

        var result = await RunDotnetAsync(workerDll, args, new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__Default"] = $"InMemory:worker_failfast_{Guid.NewGuid():N}",
            ["DataProtection__CertificateBase64"] = certBase64,
            ["DataProtection__CertificatePassword"] = certPassword,
            ["Hangfire__Enabled"] = "false",
            ["Smtp__Host"] = secretHost,
            ["Smtp__Port"] = "587",
            ["Smtp__From"] = "Alerts <no-reply@episodealert.app>",
            ["Smtp__SecurityMode"] = "None",
            ["Smtp__User"] = secretUser,
            ["Smtp__Password"] = secretPassword,
        });

        result.ExitCode.Should().NotBe(0);
        var combined = result.StdOut + "\n" + result.StdErr;
        combined.Should().Contain("Notification email SMTP configuration is invalid in Production");
        combined.Should().Contain("Smtp:SecurityMode");
        combined.Should().NotContain(secretPassword);
        combined.Should().NotContain(secretUser);
        combined.Should().NotContain(secretHost);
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
        var pfxBytes = cert.Export(X509ContentType.Pfx, password);
        return (Convert.ToBase64String(pfxBytes), password);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunDotnetAsync(
        string assemblyPath,
        string[] args,
        Dictionary<string, string?> environment)
    {
        var dotnetExecutable = ResolveDotnetHostPath();
        var psi = new ProcessStartInfo(dotnetExecutable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(assemblyPath);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Prevent developer host env vars from leaking into subprocess assertions.
        psi.Environment.Remove("Smtp__Host");
        psi.Environment.Remove("Smtp__Port");
        psi.Environment.Remove("Smtp__User");
        psi.Environment.Remove("Smtp__Password");
        psi.Environment.Remove("Smtp__PasswordFile");
        psi.Environment.Remove("Smtp__From");
        psi.Environment.Remove("Smtp__EnableSsl");
        psi.Environment.Remove("Smtp__UseAuthentication");
        psi.Environment.Remove("Smtp__SecurityMode");
        psi.Environment.Remove("Notifications__Email__Enabled");
        psi.Environment.Remove("Notifications__Email__RequireConfiguredInProduction");
        psi.Environment.Remove("Notifications__Email__Smtp__Host");
        psi.Environment.Remove("Notifications__Email__Smtp__Port");
        psi.Environment.Remove("Notifications__Email__Smtp__User");
        psi.Environment.Remove("Notifications__Email__Smtp__Password");
        psi.Environment.Remove("Notifications__Email__Smtp__PasswordFile");
        psi.Environment.Remove("Notifications__Email__Smtp__From");
        psi.Environment.Remove("Notifications__Email__Smtp__EnableSsl");
        psi.Environment.Remove("Notifications__Email__Smtp__UseAuthentication");
        psi.Environment.Remove("Notifications__Email__Smtp__SecurityMode");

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
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var fileName = Path.GetFileNameWithoutExtension(processPath);
            if (string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }
        }

        return "dotnet";
    }
}
