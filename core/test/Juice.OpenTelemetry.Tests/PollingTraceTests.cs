using System.Data.Common;
using System.Diagnostics;
using FluentAssertions;
using Juice.EF;
using Juice.EventBus.Publishing;
using Juice.Messaging.Idempotency.EF;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Juice.Messaging;
using Juice.Messaging.Diagnostics;
using Juice.Messaging.Outbox;
using Juice.Messaging.Outbox.Delivery;
using Juice.Messaging.Outbox.Delivery.Internal;
using Juice.Messaging.Outbox.Delivery.Processing;
using Juice.Messaging.Outbox.EF;
using Juice.Messaging.Policies;
using Juice.OpenTelemetry.TestConsumer;
using Juice.XUnit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Juice.OpenTelemetry.Tests
{
    public class PollingTraceTests
    {
        private static readonly ActivitySource Db = new("Test.Db");

        private static Rig NewRig(Sampler? sampler = null) => new(sampler);

        private static async Task<int> FetchWithDbSpanAsync(CancellationToken ct)
        {
            await Task.Yield();
            using var db = Db.StartActivity("SELECT outbox", ActivityKind.Client);
            return 0;
        }

        [Fact]
        public async Task Empty_poll_records_no_span_and_one_empty_cycle_Async()
        {
            using var rig = NewRig();

            await Polling.PollAsync(rig.Worker, FetchWithDbSpanAsync, n => n > 0, TestContext.Current.CancellationToken);

            rig.Spans.Snapshot().Should().BeEmpty();
            var metrics = rig.Flush();
            rig.Cycles("empty").Should().Be(1);
            Points.Of(metrics, "juice.messaging.poll.duration")
                .Where(p => p.Tags["juice.worker"] as string == rig.Worker && p.Tags["result"] as string == "empty")
                .Sum(p => p.Count).Should().Be(1);
        }

        [Fact]
        public async Task Idle_idempotency_purge_records_no_span_and_one_empty_cycle_Async()
        {
            using var rig = NewRig();
            await using var provider = new ServiceCollection()
                .AddScoped(_ => new IdempotencyContext(new DbOptions<IdempotencyContext>(),
                    new DbContextOptionsBuilder<IdempotencyContext>()
                        .UseSqlServer("Server=unused;Database=unused")
                        .AddInterceptors(new NoDatabase())
                        .Options))
                .BuildServiceProvider();
            var purge = new IdempotencyPurgeHostedService(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<IdempotencyPurgeHostedService>.Instance);

            var (recovered, purged) = await purge.RunOnceAsync(TestContext.Current.CancellationToken);

            (recovered, purged).Should().Be((0, 0));
            rig.Spans.Snapshot().Should().BeEmpty("the purge queries are dropped with the idle poll");
            NoDatabase.Queries.Should().BeGreaterThan(0, "the probe saw the purge queries");
            var worker = IdempotencyPurgeHostedService.PollWorker;
            var cycles = Points.Of(rig.Flush(), "juice.messaging.poll.cycles").Where(p => p.Tags["juice.worker"] as string == worker).ToList();
            cycles.Should().ContainSingle().Which.Tags["result"].Should().Be("empty");
            cycles.Single().Count.Should().Be(1);
        }

        [Fact]
        public async Task Cancelled_idempotency_purge_stays_quiet_Async()
        {
            using var rig = NewRig();
            await using var provider = new ServiceCollection()
                .AddScoped(_ => new IdempotencyContext(new DbOptions<IdempotencyContext>(),
                    new DbContextOptionsBuilder<IdempotencyContext>()
                        .UseSqlServer("Server=unused;Database=unused")
                        .AddInterceptors(new NoDatabase())
                        .Options))
                .BuildServiceProvider();
            var purge = new IdempotencyPurgeHostedService(provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<IdempotencyPurgeHostedService>.Instance);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => purge.RunOnceAsync(cts.Token));

            rig.Spans.Snapshot().Should().BeEmpty();
            Points.Of(rig.Flush(), "juice.messaging.poll.cycles")
                .Where(p => p.Tags["juice.worker"] as string == IdempotencyPurgeHostedService.PollWorker).Should().BeEmpty();
        }

        /// <summary>Answers every command with 0 rows, without a database, and records a database span for each, as an instrumented one would.</summary>
        private sealed class NoDatabase : DbCommandInterceptor, IDbConnectionInterceptor
        {
            ValueTask<InterceptionResult> IDbConnectionInterceptor.ConnectionOpeningAsync(DbConnection connection,
                ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken)
                => new(InterceptionResult.Suppress());

            private static int _queries;
            public static int Queries => Volatile.Read(ref _queries);

            public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
                CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _queries);
                using var db = Db.StartActivity("UPDATE idempotency", ActivityKind.Client);
                return new(InterceptionResult<int>.SuppressWithResult(0));
            }
        }

        [Fact]
        public async Task Thousand_empty_polls_record_no_span_Async()
        {
            using var rig = NewRig();

            for (var i = 0; i < 1000; i++)
            {
                await Polling.PollAsync(rig.Worker, FetchWithDbSpanAsync, n => n > 0, TestContext.Current.CancellationToken);
            }

            rig.Spans.Snapshot().Should().BeEmpty();
            MetricValues.Sum(rig.Flush(), "juice.messaging.poll.cycles", "juice.worker", rig.Worker).Should().Be(1000);
        }

        [Fact]
        public async Task Poll_exception_records_error_span_and_rethrows_Async()
        {
            using var rig = NewRig();
            var boom = new InvalidOperationException("boom");
            var fetchStart = DateTime.MinValue;

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Polling.PollAsync<int>(rig.Worker, async ct =>
            {
                fetchStart = DateTime.UtcNow;
                await FetchWithDbSpanAsync(ct);
                throw boom;
            }, n => n > 0, TestContext.Current.CancellationToken));

            thrown.Should().BeSameAs(boom);
            var span = rig.Spans.Snapshot().Should().ContainSingle("the fetch's DB span is dropped").Subject;
            span.OperationName.Should().Be("poll " + rig.Worker);
            span.Status.Should().Be(ActivityStatusCode.Error);
            span.Events.Should().Contain(e => e.Name == "exception");
            span.GetTagItem("juice.worker").Should().Be(rig.Worker);
            span.StartTimeUtc.Should().BeOnOrBefore(fetchStart);
            var metrics = rig.Flush();
            rig.Cycles("error").Should().Be(1);
            MetricValues.Sum(metrics, "juice.messaging.poll.cycles", "error.type", typeof(InvalidOperationException).FullName!).Should().Be(1);
        }

        [Theory]
        [InlineData(typeof(OperationCanceledException))]
        [InlineData(typeof(InvalidOperationException))]
        public async Task Cancelled_poll_records_nothing_Async(Type thrown)
        {
            using var rig = NewRig();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            // SqlClient may throw another exception type when the token is cancelled
            await Assert.ThrowsAnyAsync<Exception>(() => Polling.PollAsync<int>(rig.Worker,
                async ct => { await Task.Yield(); throw (Exception)Activator.CreateInstance(thrown)!; }, n => n > 0, cts.Token));

            rig.Spans.Snapshot().Should().BeEmpty();
            rig.Cycles().Should().Be(0);
        }

        [Fact]
        public async Task Poll_inside_a_recorded_request_keeps_db_spans_in_the_request_Async()
        {
            using var rig = NewRig();
            using var request = TestSources.Root.StartActivity("request")!;
            Activity? during = null;

            await Polling.PollAsync(rig.Worker, async ct => { during = Activity.Current; return await FetchWithDbSpanAsync(ct); }, n => n > 0, TestContext.Current.CancellationToken);

            during.Should().BeSameAs(request, "no carrier is started inside an activity");
            var db = rig.Spans.Snapshot().Should().ContainSingle(a => a.OperationName == "SELECT outbox").Subject;
            db.ParentSpanId.Should().Be(request.SpanId);
        }

        [Fact]
        public async Task Concurrent_polls_do_not_share_activity_Async()
        {
            using var rig = NewRig();
            var before = Activity.Current;

            var failing = Polling.PollAsync<int>(rig.Worker + "-failing", async ct =>
            {
                await FetchWithDbSpanAsync(ct);
                throw new InvalidOperationException("boom");
            }, n => n > 0, TestContext.Current.CancellationToken);
            Activity.Current.Should().BeSameAs(before);
            var idle = Polling.PollAsync(rig.Worker + "-idle", FetchWithDbSpanAsync, n => n > 0, TestContext.Current.CancellationToken);
            Activity.Current.Should().BeSameAs(before);

            await idle;
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing);

            Activity.Current.Should().BeSameAs(before);
            rig.Spans.Snapshot().Should().ContainSingle().Which.OperationName.Should().Be("poll " + rig.Worker + "-failing");
        }

        [Fact]
        public async Task AlwaysOn_sampler_records_db_span_as_orphan_Async()
        {
            using var rig = NewRig(new AlwaysOnSampler());

            await Polling.PollAsync(rig.Worker, FetchWithDbSpanAsync, n => n > 0, TestContext.Current.CancellationToken);

            var db = rig.Spans.Snapshot().Should().ContainSingle().Subject;
            db.ParentSpanId.Should().NotBe(default(ActivitySpanId), "the carrier is its parent");
        }

        [Fact]
        public async Task Poll_with_work_continues_each_producer_trace_Async()
        {
            using var rig = NewRig();
            using var worker = new WorkerRig(DeliveryPolicy.Default);
            var traces = new[] { ActivityTraceId.CreateRandom(), ActivityTraceId.CreateRandom() };
            worker.Intent.Next = traces.Select(t => WorkerRig.Delivery(DeliveryState.NotPublished, 0,
                $"00-{t}-{ActivitySpanId.CreateRandom()}-01")).ToArray();

            (await worker.Worker.ExecuteAsync(TestContext.Current.CancellationToken)).Should().BeFalse();

            var delivers = rig.Spans.Snapshot().Where(a => a.OperationName == "deliver fake").ToList();
            delivers.Select(a => a.TraceId).Should().BeEquivalentTo(traces);
            var metrics = rig.Flush();
            MetricValues.Sum(metrics, "juice.messaging.poll.cycles", "result", "work").Should().Be(1);
            MetricValues.Count(metrics, "juice.outbox.lag", "juice.worker", WorkerRig.Name).Should().Be(1);
        }

        [Fact]
        public async Task Delivery_without_traceparent_stays_a_root_deliver_span_Async()
        {
            using var rig = NewRig();
            using var worker = new WorkerRig(DeliveryPolicy.Default);
            worker.Intent.Next = [WorkerRig.Delivery(DeliveryState.NotPublished, 0)];

            await worker.Worker.ExecuteAsync(TestContext.Current.CancellationToken);

            var deliver = rig.Spans.Snapshot().Should().ContainSingle(a => a.OperationName == "deliver fake").Subject;
            deliver.ParentSpanId.Should().Be(default(ActivitySpanId));
        }

        [Fact]
        public async Task Lag_uses_oldest_creation_time_and_clamps_future_to_zero_Async()
        {
            using var rig = NewRig();
            using var worker = new WorkerRig(DeliveryPolicy.Default);
            worker.Intent.Next =
            [
                WorkerRig.Delivery(DeliveryState.NotPublished, 0, created: DateTimeOffset.UtcNow.AddSeconds(-10)),
                WorkerRig.Delivery(DeliveryState.NotPublished, 0, created: DateTimeOffset.UtcNow.AddSeconds(-60)),
            ];
            await worker.Worker.ExecuteAsync(TestContext.Current.CancellationToken);
            worker.Intent.Next = [WorkerRig.Delivery(DeliveryState.NotPublished, 0, created: DateTimeOffset.UtcNow.AddHours(1))];
            await worker.Worker.ExecuteAsync(TestContext.Current.CancellationToken);

            var lag = Points.Of(rig.Flush(), "juice.outbox.lag").Should().ContainSingle().Subject;
            lag.Count.Should().Be(2);
            lag.Sum.Should().BeInRange(60, 65, "60 s for the older batch, 0 for the clock-skewed one");
        }

        [Fact]
        public async Task Worker_name_is_context_publisher_intent_Async()
        {
            using var rig = NewRig();
            using var worker = new WorkerRig(DeliveryPolicy.Default, "Rabbit.Main/x", "send-pending");
            worker.Intent.Next = [WorkerRig.Delivery(DeliveryState.NotPublished, 0)];

            await worker.Worker.ExecuteAsync(TestContext.Current.CancellationToken);

            var metrics = rig.Flush();
            MetricValues.Sum(metrics, "juice.messaging.poll.cycles", "juice.worker", "Context/Rabbit.Main/x/send-pending").Should().Be(1);
            Points.Of(metrics, "juice.messaging.poll.cycles").SelectMany(p => p.Tags.Keys).Distinct()
                .Should().BeEquivalentTo("juice.worker", "result");
            Points.Of(metrics, "juice.messaging.poll.duration").SelectMany(p => p.Tags.Keys).Distinct()
                .Should().BeEquivalentTo("juice.worker", "result");
            Points.Of(metrics, "juice.outbox.lag").SelectMany(p => p.Tags.Keys).Distinct()
                .Should().BeEquivalentTo("juice.worker");
        }

        [Fact]
        public async Task Worker_poll_failure_reaches_the_caller_unchanged_Async()
        {
            using var rig = NewRig();
            using var worker = new WorkerRig(DeliveryPolicy.Default);
            var boom = new TimeoutException("db down");
            worker.Intent.Throw = boom;

            var thrown = await Assert.ThrowsAsync<TimeoutException>(() => worker.Worker.ExecuteAsync(TestContext.Current.CancellationToken));

            thrown.Should().BeSameAs(boom);
            rig.Spans.Snapshot().Should().ContainSingle().Which.OperationName.Should().Be("poll " + WorkerRig.Name);
        }

        /// <summary>
        /// A real SQL Server with the SqlClient instrumentation: an idle outbox records no SqlClient span, and a message
        /// posted afterwards still has its <c>deliver</c> span in the trace it was created in.
        /// </summary>
        [IntegrationTheory]
        [InlineData("fake")]
        [InitializeMessageContext]
        public async Task Idle_outbox_on_sql_server_records_no_sqlclient_span_Async(string publisher)
        {
            var configuration = new ConfigurationBuilder()
                .AddUserSecrets(typeof(PollingTraceTests).Assembly, optional: true)
                .AddEnvironmentVariables()
                .Build();
            var sqlServer = configuration.GetConnectionString("SqlServerConnection")
                ?? throw new InvalidOperationException("ConnectionStrings:SqlServerConnection is not set: run test/infra/setup-test-infra.ps1.");
            var connectionString = new SqlConnectionStringBuilder(sqlServer)
            {
                InitialCatalog = $"JuiceOtelIdle_{Guid.NewGuid():N}",
                TrustServerCertificate = true
            }.ConnectionString;
            var spans = new LockedList<Activity>();
            // asynchronous continuations: the test must not run inside the publisher, which is inside the deliver span
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddLogging();
                    services.AddOpenTelemetry().WithTracing(t => t
                        .AddSource(TestSources.Root.Name)
                        .AddJuiceInstrumentation()
                        .AddSqlClientInstrumentation()
                        .AddInMemoryExporter(spans));
                    services.AddDbContext<OrdersOutboxContext>(o => o.UseSqlServer(connectionString));
                    services.AddSingleton<IMessagePublishingPolicy>(new FixedRoutePolicy(publisher, "idle"));
                    services.AddKeyedSingleton<ITransportPublisher>(publisher, new FakePublisher(publisher, () => sent.TrySetResult()));
                    services.AddMessaging().AddOutbox().AddMessageService<OrdersOutboxContext>().AddIdempotencyInMemory()
                        .AddDelivery(delivery =>
                        {
                            delivery.AddDeliveryPolicies(o => o.DefaultPolicy = new PolicyConfiguration
                            {
                                Interval = TimeSpan.FromMilliseconds(50),
                                BatchSize = 10,
                                Timeout = TimeSpan.FromSeconds(10),
                                InitialRetryDelay = TimeSpan.FromMilliseconds(200),
                                RetryDelayMultiplier = 1.0,
                                MaxRetryAttempts = 5
                            });
                            delivery.AddDeliveryProcessor<OrdersOutboxContext>(publisher);
                        });
                })
                .Build();
            try
            {
                await using (var scope = host.Services.CreateAsyncScope())
                {
                    await scope.ServiceProvider.GetRequiredService<OrdersOutboxContext>().Database.EnsureCreatedAsync();
                }
                await host.StartAsync();
                await Task.Delay(TimeSpan.FromSeconds(2));
                spans.Snapshot().Where(a => a.Source.Name.Contains("SqlClient")).Should().BeEmpty("an idle outbox records no trace");

                using (var request = TestSources.Root.StartActivity("request")!)
                {
                    using var scope = host.Services.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IMessageService<OrdersOutboxContext>>()
                        .PublishAsync(new TracedOrderPlaced { OrderNumber = "A-1" }, TestContext.Current.CancellationToken);
                    await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    // the publisher runs inside the span: it is exported when the attempt ends
                    SpinWait.SpinUntil(() => spans.Snapshot().Any(a => a.OperationName == "deliver " + publisher), TimeSpan.FromSeconds(10));
                    spans.Snapshot().Should().Contain(a => a.OperationName == "deliver " + publisher && a.TraceId == request.TraceId);
                }
            }
            finally
            {
                await host.StopAsync();
                await using var context = new OrdersOutboxContext(new DbContextOptionsBuilder<OrdersOutboxContext>().UseSqlServer(connectionString).Options);
                await context.Database.EnsureDeletedAsync();
            }
        }

        private sealed class Rig : IDisposable
        {
            private readonly TracerProvider _tracer;
            private readonly MeterProvider _meter;
            private readonly List<Metric> _metrics = [];
            public LockedList<Activity> Spans { get; } = new();

            public Rig(Sampler? sampler)
            {
                var tracing = Sdk.CreateTracerProviderBuilder()
                    .AddSource(TestSources.Root.Name, Db.Name)
                    .AddJuiceInstrumentation()
                    .AddInMemoryExporter(Spans);
                if (sampler != null)
                {
                    tracing.SetSampler(sampler);
                }
                _tracer = tracing.Build()!;
                _meter = Sdk.CreateMeterProviderBuilder().AddJuiceInstrumentation().AddInMemoryExporter(_metrics).Build()!;
            }

            /// <summary>A name of its own, so the assertions ignore whatever else records on the shared Juice meter.</summary>
            public string Worker { get; } = "w-" + Guid.NewGuid().ToString("N");

            /// <summary>Polls of <see cref="Worker"/> with this result (any when null).</summary>
            public long Cycles(string? result = null)
                => Points.Of(Flush(), "juice.messaging.poll.cycles")
                    .Where(p => p.Tags["juice.worker"] as string == Worker && (result == null || p.Tags["result"] as string == result))
                    .Sum(p => p.Count);

            public List<Metric> Flush()
            {
                _metrics.Clear();
                _meter.ForceFlush();
                return _metrics;
            }

            public void Dispose()
            {
                _tracer.Dispose();
                _meter.Dispose();
            }
        }
    }

    internal sealed class FakePublisher(string key, Action? onPublish = null, Exception? failure = null) : ITransportPublisher
    {
        public string Key => key;
        public ValueTask PublishAsync(byte[] payload, PublishContext context, CancellationToken cancellationToken = default)
        {
            if (failure != null)
            {
                throw failure;
            }
            onPublish?.Invoke();
            return default;
        }
    }

    /// <summary>
    /// A <see cref="DeliveryWorker{TContext}"/> over fakes: the intent returns what the test sets, the publisher fails or
    /// accepts, the repository only records.
    /// </summary>
    internal sealed class WorkerRig : IDisposable
    {
        public const string Name = "Context/fake/send-pending";

        public sealed class Context;

        public sealed class FakeIntent : IDeliveryIntent<Context>
        {
            public string Name => "send-pending";
            public OutboxDelivery[] Next { get; set; } = [];
            public Exception? Throw { get; set; }

            public Task<IEnumerable<OutboxDelivery>> RetrieveDeliveriesAsync(string publisherKey, DeliveryPolicy policy, CancellationToken cancellationToken)
                => Throw != null ? Task.FromException<IEnumerable<OutboxDelivery>>(Throw) : Task.FromResult<IEnumerable<OutboxDelivery>>(Next);
        }

        public sealed class FakeRepository : IOutboxRepository<Context>
        {
            public ValueTask SaveEventsAsync(OutboxEvent[] @event, CancellationToken cancellationToken = default) => default;
            public ValueTask MarkAsPublishedAsync(Guid deliveryId, CancellationToken cancellationToken = default) => default;
            public ValueTask<int> MarkAsInProgressAsync(Guid deliveryId, CancellationToken cancellationToken = default) => new(1);
            public Exception? ReclaimFailure { get; set; }
            public ValueTask<int> ReclaimInProgressAsync(Guid deliveryId, DateTimeOffset? staleProcessedOn, CancellationToken cancellationToken = default)
                => ReclaimFailure != null ? throw ReclaimFailure : new(1);
            public ValueTask MarkAsFailedAsync(Guid deliveryId, string error, DateTimeOffset? nextAttempt, CancellationToken cancellationToken = default) => default;
            public ValueTask MarkAsSkippedAsync(Guid deliveryId, string reason, CancellationToken cancellationToken = default) => default;
            public void Dispose() { }
        }

        private sealed class FixedPolicy(DeliveryPolicy policy) : IDeliveryPolicyResolver
        {
            public ValueTask<DeliveryPolicy> GetPolicyAsync(DeliveryContext context, CancellationToken cancellationToken) => new(policy);
        }

        private readonly ServiceProvider _provider;

        public FakeIntent Intent { get; } = new();
        public FakeRepository Repository { get; } = new();
        public DeliveryWorker<Context> Worker { get; }

        public WorkerRig(DeliveryPolicy policy, string publisher = "fake", string intent = "send-pending", Exception? publishFailure = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddKeyedSingleton<IDeliveryIntent<Context>>(intent, Intent);
            services.AddKeyedSingleton<ITransportPublisher>(publisher, new FakePublisher(publisher, failure: publishFailure));
            services.AddSingleton<IOutboxRepository<Context>>(Repository);
            _ = new DeliveryProcessorBuilder(publisher, services);
            _provider = services.BuildServiceProvider();
            Worker = new DeliveryWorker<Context>(_provider, publisher, intent, new FixedPolicy(policy), NullLogger<DeliveryWorker<Context>>.Instance);
            Worker.InitializeAsync(default).GetAwaiter().GetResult();
        }

        public static OutboxDelivery Delivery(DeliveryState state, int storedRetries, string? traceparent = null, DateTimeOffset? created = null)
        {
            var headers = new Dictionary<string, object?>();
            if (traceparent != null)
            {
                headers["traceparent"] = traceparent;
            }
            var delivery = new OutboxDelivery
            {
                EventId = Guid.NewGuid(),
                PublisherKey = "fake",
                Destination = "d",
                CreationTime = created ?? DateTimeOffset.UtcNow,
                OutboxEvent = new OutboxEvent { EventId = Guid.NewGuid(), EventTypeName = "T", PayloadBytes = [1], Headers = headers }
            };
            if (state == DeliveryState.NotPublished)
            {
                return delivery;
            }
            // a claim of a Failed delivery counts a retry
            delivery.UpdateState(DeliveryState.Failed);
            for (var i = 0; i < (state == DeliveryState.InProgress ? storedRetries - 1 : storedRetries); i++)
            {
                delivery.UpdateState(DeliveryState.InProgress);
                delivery.UpdateState(DeliveryState.Failed);
            }
            if (state == DeliveryState.InProgress)
            {
                delivery.UpdateState(DeliveryState.InProgress);
            }
            return delivery;
        }

        public void Dispose() => _provider.Dispose();
    }

    internal static class Points
    {
        public sealed record Point(Dictionary<string, object?> Tags, long Count, double Sum);

        /// <summary>Counters: Count is the sum. Histograms: the sample count and sum.</summary>
        public static List<Point> Of(IEnumerable<Metric> metrics, string name)
        {
            var points = new List<Point>();
            foreach (var metric in metrics.Where(m => m.Name == name))
            {
                foreach (ref readonly var p in metric.GetMetricPoints())
                {
                    var tags = new Dictionary<string, object?>();
                    foreach (var tag in p.Tags)
                    {
                        tags[tag.Key] = tag.Value;
                    }
                    points.Add(metric.MetricType == MetricType.LongSum
                        ? new Point(tags, p.GetSumLong(), p.GetSumLong())
                        : new Point(tags, p.GetHistogramCount(), p.GetHistogramSum()));
                }
            }
            return points;
        }
    }
}
