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
                log.LogWarning("The OpenTelemetry resource lacks the Juice instance identity ({Missing}): SetResourceBuilder discards the " +
                    "Juice layer in either call order. Use ConfigureResource instead, or set the values yourself.", string.Join("; ", lost));
            }
            return Task.CompletedTask;

            void Check<T>(string signal) where T : BaseProvider
            {
                if (sp.GetService<T>() is not { } provider) { return; }
                var attributes = provider.GetResource().Attributes.Select(a => a.Key).ToHashSet();
                var missing = new[] { "service.instance.id", JuiceInstance.SlotId is null ? null : JuiceResourceAttributes.InstanceSlotId }
                    .Where(k => k is not null && !attributes.Contains(k));
                if (missing.Any()) { lost.Add($"{signal}: {string.Join(", ", missing)}"); }
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
