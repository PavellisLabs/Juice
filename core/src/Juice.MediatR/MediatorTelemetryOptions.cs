namespace Juice.MediatR
{
    /// <summary>
    /// Switches of the mediator telemetry (<c>AddMediatorTelemetry()</c>): a span on the <c>Juice</c> activity source and the
    /// <c>juice.mediator.*</c> instruments on the <c>Juice</c> meter. Recording needs no OpenTelemetry SDK: any
    /// <c>ActivityListener</c> or <c>MeterListener</c> (or the SDK, through <c>AddSource("Juice")</c> / <c>AddMeter("Juice")</c>) receives it.
    /// </summary>
    public class MediatorTelemetryOptions
    {
        /// <summary>
        /// Records a span and the <c>juice.mediator.*</c> metrics for every mediator request. Default <c>true</c>.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Also records mediator notifications (<c>IMediator.Publish</c>). Default <c>true</c>.
        /// </summary>
        public bool EnableNotifications { get; set; } = true;

        /// <summary>
        /// Optional filter on the request or notification type; return <c>false</c> to skip instrumenting it
        /// (for example a high-frequency query).
        /// </summary>
        public Func<Type, bool>? Filter { get; set; }
    }
}
