using Juice.MediatR;
using Juice.OpenTelemetry;
using Juice.OpenTelemetry.Lifecycle;
using Juice.OpenTelemetry.Mediator;
using Juice.OpenTelemetry.Resources;
using Microsoft.Extensions.Configuration;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class JuiceOpenTelemetryServiceCollectionExtensions
    {
        /// <summary>
        /// Adds the Juice instrumentation that needs services: the mediator spans and metrics (<c>AddMediatorTelemetry()</c> in
        /// <c>Juice.MediatR</c>, which records them with or without an OpenTelemetry SDK). <see cref="JuiceOpenTelemetryOptions"/>
        /// and <see cref="MediatorTelemetryOptions"/> combine: a request is instrumented only when both allow it.
        /// <para>Collect what Juice records by adding its source and meter to the host's providers:
        /// <c>services.AddOpenTelemetry().WithTracing(t => t.AddJuiceInstrumentation()).WithMetrics(m => m.AddJuiceInstrumentation())</c>.
        /// Exporters and sampling stay in that host configuration.</para>
        /// <para><b>Instance identity.</b> It also adds, to the resource of every tracer, meter and logger provider the host builds
        /// from this service collection, <c>process.pid</c>, <c>service.instance.id</c> (a Guid per process) and, under IIS
        /// (<c>APP_POOL_ID</c> set), <c>juice.instance.slot.id</c> (<c>&lt;machine&gt;/&lt;pool&gt;</c>, the same for every process an
        /// application pool starts). Juice is the lowest layer: whatever the host sets wins, whichever of
        /// <c>AddService(name, serviceInstanceId: ...)</c>, <c>ConfigureResource</c> or this call comes first, and so do keys named in
        /// <c>OTEL_RESOURCE_ATTRIBUTES</c>. <c>AddService(name)</c> alone keeps the SDK's own instance id. An id set on one signal
        /// only splits the process into two instances: set it for all signals.
        /// The counter <see cref="JuiceResourceAttributes.StoppingMetric"/> is recorded when the host starts stopping.
        /// The counter is static, so several hosts in one process each record it once.</para>
        /// <para>Known gaps: <c>SetResourceBuilder</c> discards these values <b>in either call order</b>, because Juice's layer runs
        /// first: use <c>ConfigureResource</c> instead, or set the values yourself (one startup warning is logged when the id, or
        /// under IIS the slot, is then missing); providers built with
        /// <c>Sdk.Create*ProviderBuilder()</c> instead of the host's services get none of this and no warning.</para>
        /// </summary>
        public static IServiceCollection AddJuiceOpenTelemetry(this IServiceCollection services,
            Action<JuiceOpenTelemetryOptions>? configure = default)
        {
            if (!services.Any(d => d.ImplementationType == typeof(JuiceInstanceLifecycle)))
            {
                // Registered in a scratch collection and moved to the front, so Juice is the bottom resource layer: the SDK
                // runs resource callbacks in registration order, and a later layer wins.
                var scratch = new ServiceCollection();
                scratch.ConfigureOpenTelemetryTracerProvider((sp, b) => b.ConfigureResource(r => r.AddDetector(Detector(sp))));
                scratch.ConfigureOpenTelemetryMeterProvider((sp, b) => b.ConfigureResource(r => r.AddDetector(Detector(sp))));
                scratch.ConfigureOpenTelemetryLoggerProvider((sp, b) => b.ConfigureResource(r => r.AddDetector(Detector(sp))));
                for (var i = scratch.Count - 1; i >= 0; i--) { services.Insert(0, scratch[i]); }
                services.AddHostedService<JuiceInstanceLifecycle>();
            }

            services.AddOptions<JuiceOpenTelemetryOptions>();
            if (configure != null)
            {
                services.Configure(configure);
            }
            services.AddMediatorTelemetry();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<MediatorTelemetryOptions>, JuiceOpenTelemetryMediatorOptionsSetup>());
            return services;
        }

        private static JuiceInstanceDetector Detector(IServiceProvider sp)
            => new(JuiceInstance.Values, sp.GetService<IConfiguration>()?["OTEL_RESOURCE_ATTRIBUTES"]);
    }
}
