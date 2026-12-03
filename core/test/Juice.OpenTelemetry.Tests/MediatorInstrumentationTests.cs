using System.Diagnostics;
using FluentAssertions;
using Juice.MediatR;
using Juice.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Juice.OpenTelemetry.Tests
{
    public class MediatorInstrumentationTests
    {
        private readonly ITestOutputHelper _output;

        public MediatorInstrumentationTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        [InitializeMessageContext]
        public async Task Request_should_be_traced_under_the_current_span_Async()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Tracer(spans);
            using var provider = BuildServices();
            var mediator = provider.GetRequiredService<IMediator>();

            using var root = TestSources.Root.StartActivity("test")!;
            (await mediator.Send(new PingRequest("secret-text"))).Should().Be("pong:secret-text");

            var span = spans.Snapshot().Should().ContainSingle(a => a.TraceId == root.TraceId && a.OperationName == "mediator PingRequest").Subject;
            span.ParentSpanId.Should().Be(root.SpanId);
            span.Kind.Should().Be(ActivityKind.Internal);
            span.Status.Should().Be(ActivityStatusCode.Unset, "a successful span keeps the default status");
            span.GetTagItem("juice.component").Should().Be("mediator");
            span.GetTagItem("juice.operation").Should().Be("PingRequest");
            span.GetTagItem("juice.mediator.kind").Should().Be("request");
            span.GetTagItem("juice.correlation_id").Should().Be(Juice.Messaging.MessageContext.Current.CorrelationId);
            span.TagObjects.Should().NotContain(t => (t.Value as string ?? "").Contains("secret-text"), "request values are never recorded");
        }

        [Fact]
        public async Task Tracing_behavior_should_wrap_every_other_behavior_Async()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Tracer(spans);
            var observer = new BehaviorObserver();
            using var provider = BuildServices(services =>
            {
                services.AddSingleton(observer);
                // the earliest a user behavior can sit after the tracing behavior
                services.AddSingleton<IPipelineBehavior<PingRequest, string>, EarlyBehavior>();
            });

            await provider.GetRequiredService<IMediator>().Send(new PingRequest("order"));

            observer.CurrentActivity.Should().Be("mediator PingRequest");
        }

        [Fact]
        public async Task Failing_request_should_record_the_error_Async()
        {
            var spans = new LockedList<Activity>();
            var metrics = new List<Metric>();
            using var tracer = Tracer(spans);
            using var meter = Meter(metrics);
            using var provider = BuildServices();

            using var root = TestSources.Root.StartActivity("test")!;
            var act = async () => await provider.GetRequiredService<IMediator>().Send(new FailingRequest());
            await act.Should().ThrowAsync<InvalidOperationException>();

            var span = spans.Snapshot().Should().ContainSingle(a => a.TraceId == root.TraceId && a.OperationName == "mediator FailingRequest").Subject;
            span.Status.Should().Be(ActivityStatusCode.Error);
            span.StatusDescription.Should().Be("request failed (test)");
            span.Events.Should().ContainSingle(e => e.Name == "exception");

            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.errors", "juice.operation", "FailingRequest").Should().Be(1);
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "FailingRequest").Should().Be(1);
            MetricValues.Count(metrics, "juice.mediator.request.duration", "juice.operation", "FailingRequest").Should().Be(1);
        }

        [Fact]
        public async Task Requests_should_be_counted_by_type_Async()
        {
            var metrics = new List<Metric>();
            using var meter = Meter(metrics);
            using var provider = BuildServices();
            var mediator = provider.GetRequiredService<IMediator>();

            await mediator.Send(new PingRequest("1"));
            await mediator.Send(new PingRequest("2"));

            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "PingRequest").Should().Be(2);
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.outcome", "success").Should().BeGreaterThanOrEqualTo(2);
            MetricValues.Sum(metrics, "juice.mediator.errors", "juice.operation", "PingRequest").Should().Be(0);
            MetricValues.Count(metrics, "juice.mediator.request.duration", "juice.operation", "PingRequest").Should().Be(2);
            metrics.Single(m => m.Name == "juice.mediator.request.duration").Unit.Should().Be("s");
        }

        [Fact]
        public async Task Notification_should_be_traced_Async()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Tracer(spans);
            using var provider = BuildServices();

            using var root = TestSources.Root.StartActivity("test")!;
            await provider.GetRequiredService<IMediator>().Publish(new SomethingHappened());

            spans.Snapshot().Should().ContainSingle(a => a.TraceId == root.TraceId && a.OperationName == "mediator SomethingHappened")
                .Which.GetTagItem("juice.mediator.kind").Should().Be("notification");
        }

        [Fact]
        public async Task Options_should_skip_filtered_requests_and_notifications_Async()
        {
            var spans = new LockedList<Activity>();
            using var tracer = Tracer(spans);
            using var provider = BuildServices(configure: options =>
            {
                options.Filter = type => type != typeof(PingRequest);
                options.EnableNotificationInstrumentation = false;
            });
            var mediator = provider.GetRequiredService<IMediator>();

            using var root = TestSources.Root.StartActivity("test")!;
            await mediator.Send(new PingRequest("skip"));
            await mediator.Publish(new SomethingHappened());
            await mediator.Send(new VoidRequest());

            spans.Snapshot().Where(a => a.TraceId == root.TraceId).Select(a => a.OperationName)
                .Should().BeEquivalentTo("mediator VoidRequest");
        }

        [Fact]
        public async Task Mediator_should_work_without_a_listener_Async()
        {
            using var provider = BuildServices();

            (await provider.GetRequiredService<IMediator>().Send(new PingRequest("quiet"))).Should().Be("pong:quiet");
        }

        [Fact]
        public async Task Legacy_host_should_keep_names_units_and_descriptions_Async()
        {
            var metrics = new List<Metric>();
            using var meter = Meter(metrics);
            using var provider = BuildServices(); // AddJuiceOpenTelemetry() + AddJuiceInstrumentation() only

            await provider.GetRequiredService<IMediator>().Send(new PingRequest("legacy"));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await provider.GetRequiredService<IMediator>().Send(new FailingRequest()));

            meter.ForceFlush();
            var requests = metrics.Single(m => m.Name == "juice.mediator.requests");
            requests.Unit.Should().Be("{request}");
            requests.Description.Should().Be("Mediator requests and notifications handled.");
            var errors = metrics.Single(m => m.Name == "juice.mediator.errors");
            errors.Unit.Should().Be("{error}");
            errors.Description.Should().Be("Mediator requests and notifications that threw.");
            var duration = metrics.Single(m => m.Name == "juice.mediator.request.duration");
            duration.Unit.Should().Be("s");
            duration.Description.Should().Be("Duration of mediator requests and notifications, behaviors included.");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AddJuiceOpenTelemetry_and_AddMediatorTelemetry_should_count_once_Async(bool otelFirst)
        {
            var metrics = new List<Metric>();
            var spans = new LockedList<Activity>();
            using var meter = Meter(metrics);
            using var tracer = Tracer(spans);
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddMediatR(b => b.RegisterServicesFromAssemblyContaining<MediatorInstrumentationTests>(includeNonPublicTypes: false));
            if (otelFirst)
            {
                collection.AddJuiceOpenTelemetry();
                collection.AddMediatorTelemetry();
            }
            else
            {
                collection.AddMediatorTelemetry();
                collection.AddJuiceOpenTelemetry();
            }
            using var provider = collection.BuildServiceProvider();

            using var root = TestSources.Root.StartActivity("test")!;
            await provider.GetRequiredService<IMediator>().Send(new PingRequest("once"));

            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "PingRequest").Should().Be(1);
            MetricValues.Count(metrics, "juice.mediator.request.duration", "juice.operation", "PingRequest").Should().Be(1);
            spans.Snapshot().Where(a => a.TraceId == root.TraceId && a.OperationName == "mediator PingRequest").Should().ContainSingle();
        }

        [Fact]
        public async Task JuiceOpenTelemetryOptions_should_still_disable_and_filter_Async()
        {
            var metrics = new List<Metric>();
            using var meter = Meter(metrics);

            using (var provider = BuildServices(configure: o => o.Filter = t => t != typeof(PingRequest)))
            {
                await provider.GetRequiredService<IMediator>().Send(new PingRequest("filtered"));
                await provider.GetRequiredService<IMediator>().Send(new VoidRequest());
            }
            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "PingRequest").Should().Be(0);
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "VoidRequest").Should().Be(1);

            using (var provider = BuildServices(configure: o => o.EnableMediatorInstrumentation = false))
            {
                await provider.GetRequiredService<IMediator>().Send(new FailedResultRequest());
            }
            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "FailedResultRequest").Should().Be(0);
        }

        [Fact]
        public async Task Both_option_types_should_combine_with_and_Async()
        {
            var metrics = new List<Metric>();
            using var meter = Meter(metrics);
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddMediatR(b => b.RegisterServicesFromAssemblyContaining<MediatorInstrumentationTests>(includeNonPublicTypes: false));
            collection.AddMediatorTelemetry(o => o.Filter = t => t != typeof(VoidRequest));
            collection.AddJuiceOpenTelemetry(o => o.Filter = t => t != typeof(PingRequest));
            using var provider = collection.BuildServiceProvider();
            var mediator = provider.GetRequiredService<IMediator>();

            await mediator.Send(new PingRequest("and"));
            await mediator.Send(new VoidRequest());
            await mediator.Send(new FailedResultRequest());

            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "PingRequest").Should().Be(0, "the OpenTelemetry filter rejects it");
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "VoidRequest").Should().Be(0, "the mediator filter rejects it");
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.operation", "FailedResultRequest").Should().Be(1);
        }

        [Fact]
        public async Task Failed_result_should_export_outcome_failed_and_error_status_Async()
        {
            var spans = new LockedList<Activity>();
            var metrics = new List<Metric>();
            using var tracer = Tracer(spans);
            using var meter = Meter(metrics);
            using var provider = BuildServices();

            using var root = TestSources.Root.StartActivity("test")!;
            (await provider.GetRequiredService<IMediator>().Send(new FailedResultRequest())).Succeeded.Should().BeFalse();

            var span = spans.Snapshot().Should().ContainSingle(a => a.TraceId == root.TraceId && a.OperationName == "mediator FailedResultRequest").Subject;
            span.Status.Should().Be(ActivityStatusCode.Error);
            span.StatusDescription.Should().Be("Operation result not succeeded");
            span.GetTagItem("juice.outcome").Should().Be("failed");
            span.Events.Should().BeEmpty();
            span.TagObjects.Select(t => t.Value?.ToString() ?? "").Should().NotContain(v => v.Contains("secret-message"));

            meter.ForceFlush();
            MetricValues.Sum(metrics, "juice.mediator.requests", "juice.outcome", "failed").Should().BeGreaterThanOrEqualTo(1);
            MetricValues.Sum(metrics, "juice.mediator.errors", "juice.operation", "FailedResultRequest").Should().Be(0);
        }

        // ─── helpers ───────────────────────────────────────────────────────────

        private ServiceProvider BuildServices(Action<IServiceCollection>? services = null,
            Action<JuiceOpenTelemetryOptions>? configure = null)
        {
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddTestOutputLogger(_output));
            collection.AddMediatR(b => b.RegisterServicesFromAssemblyContaining<MediatorInstrumentationTests>(includeNonPublicTypes: false));
            collection.AddJuiceOpenTelemetry(configure);
            services?.Invoke(collection);
            return collection.BuildServiceProvider();
        }

        private static TracerProvider Tracer(ICollection<Activity> spans)
            => Sdk.CreateTracerProviderBuilder()
                .AddSource(TestSources.Root.Name)
                .AddJuiceInstrumentation()
                .AddInMemoryExporter(spans)
                .Build()!;

        private static MeterProvider Meter(ICollection<Metric> metrics)
            => Sdk.CreateMeterProviderBuilder()
                .AddJuiceInstrumentation()
                .AddInMemoryExporter(metrics)
                .Build()!;
    }

    public sealed record PingRequest(string Text) : MessageBase, IRequest<string>;

    public sealed class PingHandler : IRequestHandler<PingRequest, string>
    {
        public ValueTask<string> Handle(PingRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult("pong:" + request.Text);
    }

    public sealed record VoidRequest : MessageBase, IRequest;

    public sealed class VoidHandler : IRequestHandler<VoidRequest>
    {
        public ValueTask Handle(VoidRequest request, CancellationToken cancellationToken) => default;
    }

    public sealed record FailingRequest : MessageBase, IRequest;

    public sealed class FailingHandler : IRequestHandler<FailingRequest>
    {
        public ValueTask Handle(FailingRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("request failed (test)");
    }

    public sealed record FailedResultRequest : MessageBase, IRequest<IOperationResult>;

    public sealed class FailedResultHandler : IRequestHandler<FailedResultRequest, IOperationResult>
    {
        public ValueTask<IOperationResult> Handle(FailedResultRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(OperationResult.Failed("secret-message"));
    }

    public sealed record SomethingHappened: MessageBase, INotification;

    public sealed class SomethingHappenedHandler : INotificationHandler<SomethingHappened>
    {
        public ValueTask Handle(SomethingHappened notification, CancellationToken cancellationToken = default) => default;
    }

    internal sealed class BehaviorObserver
    {
        public string? CurrentActivity { get; set; }
    }

    internal sealed class EarlyBehavior(BehaviorObserver observer) : IPipelineBehavior<PingRequest, string>
    {
        public int Order => int.MinValue + 1;

        public ValueTask<string> Handle(PingRequest request, RequestHandlerDelegate<PingRequest, string> next, CancellationToken cancellationToken)
        {
            observer.CurrentActivity = Activity.Current?.OperationName;
            return next.Invoke(request, cancellationToken);
        }
    }
}
