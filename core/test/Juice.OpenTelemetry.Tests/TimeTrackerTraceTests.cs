using System.Diagnostics;
using FluentAssertions;
using Juice.Measurement.Internal;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Juice.OpenTelemetry.Tests
{
    public class TimeTrackerTraceTests
    {
        private readonly ITestOutputHelper _output;

        public TimeTrackerTraceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static TracerProvider Trace(LockedList<Activity> spans) => Sdk.CreateTracerProviderBuilder()
            .AddSource(TestSources.Root.Name)
            .AddJuiceInstrumentation()
            .AddInMemoryExporter(spans)
            .Build()!;

        [Fact]
        public void Default_starts_root_span_outside_request()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Trace(spans);

            using (var tracker = new TimeTracker())
            using (tracker.BeginScope("work"))
            {
            }

            spans.Snapshot().Should().ContainSingle().Which.ParentSpanId.Should().Be(default(ActivitySpanId));
        }

        [Fact]
        public void RootSpans_false_starts_no_root_span()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Trace(spans);

            using (var tracker = new TimeTracker(rootSpans: false))
            using (tracker.BeginScope("work"))
            {
                Activity.Current.Should().BeNull();
            }

            spans.Snapshot().Should().BeEmpty();
        }

        [Fact]
        public void RootSpans_false_still_nests_under_request()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Trace(spans);

            using (var request = TestSources.Root.StartActivity("request")!)
            using (var tracker = new TimeTracker(rootSpans: false))
            using (tracker.BeginScope("work"))
            {
            }

            spans.Snapshot().Single(a => a.OperationName == "work").ParentId.Should().NotBeNull();
        }

        [Fact]
        public void RootSpans_false_keeps_records_and_checkpoints()
        {
            using var tracker = new TimeTracker(rootSpans: false);

            using (tracker.BeginScope("outer", "outer.id"))
            {
                tracker.Checkpoint("step");
            }

            tracker.GetScopes().Should().ContainSingle().Which.Name.Should().Be("outer");
            tracker.Records.OfType<Juice.Measurement.Internal.Checkpoint>().Should().ContainSingle().Which.Name.Should().Be("step");
            tracker.ToString().Should().Contain("outer").And.Contain("step");
        }

        [Fact]
        public async Task Scope_inside_poll_is_not_exported_Async()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Trace(spans);

            await Juice.Messaging.Diagnostics.Polling.PollAsync("w", ct =>
            {
                using var tracker = new TimeTracker(rootSpans: false);
                using (tracker.BeginScope("work"))
                {
                }
                return Task.FromResult(0);
            }, n => n > 0, TestContext.Current.CancellationToken);

            spans.Snapshot().Should().BeEmpty();
        }

        [Fact]
        public void Juice_instrumentation_should_collect_time_tracker_scopes()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Sdk.CreateTracerProviderBuilder()
                .AddSource(TestSources.Root.Name)
                .AddJuiceInstrumentation()
                .AddInMemoryExporter(spans)
                .Build()!;

            string records;
            using (var root = TestSources.Root.StartActivity("test")!)
            using (var tracker = new TimeTracker())
            {
                using (tracker.BeginScope("Saving integration events"))
                {
                    tracker.Checkpoint("SaveChanges");
                }
                records = tracker.ToString();
            }

            _output.WriteLine(records);
            _output.WriteLine("Exported spans:");
            foreach (var a in spans.Snapshot().OrderBy(a => a.StartTimeUtc))
            {
                _output.WriteLine($"  [{a.Source.Name}] {a.OperationName} [{a.SpanId}] parent={a.ParentSpanId} duration={a.Duration.TotalMilliseconds:F1}ms"
                    + string.Concat(a.Events.Select(e => $" event={e.Name}")));
            }

            var span = spans.Snapshot().Should().ContainSingle(a => a.OperationName == "Saving integration events").Subject;
            span.Source.Name.Should().Be(Juice.Measurement.TimeTrackerActivitySource.Name);
            span.Events.Select(e => e.Name).Should().Equal("SaveChanges");
        }
    }
}
