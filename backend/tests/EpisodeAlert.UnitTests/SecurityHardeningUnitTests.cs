using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Validation;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class SecurityHardeningUnitTests
{
    [Theory]
    [InlineData("")]
    [InlineData("too-short")]
    [InlineData("dev-only-jwt-signing-key-do-not-use-in-production-32chars+")]
    [InlineData("dev-compose-jwt-signing-key-please-replace-32-chars+")]
    [InlineData("e2e-deterministic-jwt-signing-key-32-chars-minimum!")]
    [InlineData("replace-with-random-secret-at-least-32-bytes")]
    [InlineData("replace-with-a-long-random-secret-of-at-least-32-chars")]
    [InlineData("replace-me-with-a-real-random-signing-key-32-bytes")]
    public void JwtOptions_ValidateForProduction_RejectsEmptyShortAndPlaceholderKeys(string key)
    {
        var opts = new JwtOptions { SigningKey = key };
        FluentActions.Invoking(() => opts.ValidateForProduction())
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void JwtOptions_ValidateForProduction_AcceptsStrongRandomKey()
    {
        var opts = new JwtOptions { SigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)) };
        FluentActions.Invoking(() => opts.ValidateForProduction()).Should().NotThrow();
    }

    [Fact]
    public void AddInfrastructure_InProduction_WithoutDataProtectionCert_FailsFast_AndSucceedsWithCert()
    {
        var env = new StubHostEnvironment(Environments.Production);
        var missingCertCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = "InMemory:dp-missing" })
            .Build();

        FluentActions.Invoking(() => new ServiceCollection().AddInfrastructure(missingCertCfg, env))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*DataProtection certificate*");

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=EpisodeAlertTestDP", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var certBase64 = Convert.ToBase64String(cert.Export(X509ContentType.Pfx));

        var validCfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:dp-valid",
                ["DataProtection:CertificateBase64"] = certBase64,
            })
            .Build();

        var services = new ServiceCollection();
        services.AddInfrastructure(validCfg, env);
        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan
            .Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    public void LocalDashboardAuth_WithConfiguredToken_FailsClosedOnLoopbackEvenInNonProduction()
    {
        var auth = new EpisodeAlert.Worker.LocalDashboardAuth(
            isProduction: false,
            allowPrivateNetworks: true,
            dashboardToken: "explicit-token-123");

        auth.IsAuthorized(IPAddress.Loopback, null, null).Should().BeFalse();
        auth.IsAuthorized(IPAddress.Parse("172.18.0.5"), "wrong", null).Should().BeFalse();
        auth.IsAuthorized(IPAddress.Parse("172.18.0.5"), "explicit-token-123", null).Should().BeTrue();
        auth.IsAuthorized(IPAddress.Loopback, null, "Bearer explicit-token-123").Should().BeTrue();
    }

    [Fact]
    public void EmailSender_ParseFromAddress_HandlesDisplayNamesBareAddressesAndInvalidStrings()
    {
        var withName = EmailSender.ParseFromAddress("EpisodeAlert <alerts@example.com>");
        withName.Address.Should().Be("alerts@example.com");
        withName.DisplayName.Should().Be("EpisodeAlert");

        var bare = EmailSender.ParseFromAddress("alerts@example.com");
        bare.Address.Should().Be("alerts@example.com");
        bare.DisplayName.Should().Be("EpisodeAlert");

        FluentActions.Invoking(() => EmailSender.ParseFromAddress("<broken-without-closing"))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => EmailSender.ParseFromAddress("   "))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task EmailSender_SendCoreAsync_ContainsTransportExceptions_AndPropagatesCallerCancellation()
    {
        var sender = new EmailSender(
            Options.Create(new SmtpOptions()),
            new StubHostEnvironment(Environments.Production),
            NullLogger<EmailSender>.Instance);

        await FluentActions.Awaiting(() => sender.SendCoreAsync(
                _ => Task.FromException(new SocketException((int)SocketError.TimedOut)),
                "Reset password",
                CancellationToken.None))
            .Should().NotThrowAsync("non-cancellation SMTP/socket failures must be contained cleanly");

        // Linked timeout cancellation when caller token is NOT cancelled must also be contained cleanly.
        await FluentActions.Awaiting(() => sender.SendCoreAsync(
                _ => Task.FromException(new OperationCanceledException("SMTP timeout")),
                "Reset password",
                CancellationToken.None))
            .Should().NotThrowAsync();

        // Caller cancellation must propagate.
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        await FluentActions.Awaiting(() => sender.SendCoreAsync(
                ct => Task.FromCanceled(ct),
                "Reset password",
                callerCts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void ChangePasswordRequestValidator_CapsCurrentPasswordLengthAt128()
    {
        var validator = new ChangePasswordRequestValidator();

        validator.Validate(new ChangePasswordRequest(new string('a', 128), "NewPass123")).IsValid.Should().BeTrue();
        var oversized = validator.Validate(new ChangePasswordRequest(new string('a', 129), "NewPass123"));
        oversized.IsValid.Should().BeFalse();
        oversized.Errors.Should().Contain(e => e.PropertyName == nameof(ChangePasswordRequest.CurrentPassword));
    }

    [Fact]
    public void ResetPasswordRequestValidator_CapsEmailLengthAt256()
    {
        var validator = new ResetPasswordRequestValidator();

        var validEmail = $"{new string('a', 244)}@example.com";
        validEmail.Length.Should().Be(256);
        validator.Validate(new ResetPasswordRequest(validEmail, "reset-token-123", "NewPass123")).IsValid.Should().BeTrue();

        var oversizedEmail = $"{new string('a', 245)}@example.com";
        oversizedEmail.Length.Should().Be(257);
        var oversized = validator.Validate(new ResetPasswordRequest(oversizedEmail, "reset-token-123", "NewPass123"));
        oversized.IsValid.Should().BeFalse();
        oversized.Errors.Should().Contain(e => e.PropertyName == nameof(ResetPasswordRequest.Email));
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
