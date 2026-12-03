using Microsoft.Extensions.Options;

namespace Juice.MediatR.Diagnostics
{
    // The instrumented path is a separate method on purpose: the lambda captures the request, and a closure is allocated
    // at method entry, so the unobserved path must not share a method with it.

    /// <summary>
    /// Outermost behavior (<see cref="int.MinValue"/>): the span and duration cover every other behavior, idempotency
    /// and the transaction included.
    /// </summary>
    internal sealed class MediatorTelemetryBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    {
        private readonly IOptions<MediatorTelemetryOptions> _options;

        public MediatorTelemetryBehavior(IOptions<MediatorTelemetryOptions> options)
        {
            _options = options;
        }

        public int Order => int.MinValue;

        public ValueTask<TResponse> Handle(TRequest request, RequestHandlerDelegate<TRequest, TResponse> next, CancellationToken cancellationToken)
            => _options.Value.ShouldInstrument(typeof(TRequest), notification: false) && MediatorTelemetry.IsObserved
                ? Instrumented(request, next, cancellationToken)
                : next.Invoke(request, cancellationToken);

        private static ValueTask<TResponse> Instrumented(TRequest request, RequestHandlerDelegate<TRequest, TResponse> next, CancellationToken cancellationToken)
            => MediatorTelemetry.RunAsync(typeof(TRequest), "request", () => next.Invoke(request, cancellationToken));
    }

    /// <inheritdoc cref="MediatorTelemetryBehavior{TRequest, TResponse}"/>
    internal sealed class MediatorTelemetryBehavior<TRequest> : IPipelineBehavior<TRequest>
        where TRequest : IRequest
    {
        private readonly IOptions<MediatorTelemetryOptions> _options;

        public MediatorTelemetryBehavior(IOptions<MediatorTelemetryOptions> options)
        {
            _options = options;
        }

        public int Order => int.MinValue;

        public ValueTask Handle(TRequest request, RequestHandlerDelegate<TRequest> next, CancellationToken cancellationToken)
            => _options.Value.ShouldInstrument(typeof(TRequest), notification: false) && MediatorTelemetry.IsObserved
                ? Instrumented(request, next, cancellationToken)
                : next.Invoke(request, cancellationToken);

        private static ValueTask Instrumented(TRequest request, RequestHandlerDelegate<TRequest> next, CancellationToken cancellationToken)
            => MediatorTelemetry.RunAsync(typeof(TRequest), "request", () => next.Invoke(request, cancellationToken));
    }

    /// <inheritdoc cref="MediatorTelemetryBehavior{TRequest, TResponse}"/>
    internal sealed class MediatorNotificationTelemetryBehavior<TNotification> : INotificationPipelineBehavior<TNotification>
        where TNotification : INotification
    {
        private readonly IOptions<MediatorTelemetryOptions> _options;

        public MediatorNotificationTelemetryBehavior(IOptions<MediatorTelemetryOptions> options)
        {
            _options = options;
        }

        public int Order => int.MinValue;

        public ValueTask Handle(TNotification notification, NotificationHandlerDelegate<TNotification> next, CancellationToken cancellationToken)
            => _options.Value.ShouldInstrument(typeof(TNotification), notification: true) && MediatorTelemetry.IsObserved
                ? Instrumented(notification, next, cancellationToken)
                : next.Invoke(notification, cancellationToken);

        private static ValueTask Instrumented(TNotification notification, NotificationHandlerDelegate<TNotification> next, CancellationToken cancellationToken)
            => MediatorTelemetry.RunAsync(typeof(TNotification), "notification", () => next.Invoke(notification, cancellationToken));
    }
}
