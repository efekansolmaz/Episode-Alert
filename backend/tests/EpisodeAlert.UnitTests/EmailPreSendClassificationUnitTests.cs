using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using SmtpSendResult = EpisodeAlert.Application.Features.Notifications.SmtpSendResult;

namespace EpisodeAlert.UnitTests;

public sealed class EmailPreSendClassificationUnitTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Classify_RecognizesTransientInfrastructureExceptions_AndRejectsUnsafeOrUnknownOnes()
    {
        // Transient Npgsql connectivity exception -> db_transient.
        var npgsqlTransient = new NpgsqlException("Host=secret-db;Password=super-secret", new SocketException((int)SocketError.ConnectionReset));
        npgsqlTransient.IsTransient.Should().BeTrue();
        var r1 = EmailPreSendFailureClassifier.Classify(npgsqlTransient, EmailPreSendStage.InfrastructureLookup);
        r1.Kind.Should().Be(EmailPreSendFailureKind.TransientInfrastructure);
        r1.ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientDb);

        // Transient Npgsql wrapping TimeoutException -> db_timeout.
        var npgsqlTimeout = new NpgsqlException("Command timed out", new TimeoutException("secret timeout detail"));
        npgsqlTimeout.IsTransient.Should().BeTrue();
        var r2 = EmailPreSendFailureClassifier.Classify(npgsqlTimeout, EmailPreSendStage.InfrastructureLookup);
        r2.Kind.Should().Be(EmailPreSendFailureKind.TransientInfrastructure);
        r2.ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientDbTimeout);

        // TimeoutException in InfrastructureLookup is transient; in PayloadValidation fails closed as Unknown.
        var timeoutInfra = EmailPreSendFailureClassifier.Classify(new TimeoutException(), EmailPreSendStage.InfrastructureLookup);
        timeoutInfra.ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientDbTimeout);
        var timeoutPayload = EmailPreSendFailureClassifier.Classify(new TimeoutException(), EmailPreSendStage.PayloadValidation);
        timeoutPayload.Kind.Should().Be(EmailPreSendFailureKind.Unknown);
        timeoutPayload.ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);

        // SocketException and IOException(SocketException) -> network_error; bare IOException/FileNotFoundException fail closed.
        EmailPreSendFailureClassifier.Classify(new SocketException((int)SocketError.HostUnreachable), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientNetwork);
        EmailPreSendFailureClassifier.Classify(new IOException("pipe", new SocketException((int)SocketError.ConnectionRefused)), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientNetwork);
        EmailPreSendFailureClassifier.Classify(new IOException("bare io"), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);
        EmailPreSendFailureClassifier.Classify(new FileNotFoundException("missing"), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);

        // Non-transient PostgresException (IsTransient == false) -> Unknown (non-requeueable).
        var nonTransientPg = new PostgresException("relation does not exist", "ERROR", "ERROR", "42P01");
        nonTransientPg.IsTransient.Should().BeFalse();
        var rNonTransient = EmailPreSendFailureClassifier.Classify(nonTransientPg, EmailPreSendStage.InfrastructureLookup);
        rNonTransient.Kind.Should().Be(EmailPreSendFailureKind.Unknown);
        rNonTransient.ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);

        // Nested safe wrappers unwrap transient inner exceptions, while bare wrappers fail closed.
        EmailPreSendFailureClassifier.Classify(new InvalidOperationException("ef wrap", npgsqlTransient), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientDb);
        EmailPreSendFailureClassifier.Classify(new CryptographicException("keyring db", npgsqlTransient), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientDb);
        EmailPreSendFailureClassifier.Classify(new CryptographicException("bad key"), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);
        EmailPreSendFailureClassifier.Classify(new InvalidOperationException("empty token"), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);

        // Poison always wins over transient in wrappers/aggregates; mixed transient+unknown fails closed.
        EmailPreSendFailureClassifier.Classify(new InvalidOperationException("wrap", new JsonException("bad json")), EmailPreSendStage.InfrastructureLookup)
            .Should().Be(new EmailPreSendFailureClassification(EmailPreSendFailureKind.PermanentOrPoison, EmailPreSendFailureClassifier.CodeInvalidPayloadJson));
        EmailPreSendFailureClassifier.Classify(new AggregateException(new SocketException(), new JsonException("bad")), EmailPreSendStage.InfrastructureLookup)
            .Should().Be(new EmailPreSendFailureClassification(EmailPreSendFailureKind.PermanentOrPoison, EmailPreSendFailureClassifier.CodeInvalidPayloadJson));
        EmailPreSendFailureClassifier.Classify(new AggregateException(new SocketException(), new InvalidOperationException("mystery")), EmailPreSendStage.InfrastructureLookup)
            .Should().Be(new EmailPreSendFailureClassification(EmailPreSendFailureKind.Unknown, EmailPreSendFailureClassifier.CodeUnknown));
        EmailPreSendFailureClassifier.Classify(new AggregateException(new SocketException(), nonTransientPg), EmailPreSendStage.InfrastructureLookup)
            .Should().Be(new EmailPreSendFailureClassification(EmailPreSendFailureKind.Unknown, EmailPreSendFailureClassifier.CodeUnknown));
        EmailPreSendFailureClassifier.Classify(new AggregateException(new SocketException(), new TimeoutException()), EmailPreSendStage.InfrastructureLookup)
            .Kind.Should().Be(EmailPreSendFailureKind.TransientInfrastructure);

        // Bare OperationCanceledException fails closed; OCE wrapping TimeoutException is transient.
        EmailPreSendFailureClassifier.Classify(new OperationCanceledException(), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeUnknown);
        EmailPreSendFailureClassifier.Classify(new OperationCanceledException("db timeout", new TimeoutException()), EmailPreSendStage.InfrastructureLookup)
            .ErrorCode.Should().Be(EmailPreSendFailureClassifier.CodeTransientDbTimeout);
    }

    [Theory]
    [InlineData("{not-valid-json", NotificationType.Test, EmailPreSendFailureClassifier.CodeInvalidPayloadJson)]
    [InlineData("", NotificationType.Test, EmailPreSendFailureClassifier.CodeInvalidPayloadFields)]
    [InlineData("null", NotificationType.Test, EmailPreSendFailureClassifier.CodeInvalidPayloadFields)]
    [InlineData("[]", NotificationType.Test, EmailPreSendFailureClassifier.CodeInvalidPayloadFields)]
    [InlineData("{\"title\":\"   \",\"body\":\"B\",\"url\":null,\"tag\":\"t\",\"locale\":\"en\"}", NotificationType.Test, EmailPreSendFailureClassifier.CodeInvalidPayloadFields)]
    [InlineData("{\"title\":\"Valid\",\"body\":\"B\",\"url\":null,\"tag\":\"t\",\"locale\":\"en\"}", (NotificationType)999, EmailPreSendFailureClassifier.CodeInvalidMessageData)]
    public void ValidateAndDeserializePayload_ClassifiesPoisonPayloads(
        string rawPayload,
        NotificationType notificationType,
        string expectedCode)
    {
        var act = () => EmailPreSendFailureClassifier.ValidateAndDeserializePayload(rawPayload, notificationType);
        Exception? caught = null;
        try
        {
            act();
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        caught.Should().NotBeNull();
        var classified = EmailPreSendFailureClassifier.Classify(caught!, EmailPreSendStage.PayloadValidation);
        classified.Kind.Should().Be(EmailPreSendFailureKind.PermanentOrPoison);
        classified.ErrorCode.Should().Be(expectedCode);
    }

    [Fact]
    public async Task EmailOutboxDispatcher_DistinguishesTransientPreSendFromPoison_NeverLeaksSecrets_AndPreservesRetryLimits()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var services = BuildServices($"ea_presend_disp_{Guid.NewGuid():N}", clock, out var transport);
        await using var provider = services.BuildServiceProvider();

        var userId = Guid.CreateVersion7();
        Guid transientId, poisonJsonId, missingTitleId;
        const string fakeSecret = "Password=TOP_SECRET_CONN_STRING;user=victim@example.com";

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Users.Add(new ApplicationUser { Id = userId, UserName = "p@example.com", Email = "p@example.com", EmailConfirmed = true, DisplayName = "P", CreatedAt = BaseNow, UpdatedAt = BaseNow });

            var mTrans = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = NotificationComposer.Test("en").Serialize(),
                IdempotencyKey = $"ps_tr:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = NotificationOutboxMessage.MaxRetries,
                NextAttemptAt = BaseNow.AddSeconds(-3),
                CreatedAt = BaseNow,
            };
            var mPoisonJson = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = "{broken-json",
                IdempotencyKey = $"ps_pj:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = NotificationOutboxMessage.MaxRetries,
                NextAttemptAt = BaseNow.AddSeconds(-2),
                CreatedAt = BaseNow,
            };
            var mMissingTitle = new NotificationOutboxMessage
            {
                UserId = userId,
                NotificationType = NotificationType.Test,
                Channel = NotificationChannel.Email,
                Payload = "{\"title\":\"\",\"body\":\"hello\",\"url\":null,\"tag\":\"t\",\"locale\":\"en\"}",
                IdempotencyKey = $"ps_mt:{Guid.NewGuid():N}",
                Status = OutboxStatus.Pending,
                RetryCount = 0,
                NextAttemptAt = BaseNow.AddSeconds(-1),
                CreatedAt = BaseNow,
            };
            db.NotificationOutbox.AddRange(mTrans, mPoisonJson, mMissingTitle);
            await db.SaveChangesAsync();
            transientId = mTrans.Id;
            poisonJsonId = mPoisonJson.Id;
            missingTitleId = mMissingTitle.Id;
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var disp = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
            disp.BeforePreSendEvaluationAsync = id =>
            {
                if (id == transientId)
                {
                    throw new NpgsqlException(fakeSecret, new SocketException((int)SocketError.ConnectionReset));
                }

                return Task.CompletedTask;
            };
            await disp.DispatchOnceAsync(CancellationToken.None);
        }

        transport.Sent.Should().BeEmpty("neither transient pre-send failure nor poison payloads may reach SMTP");

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tRow = await db.NotificationOutbox.SingleAsync(o => o.Id == transientId);
            tRow.Status.Should().Be(OutboxStatus.Failed);
            tRow.LastError.Should().Be(EmailPreSendFailureClassifier.CodeTransientDb);
            tRow.LastError.Should().NotContain("TOP_SECRET_CONN_STRING").And.NotContain("victim@example.com");

            var tHist = await db.NotificationHistory.SingleAsync(h => h.OutboxId == transientId);
            tHist.DeliveryStatus.Should().Be(DeliveryStatus.Failed);
            tHist.Error.Should().Be(EmailPreSendFailureClassifier.CodeTransientDb);

            var pjRow = await db.NotificationOutbox.SingleAsync(o => o.Id == poisonJsonId);
            pjRow.Status.Should().Be(OutboxStatus.Failed);
            pjRow.LastError.Should().Be(EmailPreSendFailureClassifier.CodeInvalidPayloadJson);

            var mtRow = await db.NotificationOutbox.SingleAsync(o => o.Id == missingTitleId);
            mtRow.Status.Should().Be(OutboxStatus.Pending);
            mtRow.RetryCount.Should().Be(1);
            mtRow.LastError.Should().Be(EmailPreSendFailureClassifier.CodeInvalidPayloadFields);
        }
    }

    [Theory]
    [InlineData(EmailPreSendFailureClassifier.CodeTransientDb, null, true)]
    [InlineData(EmailPreSendFailureClassifier.CodeTransientDbTimeout, null, true)]
    [InlineData(EmailPreSendFailureClassifier.CodeTransientNetwork, null, true)]
    [InlineData("pre_send_transient:bogus", null, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeInvalidPayloadJson, null, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeInvalidPayloadFields, null, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeInvalidMessageData, null, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeUnknown, null, false)]
    [InlineData("pre_send_error:NpgsqlException", null, false)]
    [InlineData("pre_send_error:JsonException", null, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeTransientDb, "smtp_recipient_permanent_550_5_1_1", false)]
    [InlineData("smtp_recipient_permanent_550_5_1_1", EmailPreSendFailureClassifier.CodeTransientDb, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeTransientNetwork, EmailPreSendFailureClassifier.CodeInvalidPayloadJson, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeInvalidPayloadFields, EmailPreSendFailureClassifier.CodeTransientNetwork, false)]
    [InlineData(EmailPreSendFailureClassifier.CodeTransientDbTimeout, "pre_send_error:NpgsqlException", false)]
    [InlineData("pre_send_error:NpgsqlException", EmailPreSendFailureClassifier.CodeTransientDbTimeout, false)]
    public void OperationalRecovery_IsEligibleForRequeue_AppliesClosedAllowlistAndPrecedence(
        string? outboxError,
        string? historyError,
        bool expectedEligible)
    {
        EmailOperationalRecoveryService.IsEligibleForRequeue(outboxError, historyError)
            .Should().Be(expectedEligible);
    }

    private static ServiceCollection BuildServices(string dbName, FakeTimeProvider clock, out CapturingTransport transport)
    {
        transport = new CapturingTransport();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-characters-long",
                ["Notifications:Email:Enabled"] = "true",
                ["Notifications:Email:RequireVerifiedEmail"] = "true",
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
        services.AddInfrastructure(cfg, env);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<INotificationEmailTransport>(transport);
        return services;
    }

    private sealed class CapturingTransport : INotificationEmailTransport
    {
        public List<EmailMessageRequest> Sent { get; } = [];

        public Task<SmtpSendResult> SendAsync(EmailMessageRequest message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.FromResult(SmtpSendResult.Ok);
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
