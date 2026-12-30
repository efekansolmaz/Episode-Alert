using System.Text;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Tests.Helpers;
using FluentAssertions;
using MailKit.Security;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.UnitTests;

public sealed class EmailSmtpTlsAndWireTransportTests : IDisposable
{
    private readonly EphemeralTlsPki _pki = new();

    public void Dispose() => _pki.Dispose();

    // -----------------------------------------------------------------------
    // TLS success cases (strict custom-CA validation; zero disk certs)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StartTls_ValidTrustedEphemeralCa_AuthenticatesAndSendsEncrypted()
    {
        const string secretPassword = "STARTTLS_SECRET_PASSWORD_91";
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = true,
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: logger,
            user: "smtp-user",
            password: secretPassword,
            isProduction: true);

        var result = await transport.SendAsync(
            CreateRequest("recipient@episodealert.test", "ea-starttls@episodealert.local"),
            CancellationToken.None);

        result.Accepted.Should().BeTrue();
        result.FailureKind.Should().Be(SmtpFailureKind.None);
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.WasTlsNegotiated.Should().BeTrue();
        session.WasImplicitTls.Should().BeFalse();
        session.AuthAttempted.Should().BeTrue();
        session.AuthSucceeded.Should().BeTrue();
        session.AuthWasEncrypted.Should().BeTrue();
        session.MailFromReceived.Should().BeTrue();
        session.DataTerminated.Should().BeTrue();
        session.RawMessage.Should().Contain("Message-Id: <ea-starttls@episodealert.local>");
        logger.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task SslOnConnect_ValidTrustedEphemeralCa_AuthenticatesAndSendsEncrypted()
    {
        const string secretPassword = "SSL_ON_CONNECT_SECRET_42";
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            ImplicitTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = true,
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "SslOnConnect",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: logger,
            user: "smtp-user",
            password: secretPassword,
            isProduction: true);

        var result = await transport.SendAsync(
            CreateRequest("recipient@episodealert.test", "ea-implicit@episodealert.local"),
            CancellationToken.None);

        result.Accepted.Should().BeTrue();
        result.FailureKind.Should().Be(SmtpFailureKind.None);
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.WasTlsNegotiated.Should().BeTrue();
        session.WasImplicitTls.Should().BeTrue();
        session.AuthAttempted.Should().BeTrue();
        session.AuthSucceeded.Should().BeTrue();
        session.AuthWasEncrypted.Should().BeTrue();
        session.MailFromReceived.Should().BeTrue();
        session.DataTerminated.Should().BeTrue();
        session.RawMessage.Should().Contain("Message-Id: <ea-implicit@episodealert.local>");
        logger.Messages.Should().BeEmpty();
    }

    // -----------------------------------------------------------------------
    // STARTTLS missing / rejected failure cases (no plaintext fallback!)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StartTls_ServerDoesNotAdvertiseStartTls_FailsClosedWithoutPlaintextAuthOrMailFrom()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = false,
            AdvertiseAuth = true,
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: new MailKitSmtpClientFactory(),
            logger: logger,
            user: "smtp-user",
            password: "never-send-in-plaintext",
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
        result.SafeErrorCode.Should().Be("smtp_tls_not_supported");
        result.IsOperationalFailure.Should().BeTrue();

        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.WasTlsNegotiated.Should().BeFalse();
        session.AuthAttempted.Should().BeFalse();
        session.MailFromReceived.Should().BeFalse();
        logger.Messages.Should().AllSatisfy(m => m.Should().NotContain("never-send-in-plaintext"));
    }

    [Theory]
    [InlineData("454 4.7.0 TLS not available due to temporary reason", SmtpFailureKind.TransientSmtpFailure, "smtp_transient_454")]
    [InlineData("530 5.7.0 Must issue a STARTTLS command first", SmtpFailureKind.OperationalTlsFailure, "smtp_530_tls_required")]
    public async Task StartTls_ServerRejectsStartTlsCommand_FailsClosedWithoutPlaintextAuthOrMailFrom(
        string startTlsReply,
        SmtpFailureKind expectedKind,
        string expectedCode)
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            RejectStartTlsCommand = true,
            StartTlsReply = startTlsReply,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = true,
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: logger,
            user: "smtp-user",
            password: "never-send-in-plaintext",
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(expectedKind);
        result.SafeErrorCode.Should().Be(expectedCode);

        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.WasTlsNegotiated.Should().BeFalse();
        session.AuthAttempted.Should().BeFalse();
        session.MailFromReceived.Should().BeFalse();
        logger.Messages.Should().AllSatisfy(m => m.Should().NotContain("never-send-in-plaintext"));
    }

    // -----------------------------------------------------------------------
    // Certificate validation failures (untrusted, hostname mismatch, expired)
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("StartTls", false)]
    [InlineData("SslOnConnect", true)]
    public async Task UntrustedCertificate_RejectedByProductionFactoryAndCustomCaFactory(string mode, bool implicitTls)
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            ImplicitTls = implicitTls,
            AdvertiseStartTls = !implicitTls,
            ServerCertificate = _pki.UntrustedServerCert,
        });

        foreach (var factory in new IMailKitSmtpClientFactory[] { new MailKitSmtpClientFactory(), _pki.CreateTrustedClientFactory() })
        {
            var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
            var transport = CreateTransport(
                server.Port,
                securityMode: mode,
                clientFactory: factory,
                logger: logger,
                user: "smtp-user",
                password: "secret-password",
                isProduction: true);

            var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

            result.Accepted.Should().BeFalse();
            result.FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
            result.SafeErrorCode.Should().Be("smtp_tls_failed");
            logger.Messages.Should().AllSatisfy(m => m.Should().NotContain("secret-password"));
        }

        var sessions = await server.WaitForSessionsAsync(2);
        sessions.Should().HaveCount(2);
        sessions.Should().AllSatisfy(s =>
        {
            s.AuthAttempted.Should().BeFalse();
            s.MailFromReceived.Should().BeFalse();
            s.DataTerminated.Should().BeFalse();
            s.CommandsReceived.Should().NotContain(c =>
                c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("DATA", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task HostnameMismatchCertificate_RejectedByCustomCaAndProductionFactories()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.HostnameMismatchServerCert,
        });

        foreach (var factory in new IMailKitSmtpClientFactory[] { _pki.CreateTrustedClientFactory(), new MailKitSmtpClientFactory() })
        {
            var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
            var transport = CreateTransport(
                server.Port,
                securityMode: "StartTls",
                clientFactory: factory,
                logger: logger,
                user: "smtp-user",
                password: "secret-password",
                isProduction: true);

            var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

            result.Accepted.Should().BeFalse();
            result.FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
            result.SafeErrorCode.Should().Be("smtp_tls_failed");
        }

        var sessions = await server.WaitForSessionsAsync(2);
        sessions.Should().HaveCount(2);
        sessions.Should().AllSatisfy(s =>
        {
            s.AuthAttempted.Should().BeFalse();
            s.MailFromReceived.Should().BeFalse();
            s.DataTerminated.Should().BeFalse();
            s.CommandsReceived.Should().NotContain(c =>
                c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("DATA", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task ExpiredCertificate_RejectedByCustomCaAndProductionFactories()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            ImplicitTls = true,
            ServerCertificate = _pki.ExpiredServerCert,
        });

        foreach (var factory in new IMailKitSmtpClientFactory[] { _pki.CreateTrustedClientFactory(), new MailKitSmtpClientFactory() })
        {
            var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
            var transport = CreateTransport(
                server.Port,
                securityMode: "SslOnConnect",
                clientFactory: factory,
                logger: logger,
                user: "smtp-user",
                password: "secret-password",
                isProduction: true);

            var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

            result.Accepted.Should().BeFalse();
            result.FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
            result.SafeErrorCode.Should().Be("smtp_tls_failed");
        }

        var sessions = await server.WaitForSessionsAsync(2);
        sessions.Should().HaveCount(2);
        sessions.Should().AllSatisfy(s =>
        {
            s.AuthAttempted.Should().BeFalse();
            s.MailFromReceived.Should().BeFalse();
            s.DataTerminated.Should().BeFalse();
            s.CommandsReceived.Should().NotContain(c =>
                c.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("DATA", StringComparison.OrdinalIgnoreCase));
        });
    }

    // -----------------------------------------------------------------------
    // Protocol & failure behavior over real MailKit
    // -----------------------------------------------------------------------

    [Fact]
    public async Task AuthFailureOverStartTls_ClassifiesOperationalAuthFailure_AndRedactsSecret()
    {
        const string secretPassword = "SUPER_SECRET_TLS_AUTH_PASSWORD";
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = true,
            AuthFails = true,
            AuthReply = $"535 5.7.8 Authentication credentials invalid {secretPassword}",
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: logger,
            user: "smtp-user",
            password: secretPassword,
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.OperationalAuthFailure);
        result.SafeErrorCode.Should().NotContain(secretPassword);
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.AuthWasEncrypted.Should().BeTrue();
        session.MailFromReceived.Should().BeFalse();
        logger.Messages.Should().AllSatisfy(m => m.Should().NotContain(secretPassword).And.NotContain("smtp-user"));
    }

    [Fact]
    public async Task AuthFailsDefault_WithoutExplicitAuthReply_FailsAuthentication()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = true,
            AuthFails = true,
        });

        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
            user: "smtp-user",
            password: "wrong-password",
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.OperationalAuthFailure);
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.AuthAttempted.Should().BeTrue();
        session.AuthSucceeded.Should().BeFalse();
        session.AuthWasEncrypted.Should().BeTrue();
        session.MailFromReceived.Should().BeFalse();
    }

    [Theory]
    [InlineData("550 5.7.1 Sender address rejected: policy", "250 2.1.5 OK")]
    [InlineData("250 2.1.0 OK", "550 5.7.1 Relaying denied")]
    public async Task SenderOrRelayRejection_ClassifiesOperationalPolicyFailure_NotRecipientBounce(string mailFromReply, string rcptToReply)
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            MailFromReply = mailFromReply,
            RcptToReply = rcptToReply,
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: logger,
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.OperationalSenderOrRelayPolicyFailure);
        result.FailureKind.Should().NotBe(SmtpFailureKind.RecipientPermanentFailure);
    }

    [Fact]
    public async Task PermanentRecipientRejection_ClassifiesRecipientPermanentFailure_AndRedactsRecipient()
    {
        const string victim = "victim-secret@episodealert.test";
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            RcptToReply = $"550 5.1.1 User {victim} does not exist",
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: logger,
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest(victim), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.RecipientPermanentFailure);
        result.SafeErrorCode.Should().Contain("550_5_1_1");
        result.SafeErrorCode.Should().NotContain(victim);
        logger.Messages.Should().AllSatisfy(m => m.Should().NotContain(victim));
    }

    [Fact]
    public async Task ConnectionRefused_ClassifiesTransientNetworkFailure()
    {
        var closedPort = LoopbackFakeSmtpServer.GetClosedLoopbackPort();
        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            closedPort,
            securityMode: "StartTls",
            clientFactory: new MailKitSmtpClientFactory(),
            logger: logger,
            isProduction: true,
            perMessageTimeout: TimeSpan.FromSeconds(5));

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.TransientNetworkFailure);
        result.SafeErrorCode.Should().Be("smtp_network_error");
    }

    [Fact]
    public async Task MalformedSmtpBanner_ClassifiesTransientProtocolError()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            Greeting = "GARBAGE NOT AN SMTP GREETING",
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(
            server.Port,
            securityMode: "None",
            clientFactory: new MailKitSmtpClientFactory(),
            logger: logger,
            isProduction: false);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.TransientSmtpFailure);
        result.SafeErrorCode.Should().Be("smtp_protocol_error");
    }

    [Fact]
    public async Task ServerStallBeforeGreeting_AndAfterDataTerminator_ClassifyTransientTimeout()
    {
        await using (var stallGreeting = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior { StallBeforeGreeting = true }))
        {
            var transport = CreateTransport(
                stallGreeting.Port,
                securityMode: "None",
                clientFactory: new MailKitSmtpClientFactory(),
                logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
                isProduction: false,
                perMessageTimeout: TimeSpan.FromMilliseconds(300));

            var res = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);
            res.Accepted.Should().BeFalse();
            res.FailureKind.Should().Be(SmtpFailureKind.TransientTimeout);
        }

        await using (var stallData = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior { StallAfterDataTerminator = true }))
        {
            var transport = CreateTransport(
                stallData.Port,
                securityMode: "None",
                clientFactory: new MailKitSmtpClientFactory(),
                logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
                isProduction: false,
                perMessageTimeout: TimeSpan.FromMilliseconds(300));

            var res = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);
            res.Accepted.Should().BeFalse();
            res.FailureKind.Should().Be(SmtpFailureKind.TransientTimeout);
        }
    }

    [Fact]
    public async Task DisconnectAfterDataTerminator_ReturnsTransientFailure_NeverAcceptedOrRecipientBounce()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            DisconnectAfterDataTerminator = true,
        });

        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.IsTransientFailure.Should().BeTrue();
        result.FailureKind.Should().NotBe(SmtpFailureKind.RecipientPermanentFailure);
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        sessions.Single().DataTerminated.Should().BeTrue();
    }

    [Fact]
    public async Task CallerCancellation_DuringConnectAndDuringData_RethrowsOperationCanceledException()
    {
        var connectEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            StallBeforeGreeting = true,
            ClientConnectedSignal = connectEntered,
        }))
        {
            var transport = CreateTransport(
                server.Port,
                securityMode: "None",
                clientFactory: new MailKitSmtpClientFactory(),
                logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
                isProduction: false,
                perMessageTimeout: TimeSpan.FromSeconds(10));

            using var cts = new CancellationTokenSource();
            var task = transport.SendAsync(CreateRequest("recipient@episodealert.test"), cts.Token);
            await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cts.CancelAsync();

            var act = async () => await task;
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        var dataEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            StallAfterDataTerminator = true,
            DataEnteredSignal = dataEntered,
        }))
        {
            var transport = CreateTransport(
                server.Port,
                securityMode: "None",
                clientFactory: new MailKitSmtpClientFactory(),
                logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
                isProduction: false,
                perMessageTimeout: TimeSpan.FromSeconds(10));

            using var cts = new CancellationTokenSource();
            var task = transport.SendAsync(CreateRequest("recipient@episodealert.test"), cts.Token);
            await dataEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cts.CancelAsync();

            var act = async () => await task;
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    // -----------------------------------------------------------------------
    // Security mode continuity (PR A rules + omitted default wire behavior)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task OmittedSecurityMode_ResolvesPort465ToSslOnConnect_AndPerformsStartTlsOnEphemeralNon465Port()
    {
        var port465Opts = new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 465,
            From = "Alerts <no-reply@episodealert.app>",
            EnableSsl = true,
            SecurityMode = null,
        };
        port465Opts.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.Configured);
        MailKitNotificationEmailTransport.ResolveSecureSocketOptions(port465Opts, isProduction: true)
            .Should().Be(SecureSocketOptions.SslOnConnect);

        // Production still rejects None and explicit Auto.
        new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 587,
            From = "Alerts <no-reply@episodealert.app>",
            SecurityMode = "None",
        }.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);

        new NotificationSmtpOptions
        {
            Host = "smtp.provider.test",
            Port = 587,
            From = "Alerts <no-reply@episodealert.app>",
            SecurityMode = "Auto",
        }.ValidateConfiguration(isProduction: true).Status.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);

        // Ephemeral non-465 port with omitted SecurityMode and EnableSsl=true executes real STARTTLS over loopback.
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
        });

        var transport = CreateTransport(
            server.Port,
            securityMode: null,
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
            isProduction: true,
            enableSsl: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);
        result.Accepted.Should().BeTrue();
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.WasTlsNegotiated.Should().BeTrue();
        session.WasImplicitTls.Should().BeFalse();
    }

    [Theory]
    [InlineData("arbitrary message")]
    [InlineData("Sunucu bu uzantiyi desteklemiyor.")]
    public void SmtpFailureClassifier_NotSupportedException_AtConnectWithStartTls_AlwaysMapsToTlsNotSupported(string message)
    {
        var result = SmtpFailureClassifier.ClassifyException(
            new NotSupportedException(message),
            callerCancelled: false,
            stage: SmtpOperationStage.Connect,
            secureSocketOptions: SecureSocketOptions.StartTls);

        result.FailureKind.Should().Be(SmtpFailureKind.OperationalTlsFailure);
        result.SafeErrorCode.Should().Be("smtp_tls_not_supported");
    }

    [Theory]
    [InlineData("Connect", SecureSocketOptions.SslOnConnect, "STARTTLS TLS SSL")]
    [InlineData("Authenticate", SecureSocketOptions.StartTls, "STARTTLS TLS SSL auth not supported")]
    [InlineData("Send", SecureSocketOptions.StartTls, "STARTTLS TLS SSL send not supported")]
    [InlineData("Unknown", SecureSocketOptions.StartTls, "The SMTP server does not support the STARTTLS extension.")]
    public void SmtpFailureClassifier_NotSupportedException_OutsideConnectStartTls_DoesNotMapToTlsNotSupported(
        string stageName,
        SecureSocketOptions secureSocketOptions,
        string message)
    {
        var stage = Enum.Parse<SmtpOperationStage>(stageName);
        var result = SmtpFailureClassifier.ClassifyException(
            new NotSupportedException(message),
            callerCancelled: false,
            stage: stage,
            secureSocketOptions: secureSocketOptions);

        result.FailureKind.Should().Be(SmtpFailureKind.TransientSmtpFailure);
        result.SafeErrorCode.Should().Be("smtp_unexpected_error");
    }

    [Fact]
    public async Task StartTls_ServerAdvertisesStartTlsButNotAuth_AuthenticateNotSupported_DoesNotClassifyAsTlsNotSupported()
    {
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = false,
        });

        var transport = CreateTransport(
            server.Port,
            securityMode: "StartTls",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
            user: "smtp-user",
            password: "never-sent-password",
            isProduction: true);

        var result = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().NotBe(SmtpFailureKind.OperationalTlsFailure);
        result.SafeErrorCode.Should().NotBe("smtp_tls_not_supported");

        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        var session = sessions.Single();
        session.WasTlsNegotiated.Should().BeTrue();
        session.AuthAttempted.Should().BeFalse();
        session.MailFromReceived.Should().BeFalse();
    }

    [Fact]
    public async Task WaitForSessionsAsync_WhenDisposedBeforeExpectedSession_ThrowsObjectDisposedException()
    {
        var server = LoopbackFakeSmtpServer.Start();
        var waitTask = server.WaitForSessionsAsync(expectedCount: 1, timeout: TimeSpan.FromSeconds(10));

        await server.DisposeAsync();

        var act = async () => await waitTask;
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task DisposeAsync_WhenServerTaskFaultsUnexpectedly_ThrowsAggregateException()
    {
        var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            ImplicitTls = true,
            ServerCertificate = null, // Triggers InvalidOperationException on the server task.
        });

        var transport = CreateTransport(
            server.Port,
            securityMode: "SslOnConnect",
            clientFactory: _pki.CreateTrustedClientFactory(),
            logger: new CapturingLogger<MailKitNotificationEmailTransport>(),
            isProduction: true);

        _ = await transport.SendAsync(CreateRequest("recipient@episodealert.test"), CancellationToken.None);
        var sessions = await server.WaitForSessionsAsync(1);
        sessions.Should().ContainSingle();
        sessions.Single().ServerExceptionType.Should().Be(nameof(InvalidOperationException));

        var act = async () => await server.DisposeAsync();
        (await act.Should().ThrowAsync<AggregateException>())
            .Which.InnerExceptions.Should().ContainSingle(ex => ex is InvalidOperationException);
    }

    private static MailKitNotificationEmailTransport CreateTransport(
        int port,
        string? securityMode,
        IMailKitSmtpClientFactory clientFactory,
        ILogger<MailKitNotificationEmailTransport> logger,
        string? user = null,
        string? password = null,
        bool isProduction = true,
        bool enableSsl = true,
        TimeSpan? perMessageTimeout = null)
    {
        var opts = new NotificationSmtpOptions
        {
            Host = "127.0.0.1",
            Port = port,
            From = "EpisodeAlert <no-reply@episodealert.app>",
            EnableSsl = enableSsl,
            SecurityMode = securityMode,
            UseAuthentication = user is not null,
            User = user,
            Password = password,
        };

        return new MailKitNotificationEmailTransport(
            new StaticOptionsMonitor<NotificationSmtpOptions>(opts),
            new StubRuntimeOptions(perMessageTimeout ?? TimeSpan.FromSeconds(5)),
            new StubHostEnvironment(isProduction ? Environments.Production : Environments.Development),
            clientFactory,
            TimeProvider.System,
            logger);
    }

    private static EmailMessageRequest CreateRequest(string to, string? messageId = null) =>
        new(to, "Test User", "Subject", "Hello text", "<p>Hello html</p>", messageId ?? $"ea-test-{Guid.NewGuid():N}@episodealert.local");

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubRuntimeOptions(TimeSpan perMessageTimeout) : IEmailNotificationRuntimeOptions
    {
        public int TransientCircuitBreakerThreshold => 5;
        public TimeSpan SmtpOperationTimeout => TimeSpan.FromSeconds(5);
        public TimeSpan PerMessageTimeout => perMessageTimeout;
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
