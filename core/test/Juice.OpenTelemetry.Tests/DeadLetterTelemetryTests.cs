using System.Diagnostics;
using FluentAssertions;
using Juice.EventBus.Publishing;
using Juice.Messaging.Outbox;
using Juice.Messaging.Outbox.Delivery;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Juice.OpenTelemetry.Tests
{
    /// <summary>
    /// The last failed attempt of a delivery says so on its <c>deliver</c> span (the event <c>juice.delivery.dead_lettered</c>)
    /// and on <c>juice.outbox.errors</c> (the attribute of the same name).
    /// </summary>
    public class DeadLetterTelemetryTests
    {
        private const string Event = "juice.delivery.dead_lettered";

        private static DeliveryPolicy Policy(int maxRetries) => DeliveryPolicy.Default with { MaxRetryAttempts = maxRetries };

        private static async Task<(Activity Span, List<Metric> Metrics)> RunAsync(OutboxDelivery delivery, int maxRetries, Exception failure)
        {
            var spans = new LockedList<Activity>();
            var metrics = new List<Metric>();
            using var tracer = Sdk.CreateTracerProviderBuilder().AddJuiceInstrumentation().AddInMemoryExporter(spans).Build();
            using var meter = Sdk.CreateMeterProviderBuilder().AddJuiceInstrumentation().AddInMemoryExporter(metrics).Build();
            using var rig = new WorkerRig(Policy(maxRetries), publishFailure: failure);
            rig.Intent.Next = [delivery];

            await rig.Worker.ExecuteAsync(default);

            meter.ForceFlush();
            return (spans.Snapshot().Single(a => a.OperationName == "deliver fake"), metrics.ToList());
        }

        private static long DeadLetteredErrors(List<Metric> metrics)
            => Points.Of(metrics, "juice.outbox.errors").Where(p => p.Tags.ContainsKey(Event)).Sum(p => p.Count);

        private static void ShouldBeDeadLettered(Activity span, List<Metric> metrics)
        {
            span.Events.Should().Contain(e => e.Name == Event);
            Points.Of(metrics, "juice.outbox.errors").Should().ContainSingle(p => p.Tags.ContainsKey(Event))
                .Which.Tags[Event].Should().Be(true);
        }

        [Fact]
        public async Task Final_attempt_adds_dead_lettered_event_Async()
        {
            // stored 2 + the claim = attempt 3 of 3
            var (span, metrics) = await RunAsync(WorkerRig.Delivery(DeliveryState.Failed, 2), 3, new InvalidOperationException("down"));

            ShouldBeDeadLettered(span, metrics);
        }

        [Fact]
        public async Task Earlier_attempt_is_not_dead_lettered_Async()
        {
            var (span, metrics) = await RunAsync(WorkerRig.Delivery(DeliveryState.Failed, 1), 3, new InvalidOperationException("down"));

            span.Events.Should().NotContain(e => e.Name == Event);
            DeadLetteredErrors(metrics).Should().Be(0);
            MetricValues.Sum(metrics, "juice.outbox.errors", "juice.publisher", "fake").Should().Be(1);
        }

        [Fact]
        public async Task Zero_retries_dead_letters_first_failure_Async()
        {
            var (span, metrics) = await RunAsync(WorkerRig.Delivery(DeliveryState.NotPublished, 0), 0, new InvalidOperationException("down"));

            ShouldBeDeadLettered(span, metrics);
        }

        [Fact]
        public async Task Deferred_is_never_dead_lettered_Async()
        {
            var (span, metrics) = await RunAsync(WorkerRig.Delivery(DeliveryState.Failed, 2), 3, new DeliveryDeferredException("not yet"));

            span.Events.Should().NotContain(e => e.Name == Event);
            DeadLetteredErrors(metrics).Should().Be(0);
        }

        [Fact]
        public async Task Abandon_adds_event_Async()
        {
            // reclaimed after 3 stored retries: attempt 4 of 3 is not sent
            var (span, metrics) = await RunAsync(WorkerRig.Delivery(DeliveryState.InProgress, 3), 3, new InvalidOperationException("never sent"));

            span.GetTagItem("juice.delivery.outcome").Should().Be("abandoned");
            ShouldBeDeadLettered(span, metrics);
        }

        [Fact]
        public async Task Reclaimed_final_attempt_dead_letters_Async()
        {
            // reclaimed with 2 stored retries: attempt 3 of 3 is sent and fails
            var (span, metrics) = await RunAsync(WorkerRig.Delivery(DeliveryState.InProgress, 2), 3, new InvalidOperationException("down"));

            span.GetTagItem("juice.delivery.outcome").Should().Be("failed");
            ShouldBeDeadLettered(span, metrics);
        }


        [Theory]
        [InlineData(3, false)]
        [InlineData(4, true)]
        public async Task Failed_reclaim_dead_letters_only_on_the_last_attempt_Async(int storedRetries, bool deadLettered)
        {
            var spans = new LockedList<Activity>();
            var metrics = new List<Metric>();
            using var tracer = Sdk.CreateTracerProviderBuilder().AddJuiceInstrumentation().AddInMemoryExporter(spans).Build();
            using var meter = Sdk.CreateMeterProviderBuilder().AddJuiceInstrumentation().AddInMemoryExporter(metrics).Build();
            using var rig = new WorkerRig(Policy(4));
            rig.Repository.ReclaimFailure = new InvalidOperationException("db down");
            var trace = ActivityTraceId.CreateRandom();
            var messageSpan = ActivitySpanId.CreateRandom();
            rig.Intent.Next = [WorkerRig.Delivery(DeliveryState.InProgress, storedRetries, $"00-{trace}-{messageSpan}-01")];

            await rig.Worker.ExecuteAsync(TestContext.Current.CancellationToken);

            meter.ForceFlush();
            DeadLetteredErrors(metrics).Should().Be(deadLettered ? 1 : 0);
            var delivers = spans.Snapshot().Where(a => a.OperationName == "deliver fake").ToList();
            if (deadLettered)
            {
                // no attempt ran: the event gets a span of its own, in the trace of its message
                var deliver = delivers.Should().ContainSingle().Subject;
                deliver.TraceId.Should().Be(trace, "the deliver span joins the trace of its own message");
                deliver.ParentSpanId.Should().Be(messageSpan);
            }
            else
            {
                delivers.Should().BeEmpty();
            }
            spans.Snapshot().Any(a => a.Events.Any(e => e.Name == Event)).Should().Be(deadLettered);
        }
        [Fact]
        public async Task Outcome_tag_values_unchanged_Async()
        {
            (await RunAsync(WorkerRig.Delivery(DeliveryState.Failed, 2), 3, new InvalidOperationException("down")))
                .Span.GetTagItem("juice.delivery.outcome").Should().Be("failed");
            (await RunAsync(WorkerRig.Delivery(DeliveryState.NotPublished, 0), 3, new DeliveryDeferredException("later")))
                .Span.GetTagItem("juice.delivery.outcome").Should().Be("deferred");
        }
    }
}
