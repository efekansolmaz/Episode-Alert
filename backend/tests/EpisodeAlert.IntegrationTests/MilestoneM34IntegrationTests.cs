using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Serilog.Core;
using Serilog.Events;

namespace EpisodeAlert.IntegrationTests;

public sealed class MilestoneM34IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task CorrelationId_ValidatesSanitizesEchoes_AndAlignsWithProblemDetailsAndSerilog()
    {
        var sink = new InMemorySerilogSink();
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.ConfigureServices(services => services.AddSingleton<ILogEventSink>(sink)));
        using var client = factory.CreateClient();

        // 1. Valid inbound X-Correlation-Id is echoed back and pushed into Serilog LogContext.
        const string validId = "req-m34_trace.01";
        using var okReq = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        okReq.Headers.Add(CorrelationIdMiddleware.HeaderName, validId);
        var okResp = await client.SendAsync(okReq);
        okResp.StatusCode.Should().Be(HttpStatusCode.OK);
        okResp.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Should().ContainSingle(validId);

        sink.Events.Any(e =>
            e.Properties.TryGetValue("CorrelationId", out var prop) &&
            prop is ScalarValue { Value: string v } &&
            v == validId).Should().BeTrue();

        // 2. Invalid inbound X-Correlation-Id (newline / spaces / too long) is replaced with a fresh generated ID.
        using var badHeaderReq = new HttpRequestMessage(HttpMethod.Get, "/api/users/me");
        badHeaderReq.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, "bad id with spaces!");
        var unauthResp = await client.SendAsync(badHeaderReq);
        unauthResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var generatedId = unauthResp.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single();
        generatedId.Should().NotBe("bad id with spaces!");
        CorrelationIdMiddleware.IsValid(generatedId).Should().BeTrue();

        // 3. ProblemDetails traceId aligns with X-Correlation-Id on 400 validation errors.
        const string errCorrId = "corr-error-400";
        using var badExportReq = new HttpRequestMessage(HttpMethod.Get, "/api/calendar?country=ZZ");
        badExportReq.Headers.Add(CorrelationIdMiddleware.HeaderName, errCorrId);
        await RegisterAsync(client, $"m34-corr-{Guid.NewGuid():N}@example.com");
        badExportReq.Headers.Authorization = client.DefaultRequestHeaders.Authorization;
        var errResp = await client.SendAsync(badExportReq);
        errResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        errResp.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Should().ContainSingle(errCorrId);

        using var doc = JsonDocument.Parse(await errResp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("traceId").GetString().Should().Be(errCorrId);
    }

    [Fact]
    public async Task CorrelationId_IsReturnedOnRateLimited429Responses()
    {
        await using var baseFactory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(b =>
            b.UseSetting("RateLimiting:CalendarFeedPermitPerMinute", "1"));
        using var client = factory.CreateClient();

        const string corrId = "corr-rate-429";
        (await client.GetAsync("/api/calendar/feed/missing-token-1234567890.ics")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/calendar/feed/missing-token-1234567890.ics");
        req.Headers.Add(CorrelationIdMiddleware.HeaderName, corrId);
        var limited = await client.SendAsync(req);
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Should().ContainSingle(corrId);

        using var doc = JsonDocument.Parse(await limited.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("traceId").GetString().Should().Be(corrId);
    }

    [Fact]
    public async Task ApiExceptionHandler_RedactsCalendarFeedTokenIn500ErrorLog_AndPreservesTraceId()
    {
        var messages = new List<string>();
        var logger = new CapturingLogger<ApiExceptionHandler>(messages);
        var handler = new ApiExceptionHandler(logger);

        const string rawToken = "SuperSecretCalendarToken9876543210";
        var ctx = new DefaultHttpContext
        {
            TraceIdentifier = "corr-500-redact",
        };
        ctx.Request.Method = "GET";
        ctx.Request.Path = $"/api/calendar/feed/{rawToken}.ics";
        ctx.Response.Body = new MemoryStream();

        var handled = await handler.TryHandleAsync(ctx, new InvalidOperationException("Simulated failure"), CancellationToken.None);
        handled.Should().BeTrue();
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);

        messages.Should().Contain(m => m.Contains("/api/calendar/feed/[redacted].ics", StringComparison.Ordinal));
        messages.Should().NotContain(m => m.Contains(rawToken, StringComparison.Ordinal));

        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        doc.RootElement.GetProperty("traceId").GetString().Should().Be("corr-500-redact");
    }

    [Fact]
    public async Task Metrics_RecordedForCalendarFeed_DueNotifications_AndOutboxDelivery()
    {
        var longSamples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, ml) =>
        {
            if (inst.Meter.Name == EpisodeAlertMetrics.MeterName) ml.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags) dict[kv.Key] = kv.Value;
            longSamples.Add((inst.Name, val, dict));
        });
        listener.Start();

        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        using var anonClient = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m34-metrics-{Guid.NewGuid():N}@example.com");

        // Calendar feed ok & not_found metrics
        var rotated = (await (await client.PostAsync("/api/calendar/feed/rotate", null))
            .Content.ReadFromJsonAsync<CalendarFeedRotatedDto>(Json))!;
        (await anonClient.GetAsync(rotated.FeedPath)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonClient.GetAsync("/api/calendar/feed/unknown-token-1234567890.ics")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Seed a due scheduled notification and run DueNotificationProcessor + OutboxDispatcher
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "Metrics Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(2), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            db.Shows.Add(show);
            db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            db.ScheduledNotifications.Add(new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddMinutes(-1),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                IdempotencyKey = $"m34-metrics-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();

            var enqueued = await scope.ServiceProvider.GetRequiredService<DueNotificationProcessor>().ProcessAsync(50, CancellationToken.None);
            enqueued.Should().Be(1);
            var dispatched = await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(50, CancellationToken.None);
            dispatched.Should().Be(1);
        }

        longSamples.Should().Contain(s => s.Name == EpisodeAlertMetrics.CalendarFeedRequestsName && Equals(s.Tags["outcome"], "ok"));
        longSamples.Should().Contain(s => s.Name == EpisodeAlertMetrics.CalendarFeedRequestsName && Equals(s.Tags["outcome"], "not_found"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.NotificationsProcessedName &&
            Equals(s.Tags["type"], "upcoming_reminder") &&
            Equals(s.Tags["outcome"], "enqueued"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.OutboxDeliveryOutcomesName &&
            Equals(s.Tags["channel"], "in_app") &&
            Equals(s.Tags["outcome"], "delivered"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.OutboxMessageOutcomesName &&
            Equals(s.Tags["channel"], "in_app") &&
            Equals(s.Tags["outcome"], "processed"));
    }

    [Fact]
    public async Task OutboxMetrics_MultiTargetDelivery_SeparatesPerTargetDeliveryAndSingleMessageOutcome()
    {
        var longSamples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        var captureNewMeterOnly = false;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, ml) =>
        {
            if (captureNewMeterOnly && inst.Meter.Name == EpisodeAlertMetrics.MeterName) ml.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags) dict[kv.Key] = kv.Value;
            longSamples.Add((inst.Name, val, dict));
        });
        listener.Start();

        captureNewMeterOnly = true;
        using var metrics = new EpisodeAlertMetrics();
        captureNewMeterOnly = false;

        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m34-multi-{Guid.NewGuid():N}@example.com");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = factory.Clock.GetUtcNow();

        var outboxMsg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, now);
        db.NotificationOutbox.Add(outboxMsg);
        await db.SaveChangesAsync();

        // 1 InApp target + 2 WebPush device targets = 3 delivery outcomes, 1 message outcome.
        var dev1 = Guid.NewGuid();
        var dev2 = Guid.NewGuid();
        var dispatcher = new OutboxDispatcher(
            db,
            new FixedOutboxStore([outboxMsg.Id]),
            [
                new EpisodeAlert.Infrastructure.Notifications.InAppNotificationChannel(),
                new FakeMultiDeviceWebPushChannel([dev1, dev2]),
            ],
            factory.Clock,
            NullLogger<OutboxDispatcher>.Instance,
            metrics);

        var dispatched = await dispatcher.DispatchAsync(10, CancellationToken.None);
        dispatched.Should().Be(1);

        var deliverySamples = longSamples.Where(s => s.Name == EpisodeAlertMetrics.OutboxDeliveryOutcomesName).ToList();
        var messageSamples = longSamples.Where(s => s.Name == EpisodeAlertMetrics.OutboxMessageOutcomesName).ToList();

        deliverySamples.Should().HaveCount(3);
        deliverySamples.Count(s => Equals(s.Tags["channel"], "in_app") && Equals(s.Tags["outcome"], "delivered")).Should().Be(1);
        deliverySamples.Count(s => Equals(s.Tags["channel"], "web_push") && Equals(s.Tags["outcome"], "delivered")).Should().Be(2);
        messageSamples.Should().HaveCount(1);
        messageSamples.Count(s => Equals(s.Tags["channel"], "web_push") && Equals(s.Tags["outcome"], "processed")).Should().Be(1);
    }

    [Fact]
    public async Task Metrics_NotEmitted_WhenDatabasePersistenceFails()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        using var client = factory.CreateClient();
        var userId = await RegisterAsync(client, $"m34-dbfail-{Guid.NewGuid():N}@example.com");

        Guid scheduledId, outboxId;
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = factory.Clock.GetUtcNow();
            var show = new Show { Title = "DB Fail Show", ShowType = ShowType.Tv, OriginCountry = "US", DataOrigin = DataOrigin.Provider, CreatedAt = now, UpdatedAt = now };
            var season = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "S1" };
            var ep = new Episode { ShowId = show.Id, SeasonId = season.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1" };
            var rel = EpisodeRelease.Create(ep.Id, "US", now.AddHours(2), true, ProviderKind.Tvmaze, Confidence.High, now);
            ep.Releases.Add(rel);
            show.Seasons.Add(season);
            show.Episodes.Add(ep);
            seedDb.Shows.Add(show);
            seedDb.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now });
            var sn = new ScheduledNotification
            {
                UserId = userId,
                EpisodeReleaseId = rel.Id,
                NotificationType = NotificationType.UpcomingReminder,
                Channel = NotificationChannel.InApp,
                DueAtUtc = now.AddMinutes(-1),
                ReleaseScheduledAtUtc = rel.ScheduledAtUtc,
                IdempotencyKey = $"m34-dbfail-sn-{Guid.NewGuid():N}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            seedDb.ScheduledNotifications.Add(sn);
            var outbox = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.InApp, now);
            seedDb.NotificationOutbox.Add(outbox);
            await seedDb.SaveChangesAsync();
            scheduledId = sn.Id;
            outboxId = outbox.Id;
        }

        // 1. DueNotificationProcessor: dedicated PostgreSQL DbContext, interceptor, and instance-scoped MeterListener.
        using var processorMetrics = new EpisodeAlertMetrics();
        var processorSamples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var processorListener = CreateInstanceScopedLongListener(processorMetrics, processorSamples);

        var processorInterceptor = new FailingSaveChangesInterceptor();
        var processorDbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(processorInterceptor)
            .Options;

        await using (var processorDb = new AppDbContext(processorDbOptions))
        {
            var processor = new DueNotificationProcessor(
                processorDb,
                new FixedScheduledStore([scheduledId]),
                new UserContextLoader(processorDb),
                factory.Clock,
                NullLogger<DueNotificationProcessor>.Instance,
                processorMetrics);

            var procAct = () => processor.ProcessAsync(10, CancellationToken.None);
            await procAct.Should().ThrowAsync<DbUpdateException>().WithMessage("*Simulated persistence failure*");
        }

        processorInterceptor.ThrownCount.Should().Be(1);
        processorSamples.Where(s => s.Name == EpisodeAlertMetrics.NotificationsProcessedName).Should().BeEmpty();

        // 2. OutboxDispatcher: separate PostgreSQL DbContext, interceptor, and instance-scoped MeterListener.
        using var outboxMetrics = new EpisodeAlertMetrics();
        var outboxSamples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        using var outboxListener = CreateInstanceScopedLongListener(outboxMetrics, outboxSamples);

        var outboxInterceptor = new FailingSaveChangesInterceptor();
        var outboxDbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(outboxInterceptor)
            .Options;
        var outboxErrorLogs = new List<string>();
        var outboxExceptions = new List<Exception?>();

        await using (var outboxDb = new AppDbContext(outboxDbOptions))
        {
            var dispatcher = new OutboxDispatcher(
                outboxDb,
                new FixedOutboxStore([outboxId]),
                [new EpisodeAlert.Infrastructure.Notifications.InAppNotificationChannel()],
                factory.Clock,
                new CapturingLogger<OutboxDispatcher>(outboxErrorLogs, outboxExceptions),
                outboxMetrics);

            // DispatchAsync isolates per-message exceptions to protect batch processing;
            // verify SaveChangesAsync threw DbUpdateException, DispatchOneAsync propagated it to DispatchAsync's error boundary,
            // processed count remained 0, and ZERO delivery/message metrics were emitted.
            var dispatched = await dispatcher.DispatchAsync(10, CancellationToken.None);
            dispatched.Should().Be(0);
        }

        outboxInterceptor.ThrownCount.Should().BeGreaterThanOrEqualTo(1);
        outboxExceptions.Should().Contain(ex => ex is DbUpdateException && ex.Message.Contains("Simulated persistence failure"));
        outboxErrorLogs.Should().Contain(m => m.Contains("Unexpected failure dispatching outbox message", StringComparison.Ordinal));
        outboxSamples.Where(s => s.Name == EpisodeAlertMetrics.OutboxDeliveryOutcomesName).Should().BeEmpty();
        outboxSamples.Where(s => s.Name == EpisodeAlertMetrics.OutboxMessageOutcomesName).Should().BeEmpty();
    }

    private static MeterListener CreateInstanceScopedLongListener(
        EpisodeAlertMetrics metrics,
        ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)> samples)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (inst, ml) =>
        {
            if (ReferenceEquals(inst.Meter, metrics.Meter))
            {
                ml.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            if (!ReferenceEquals(inst.Meter, metrics.Meter))
            {
                return;
            }

            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags) dict[kv.Key] = kv.Value;
            samples.Add((inst.Name, val, dict));
        });
        listener.Start();
        return listener;
    }

    private sealed class FailingSaveChangesInterceptor : SaveChangesInterceptor
    {
        public int ThrownCount { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrownCount++;
            throw new DbUpdateException("Simulated persistence failure");
        }
    }

    private sealed class FixedScheduledStore(IReadOnlyList<Guid> ids) : IScheduledNotificationStore
    {
        public Task<IReadOnlyList<Guid>> ClaimDueBatchAsync(int batchSize, CancellationToken ct) => Task.FromResult(ids);
        public Task<int> InsertIgnoreConflictsAsync(IReadOnlyList<ScheduledNotification> notifications, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class FixedOutboxStore(IReadOnlyList<Guid> ids) : IOutboxStore
    {
        public Task<IReadOnlyList<Guid>> ClaimBatchAsync(int batchSize, TimeSpan lease, CancellationToken ct) => Task.FromResult(ids);
    }

    private sealed class FakeMultiDeviceWebPushChannel(Guid[] deviceIds) : INotificationChannel
    {
        public NotificationChannel Channel => NotificationChannel.WebPush;

        public async IAsyncEnumerable<ChannelDeliveryResult> DeliverAsync(
            NotificationOutboxMessage message,
            NotificationPayload payload,
            IReadOnlySet<Guid> alreadyDeliveredDeviceIds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var deviceId in deviceIds)
            {
                if (!alreadyDeliveredDeviceIds.Contains(deviceId))
                {
                    yield return new ChannelDeliveryResult(deviceId, DeliveryStatus.Delivered, false, null);
                }
            }
        }
    }

    [Fact]
    public async Task WorkerTelemetry_RecordsJobAndPollDurationsAndOutcomes()
    {
        var doubleSamples = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, ml) =>
        {
            if (inst.Meter.Name == EpisodeAlertMetrics.MeterName) ml.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<double>((inst, val, tags, _) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags) dict[kv.Key] = kv.Value;
            doubleSamples.Add((inst.Name, val, dict));
        });
        listener.Start();

        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        var metrics = factory.Services.GetRequiredService<EpisodeAlertMetrics>();

        // Test WorkerJobs.RunTrackedAsync success and error telemetry (preserving exception propagation)
        var jobs = new WorkerJobs(
            null!, null!, null!, null!, null!, null!, null!, null!,
            Options.Create(new JobScheduleOptions()),
            metrics,
            NullLogger<WorkerJobs>.Instance);

        await jobs.RunTrackedAsync("schedule-sync", _ => Task.CompletedTask, CancellationToken.None);
        var act = () => jobs.RunTrackedAsync("cleanup", _ => throw new InvalidOperationException("boom"), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();

        // Test WorkerCoordinatorService.RunPollIterationAsync against real PostgreSQL DI scope
        var coordinator = new WorkerCoordinatorService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new JobScheduleOptions()),
            new ConfigurationBuilder().Build(),
            metrics,
            NullLogger<WorkerCoordinatorService>.Instance);
        await coordinator.RunPollIterationAsync(CancellationToken.None);

        doubleSamples.Should().Contain(s =>
            s.Name == "episodealert.worker.job.duration_ms" &&
            Equals(s.Tags["job"], "schedule-sync") &&
            Equals(s.Tags["outcome"], "ok") &&
            s.Value >= 0);
        doubleSamples.Should().Contain(s =>
            s.Name == "episodealert.worker.job.duration_ms" &&
            Equals(s.Tags["job"], "cleanup") &&
            Equals(s.Tags["outcome"], "error") &&
            s.Value >= 0);
        doubleSamples.Should().Contain(s =>
            s.Name == "episodealert.worker.poll.duration_ms" &&
            Equals(s.Tags["outcome"], "ok") &&
            s.Value >= 0);
    }

    private sealed class InMemorySerilogSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);
    }

    private sealed class CapturingLogger<T>(List<string> messages, List<Exception?>? exceptions = null) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            messages.Add(formatter(state, exception));
            exceptions?.Add(exception);
        }
    }

    private static async Task<Guid> RegisterAsync(HttpClient client, string email)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "M34Tester", "en", "UTC", "US"), Json);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await resp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth.User.Id;
    }
}
