using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Juice.EF.Tests.Events;
using Juice.EventBus.RabbitMQ.Consuming;
using Juice.EventBus.Subscriptions;
using Juice.Messaging;
using Juice.Messaging.Idempotency;
using Juice.Messaging.Integrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Juice.EventBus.Tests
{
    /// <summary>How the consumer settles a delivery, without a broker: the channel only records what it is told.</summary>
    public class RabbitMQConsumerEngineTest
    {
        [Fact(DisplayName = "A message another delivery holds is rejected for a retry, not acknowledged")]
        public async Task InProgress_is_not_acknowledgedAsync()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDistributedMemoryCache();
            services.AddMessaging().AddIdempotencyDistributedCache();
            services.AddEventBus().AddConsumerServices("test");
            services.AddSingleton<LifecycleProbe>();
            services.AddTransient<LifecycleProbeHandler>();
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredKeyedService<ISubscriptionsManager>("test").AddSubscription(typeof(LogEvent), typeof(LifecycleProbeHandler), "kernel.probe");
            var engine = new RabbitMQConsumerEngine(provider, provider.GetRequiredService<IntegrationEventDispatcher>(),
                provider.GetRequiredService<IMessageSerializer>(), provider.GetRequiredService<ILogger<RabbitMQConsumerEngine>>());
            engine.Configure("test", new RabbitMQConsumerEndpoint { Queue = "q" }, provider.GetRequiredKeyedService<ISubscriptionsManager>("test"));
            var evt = new LogEvent { Facility = "kernel", Serverty = LogLevel.Information };
            var idempotency = provider.CreateScope().ServiceProvider.GetRequiredService<IIdempotencyService>();
            await idempotency.TryBeginRequestAsync("kernel.probe", $"test:{evt.MessageId}");
            var body = provider.GetRequiredService<IMessageSerializer>().SerializeToUtf8Bytes(evt);
            BasicDeliverEventArgs Delivery(ulong tag) => new("consumer", tag, false, "x", "kernel.probe", new BasicProperties(), body);
            var channel = DispatchProxy.Create<IChannel, RecordingChannel>();

            await engine.HandleAsync(channel, Delivery(1));
            await idempotency.TryCompleteRequestAsync("kernel.probe", $"test:{evt.MessageId}", false); // the holder failed
            await engine.HandleAsync(channel, Delivery(2));

            ((RecordingChannel)(object)channel).Calls.Should().Equal(nameof(IChannel.BasicNackAsync), nameof(IChannel.BasicAckAsync));
            provider.GetRequiredService<LifecycleProbe>().Calls(evt.MessageId).Should().Be(1);
        }

        /// <summary>Records the Basic* calls (ack, nack, publish); every call returns its type's default.</summary>
        public class RecordingChannel : DispatchProxy
        {
            public ConcurrentQueue<string> Calls { get; } = new();

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method!.Name.StartsWith("Basic"))
                {
                    Calls.Enqueue(method.Name);
                }
                var type = method.ReturnType;
                return type == typeof(Task) ? Task.CompletedTask : type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
            }
        }
    }
}
