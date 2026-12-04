using System.Diagnostics.Metrics;
using Juice.Messaging.Diagnostics;
using Juice.OpenTelemetry.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Juice.OpenTelemetry.Lifecycle
{
    /// <summary>
    /// Records <see cref="JuiceResourceAttributes.StoppingMetric"/> once when the host starts stopping, and warns at startup when a
    /// provider's resource lost the Juice identity.
    /// </summary>
    internal sealed class JuiceInstanceLifecycle(IHostApplicationLifetime lifetime, IServiceProvider sp, ILogger<JuiceInstanceLifecycle> log) : IHostedService
    {
        private static readonly Counter<long> Stopping = JuiceMeter.Meter.CreateCounter<long>(JuiceResourceAttributes.StoppingMetric,
            description: "1 when the host starts stopping; lets a backend tell a stop from silence.");

        public Task StartAsync(CancellationToken cancellationToken)
        {
            lifetime.ApplicationStopping.Register(() => Stopping.Add(1));

            var lost = new List<string>();
            Check<TracerProvider>("traces");
            Check<MeterProvider>("metrics");
            Check<LoggerProvider>("logs");
            if (lost.Count > 0)
            {
                log.LogWarning("The OpenTelemetry resource of {Signals} lacks the Juice instance identity (service.instance.id" +
                    "{Slot}): SetResourceBuilder replaced the Juice layer. Call it before AddJuiceOpenTelemetry(), or set the values yourself.",
                    string.Join(", ", lost), JuiceInstance.SlotId is null ? "" : ", juice.instance.slot.id");
            }
            return Task.CompletedTask;

            void Check<T>(string signal) where T : BaseProvider
            {
                if (sp.GetService<T>() is not { } provider) { return; }
                var attributes = provider.GetResource().Attributes.Select(a => a.Key).ToHashSet();
                if (!attributes.Contains("service.instance.id")
                    || (JuiceInstance.SlotId is not null && !attributes.Contains(JuiceResourceAttributes.InstanceSlotId)))
                {
                    lost.Add(signal);
                }
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
