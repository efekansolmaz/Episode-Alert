using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace EpisodeAlert.Application.Common;

/// <summary>
/// Dependency-free application metrics backed by System.Diagnostics.Metrics.
/// Uses strictly bounded-cardinality tags (never user IDs, show IDs, tokens, or URLs).
/// </summary>
public sealed class EpisodeAlertMetrics : IDisposable
{
    public const string MeterName = "EpisodeAlert";

    public const string OutboxDeliveryOutcomesName = "episodealert.outbox.delivery_outcomes";
    public const string OutboxMessageOutcomesName = "episodealert.outbox.message_outcomes";
    public const string NotificationsProcessedName = "episodealert.notifications.processed";
    public const string ReleaseEventsProcessedName = "episodealert.release_events.processed";
    public const string CalendarFeedRequestsName = "episodealert.calendar_feed.requests";
    public const string WorkerPollDurationMsName = "episodealert.worker.poll.duration_ms";
    public const string EmailWorkerPollDurationMsName = "episodealert.email.worker.poll.duration_ms";
    public const string WorkerJobDurationMsName = "episodealert.worker.job.duration_ms";
    public const string EmailCircuitBreakerTransitionsName = "episodealert.email.circuit_breaker.transitions";

    private readonly Meter _meter;

    public Meter Meter => _meter;
    private readonly Counter<long> _outboxDeliveryOutcomes;
    private readonly Counter<long> _outboxMessageOutcomes;
    private readonly Counter<long> _notificationsProcessed;
    private readonly Counter<long> _releaseEventsProcessed;
    private readonly Counter<long> _calendarFeedRequests;
    private readonly Histogram<double> _workerPollDurationMs;
    private readonly Histogram<double> _emailWorkerPollDurationMs;
    private readonly Histogram<double> _workerJobDurationMs;
    private readonly Counter<long> _emailCircuitBreakerTransitions;

    public EpisodeAlertMetrics()
    {
        _meter = new Meter(MeterName, "1.0.0");
        _outboxDeliveryOutcomes = _meter.CreateCounter<long>(
            OutboxDeliveryOutcomesName,
            unit: "{delivery}",
            description: "Per-target/device outbox delivery outcomes by channel and outcome.");
        _outboxMessageOutcomes = _meter.CreateCounter<long>(
            OutboxMessageOutcomesName,
            unit: "{message}",
            description: "Outbox message-level outcomes by requested channel and outcome.");
        _notificationsProcessed = _meter.CreateCounter<long>(
            NotificationsProcessedName,
            unit: "{notification}",
            description: "Scheduled notifications processed by type and outcome.");
        _releaseEventsProcessed = _meter.CreateCounter<long>(
            ReleaseEventsProcessedName,
            unit: "{event}",
            description: "Durable release fan-out events processed by type and outcome.");
        _calendarFeedRequests = _meter.CreateCounter<long>(
            CalendarFeedRequestsName,
            unit: "{request}",
            description: "Anonymous iCalendar feed requests by outcome.");
        _workerPollDurationMs = _meter.CreateHistogram<double>(
            WorkerPollDurationMsName,
            unit: "ms",
            description: "Duration of background worker outbox poll iterations.");
        _emailWorkerPollDurationMs = _meter.CreateHistogram<double>(
            EmailWorkerPollDurationMsName,
            unit: "ms",
            description: "Duration of email outbox worker poll iterations by bounded outcome.");
        _workerJobDurationMs = _meter.CreateHistogram<double>(
            WorkerJobDurationMsName,
            unit: "ms",
            description: "Duration of background worker recurring jobs by job name and outcome.");
        _emailCircuitBreakerTransitions = _meter.CreateCounter<long>(
            EmailCircuitBreakerTransitionsName,
            unit: "{transition}",
            description: "Notification email SMTP circuit breaker state transitions by previous state, new state, and bounded reason.");
    }

    public void RecordOutboxDeliveryOutcome(string channel, string outcome)
    {
        _outboxDeliveryOutcomes.Add(1, new TagList
        {
            { "channel", channel },
            { "outcome", outcome },
        });
    }

    public void RecordOutboxMessageOutcome(string channel, string outcome)
    {
        _outboxMessageOutcomes.Add(1, new TagList
        {
            { "channel", channel },
            { "outcome", outcome },
        });
    }

    public void RecordNotificationProcessed(string type, string outcome)
    {
        _notificationsProcessed.Add(1, new TagList
        {
            { "type", type },
            { "outcome", outcome },
        });
    }

    public void RecordReleaseEventProcessed(string type, string outcome)
    {
        _releaseEventsProcessed.Add(1, new TagList
        {
            { "type", type },
            { "outcome", outcome },
        });
    }

    public void RecordCalendarFeedRequest(string outcome)
    {
        _calendarFeedRequests.Add(1, new TagList
        {
            { "outcome", outcome },
        });
    }

    public void RecordWorkerPoll(string outcome, double durationMs)
    {
        _workerPollDurationMs.Record(durationMs, new TagList
        {
            { "outcome", outcome },
        });
    }

    public void RecordEmailWorkerPoll(string outcome, double durationMs)
    {
        _emailWorkerPollDurationMs.Record(durationMs, new TagList
        {
            { "outcome", outcome },
        });
    }

    public void RecordWorkerJob(string jobName, string outcome, double durationMs)
    {
        _workerJobDurationMs.Record(durationMs, new TagList
        {
            { "job", jobName },
            { "outcome", outcome },
        });
    }

    public void RecordEmailCircuitBreakerTransition(string fromState, string toState, string reason)
    {
        _emailCircuitBreakerTransitions.Add(1, new TagList
        {
            { "from_state", fromState },
            { "to_state", toState },
            { "reason", reason },
        });
    }

    public void Dispose() => _meter.Dispose();
}
