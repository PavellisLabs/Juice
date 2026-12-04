using System.Diagnostics.Metrics;
using FluentAssertions;
using Juice.OpenTelemetry.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Juice.OpenTelemetry.Tests
{
    /// <summary>
    /// Juice's resource layer under the SDK's real resolution order. Hosts are built with the hosting
    /// <c>AddOpenTelemetry()</c> (traces, metrics, logs); the classic logging provider has its own test.
    /// </summary>
    public class InstanceIdentityTests
    {
        private const string Id = "service.instance.id";
        private static readonly string JuiceId = JuiceInstance.ServiceInstanceId;

        private sealed class Capture : ILoggerProvider, ILogger
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = new();
            public ILogger CreateLogger(string categoryName) => categoryName.Contains("JuiceInstanceLifecycle") ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            public void Dispose() { }
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception)));
        }

        private static string? Attr(BaseProvider provider, string key)
            => provider.GetResource().Attributes.FirstOrDefault(a => a.Key == key).Value?.ToString();

        /// <summary>The id each signal's resource carries, after building a host with the call order given.</summary>
        private static Dictionary<string, string?> Ids(bool juiceFirst, Action<IOpenTelemetryBuilder>? host = null, Capture? capture = null, string key = Id)
        {
            var hb = Host.CreateApplicationBuilder();
            hb.Logging.ClearProviders();
            if (capture != null) { hb.Logging.AddProvider(capture); }
            if (juiceFirst) { hb.Services.AddJuiceOpenTelemetry(); }
            var otel = hb.Services.AddOpenTelemetry();
            host?.Invoke(otel);
            otel.WithTracing(_ => { }).WithMetrics(_ => { }).WithLogging();
            if (!juiceFirst) { hb.Services.AddJuiceOpenTelemetry(); }
            using var app = hb.Build();
            app.Start();
            var sp = app.Services;
            return new()
            {
                ["trace"] = Attr(sp.GetRequiredService<TracerProvider>(), key),
                ["metric"] = Attr(sp.GetRequiredService<MeterProvider>(), key),
                ["log"] = Attr(sp.GetRequiredService<LoggerProvider>(), key),
            };
        }

        private static void ExplicitWins(bool juiceFirst)
            => Ids(juiceFirst, o => o.ConfigureResource(r => r.AddService("svc", serviceInstanceId: "explicit")))
                .Values.Should().OnlyContain(v => v == "explicit");

        [Fact] public void Explicit_AddService_id_before_Juice_wins() => ExplicitWins(juiceFirst: false);

        [Fact] public void Explicit_AddService_id_after_Juice_wins() => ExplicitWins(juiceFirst: true);

        [Theory, InlineData(true), InlineData(false)]
        public void Classic_logging_provider_gets_explicit_id_or_Juice_id(bool juiceFirst)
        {
            LoggerProvider? logs = null;
            foreach (var explicitId in new[] { "explicit", null })
            {
                var hb = Host.CreateApplicationBuilder();
                hb.Logging.ClearProviders();
                hb.Logging.AddOpenTelemetry(_ => { });
                if (juiceFirst) { hb.Services.AddJuiceOpenTelemetry(); }
                if (explicitId != null) { hb.Services.AddOpenTelemetry().ConfigureResource(r => r.AddService("svc", serviceInstanceId: explicitId)); }
                if (!juiceFirst) { hb.Services.AddJuiceOpenTelemetry(); }
                using var app = hb.Build();
                logs = app.Services.GetRequiredService<LoggerProvider>();
                Attr(logs, Id).Should().Be(explicitId ?? JuiceId);
            }
        }

        [Fact]
        public void Per_signal_explicit_id_splits_identity_documented()
        {
            var ids = Ids(juiceFirst: true, o => o.WithTracing(t => t.ConfigureResource(r => r.AddAttributes(new Dictionary<string, object> { [Id] = "per-signal" }))));
            ids["trace"].Should().Be("per-signal");
            ids["metric"].Should().Be(JuiceId);
        }

        [Fact]
        public void AddService_name_uses_sdk_id_same_on_all_signals()
        {
            var ids = Ids(juiceFirst: true, o => o.ConfigureResource(r => r.AddService("svc")));
            ids.Values.Distinct().Should().ContainSingle().Which.Should().NotBe(JuiceId);
        }

        [Theory, InlineData(true), InlineData(false)]
        public void No_AddService_gets_Juice_id(bool juiceFirst)
            => Ids(juiceFirst).Values.Should().OnlyContain(v => v == JuiceId);

        [Fact]
        public void Env_OTEL_RESOURCE_ATTRIBUTES_wins()
        {
            const string Env = "OTEL_RESOURCE_ATTRIBUTES";
            var values = new Dictionary<string, object> { [Id] = "juice", ["juice.instance.slot.id"] = "M/A", ["process.pid"] = 1 };
            string[] Keys(string? env) => new JuiceInstanceDetector(values, env).Detect().Attributes.Select(a => a.Key).OrderBy(k => k).ToArray();

            Keys("service.instance.id=a, juice.instance.slot.id = b ,").Should().Equal("process.pid");
            // keys are matched as written (the SDK does not decode them) and case sensitive
            Keys("service%2Einstance%2Eid=a").Should().Equal("juice.instance.slot.id", "process.pid", Id);
            Keys("Juice.Instance.Slot.Id=x,SERVICE.INSTANCE.ID=y").Should().Equal("juice.instance.slot.id", "process.pid", Id);

            var before = Environment.GetEnvironmentVariable(Env);
            Environment.SetEnvironmentVariable(Env, "service.instance.id=env-id");
            try { Ids(juiceFirst: true).Values.Should().OnlyContain(v => v == "env-id"); }
            finally { Environment.SetEnvironmentVariable(Env, before); }
        }

        [Theory, InlineData(true), InlineData(false)]
        public void SetResourceBuilder_in_either_order_logs_one_warning(bool juiceFirst)
        {
            var capture = new Capture();
            Ids(juiceFirst, o => o.WithTracing(t => t.SetResourceBuilder(ResourceBuilder.CreateEmpty())).WithMetrics(m => m.SetResourceBuilder(ResourceBuilder.CreateEmpty())), capture);
            capture.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which.Message
                .Should().Contain("traces: service.instance.id; metrics: service.instance.id");
        }

        [Theory, InlineData(true), InlineData(false)]
        public void Slot_reaches_every_signal_and_warning_names_only_the_missing_slot(bool juiceFirst)
        {
            var before = JuiceInstance.SlotId;
            JuiceInstance.SlotId = "M1/A"; // as under IIS
            try
            {
                Ids(juiceFirst, key: JuiceResourceAttributes.InstanceSlotId).Values.Should().OnlyContain(v => v == "M1/A");

                var capture = new Capture();
                Ids(juiceFirst, o => o.WithTracing(t => t.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("svc"))), capture);
                var message = capture.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject.Message;
                message.Should().Contain("traces: juice.instance.slot.id").And.NotContain("service.instance.id");
            }
            finally { JuiceInstance.SlotId = before; }
        }

        [Fact]
        public void No_warning_when_identity_intact()
        {
            var capture = new Capture();
            Ids(juiceFirst: true, capture: capture);
            capture.Entries.Should().BeEmpty();
        }

        [Fact]
        public void Slot_is_machine_slash_app_pool()
        {
            string? Slot(string machine, string? pool) => JuiceInstance.Compute(k => k == "APP_POOL_ID" ? pool : null, machine);

            Slot("M1", "A").Should().Be("M1/A");
            new[] { Slot("M1", "A"), Slot("M1", "B"), Slot("M2", "A") }.Distinct().Should().HaveCount(3);
            // verbatim: case and trailing slash kept, surrounding spaces trimmed
            Slot("M1", " Pool/ ").Should().Be("M1/Pool/");
        }

        [Fact]
        public void Instance_id_is_a_Guid_and_pid_is_this_process()
        {
            Guid.TryParseExact(JuiceId, "D", out _).Should().BeTrue();
            JuiceInstance.Values[Id].Should().Be(JuiceId);
            JuiceInstance.Values["process.pid"].Should().Be(Environment.ProcessId);
        }

        [Fact]
        public void No_APP_POOL_ID_no_slot_but_id_added_when_absent()
        {
            JuiceInstance.Compute(_ => null, "M1").Should().BeNull();
            JuiceInstance.Values.Should().NotContainKey("juice.instance.slot.id");
            Ids(juiceFirst: true).Values.Should().OnlyContain(v => v == JuiceId);
        }

        [Theory, InlineData(""), InlineData("  "), InlineData("a\tb"), InlineData("a\nb")]
        public void Blank_or_control_char_pool_no_slot(string pool)
            => JuiceInstance.Compute(_ => pool, "M1").Should().BeNull();

        [Fact]
        public void Slot_257_omitted_256_kept()
        {
            JuiceInstance.Compute(_ => new string('p', 253), "M1").Should().HaveLength(256);
            JuiceInstance.Compute(_ => new string('p', 254), "M1").Should().BeNull();
        }

        [Fact]
        public void SDK_CreateDefault_no_id_AddService_id_process_static()
        {
            string? Of(ResourceBuilder b) => b.Build().Attributes.FirstOrDefault(a => a.Key == Id).Value?.ToString();

            Of(ResourceBuilder.CreateDefault()).Should().BeNull();
            Of(ResourceBuilder.CreateDefault().AddService("a")).Should().NotBeNull()
                .And.Be(Of(ResourceBuilder.CreateDefault().AddService("b")));
        }

        [Fact]
        public void AddJuiceOpenTelemetry_twice_one_layer()
        {
            var services = new ServiceCollection();
            services.AddJuiceOpenTelemetry();
            var count = services.Count;
            services.AddJuiceOpenTelemetry();
            services.Count.Should().Be(count);
        }

        [Fact]
        public async Task Stopping_counter_exported_on_host_Dispose()
        {
            var metrics = new LockedList<Metric>();
            var measurements = 0;
            using var listener = new MeterListener
            {
                InstrumentPublished = (i, l) => { if (i.Name == JuiceResourceAttributes.StoppingMetric) l.EnableMeasurementEvents(i); }
            };
            listener.SetMeasurementEventCallback<long>((_, _, _, _) => measurements++);
            listener.Start();

            var hb = Host.CreateApplicationBuilder();
            hb.Logging.ClearProviders();
            hb.Services.AddJuiceOpenTelemetry();
            hb.Services.AddOpenTelemetry().WithMetrics(m => m.AddJuiceInstrumentation().AddInMemoryExporter(metrics));
            var app = hb.Build();
            await app.StartAsync(TestContext.Current.CancellationToken);
            await app.StopAsync(TestContext.Current.CancellationToken);
            measurements.Should().Be(1);
            app.Dispose();

            metrics.Snapshot().Where(m => m.Name == JuiceResourceAttributes.StoppingMetric).Should().ContainSingle();
            long sum = 0;
            foreach (ref readonly var point in metrics.Snapshot().Single(m => m.Name == JuiceResourceAttributes.StoppingMetric).GetMetricPoints())
            {
                sum += point.GetSumLong();
            }
            sum.Should().Be(1);
        }

        [Fact]
        public async Task Not_exported_without_Juice_metrics_no_throw()
        {
            var hb = Host.CreateApplicationBuilder();
            hb.Logging.ClearProviders();
            hb.Services.AddJuiceOpenTelemetry();
            var app = hb.Build();
            await app.StartAsync(TestContext.Current.CancellationToken);
            await app.StopAsync(TestContext.Current.CancellationToken);
            app.Dispose();
        }
    }
}
