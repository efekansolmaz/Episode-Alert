using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Tests.Helpers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

/// <summary>
/// Full-stack PostgreSQL 17 integration tests exercising the REAL production path:
/// EmailNotificationApiService -> notification_outbox -> OutboxStore claim/lease
/// -> EmailOutboxDispatcher -> MailKitNotificationEmailTransport -> LoopbackFakeSmtpServer
/// -> terminal history / preferences / circuit breaker state.
/// </summary>
public sealed class EmailDeliveryFakeSmtpE2ETests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly EphemeralTlsPki _pki = new();

    public void Dispose() => _pki.Dispose();

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for PR C1 E2E email delivery tests.");
    }

    [Theory]
    [InlineData("StartTls", false)]
    [InlineData("SslOnConnect", true)]
    public async Task EndToEndDelivery_OverTls_PersistsSingleDeliveredHistoryAndUpdatesRecipientHealth(string securityMode, bool implicitTls)
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            ImplicitTls = implicitTls,
            AdvertiseStartTls = !implicitTls,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            AdvertiseAuth = true,
        });

        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            var userId = await SeedVerifiedUserAsync(isolatedCs, "e2e-ok@episodealert.test");

            await using var provider = BuildE2EProvider(
                isolatedCs,
                clock,
                userId,
                server.Port,
                securityMode,
                _pki.CreateTrustedClientFactory());

            Guid outboxId;
            await using (var scope = provider.CreateAsyncScope())
            {
                var apiService = scope.ServiceProvider.GetRequiredService<EmailNotificationApiService>();
                await apiService.SendTestEmailAsync(CancellationToken.None);

                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var outbox = await db.NotificationOutbox.SingleAsync(o => o.UserId == userId && o.Channel == NotificationChannel.Email);
                outbox.Status.Should().Be(OutboxStatus.Pending);
                outboxId = outbox.Id;

                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            var sessions = await server.WaitForSessionsAsync(1);
            sessions.Should().ContainSingle();
            var session = sessions.Single();
            session.WasTlsNegotiated.Should().BeTrue();
            session.AuthWasEncrypted.Should().BeTrue();
            session.DataTerminated.Should().BeTrue();
            session.RawMessage.Should().Contain($"Message-Id: <ea-{outboxId:N}@episodealert.local>");
            session.RawMessage.Should().Contain("Auto-Submitted: auto-generated");
            session.RawMessage.Should().Contain("List-Unsubscribe:");
            session.RawMessage.Should().Contain("List-Unsubscribe-Post: List-Unsubscribe=One-Click");

            await using (var db = CreateDbContext(isolatedCs))
            {
                var outbox = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                outbox.Status.Should().Be(OutboxStatus.Processed);
                outbox.LastError.Should().BeNull();

                var history = await db.NotificationHistory.Where(h => h.OutboxId == outboxId).ToListAsync();
                history.Should().ContainSingle();
                history[0].DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
                history[0].Error.Should().BeNull();

                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.EmailLastDeliveredAt.Should().Be(BaseNow);
                prefs.EmailLastAcceptedMessageCreatedAt.Should().Be(BaseNow);
                prefs.EmailFailureCount.Should().Be(0);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task TransientSmtp421_SchedulesRetryWithBackoff_AndEventuallyDeliversExactlyOnceToHistory()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        await using var server = LoopbackFakeSmtpServer.Start(scriptedSessions:
        [
            new FakeSmtpSessionBehavior
            {
                AdvertiseStartTls = true,
                ServerCertificate = _pki.ValidLoopbackServerCert,
                MailFromReply = "421 4.7.0 Service temporarily unavailable",
            },
            new FakeSmtpSessionBehavior
            {
                AdvertiseStartTls = true,
                ServerCertificate = _pki.ValidLoopbackServerCert,
            },
        ]);

        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            var userId = await SeedVerifiedUserAsync(isolatedCs, "e2e-retry@episodealert.test");

            await using var provider = BuildE2EProvider(
                isolatedCs,
                clock,
                userId,
                server.Port,
                "StartTls",
                _pki.CreateTrustedClientFactory());

            Guid outboxId;
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailNotificationApiService>().SendTestEmailAsync(CancellationToken.None);
                outboxId = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                    .NotificationOutbox.Where(o => o.UserId == userId && o.Channel == NotificationChannel.Email)
                    .Select(o => o.Id)
                    .SingleAsync();

                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var afterFirst = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                afterFirst.Status.Should().Be(OutboxStatus.Pending);
                afterFirst.RetryCount.Should().Be(1);
                afterFirst.NextAttemptAt.Should().BeAfter(BaseNow);
                afterFirst.LastError.Should().Be("smtp_transient_421");
                (await db.NotificationHistory.CountAsync(h => h.OutboxId == outboxId)).Should().Be(0);

                var breaker = await db.SmtpCircuitBreakerStates.SingleAsync();
                breaker.State.Should().Be(SmtpCircuitBreakerState.StateClosed);
                breaker.ConsecutiveFailures.Should().Be(1);

                // Advance past retry backoff (2^1 * 30s = 60s).
                clock.SetUtcNow(afterFirst.NextAttemptAt.AddSeconds(1));
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            var sessions = await server.WaitForSessionsAsync(2);
            sessions.Should().HaveCount(2);
            await using (var db = CreateDbContext(isolatedCs))
            {
                var finalOutbox = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                finalOutbox.Status.Should().Be(OutboxStatus.Processed);

                var history = await db.NotificationHistory.Where(h => h.OutboxId == outboxId).ToListAsync();
                history.Should().ContainSingle();
                history[0].DeliveryStatus.Should().Be(DeliveryStatus.Delivered);

                var breaker = await db.SmtpCircuitBreakerStates.SingleAsync();
                breaker.State.Should().Be(SmtpCircuitBreakerState.StateClosed);
                breaker.ConsecutiveFailures.Should().Be(0);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task PermanentRecipientRejection550_TerminatesOutbox_SuppressesRecipient_AndKeepsBreakerClosed()
    {
        const string recipient = "secret-bounce-user@episodealert.test";
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.ValidLoopbackServerCert,
            RcptToReply = $"550 5.1.1 User {recipient} does not exist",
        });

        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            var userId = await SeedVerifiedUserAsync(isolatedCs, recipient);

            await using var provider = BuildE2EProvider(
                isolatedCs,
                clock,
                userId,
                server.Port,
                "StartTls",
                _pki.CreateTrustedClientFactory(),
                maxConsecutivePermanentFailures: 1);

            Guid outboxId;
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailNotificationApiService>().SendTestEmailAsync(CancellationToken.None);
                outboxId = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                    .NotificationOutbox.Where(o => o.UserId == userId && o.Channel == NotificationChannel.Email)
                    .Select(o => o.Id)
                    .SingleAsync();

                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var outbox = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                outbox.Status.Should().Be(OutboxStatus.Failed);
                outbox.LastError.Should().Contain("smtp_recipient_permanent_550_5_1_1");
                outbox.LastError.Should().NotContain(recipient);

                var history = await db.NotificationHistory.Where(h => h.OutboxId == outboxId).ToListAsync();
                history.Should().ContainSingle();
                history[0].DeliveryStatus.Should().Be(DeliveryStatus.Failed);
                history[0].Error.Should().Contain("smtp_recipient_permanent_550_5_1_1");
                history[0].Error.Should().NotContain(recipient);

                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.EmailFailureCount.Should().Be(1);
                prefs.EmailDeliverySuppressedAt.Should().NotBeNull();

                var breaker = await db.SmtpCircuitBreakerStates.SingleAsync();
                breaker.State.Should().Be(SmtpCircuitBreakerState.StateClosed);
                breaker.ConsecutiveFailures.Should().Be(0);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task OperationalTlsFailure_WithProductionFactory_OpensBreaker_DefersOutbox_AndNeverBlamesRecipient()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        await using var server = LoopbackFakeSmtpServer.Start(new FakeSmtpSessionBehavior
        {
            AdvertiseStartTls = true,
            ServerCertificate = _pki.UntrustedServerCert,
            AdvertiseAuth = true,
        });

        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            var userId = await SeedVerifiedUserAsync(isolatedCs, "e2e-tls-fail@episodealert.test");

            // Use the unmodified production MailKitSmtpClientFactory (strict OS trust store).
            await using var provider = BuildE2EProvider(
                isolatedCs,
                clock,
                userId,
                server.Port,
                "StartTls",
                new MailKitSmtpClientFactory());

            Guid outboxId;
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailNotificationApiService>().SendTestEmailAsync(CancellationToken.None);
                outboxId = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                    .NotificationOutbox.Where(o => o.UserId == userId && o.Channel == NotificationChannel.Email)
                    .Select(o => o.Id)
                    .SingleAsync();

                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            var sessions = await server.WaitForSessionsAsync(1);
            sessions.Should().ContainSingle();
            var session = sessions.Single();
            // Server-side TLS handshake completes before the client rejects the untrusted certificate and aborts;
            // crucially, NO authentication, MAIL FROM, or message data may ever occur.
            session.AuthAttempted.Should().BeFalse();
            session.MailFromReceived.Should().BeFalse();
            session.DataTerminated.Should().BeFalse();

            await using (var db = CreateDbContext(isolatedCs))
            {
                var breaker = await db.SmtpCircuitBreakerStates.SingleAsync();
                breaker.State.Should().Be(SmtpCircuitBreakerState.StateOpen);
                breaker.LastFailureCategory.Should().Be("smtp_tls_failed");

                var outbox = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                outbox.Status.Should().Be(OutboxStatus.Pending);
                outbox.RetryCount.Should().Be(0);
                outbox.LastError.Should().Be("smtp_tls_failed");
                outbox.NextAttemptAt.Should().Be(breaker.CooldownUntil);

                (await db.NotificationHistory.CountAsync(h => h.OutboxId == outboxId)).Should().Be(0);
                var prefs = await db.NotificationPreferences.SingleAsync(p => p.UserId == userId);
                prefs.EmailFailureCount.Should().Be(0);
                prefs.EmailDeliverySuppressedAt.Should().BeNull();
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task AmbiguousPostDataDisconnect_DemonstratesAtLeastOnceDelivery_WithDeterministicMessageIdAndSingleHistoryRow()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        await using var server = LoopbackFakeSmtpServer.Start(scriptedSessions:
        [
            new FakeSmtpSessionBehavior
            {
                AdvertiseStartTls = true,
                ServerCertificate = _pki.ValidLoopbackServerCert,
                DisconnectAfterDataTerminator = true,
            },
            new FakeSmtpSessionBehavior
            {
                AdvertiseStartTls = true,
                ServerCertificate = _pki.ValidLoopbackServerCert,
            },
        ]);

        try
        {
            await MigrateToLatestAsync(isolatedCs);
            var clock = new FakeTimeProvider(BaseNow);
            var userId = await SeedVerifiedUserAsync(isolatedCs, "e2e-atleastonce@episodealert.test");

            await using var provider = BuildE2EProvider(
                isolatedCs,
                clock,
                userId,
                server.Port,
                "StartTls",
                _pki.CreateTrustedClientFactory());

            Guid outboxId;
            await using (var scope = provider.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<EmailNotificationApiService>().SendTestEmailAsync(CancellationToken.None);
                outboxId = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                    .NotificationOutbox.Where(o => o.UserId == userId && o.Channel == NotificationChannel.Email)
                    .Select(o => o.Id)
                    .SingleAsync();

                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            await using (var db = CreateDbContext(isolatedCs))
            {
                var afterDrop = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                afterDrop.Status.Should().Be(OutboxStatus.Pending);
                afterDrop.RetryCount.Should().Be(1);
                (await db.NotificationHistory.CountAsync(h => h.OutboxId == outboxId)).Should().Be(0);
                clock.SetUtcNow(afterDrop.NextAttemptAt.AddSeconds(1));
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                (await dispatcher.DispatchOnceAsync(CancellationToken.None)).Should().Be(1);
            }

            // At-least-once external delivery: both attempts transmitted the full message with the SAME deterministic Message-ID.
            var sessions = await server.WaitForSessionsAsync(2);
            sessions.Should().HaveCount(2);
            var expectedMessageId = $"Message-Id: <ea-{outboxId:N}@episodealert.local>";
            sessions[0].DataTerminated.Should().BeTrue();
            sessions[0].RawMessage.Should().Contain(expectedMessageId);
            sessions[1].DataTerminated.Should().BeTrue();
            sessions[1].RawMessage.Should().Contain(expectedMessageId);

            // Database convergence: exactly one terminal Delivered history row.
            await using (var db = CreateDbContext(isolatedCs))
            {
                var outbox = await db.NotificationOutbox.SingleAsync(o => o.Id == outboxId);
                outbox.Status.Should().Be(OutboxStatus.Processed);

                var history = await db.NotificationHistory.Where(h => h.OutboxId == outboxId).ToListAsync();
                history.Should().ContainSingle();
                history[0].DeliveryStatus.Should().Be(DeliveryStatus.Delivered);
            }
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    private static ServiceProvider BuildE2EProvider(
        string connectionString,
        FakeTimeProvider clock,
        Guid userId,
        int smtpPort,
        string securityMode,
        IMailKitSmtpClientFactory clientFactory,
        int maxConsecutivePermanentFailures = 3)
    {
        var (certBase64, certPassword) = CreateEphemeralDataProtectionPfx();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = connectionString,
            ["Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
            ["App:PublicUrl"] = "https://app.episodealert.app",
            ["DataProtection:CertificateBase64"] = certBase64,
            ["DataProtection:CertificatePassword"] = certPassword,
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:RequireVerifiedEmail"] = "true",
            ["Notifications:Email:MaxConsecutivePermanentFailures"] = maxConsecutivePermanentFailures.ToString(CultureInfo.InvariantCulture),
            ["Notifications:Email:ConfigFailureCooldownSeconds"] = "300",
            ["Notifications:Email:Smtp:Host"] = "127.0.0.1",
            ["Notifications:Email:Smtp:Port"] = smtpPort.ToString(CultureInfo.InvariantCulture),
            ["Notifications:Email:Smtp:From"] = "EpisodeAlert <no-reply@episodealert.app>",
            ["Notifications:Email:Smtp:SecurityMode"] = securityMode,
            ["Notifications:Email:Smtp:UseAuthentication"] = "true",
            ["Notifications:Email:Smtp:User"] = "e2e-smtp-user",
            ["Notifications:Email:Smtp:Password"] = "e2e-smtp-password",
        }).Build();

        var env = new StubHostEnvironment(Environments.Production);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(env);
        services.AddApplication();
        services.AddInfrastructure(config, env);
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(clock);
        services.RemoveAll<IMailKitSmtpClientFactory>();
        services.AddSingleton(clientFactory);
        services.AddScoped<ICurrentUser>(_ => new FixedCurrentUser(userId));
        return services.BuildServiceProvider();
    }

    private static (string Base64, string Password) CreateEphemeralDataProtectionPfx()
    {
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=EpisodeAlert-E2E-DP", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return (Convert.ToBase64String(cert.Export(X509ContentType.Pfx, password)), password);
    }

    private static async Task<Guid> SeedVerifiedUserAsync(string connectionString, string email)
    {
        var userId = Guid.CreateVersion7();
        await using var db = CreateDbContext(connectionString);
        db.Users.Add(new ApplicationUser
        {
            Id = userId,
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            DisplayName = "E2E User",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = BaseNow.AddDays(-1),
            UpdatedAt = BaseNow.AddDays(-1),
        });
        db.UserPreferences.Add(new UserPreferences
        {
            UserId = userId,
            Language = "en",
        });
        db.NotificationPreferences.Add(new NotificationPreferences
        {
            UserId = userId,
            Enabled = true,
            PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email],
        });
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task MigrateToLatestAsync(string connectionString)
    {
        await using var db = CreateDbContext(connectionString);
        await db.Database.MigrateAsync();
    }

    private async Task<string> CreateIsolatedDatabaseAsync()
    {
        RequireRealPostgres();
        var dbName = $"ea_prc1_email_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        await using (var conn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
            await cmd.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private async Task DropIsolatedDatabaseAsync(string connectionString)
    {
        var targetBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var dbName = targetBuilder.Database;
        if (string.IsNullOrWhiteSpace(dbName) || !dbName.StartsWith("ea_prc1_email_", StringComparison.Ordinal))
        {
            return;
        }

        NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
        var adminBuilder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(adminBuilder.ConnectionString);
        await conn.OpenAsync();
        await using (var terminateCmd = conn.CreateCommand())
        {
            terminateCmd.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid()";
            terminateCmd.Parameters.AddWithValue("db", dbName);
            await terminateCmd.ExecuteNonQueryAsync();
        }

        await using (var dropCmd = conn.CreateCommand())
        {
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\"";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    private static AppDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(options);
    }

    private sealed class FixedCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid UserId => userId;
        public Guid? UserIdOrNull => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
