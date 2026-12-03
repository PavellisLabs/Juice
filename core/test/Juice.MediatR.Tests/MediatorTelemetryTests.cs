using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Juice.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Juice.MediatR.Tests
{
    /// <summary>
    /// The mediator telemetry in Juice.MediatR: no OpenTelemetry package here, only a <see cref="MeterListener"/> and an
    /// <see cref="ActivityListener"/> on the <c>Juice</c> meter and source. Shares a collection with the other listener tests
    /// so no other listener makes the "unobserved" case observed.
    /// </summary>
    [Collection(JuiceTelemetryCollection.Name)]
    public class MediatorTelemetryTests
    {
        // ─── success / failed / error ──────────────────────────────────────────

        [Fact]
        public async Task Success_request_should_count_once_with_outcome_success()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            (await Send(provider, new TOkRequest())).Should().Be("ok");

            recorder.Sum("juice.mediator.requests", "TOkRequest", "juice.outcome", "success").Should().Be(1);
            recorder.Count("juice.mediator.request.duration", "TOkRequest", "juice.outcome", "success").Should().Be(1);
            recorder.Sum("juice.mediator.errors", "TOkRequest").Should().Be(0);
            recorder.Sum("juice.mediator.requests", "TOkRequest").Should().Be(1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Failed_operation_result_should_count_once_with_outcome_failed(bool generic)
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            if (generic)
            {
                (await Send(provider, new TFailedGenericRequest())).Succeeded.Should().BeFalse();
            }
            else
            {
                (await Send(provider, new TFailedRequest())).Succeeded.Should().BeFalse();
            }

            var op = generic ? "TFailedGenericRequest" : "TFailedRequest";
            recorder.Sum("juice.mediator.requests", op, "juice.outcome", "failed").Should().Be(1);
            recorder.Count("juice.mediator.request.duration", op, "juice.outcome", "failed").Should().Be(1);
            recorder.Sum("juice.mediator.requests", op).Should().Be(1);
            recorder.Sum("juice.mediator.errors", op).Should().Be(0, "a returned failure is not a throw");
        }

        [Fact]
        public async Task Throwing_request_should_count_once_with_outcome_error()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            var act = async () => await Send(provider, new TThrowingRequest());
            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(TThrowingHandler.Thrown);

            recorder.Sum("juice.mediator.requests", "TThrowingRequest", "juice.outcome", "error").Should().Be(1);
            recorder.Sum("juice.mediator.requests", "TThrowingRequest", "error.type", typeof(InvalidOperationException).FullName!).Should().Be(1);
            recorder.Sum("juice.mediator.errors", "TThrowingRequest").Should().Be(1);
            recorder.Points("juice.mediator.errors", "TThrowingRequest").Should().OnlyContain(p => !p.Tags.ContainsKey("juice.outcome"),
                "the errors series keeps the tags it had");
            recorder.Points("juice.mediator.errors", "TThrowingRequest").Should().OnlyContain(p => p.Tags.ContainsKey("error.type"));
        }

        [Fact]
        public async Task Void_request_and_notification_should_never_be_failed()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            await Send(provider, new TVoidRequest());
            await Publish(provider, new TNotification());
            await Send(provider, new TVoidThrowingRequest()).AsTask().ContinueWith(_ => { });
            await Publish(provider, new TThrowingNotification()).AsTask().ContinueWith(_ => { });

            foreach (var op in new[] { "TVoidRequest", "TNotification" })
            {
                recorder.Sum("juice.mediator.requests", op, "juice.outcome", "success").Should().Be(1);
                recorder.Sum("juice.mediator.requests", op).Should().Be(1);
            }
            foreach (var op in new[] { "TVoidThrowingRequest", "TThrowingNotification" })
            {
                recorder.Sum("juice.mediator.requests", op, "juice.outcome", "error").Should().Be(1);
                recorder.Sum("juice.mediator.requests", op).Should().Be(1);
                recorder.Sum("juice.mediator.errors", op).Should().Be(1);
            }
            recorder.Points("juice.mediator.requests").Where(p => p.Tags["juice.operation"] is "TVoidRequest" or "TNotification" or "TVoidThrowingRequest" or "TThrowingNotification")
                .Should().OnlyContain(p => (string)p.Tags["juice.outcome"]! != "failed");
        }

        [Fact]
        public async Task Null_result_should_be_success()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            (await Send(provider, new TNullRequest())).Should().BeNull();

            recorder.Sum("juice.mediator.requests", "TNullRequest", "juice.outcome", "success").Should().Be(1);
        }

        [Fact]
        public async Task Object_typed_response_holding_failed_result_should_be_failed()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            (await Send(provider, new TObjectRequest(failed: true))).Should().BeAssignableTo<IOperationResult>();
            (await Send(provider, new TObjectRequest(failed: false))).Should().Be("text");

            recorder.Sum("juice.mediator.requests", "TObjectRequest", "juice.outcome", "failed").Should().Be(1);
            recorder.Sum("juice.mediator.requests", "TObjectRequest", "juice.outcome", "success").Should().Be(1);
        }

        // ─── registration ──────────────────────────────────────────────────────

        [Fact]
        public async Task Registering_through_every_path_should_count_once()
        {
            using var recorder = new TelemetryRecorder();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatorTelemetry();
            services.AddMediatorTelemetry();
            services.AddMediatR(b => b.AddTelemetry()
                .RegisterServicesFromAssembly(typeof(IMediator).Assembly, includeNonPublicTypes: true));
            services.AddMediatorTelemetry();
            AddHandlers(services);
            using var provider = services.BuildServiceProvider();

            await Send(provider, new TOkRequest());
            await Send(provider, new TVoidRequest());
            await Publish(provider, new TNotification());

            recorder.Sum("juice.mediator.requests", "TOkRequest").Should().Be(1);
            recorder.Sum("juice.mediator.requests", "TVoidRequest").Should().Be(1);
            recorder.Sum("juice.mediator.requests", "TNotification").Should().Be(1);
            recorder.Spans("TOkRequest").Should().HaveCount(1);
        }

        [Fact]
        public async Task Meter_listener_only_host_should_receive_requests_and_duration()
        {
            // no ActivityListener and no OpenTelemetry SDK in this host
            using var recorder = new TelemetryRecorder(spans: false);
            using var provider = Build();

            await Send(provider, new TOkRequest());

            recorder.Sum("juice.mediator.requests", "TOkRequest", "juice.outcome", "success").Should().Be(1);
            recorder.Count("juice.mediator.request.duration", "TOkRequest").Should().Be(1);
            recorder.Spans("TOkRequest").Should().BeEmpty();
        }

        // ─── span ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task Failed_span_should_have_error_status_with_fixed_description()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            await Send(provider, new TFailedRequest());

            var span = recorder.Spans("TFailedRequest").Should().ContainSingle().Subject;
            span.Status.Should().Be(ActivityStatusCode.Error);
            span.StatusDescription.Should().Be("Operation result not succeeded");
            span.GetTagItem("juice.outcome").Should().Be("failed");
            span.Events.Should().BeEmpty("no exception event for a returned failure");
            span.TagObjects.Select(t => t.Value?.ToString() ?? "").Should().NotContain(v => v.Contains("secret") || v.Contains("script"));
            (span.StatusDescription ?? "").Should().NotContain("secret");
        }

        [Fact]
        public async Task Success_and_error_spans_should_carry_the_outcome()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            await Send(provider, new TOkRequest());
            await Send(provider, new TThrowingRequest()).AsTask().ContinueWith(_ => { });

            var ok = recorder.Spans("TOkRequest").Should().ContainSingle().Subject;
            ok.Status.Should().Be(ActivityStatusCode.Unset);
            ok.GetTagItem("juice.outcome").Should().Be("success");
            var error = recorder.Spans("TThrowingRequest").Should().ContainSingle().Subject;
            error.Status.Should().Be(ActivityStatusCode.Error);
            error.GetTagItem("juice.outcome").Should().Be("error");
            error.Events.Should().ContainSingle(e => e.Name == "exception");
        }

        [Fact]
        public async Task Unobserved_mediator_should_create_no_activity_and_record_nothing()
        {
            using var provider = Build();
            TObservingHandler.Seen = "not run";

            // a meter listener exists but enables no Juice instrument, and no activity listener: nothing observes the mediator
            using (var idle = new TelemetryRecorder(spans: false, enable: false))
            {
                Diagnostics.MediatorTelemetry.IsObserved.Should().BeFalse();
                (await Send(provider, new TObservingRequest())).Should().Be("done");
                TObservingHandler.Seen.Should().BeNull("Activity.Current stays null: no span was started");
                idle.Points("juice.mediator.requests", "TObservingRequest").Should().BeEmpty();
                idle.Points("juice.mediator.request.duration", "TObservingRequest").Should().BeEmpty();
            }

            // observed again once a listener enables the instruments: the same handler runs inside the span
            using var recorder = new TelemetryRecorder();
            Diagnostics.MediatorTelemetry.IsObserved.Should().BeTrue();
            await Send(provider, new TObservingRequest());
            TObservingHandler.Seen.Should().Be("mediator TObservingRequest");
            recorder.Sum("juice.mediator.requests", "TObservingRequest").Should().Be(1);
        }

        [Fact]
        public async Task Scanning_the_Juice_MediatR_assembly_without_AddTelemetry_should_not_register_telemetry()
        {
            using var recorder = new TelemetryRecorder();
            var services = new ServiceCollection();
            services.AddLogging(); // no AddOptions<MediatorTelemetryOptions>(), no AddTelemetry()
            services.AddMediatR(b => b.RegisterServicesFromAssembly(typeof(IMediator).Assembly, includeNonPublicTypes: true));
            AddHandlers(services);
            using var provider = services.BuildServiceProvider();

            services.Should().NotContain(d => d.ImplementationType != null && d.ImplementationType.Namespace == "Juice.MediatR.Diagnostics");
            (await Send(provider, new TOkRequest())).Should().Be("ok");
            await Send(provider, new TVoidRequest());
            await Publish(provider, new TNotification());

            recorder.Points("juice.mediator.requests", "TOkRequest").Should().BeEmpty("telemetry is opt-in");
            recorder.Points("juice.mediator.requests", "TVoidRequest").Should().BeEmpty();
            recorder.Points("juice.mediator.requests", "TNotification").Should().BeEmpty();
            recorder.Spans("TOkRequest").Should().BeEmpty();
        }

        [Fact]
        public async Task Nullable_struct_response_holding_a_failed_result_should_be_failed()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            (await Send(provider, new TStructRequest(succeeded: false))).Should().NotBeNull();
            (await Send(provider, new TStructRequest(succeeded: true))).Should().NotBeNull();

            recorder.Sum("juice.mediator.requests", "TStructRequest", "juice.outcome", "failed").Should().Be(1);
            recorder.Sum("juice.mediator.requests", "TStructRequest", "juice.outcome", "success").Should().Be(1);
        }

        // ─── options ───────────────────────────────────────────────────────────

        [Fact]
        public async Task Options_should_disable_requests_notifications_and_filter_types()
        {
            using var recorder = new TelemetryRecorder();

            using (var provider = Build(o => o.Filter = t => t != typeof(TOkRequest)))
            {
                await Send(provider, new TOkRequest());
                await Send(provider, new TVoidRequest());
            }
            recorder.Sum("juice.mediator.requests", "TOkRequest").Should().Be(0, "filtered out");
            recorder.Sum("juice.mediator.requests", "TVoidRequest").Should().Be(1);
            recorder.Spans("TOkRequest").Should().BeEmpty();

            using (var provider = Build(o => o.EnableNotifications = false))
            {
                await Publish(provider, new TNotification());
                await Send(provider, new TNullRequest());
            }
            recorder.Sum("juice.mediator.requests", "TNotification").Should().Be(0, "notifications disabled");
            recorder.Sum("juice.mediator.requests", "TNullRequest").Should().Be(1);

            using (var provider = Build(o => o.Enabled = false))
            {
                await Send(provider, new TObjectRequest(false));
                await Publish(provider, new TNotification());
            }
            recorder.Sum("juice.mediator.requests", "TObjectRequest").Should().Be(0, "disabled");
            recorder.Sum("juice.mediator.requests", "TNotification").Should().Be(0);
        }

        // ─── concurrency, tags, semantics, order ───────────────────────────────

        [Fact]
        public async Task Concurrent_requests_should_partition_exactly()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            await Task.WhenAll(Enumerable.Range(0, 300).Select(i => Task.Run(async () =>
            {
                try
                {
                    await Send(provider, new TConcurrentRequest(i % 3));
                }
                catch (InvalidOperationException)
                {
                }
            })));

            recorder.Sum("juice.mediator.requests", "TConcurrentRequest").Should().Be(300);
            recorder.Sum("juice.mediator.requests", "TConcurrentRequest", "juice.outcome", "success").Should().Be(100);
            recorder.Sum("juice.mediator.requests", "TConcurrentRequest", "juice.outcome", "failed").Should().Be(100);
            recorder.Sum("juice.mediator.requests", "TConcurrentRequest", "juice.outcome", "error").Should().Be(100);
            recorder.Sum("juice.mediator.errors", "TConcurrentRequest").Should().Be(100);
            recorder.Count("juice.mediator.request.duration", "TConcurrentRequest").Should().Be(300);
            recorder.Spans("TConcurrentRequest").Should().HaveCount(300);
        }

        [Fact]
        public async Task Tags_should_be_bounded()
        {
            using var recorder = new TelemetryRecorder();
            using var provider = Build();

            await Send(provider, new TOkRequest());
            await Send(provider, new TFailedRequest());
            await Send(provider, new TThrowingRequest()).AsTask().ContinueWith(_ => { });

            var ops = new[] { "TOkRequest", "TFailedRequest", "TThrowingRequest" };
            foreach (var name in new[] { "juice.mediator.requests", "juice.mediator.request.duration" })
            {
                foreach (var op in ops)
                {
                    var keys = recorder.Points(name, op).Select(p => p.Tags.Keys.OrderBy(k => k).ToArray()).Distinct(new SequenceComparer()).ToList();
                    var expected = op == "TThrowingRequest"
                        ? new[] { "error.type", "juice.mediator.kind", "juice.operation", "juice.outcome" }
                        : new[] { "juice.mediator.kind", "juice.operation", "juice.outcome" };
                    keys.Should().ContainSingle().Which.Should().Equal(expected);
                }
            }
            recorder.Points("juice.mediator.errors", "TThrowingRequest").Single().Tags.Keys.Should().BeEquivalentTo(
                ["error.type", "juice.mediator.kind", "juice.operation"]);
            recorder.Points("juice.mediator.requests", "TFailedRequest").SelectMany(p => p.Tags.Values)
                .Select(v => v?.ToString() ?? "").Should().NotContain(v => v.Contains("secret"));
        }

        [Fact]
        public async Task Exception_converted_by_OperationExceptionBehavior_should_count_failed_not_error()
        {
            using var recorder = new TelemetryRecorder();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatR(b => b.AddTelemetry().AddOperationLoggingBehavior());
            AddHandlers(services);
            using var provider = services.BuildServiceProvider();

            (await Send(provider, new TConvertedRequest())).Succeeded.Should().BeFalse();

            recorder.Sum("juice.mediator.requests", "TConvertedRequest", "juice.outcome", "failed").Should().Be(1);
            recorder.Sum("juice.mediator.errors", "TConvertedRequest").Should().Be(0, "the behavior turned the throw into a failed result");
        }

        [Fact]
        public async Task Telemetry_behavior_should_wrap_idempotency_and_transaction_orders()
        {
            using var recorder = new TelemetryRecorder();
            var seen = new List<string?>();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatR(b => b.AddTelemetry());
            AddHandlers(services);
            services.AddSingleton<IPipelineBehavior<TOrderRequest, string>>(new RecordingBehavior(int.MinValue + 10, seen));
            services.AddSingleton<IPipelineBehavior<TOrderRequest, string>>(new LateRecordingBehavior(int.MaxValue - 20, seen));
            using var provider = services.BuildServiceProvider();

            await Send(provider, new TOrderRequest());

            seen.Should().Equal("mediator TOrderRequest", "mediator TOrderRequest");
        }

        // ─── helpers ───────────────────────────────────────────────────────────

        private static ServiceProvider Build(Action<MediatorTelemetryOptions>? configure = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatR(b => b.AddTelemetry(configure));
            AddHandlers(services);
            return services.BuildServiceProvider();
        }

        private static void AddHandlers(IServiceCollection services)
        {
            services.AddTransient<IRequestHandler<TOkRequest, string>, TOkHandler>();
            services.AddTransient<IRequestHandler<TFailedRequest, IOperationResult>, TFailedHandler>();
            services.AddTransient<IRequestHandler<TFailedGenericRequest, IOperationResult<int>>, TFailedGenericHandler>();
            services.AddTransient<IRequestHandler<TThrowingRequest, string>, TThrowingHandler>();
            services.AddTransient<IRequestHandler<TVoidRequest>, TVoidHandler>();
            services.AddTransient<IRequestHandler<TVoidThrowingRequest>, TVoidThrowingHandler>();
            services.AddTransient<INotificationHandler<TNotification>, TNotificationHandler>();
            services.AddTransient<INotificationHandler<TThrowingNotification>, TThrowingNotificationHandler>();
            services.AddTransient<IRequestHandler<TNullRequest, IOperationResult?>, TNullHandler>();
            services.AddTransient<IRequestHandler<TObjectRequest, object>, TObjectHandler>();
            services.AddTransient<IRequestHandler<TStructRequest, TStructResult?>, TStructHandler>();
            services.AddTransient<IRequestHandler<TObservingRequest, string>, TObservingHandler>();
            services.AddTransient<IRequestHandler<TConcurrentRequest, IOperationResult>, TConcurrentHandler>();
            services.AddTransient<IRequestHandler<TConvertedRequest, IOperationResult>, TConvertedHandler>();
            services.AddTransient<IRequestHandler<TOrderRequest, string>, TOrderHandler>();
        }

        private static async ValueTask<T> Send<T>(IServiceProvider provider, IRequest<T> request)
        {
            using var scope = provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(request);
        }

        private static async ValueTask Send<T>(IServiceProvider provider, T request) where T : IRequest
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(request);
        }

        private static async ValueTask Publish(IServiceProvider provider, INotification notification)
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IMediator>().Publish(notification);
        }

        private sealed class SequenceComparer : IEqualityComparer<string[]>
        {
            public bool Equals(string[]? x, string[]? y) => x!.SequenceEqual(y!);
            public int GetHashCode(string[] obj) => string.Join("|", obj).GetHashCode();
        }

        // two types: the mediator keeps one behavior instance per type
        private sealed class LateRecordingBehavior(int order, List<string?> seen) : RecordingBehavior(order, seen);

        private class RecordingBehavior(int order, List<string?> seen) : IPipelineBehavior<TOrderRequest, string>
        {
            public int Order => order;

            public ValueTask<string> Handle(TOrderRequest request, RequestHandlerDelegate<TOrderRequest, string> next, CancellationToken cancellationToken)
            {
                lock (seen) seen.Add(Activity.Current?.OperationName);
                return next.Invoke(request, cancellationToken);
            }
        }
    }

    // ─── requests: each test type has its own name so listeners can tell tests apart ───

    public record TOkRequest : MessageBase, IRequest<string>;
    public class TOkHandler : IRequestHandler<TOkRequest, string>
    {
        public ValueTask<string> Handle(TOkRequest request, CancellationToken cancellationToken) => new("ok");
    }

    public record TFailedRequest : MessageBase, IRequest<IOperationResult>;
    public class TFailedHandler : IRequestHandler<TFailedRequest, IOperationResult>
    {
        public ValueTask<IOperationResult> Handle(TFailedRequest request, CancellationToken cancellationToken)
            => new(OperationResult.Failed("<script>\r\n\u0001secret"));
    }

    public record TFailedGenericRequest : MessageBase, IRequest<IOperationResult<int>>;
    public class TFailedGenericHandler : IRequestHandler<TFailedGenericRequest, IOperationResult<int>>
    {
        public ValueTask<IOperationResult<int>> Handle(TFailedGenericRequest request, CancellationToken cancellationToken)
            => new(OperationResult.Failed<int>("<script>\r\n\u0001secret"));
    }

    public record TThrowingRequest : MessageBase, IRequest<string>;
    public class TThrowingHandler : IRequestHandler<TThrowingRequest, string>
    {
        public static readonly InvalidOperationException Thrown = new("boom (test)");
        public ValueTask<string> Handle(TThrowingRequest request, CancellationToken cancellationToken) => throw Thrown;
    }

    public record TVoidRequest : MessageBase, IRequest;
    public class TVoidHandler : IRequestHandler<TVoidRequest>
    {
        public ValueTask Handle(TVoidRequest request, CancellationToken cancellationToken) => default;
    }

    public record TVoidThrowingRequest : MessageBase, IRequest;
    public class TVoidThrowingHandler : IRequestHandler<TVoidThrowingRequest>
    {
        public ValueTask Handle(TVoidThrowingRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException("void boom");
    }

    public record TNotification : MessageBase, INotification;
    public class TNotificationHandler : INotificationHandler<TNotification>
    {
        public ValueTask Handle(TNotification notification, CancellationToken cancellationToken = default) => default;
    }

    public record TThrowingNotification : MessageBase, INotification;
    public class TThrowingNotificationHandler : INotificationHandler<TThrowingNotification>
    {
        public ValueTask Handle(TThrowingNotification notification, CancellationToken cancellationToken = default) => throw new InvalidOperationException("notification boom");
    }

    public record TNullRequest : MessageBase, IRequest<IOperationResult?>;
    public class TNullHandler : IRequestHandler<TNullRequest, IOperationResult?>
    {
        public ValueTask<IOperationResult?> Handle(TNullRequest request, CancellationToken cancellationToken) => new((IOperationResult?)null);
    }

    public record TObjectRequest(bool failed) : MessageBase, IRequest<object>;
    public class TObjectHandler : IRequestHandler<TObjectRequest, object>
    {
        public ValueTask<object> Handle(TObjectRequest request, CancellationToken cancellationToken)
            => new(request.failed ? OperationResult.Failed("object typed") : "text");
    }

    public readonly struct TStructResult(bool succeeded) : IOperationResult
    {
        public string? Message => "<script>secret";
        public string? StackTrace => null;
        public bool Succeeded => succeeded;
        public Juice.Operation.OperationalFailure Failure => Juice.Operation.OperationalFailure.None;
        public Exception? Exception => null;
        public void ThrowIfNotSucceeded() { }
    }

    public record TStructRequest(bool succeeded) : MessageBase, IRequest<TStructResult?>;
    public class TStructHandler : IRequestHandler<TStructRequest, TStructResult?>
    {
        public ValueTask<TStructResult?> Handle(TStructRequest request, CancellationToken cancellationToken) => new(new TStructResult(request.succeeded));
    }

    public record TObservingRequest : MessageBase, IRequest<string>;
    public class TObservingHandler : IRequestHandler<TObservingRequest, string>
    {
        public static string? Seen;
        public ValueTask<string> Handle(TObservingRequest request, CancellationToken cancellationToken)
        {
            Seen = Activity.Current?.OperationName;
            return new("done");
        }
    }

    /// <summary>Mode 0 succeeds, 1 returns a failure, 2 throws.</summary>
    public record TConcurrentRequest(int Mode) : MessageBase, IRequest<IOperationResult>;
    public class TConcurrentHandler : IRequestHandler<TConcurrentRequest, IOperationResult>
    {
        public async ValueTask<IOperationResult> Handle(TConcurrentRequest request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return request.Mode switch
            {
                0 => OperationResult.Success,
                1 => OperationResult.Failed("failed (test)"),
                _ => throw new InvalidOperationException("boom (test)")
            };
        }
    }

    public record TConvertedRequest : MessageBase, IRequest<IOperationResult>;
    public class TConvertedHandler : IRequestHandler<TConvertedRequest, IOperationResult>
    {
        public ValueTask<IOperationResult> Handle(TConvertedRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException("converted");
    }

    public record TOrderRequest : MessageBase, IRequest<string>;
    public class TOrderHandler : IRequestHandler<TOrderRequest, string>
    {
        public ValueTask<string> Handle(TOrderRequest request, CancellationToken cancellationToken) => new("order");
    }

    // ─── listeners ─────────────────────────────────────────────────────────────

    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class JuiceTelemetryCollection
    {
        public const string Name = "Juice telemetry listeners";
    }

    public sealed record TelemetryPoint(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

    /// <summary>
    /// A <see cref="MeterListener"/> on the <c>Juice</c> meter and, optionally, an <see cref="ActivityListener"/> on the
    /// <c>Juice</c> source. No OpenTelemetry package involved.
    /// </summary>
    public sealed class TelemetryRecorder : IDisposable
    {
        private readonly List<TelemetryPoint> _points = new();
        private readonly List<Activity> _spans = new();
        private readonly MeterListener _meters = new();
        private readonly List<Instrument> _enabled = new();
        private readonly ActivityListener? _activities;

        public TelemetryRecorder(bool spans = true, string prefix = "juice.mediator.", bool enable = true)
        {
            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (enable && instrument.Meter.Name == "Juice" && instrument.Name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                    lock (_enabled) _enabled.Add(instrument);
                }
            };
            _meters.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
            _meters.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
            _meters.Start();

            if (spans)
            {
                _activities = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == "Juice",
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                    ActivityStopped = a => { lock (_spans) _spans.Add(a); }
                };
                ActivitySource.AddActivityListener(_activities);
            }
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dict = new Dictionary<string, object?>();
            foreach (var tag in tags)
            {
                dict[tag.Key] = tag.Value;
            }
            lock (_points) _points.Add(new TelemetryPoint(instrument.Name, value, dict));
        }

        public List<TelemetryPoint> Points(string instrument, string? operation = null)
        {
            lock (_points)
            {
                return _points.Where(p => p.Instrument == instrument
                    && (operation == null || Equals(p.Tags.GetValueOrDefault("juice.operation"), operation))).ToList();
            }
        }

        /// <summary>Sum of the counter's measurements for the operation, optionally only those carrying <c>key=value</c>.</summary>
        public long Sum(string instrument, string operation, string? key = null, string? value = null)
            => (long)Filter(instrument, operation, key, value).Sum(p => p.Value);

        /// <summary>Number of histogram records for the operation, optionally only those carrying <c>key=value</c>.</summary>
        public int Count(string instrument, string operation, string? key = null, string? value = null)
            => Filter(instrument, operation, key, value).Count();

        private IEnumerable<TelemetryPoint> Filter(string instrument, string operation, string? key, string? value)
            => Points(instrument, operation).Where(p => key == null || Equals(p.Tags.GetValueOrDefault(key), value));

        public List<Activity> Spans(string operation)
        {
            lock (_spans)
            {
                return _spans.Where(a => Equals(a.GetTagItem("juice.operation"), operation)).ToList();
            }
        }

        public void Dispose()
        {
            // disable explicitly: on net8 a disposed listener can leave its instruments enabled
            lock (_enabled) foreach (var i in _enabled) _meters.DisableMeasurementEvents(i);
            _meters.Dispose();
            _activities?.Dispose();
        }
    }
}
