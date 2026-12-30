using System.Net;
using System.Net.Sockets;
using System.Text;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure.Notifications;
using FluentAssertions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class EmailNotificationPr2TransportTests
{
    [Fact]
    public async Task Transport_SendsSuccessfullyOverLoopbackSmtp_AndQuietDisconnectNeverMasksAccepted()
    {
        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250-fake.local");
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 2.1.0 OK");
                }
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");
                    while (await reader.ReadLineAsync(ct) is { } dataLine && dataLine != ".")
                    {
                    }
                    await writer.WriteLineAsync("250 2.0.0 Ok: queued");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    // Drop connection abruptly on QUIT to verify disconnect errors never mask 250 OK.
                    break;
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger);

        var result = await transport.SendAsync(CreateRequest("recipient@example.com"), CancellationToken.None);

        result.Accepted.Should().BeTrue();
        result.FailureKind.Should().Be(SmtpFailureKind.None);
        logger.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task Transport_ClassifiesRecipientPermanent550_AndNeverLogsRecipientOrBanner()
    {
        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 2.1.0 OK");
                }
                else if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("550 5.1.1 User secret-recipient@example.com does not exist");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger);

        var result = await transport.SendAsync(CreateRequest("secret-recipient@example.com"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.RecipientPermanentFailure);
        result.SafeErrorCode.Should().Contain("550");
        result.SafeErrorCode.Should().NotContain("secret-recipient@example.com");
        logger.Messages.Should().NotBeEmpty();
        logger.Messages.Should().AllSatisfy(m => m.Should().NotContain("secret-recipient@example.com"));
    }

    [Fact]
    public async Task Transport_ClassifiesAuthFailure535_AndNeverLogsCredentials()
    {
        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250-fake.local");
                    await writer.WriteLineAsync("250 AUTH PLAIN LOGIN");
                }
                else if (line.StartsWith("AUTH ", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("535 5.7.8 Authentication credentials invalid super-secret-password");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger, user: "smtp-user", password: "super-secret-password");

        var result = await transport.SendAsync(CreateRequest("recipient@example.com"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.OperationalAuthFailure);
        result.SafeErrorCode.Should().NotContain("super-secret-password");
        logger.Messages.Should().AllSatisfy(m =>
        {
            m.Should().NotContain("super-secret-password");
            m.Should().NotContain("smtp-user");
            m.Should().NotContain("recipient@example.com");
        });
    }

    [Fact]
    public async Task Transport_ClassifiesTransient421()
    {
        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("421 4.7.0 Service temporarily unavailable");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger);

        var result = await transport.SendAsync(CreateRequest("recipient@example.com"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.TransientSmtpFailure);
    }

    [Fact]
    public async Task Transport_CallerCancellationRethrows_WhileTimeoutClassifiesAsTransientTimeout()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new StallTcpServer(entered);
        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger, perMessageTimeout: TimeSpan.FromMilliseconds(250));

        // 1. Caller cancellation must rethrow OperationCanceledException.
        using (var callerCts = new CancellationTokenSource())
        {
            var sendTask = transport.SendAsync(CreateRequest("recipient@example.com"), callerCts.Token);
            await entered.Task;
            callerCts.Cancel();
            var act = async () => await sendTask;
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        // 2. Per-message timeout must classify cleanly as TransientTimeout.
        var timeoutResult = await transport.SendAsync(CreateRequest("recipient@example.com"), CancellationToken.None);
        timeoutResult.Accepted.Should().BeFalse();
        timeoutResult.FailureKind.Should().Be(SmtpFailureKind.TransientTimeout);
    }

    [Fact]
    public async Task Transport_M5B_PostDataTerminatorDrop_ReturnsTransientNetworkFailure_NotAcceptedOrRecipientBounce()
    {
        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 2.1.0 OK");
                }
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");
                    while (await reader.ReadLineAsync(ct) is { } dataLine && dataLine != ".")
                    {
                    }
                    // Ambiguous boundary: drop connection immediately after <CRLF>.<CRLF> with no 250 OK.
                    break;
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger);

        var result = await transport.SendAsync(CreateRequest("recipient@example.com"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.IsTransientFailure.Should().BeTrue();
        result.FailureKind.Should().BeOneOf(SmtpFailureKind.TransientNetworkFailure, SmtpFailureKind.TransientSmtpFailure);
        result.FailureKind.Should().NotBe(SmtpFailureKind.RecipientPermanentFailure);
    }

    [Fact]
    public async Task Transport_M5B_PostDataTerminatorStall_ReturnsTransientTimeout_NotAcceptedOrRecipientBounce()
    {
        await using var server = await FakeSmtpServer.StartAsync(async (reader, writer, ct) =>
        {
            await writer.WriteLineAsync("220 fake.local ESMTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 2.1.0 OK");
                }
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");
                    while (await reader.ReadLineAsync(ct) is { } dataLine && dataLine != ".")
                    {
                    }
                    // Ambiguous boundary: stall after <CRLF>.<CRLF> until per-message timeout expires.
                    await Task.Delay(Timeout.Infinite, ct);
                }
            }
        });

        var logger = new CapturingLogger<MailKitNotificationEmailTransport>();
        var transport = CreateTransport(server.Port, logger, perMessageTimeout: TimeSpan.FromMilliseconds(250));

        var result = await transport.SendAsync(CreateRequest("recipient@example.com"), CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.FailureKind.Should().Be(SmtpFailureKind.TransientTimeout);
        result.FailureKind.Should().NotBe(SmtpFailureKind.RecipientPermanentFailure);
    }

    private static MailKitNotificationEmailTransport CreateTransport(
        int port,
        ILogger<MailKitNotificationEmailTransport> logger,
        string? user = null,
        string? password = null,
        TimeSpan? perMessageTimeout = null)
    {
        var smtpOpts = new NotificationSmtpOptions
        {
            Host = "127.0.0.1",
            Port = port,
            From = "EpisodeAlert <noreply@episodealert.local>",
            EnableSsl = false,
            SecurityMode = "None",
            UseAuthentication = user is not null,
            User = user,
            Password = password,
        };
        var runtime = new StubRuntimeOptions(perMessageTimeout ?? TimeSpan.FromSeconds(5));
        return new MailKitNotificationEmailTransport(
            new StaticOptionsMonitor<NotificationSmtpOptions>(smtpOpts),
            runtime,
            new StubHostEnvironment(Environments.Development),
            new MailKitSmtpClientFactory(),
            TimeProvider.System,
            logger);
    }

    private static EmailMessageRequest CreateRequest(string to) =>
        new(to, "Test User", "Subject", "Hello text", "<p>Hello html</p>", $"ea-test-{Guid.NewGuid():N}@episodealert.local");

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

    private sealed class StallTcpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public int Port { get; }

        public StallTcpServer(TaskCompletionSource entered)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                        entered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, _cts.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (SocketException) { }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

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
        public string ApplicationName { get; set; } = "EpisodeAlert.Tests";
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
