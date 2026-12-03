using Juice.MediatR;
using Juice.OpenTelemetry;
using Juice.OpenTelemetry.Mediator;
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
        /// </summary>
        public static IServiceCollection AddJuiceOpenTelemetry(this IServiceCollection services,
            Action<JuiceOpenTelemetryOptions>? configure = default)
        {
            services.AddOptions<JuiceOpenTelemetryOptions>();
            if (configure != null)
            {
                services.Configure(configure);
            }
            services.AddMediatorTelemetry();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<MediatorTelemetryOptions>, JuiceOpenTelemetryMediatorOptionsSetup>());
            return services;
        }
    }
}
