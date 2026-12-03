using System;
using System.Collections.Generic;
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
    /// #138: the identified-command counters on the <c>Juice</c> meter, with the old <c>delivery.metrics</c> names unchanged.
    /// </summary>
    [Collection(JuiceTelemetryCollection.Name)]
    public class IdentifiedCommandMetricsTests
    {
        private static readonly string[] JuiceNames =
        [
            "juice.mediator.identified_commands.received", "juice.mediator.identified_commands.duplicated",
            "juice.mediator.identified_commands.processed", "juice.mediator.identified_commands.failed",
            "juice.mediator.identified_commands.duration"
        ];

        private static readonly string[] LegacyNames =
        [
            "identified_commands_received", "identified_commands_duplicated", "identified_commands_processed",
            "identified_commands_failed", "identified_commands_latency_ms"
        ];

        [Fact]
        public void Each_call_should_record_once_on_each_meter()
        {
            const string command = "EachCallCommand";
            using var listener = new TwoMeterListener();

            MediatorMetrics.IncrementIdentifiedCommandReceived(command);
            MediatorMetrics.IncrementIdentifiedCommandDuplicated(command);
            MediatorMetrics.IncrementIdentifiedCommandProcessed(command);
            MediatorMetrics.IncrementIdentifiedCommandFailed(command);
            MediatorMetrics.RecordIdentifiedCommandLatency(command, TimeSpan.FromMilliseconds(10));

            foreach (var name in JuiceNames)
            {
                listener.For("Juice", name, command).Should().ContainSingle(name);
            }
            foreach (var name in LegacyNames)
            {
                listener.For("delivery.metrics", name, command).Should().ContainSingle(name);
            }
        }

        [Fact]
        public void Juice_meter_only_listener_should_receive_identified_commands()
        {
            const string command = "JuiceOnlyCommand";
            using var listener = new TwoMeterListener(delivery: false);

            MediatorMetrics.IncrementIdentifiedCommandReceived(command);
            MediatorMetrics.RecordIdentifiedCommandLatency(command, TimeSpan.FromMilliseconds(5));

            listener.For("Juice", "juice.mediator.identified_commands.received", command).Should().ContainSingle()
                .Which.Unit.Should().Be("{command}");
            listener.For("Juice", "juice.mediator.identified_commands.duration", command).Should().ContainSingle()
                .Which.Unit.Should().Be("s");
            listener.Seen.Should().NotContain(m => m.Meter == "delivery.metrics");
        }

        [Fact]
        public void Delivery_metrics_listener_should_see_no_change()
        {
            const string command = "LegacyOnlyCommand";
            using var listener = new TwoMeterListener(juice: false);

            MediatorMetrics.IncrementIdentifiedCommandReceived(command);
            MediatorMetrics.IncrementIdentifiedCommandDuplicated(command);
            MediatorMetrics.IncrementIdentifiedCommandProcessed(command);
            MediatorMetrics.IncrementIdentifiedCommandFailed(command);
            MediatorMetrics.RecordIdentifiedCommandLatency(command, TimeSpan.FromMilliseconds(5));

            var expected = new Dictionary<string, (string? Unit, string Description)>
            {
                ["identified_commands_received"] = (null, "Total identified command received"),
                ["identified_commands_duplicated"] = (null, "Total identified command duplicates"),
                ["identified_commands_processed"] = (null, "Total identified command processed"),
                ["identified_commands_failed"] = (null, "Total identified command failed"),
                ["identified_commands_latency_ms"] = ("ms", "Identified command processing latency in milliseconds"),
            };
            foreach (var (name, (unit, description)) in expected)
            {
                var m = listener.For("delivery.metrics", name, command).Should().ContainSingle(name).Subject;
                m.Unit.Should().Be(unit);
                m.Description.Should().Be(description);
            }
            listener.Seen.Should().NotContain(m => m.Instrument.StartsWith("juice."));
        }

        [Fact]
        public void Duration_should_be_seconds_on_juice_and_ms_on_legacy()
        {
            const string command = "DurationCommand";
            using var listener = new TwoMeterListener();

            MediatorMetrics.RecordIdentifiedCommandLatency(command, TimeSpan.FromMilliseconds(1500));

            listener.For("Juice", "juice.mediator.identified_commands.duration", command).Single().Value.Should().Be(1.5);
            listener.For("delivery.metrics", "identified_commands_latency_ms", command).Single().Value.Should().Be(1500);
        }

        [Fact]
        public void Only_the_command_tag_should_be_recorded()
        {
            const string command = "TagCommand";
            using var listener = new TwoMeterListener();

            MediatorMetrics.IncrementIdentifiedCommandReceived(command);
            MediatorMetrics.RecordIdentifiedCommandLatency(command, TimeSpan.FromMilliseconds(1));

            listener.Seen.Where(m => Equals(m.Tags.GetValueOrDefault("command"), command))
                .Should().OnlyContain(m => m.Tags.Count == 1);
        }

        [Fact]
        public async Task Idempotent_command_through_behavior_should_count_received_processed_then_duplicated()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatR(cfg =>
            {
                cfg.AddIdempotencyRequestBehavior();
            });
            services.AddTransient<IRequestHandler<MetricsIdentifiedCommand, string>, MetricsIdentifiedCommandHandler>();
            services.AddDistributedMemoryCache();
            services.AddMessaging().AddIdempotencyDistributedCache();
            using var provider = services.BuildServiceProvider();
            var key = Guid.NewGuid().ToString();
            using var listener = new TwoMeterListener();

            await SendAsync(provider, key);
            Totals(listener, "MetricsIdentifiedCommand").Should().Be((1, 0, 1, 0));
            await SendAsync(provider, key);

            Totals(listener, "MetricsIdentifiedCommand").Should().Be((2, 1, 1, 0));
            listener.For("Juice", "juice.mediator.identified_commands.duration", "MetricsIdentifiedCommand").Should().HaveCount(2);
        }

        [Fact]
        public async Task Concurrent_calls_should_count_exactly()
        {
            const string command = "ConcurrentMetricsCommand";
            using var listener = new TwoMeterListener();

            await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() =>
            {
                MediatorMetrics.IncrementIdentifiedCommandReceived(command);
                MediatorMetrics.IncrementIdentifiedCommandProcessed(command);
                MediatorMetrics.RecordIdentifiedCommandLatency(command, TimeSpan.FromMilliseconds(1));
            })));

            listener.For("Juice", "juice.mediator.identified_commands.received", command).Sum(m => m.Value).Should().Be(200);
            listener.For("delivery.metrics", "identified_commands_received", command).Sum(m => m.Value).Should().Be(200);
            listener.For("Juice", "juice.mediator.identified_commands.processed", command).Sum(m => m.Value).Should().Be(200);
            listener.For("Juice", "juice.mediator.identified_commands.duration", command).Should().HaveCount(200);
            listener.For("delivery.metrics", "identified_commands_latency_ms", command).Should().HaveCount(200);
        }

        private static (double Received, double Duplicated, double Processed, double Failed) Totals(TwoMeterListener l, string command)
        {
            double Sum(string kind) => l.For("Juice", "juice.mediator.identified_commands." + kind, command).Sum(m => m.Value);
            return (Sum("received"), Sum("duplicated"), Sum("processed"), Sum("failed"));
        }

        private static async Task SendAsync(IServiceProvider provider, string key)
        {
            using var scope = provider.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new MetricsIdentifiedCommand(key))).Should().Be("handled");
        }

        private sealed record Measured(string Meter, string Instrument, string? Unit, string? Description, double Value, IReadOnlyDictionary<string, object?> Tags);

        private sealed class TwoMeterListener : IDisposable
        {
            private readonly MeterListener _listener = new();
            private readonly List<Measured> _seen = new();

            public TwoMeterListener(bool juice = true, bool delivery = true)
            {
                _listener.InstrumentPublished = (instrument, l) =>
                {
                    var name = instrument.Meter.Name;
                    if ((juice && name == "Juice" && instrument.Name.StartsWith("juice.mediator.identified_commands.", StringComparison.Ordinal))
                        || (delivery && name == "delivery.metrics" && instrument.Name.StartsWith("identified_commands_", StringComparison.Ordinal)))
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                };
                _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
                _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
                _listener.Start();
            }

            private void Add(Instrument i, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                var dict = new Dictionary<string, object?>();
                foreach (var t in tags) dict[t.Key] = t.Value;
                lock (_seen) _seen.Add(new Measured(i.Meter.Name, i.Name, i.Unit, i.Description, value, dict));
            }

            public List<Measured> Seen { get { lock (_seen) return _seen.ToList(); } }

            public List<Measured> For(string meter, string instrument, string command)
                => Seen.Where(m => m.Meter == meter && m.Instrument == instrument && Equals(m.Tags.GetValueOrDefault("command"), command)).ToList();

            public void Dispose() => _listener.Dispose();
        }
    }

    public record MetricsIdentifiedCommand(string IdempotencyKey) : MessageBase, IRequest<string>, IIdempotentRequest;

    public class MetricsIdentifiedCommandHandler : IRequestHandler<MetricsIdentifiedCommand, string>
    {
        public ValueTask<string> Handle(MetricsIdentifiedCommand request, CancellationToken cancellationToken) => new("handled");
    }
}
