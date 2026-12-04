namespace Juice.OpenTelemetry
{
    /// <summary>
    /// Names Juice adds to the OpenTelemetry resource and the metric it records when the host stops.
    /// </summary>
    public static class JuiceResourceAttributes
    {
        /// <summary>
        /// The stable slot a process runs in: <c>&lt;machine&gt;/&lt;APP_POOL_ID&gt;</c> under IIS, so the successive processes of
        /// one application pool (recycles) share it. Not set outside IIS.
        /// </summary>
        public const string InstanceSlotId = "juice.instance.slot.id";

        /// <summary>
        /// Counter, 1 when the host starts stopping. It reaches a backend when the meter provider shuts down, which is on host
        /// dispose, so it needs <c>AddJuiceInstrumentation()</c> on the meter provider and a push exporter.
        /// </summary>
        public const string StoppingMetric = "juice.instance.stopping";
    }
}
