using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace EpisodeAlert.Tests.Helpers;

/// <summary>
/// Configurable per-connection script for <see cref="LoopbackFakeSmtpServer"/>.
/// </summary>
internal sealed class FakeSmtpSessionBehavior
{
    public bool ImplicitTls { get; init; }
    public bool AdvertiseStartTls { get; init; }
    public X509Certificate2? ServerCertificate { get; init; }
    public string StartTlsReply { get; init; } = "220 2.0.0 Ready to start TLS";
    public bool RejectStartTlsCommand { get; init; }

    public string Greeting { get; init; } = "220 fake.local ESMTP ready";
    public bool DisconnectImmediately { get; init; }
    public bool StallBeforeGreeting { get; init; }

    public bool AdvertiseAuth { get; init; } = true;
    public string? AuthReply { get; init; }
    public bool AuthFails { get; init; }

    public string MailFromReply { get; init; } = "250 2.1.0 OK";
    public string RcptToReply { get; init; } = "250 2.1.5 OK";
    public string DataReply { get; init; } = "250 2.0.0 Ok: queued";

    public bool DisconnectDuringData { get; init; }
    public bool DisconnectAfterDataTerminator { get; init; }
    public bool StallAfterDataTerminator { get; init; }
    public bool DisconnectOnQuit { get; init; }

    public TaskCompletionSource<bool>? ClientConnectedSignal { get; init; }
    public TaskCompletionSource<bool>? DataEnteredSignal { get; init; }
}

/// <summary>
/// Immutable snapshot of what the fake SMTP server actually observed during a single TCP connection.
/// </summary>
internal sealed class CapturedSmtpSession
{
    public bool WasTlsNegotiated { get; init; }
    public bool WasImplicitTls { get; init; }
    public bool AuthAttempted { get; init; }
    public bool AuthSucceeded { get; init; }
    public bool AuthWasEncrypted { get; init; }
    public string? AuthMechanism { get; init; }
    public bool MailFromReceived { get; init; }
    public string? MailFrom { get; init; }
    public IReadOnlyList<string> RcptTo { get; init; } = [];
    public string? RawMessage { get; init; }
    public bool DataTerminated { get; init; }
    public IReadOnlyList<string> CommandsReceived { get; init; } = [];
    public string? ServerExceptionType { get; init; }
}

/// <summary>
/// Deterministic, reusable loopback-only TCP/TLS fake SMTP server for MailKit wire and E2E testing.
/// Supports STARTTLS, implicit TLS (SslOnConnect), AUTH PLAIN/LOGIN, message capture, scripted reply codes,
/// malformed banners, stalls, and controlled disconnects without touching the public network or disk.
/// </summary>
internal sealed class LoopbackFakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<FakeSmtpSessionBehavior> _scriptQueue = new();
    private readonly FakeSmtpSessionBehavior _defaultBehavior;
    private readonly ConcurrentBag<Task> _sessionTasks = [];
    private readonly object _sessionsLock = new();
    private readonly List<CapturedSmtpSession> _sessions = [];
    private readonly List<(int ExpectedCount, TaskCompletionSource<IReadOnlyList<CapturedSmtpSession>> Tcs)> _waiters = [];
    private readonly ConcurrentQueue<Exception> _unexpectedFaults = new();
    private readonly Task _acceptLoop;
    private bool _disposed;

    public int Port { get; }
    public IReadOnlyList<CapturedSmtpSession> Sessions
    {
        get
        {
            lock (_sessionsLock)
            {
                return [.. _sessions];
            }
        }
    }

    public IReadOnlyList<Exception> UnexpectedFaults => [.. _unexpectedFaults];

    public async Task<IReadOnlyList<CapturedSmtpSession>> WaitForSessionsAsync(
        int expectedCount,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedCount);

        TaskCompletionSource<IReadOnlyList<CapturedSmtpSession>> tcs;
        (int ExpectedCount, TaskCompletionSource<IReadOnlyList<CapturedSmtpSession>> Tcs) waiter;
        lock (_sessionsLock)
        {
            if (_sessions.Count >= expectedCount)
            {
                return [.. _sessions];
            }

            ObjectDisposedException.ThrowIf(_disposed, this);

            tcs = new TaskCompletionSource<IReadOnlyList<CapturedSmtpSession>>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = (expectedCount, tcs);
            _waiters.Add(waiter);
        }

        using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await tcs.Task.WaitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            int capturedCount;
            lock (_sessionsLock)
            {
                capturedCount = _sessions.Count;
            }

            throw new TimeoutException(
                $"Timed out waiting for {expectedCount} completed SMTP session(s); captured {capturedCount}.");
        }
        finally
        {
            lock (_sessionsLock)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    private LoopbackFakeSmtpServer(
        TcpListener listener,
        FakeSmtpSessionBehavior defaultBehavior,
        IEnumerable<FakeSmtpSessionBehavior>? scriptedSessions)
    {
        _listener = listener;
        _defaultBehavior = defaultBehavior;
        if (scriptedSessions is not null)
        {
            foreach (var script in scriptedSessions)
            {
                _scriptQueue.Enqueue(script);
            }
        }

        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public static LoopbackFakeSmtpServer Start(
        FakeSmtpSessionBehavior? defaultBehavior = null,
        IEnumerable<FakeSmtpSessionBehavior>? scriptedSessions = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new LoopbackFakeSmtpServer(
            listener,
            defaultBehavior ?? new FakeSmtpSessionBehavior(),
            scriptedSessions);
    }

    public void EnqueueSession(FakeSmtpSessionBehavior behavior) => _scriptQueue.Enqueue(behavior);

    /// <summary>
    /// Allocates and immediately closes an ephemeral loopback port to deterministically produce a connection-refused target.
    /// </summary>
    public static int GetClosedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            var behavior = _scriptQueue.TryDequeue(out var scripted) ? scripted : _defaultBehavior;
            var task = Task.Run(() => HandleClientAsync(client, behavior, _cts.Token));
            _sessionTasks.Add(task);
        }
    }

    private async Task HandleClientAsync(TcpClient client, FakeSmtpSessionBehavior behavior, CancellationToken ct)
    {
        var commands = new List<string>();
        var rcptTo = new List<string>();
        var wasTls = false;
        var authAttempted = false;
        var authSucceeded = false;
        var authWasEncrypted = false;
        string? authMechanism = null;
        var mailFromReceived = false;
        string? mailFrom = null;
        string? rawMessage = null;
        var dataTerminated = false;
        string? serverExceptionType = null;

        Stream? activeStream = null;
        StreamReader? reader = null;
        StreamWriter? writer = null;

        try
        {
            using (client)
            {
                behavior.ClientConnectedSignal?.TrySetResult(true);

                if (behavior.DisconnectImmediately)
                {
                    return;
                }

                if (behavior.StallBeforeGreeting)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return;
                }

                activeStream = client.GetStream();

                if (behavior.ImplicitTls)
                {
                    if (behavior.ServerCertificate is null)
                    {
                        throw new InvalidOperationException("ImplicitTls requires ServerCertificate.");
                    }

                    var sslStream = new SslStream(activeStream, leaveInnerStreamOpen: false);
                    activeStream = sslStream;
                    await sslStream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = behavior.ServerCertificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            ClientCertificateRequired = false,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        },
                        ct);
                    wasTls = sslStream.IsEncrypted;
                }

                reader = new StreamReader(activeStream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                writer = new StreamWriter(activeStream, Encoding.ASCII, bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };

                await writer.WriteLineAsync(behavior.Greeting);

                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null)
                    {
                        break;
                    }

                    commands.Add(line.StartsWith("AUTH ", StringComparison.OrdinalIgnoreCase) ? "AUTH <redacted>" : line);

                    if (line.StartsWith("EHLO ", StringComparison.OrdinalIgnoreCase) ||
                        line.Equals("EHLO", StringComparison.OrdinalIgnoreCase))
                    {
                        var capabilities = new List<string> { "fake.local" };
                        if (behavior.AdvertiseStartTls && !wasTls)
                        {
                            capabilities.Add("STARTTLS");
                        }

                        if (behavior.AdvertiseAuth)
                        {
                            capabilities.Add("AUTH PLAIN LOGIN");
                        }

                        capabilities.Add("8BITMIME");
                        for (var i = 0; i < capabilities.Count; i++)
                        {
                            var sep = i == capabilities.Count - 1 ? " " : "-";
                            await writer.WriteLineAsync($"250{sep}{capabilities[i]}");
                        }
                    }
                    else if (line.StartsWith("HELO ", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("250 fake.local");
                    }
                    else if (line.Equals("STARTTLS", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync(behavior.StartTlsReply);
                        if (behavior.RejectStartTlsCommand || !behavior.StartTlsReply.StartsWith("220", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (behavior.ServerCertificate is null)
                        {
                            throw new InvalidOperationException("STARTTLS requires ServerCertificate.");
                        }

                        reader.Dispose();
                        writer.Dispose();

                        var sslStream = new SslStream(activeStream, leaveInnerStreamOpen: false);
                        activeStream = sslStream;
                        await sslStream.AuthenticateAsServerAsync(
                            new SslServerAuthenticationOptions
                            {
                                ServerCertificate = behavior.ServerCertificate,
                                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                                ClientCertificateRequired = false,
                                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                            },
                            ct);
                        wasTls = sslStream.IsEncrypted;

                        reader = new StreamReader(activeStream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                        writer = new StreamWriter(activeStream, Encoding.ASCII, bufferSize: 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
                    }
                    else if (line.StartsWith("AUTH ", StringComparison.OrdinalIgnoreCase))
                    {
                        authAttempted = true;
                        authWasEncrypted = wasTls;
                        var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                        authMechanism = parts.Length > 1 ? parts[1].ToUpperInvariant() : "UNKNOWN";

                        if (authMechanism == "PLAIN")
                        {
                            if (parts.Length <= 2)
                            {
                                await writer.WriteLineAsync("334 ");
                                _ = await reader.ReadLineAsync(ct);
                            }
                        }
                        else if (authMechanism == "LOGIN")
                        {
                            await writer.WriteLineAsync("334 VXNlcm5hbWU6");
                            _ = await reader.ReadLineAsync(ct);
                            await writer.WriteLineAsync("334 UGFzc3dvcmQ6");
                            _ = await reader.ReadLineAsync(ct);
                        }

                        var effectiveAuthReply = behavior.AuthReply
                            ?? (behavior.AuthFails
                                ? "535 5.7.8 Authentication credentials invalid"
                                : "235 2.7.0 Authentication successful");
                        await writer.WriteLineAsync(effectiveAuthReply);
                        authSucceeded = !behavior.AuthFails && effectiveAuthReply.StartsWith("235", StringComparison.Ordinal);
                    }
                    else if (line.StartsWith("MAIL FROM:", StringComparison.OrdinalIgnoreCase))
                    {
                        mailFromReceived = true;
                        mailFrom = line["MAIL FROM:".Length..].Trim();
                        await writer.WriteLineAsync(behavior.MailFromReply);
                    }
                    else if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                    {
                        rcptTo.Add(line["RCPT TO:".Length..].Trim());
                        await writer.WriteLineAsync(behavior.RcptToReply);
                    }
                    else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                    {
                        behavior.DataEnteredSignal?.TrySetResult(true);
                        await writer.WriteLineAsync("354 Start mail input; end with <CRLF>.<CRLF>");
                        var msg = new StringBuilder();
                        while (await reader.ReadLineAsync(ct) is { } dataLine)
                        {
                            if (behavior.DisconnectDuringData)
                            {
                                return;
                            }

                            if (dataLine == ".")
                            {
                                dataTerminated = true;
                                break;
                            }

                            // Undo SMTP dot-stuffing.
                            msg.AppendLine(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine);
                        }

                        rawMessage = msg.ToString();

                        if (behavior.DisconnectAfterDataTerminator)
                        {
                            return;
                        }

                        if (behavior.StallAfterDataTerminator)
                        {
                            await Task.Delay(Timeout.Infinite, ct);
                            return;
                        }

                        await writer.WriteLineAsync(behavior.DataReply);
                    }
                    else if (line.Equals("RSET", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("250 2.0.0 Reset OK");
                    }
                    else if (line.Equals("NOOP", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("250 2.0.0 OK");
                    }
                    else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!behavior.DisconnectOnQuit)
                        {
                            await writer.WriteLineAsync("221 2.0.0 Bye");
                        }

                        break;
                    }
                    else
                    {
                        await writer.WriteLineAsync("502 5.5.1 Command not implemented");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or ObjectDisposedException)
        {
            serverExceptionType = ex.GetType().Name;
        }
        catch (Exception ex)
        {
            serverExceptionType = ex.GetType().Name;
            _unexpectedFaults.Enqueue(ex);
        }
        finally
        {
            reader?.Dispose();
            writer?.Dispose();
            if (activeStream is not null)
            {
                await activeStream.DisposeAsync();
            }

            var captured = new CapturedSmtpSession
            {
                WasTlsNegotiated = wasTls,
                WasImplicitTls = behavior.ImplicitTls,
                AuthAttempted = authAttempted,
                AuthSucceeded = authSucceeded,
                AuthWasEncrypted = authWasEncrypted,
                AuthMechanism = authMechanism,
                MailFromReceived = mailFromReceived,
                MailFrom = mailFrom,
                RcptTo = rcptTo,
                RawMessage = rawMessage,
                DataTerminated = dataTerminated,
                CommandsReceived = commands,
                ServerExceptionType = serverExceptionType,
            };

            List<TaskCompletionSource<IReadOnlyList<CapturedSmtpSession>>>? completedWaiters = null;
            IReadOnlyList<CapturedSmtpSession>? snapshot = null;
            lock (_sessionsLock)
            {
                _sessions.Add(captured);
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_sessions.Count >= _waiters[i].ExpectedCount)
                    {
                        snapshot ??= [.. _sessions];
                        completedWaiters ??= [];
                        completedWaiters.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (completedWaiters is not null && snapshot is not null)
            {
                foreach (var tcs in completedWaiters)
                {
                    tcs.TrySetResult(snapshot);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _cts.CancelAsync();
            _listener.Stop();

            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _unexpectedFaults.Enqueue(ex);
            }

            if (!_sessionTasks.IsEmpty)
            {
                try
                {
                    await Task.WhenAll(_sessionTasks).WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _unexpectedFaults.Enqueue(ex);
                }
            }
        }
        finally
        {
            List<TaskCompletionSource<IReadOnlyList<CapturedSmtpSession>>> remainingWaiters;
            lock (_sessionsLock)
            {
                _disposed = true;
                remainingWaiters = _waiters.Select(w => w.Tcs).ToList();
                _waiters.Clear();
            }

            foreach (var tcs in remainingWaiters)
            {
                tcs.TrySetException(new ObjectDisposedException(nameof(LoopbackFakeSmtpServer)));
            }

            _cts.Dispose();
        }

        if (!_unexpectedFaults.IsEmpty)
        {
            throw new AggregateException(
                "LoopbackFakeSmtpServer encountered unexpected server-side fault(s).",
                _unexpectedFaults.ToArray());
        }
    }
}
