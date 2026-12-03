using Juice.MediatR;
using Microsoft.Extensions.Options;

namespace Juice.OpenTelemetry.Mediator
{
    /// <summary>
    /// Applies <see cref="JuiceOpenTelemetryOptions"/> to the mediator telemetry it now delegates to. Both option types
    /// combine with AND: a request is instrumented only when both allow it.
    /// </summary>
    internal sealed class JuiceOpenTelemetryMediatorOptionsSetup : IPostConfigureOptions<MediatorTelemetryOptions>
    {
        private readonly IOptions<JuiceOpenTelemetryOptions> _legacy;

        public JuiceOpenTelemetryMediatorOptionsSetup(IOptions<JuiceOpenTelemetryOptions> legacy)
        {
            _legacy = legacy;
        }

        public void PostConfigure(string? name, MediatorTelemetryOptions options)
        {
            if (name != Options.DefaultName)
            {
                return;
            }
            var legacy = _legacy.Value;
            options.Enabled &= legacy.EnableMediatorInstrumentation;
            options.EnableNotifications &= legacy.EnableNotificationInstrumentation;
            var own = options.Filter;
            var other = legacy.Filter;
            if (other != null)
            {
                options.Filter = own == null ? other : type => own(type) && other(type);
            }
        }
    }
}
