using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using EpisodeAlert.Application.Common;
using FluentAssertions;

namespace EpisodeAlert.UnitTests;

public sealed class MilestoneM34UnitTests
{
    [Fact]
    public void EpisodeAlertMetrics_SeparatesDeliveryAndMessageCounters_WithAccurateUnitsAndBoundedTags()
    {
        using var metrics = new EpisodeAlertMetrics();
        var published = new ConcurrentDictionary<string, (string? Unit, string? Description)>();
        var longSamples = new ConcurrentBag<(string Name, long Value, Dictionary<string, object?> Tags)>();
        var doubleSamples = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == EpisodeAlertMetrics.MeterName)
            {
                published[instrument.Name] = (instrument.Unit, instrument.Description);
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags) dict[kv.Key] = kv.Value;
            longSamples.Add((inst.Name, val, dict));
        });
        listener.SetMeasurementEventCallback<double>((inst, val, tags, _) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kv in tags) dict[kv.Key] = kv.Value;
            doubleSamples.Add((inst.Name, val, dict));
        });
        listener.Start();

        // Verify units & descriptions match semantics
        published[EpisodeAlertMetrics.OutboxDeliveryOutcomesName].Unit.Should().Be("{delivery}");
        published[EpisodeAlertMetrics.OutboxDeliveryOutcomesName].Description.Should().NotBeNullOrWhiteSpace();
        published[EpisodeAlertMetrics.OutboxMessageOutcomesName].Unit.Should().Be("{message}");
        published[EpisodeAlertMetrics.OutboxMessageOutcomesName].Description.Should().NotBeNullOrWhiteSpace();
        published[EpisodeAlertMetrics.NotificationsProcessedName].Unit.Should().Be("{notification}");
        published[EpisodeAlertMetrics.NotificationsProcessedName].Description.Should().NotBeNullOrWhiteSpace();
        published[EpisodeAlertMetrics.CalendarFeedRequestsName].Unit.Should().Be("{request}");
        published[EpisodeAlertMetrics.WorkerPollDurationMsName].Unit.Should().Be("ms");
        published[EpisodeAlertMetrics.WorkerJobDurationMsName].Unit.Should().Be("ms");

        // Record representative measurements
        metrics.RecordOutboxDeliveryOutcome("in_app", "delivered");
        metrics.RecordOutboxDeliveryOutcome("web_push", "expired_subscription");
        metrics.RecordOutboxMessageOutcome("web_push", "suppressed");
        metrics.RecordOutboxMessageOutcome("web_push", "retry_scheduled");
        metrics.RecordOutboxMessageOutcome("web_push", "dead_lettered");
        metrics.RecordOutboxMessageOutcome("in_app", "processed");
        metrics.RecordNotificationProcessed("upcoming_reminder", "enqueued");
        metrics.RecordNotificationProcessed("upcoming_reminder", "cancelled");
        metrics.RecordNotificationProcessed("aired", "skipped");
        metrics.RecordNotificationProcessed("release_changed", "deferred");
        metrics.RecordCalendarFeedRequest("ok");
        metrics.RecordCalendarFeedRequest("not_found");
        metrics.RecordWorkerPoll("ok", 14.5);
        metrics.RecordWorkerJob("due-notifications", "ok", 42.25);

        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.OutboxDeliveryOutcomesName &&
            s.Value == 1 &&
            Equals(s.Tags["channel"], "in_app") &&
            Equals(s.Tags["outcome"], "delivered"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.OutboxDeliveryOutcomesName &&
            s.Value == 1 &&
            Equals(s.Tags["channel"], "web_push") &&
            Equals(s.Tags["outcome"], "expired_subscription"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.OutboxMessageOutcomesName &&
            s.Value == 1 &&
            Equals(s.Tags["channel"], "web_push") &&
            Equals(s.Tags["outcome"], "suppressed"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.OutboxMessageOutcomesName &&
            s.Value == 1 &&
            Equals(s.Tags["channel"], "in_app") &&
            Equals(s.Tags["outcome"], "processed"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.NotificationsProcessedName &&
            s.Value == 1 &&
            Equals(s.Tags["type"], "upcoming_reminder") &&
            Equals(s.Tags["outcome"], "enqueued"));
        longSamples.Should().Contain(s =>
            s.Name == EpisodeAlertMetrics.NotificationsProcessedName &&
            s.Value == 1 &&
            Equals(s.Tags["type"], "release_changed") &&
            Equals(s.Tags["outcome"], "deferred"));

        // Verify strictly bounded tag keys (never user/show/token/url keys)
        var allowedKeys = new HashSet<string> { "channel", "outcome", "type", "job" };
        foreach (var sample in longSamples)
        {
            sample.Tags.Keys.Should().OnlyContain(k => allowedKeys.Contains(k));
        }
        foreach (var sample in doubleSamples)
        {
            sample.Tags.Keys.Should().OnlyContain(k => allowedKeys.Contains(k));
        }
    }

    [Fact]
    public async Task InstanceScopedMeterListener_IgnoresConcurrentEmissionsFromOtherMetricsInstances()
    {
        using var target = new EpisodeAlertMetrics();
        using var other = new EpisodeAlertMetrics();
        var observed = new System.Collections.Concurrent.ConcurrentBag<string>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (ReferenceEquals(instrument.Meter, target.Meter))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
        {
            if (ReferenceEquals(instrument.Meter, target.Meter))
            {
                observed.Add(instrument.Name);
            }
        });
        listener.Start();

        await Task.WhenAll(
            Task.Run(() =>
            {
                for (var i = 0; i < 50; i++)
                {
                    other.RecordOutboxDeliveryOutcome("in_app", "delivered");
                    other.RecordOutboxMessageOutcome("in_app", "processed");
                }
            }),
            Task.Run(() =>
            {
                using var transient = new EpisodeAlertMetrics();
                transient.RecordNotificationProcessed("aired", "enqueued");
            }));

        observed.Should().BeEmpty();

        target.RecordOutboxDeliveryOutcome("web_push", "failed");
        observed.Should().ContainSingle().Which.Should().Be(EpisodeAlertMetrics.OutboxDeliveryOutcomesName);
    }
}
