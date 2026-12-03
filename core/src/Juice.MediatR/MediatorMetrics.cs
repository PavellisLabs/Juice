using System.Diagnostics.Metrics;
using Juice.Messaging.Diagnostics;

namespace Juice.MediatR
{
    /// <summary>
    /// Counters of the identified (idempotent) commands. Every call records on two meters:
    /// <list type="bullet">
    /// <item>the <c>Juice</c> meter (<see cref="JuiceMeter"/>) as <c>juice.mediator.identified_commands.received|duplicated|processed|failed</c>
    /// (<c>{command}</c>) and <c>juice.mediator.identified_commands.duration</c> (seconds);</item>
    /// <item>the <c>delivery.metrics</c> meter as <c>identified_commands_*</c> and <c>identified_commands_latency_ms</c>. These names are
    /// obsolete and kept unchanged for existing dashboards until a major version.</item>
    /// </list>
    /// The only tag is <c>command</c>, the command type name.
    /// </summary>
    public static class MediatorMetrics
    {
        private static readonly Meter Meter = new(
            name: "delivery.metrics",
            version: "1.0.0");

        // ─── Juice meter ───────────────────────────────────────────────────────

        private static readonly Counter<long> JuiceReceived = JuiceMeter.Meter.CreateCounter<long>(
            "juice.mediator.identified_commands.received", unit: "{command}", description: "Identified commands received.");

        private static readonly Counter<long> JuiceDuplicated = JuiceMeter.Meter.CreateCounter<long>(
            "juice.mediator.identified_commands.duplicated", unit: "{command}", description: "Identified commands received again with a known key.");

        private static readonly Counter<long> JuiceProcessed = JuiceMeter.Meter.CreateCounter<long>(
            "juice.mediator.identified_commands.processed", unit: "{command}", description: "Identified commands processed.");

        private static readonly Counter<long> JuiceFailed = JuiceMeter.Meter.CreateCounter<long>(
            "juice.mediator.identified_commands.failed", unit: "{command}", description: "Identified commands that failed.");

        private static readonly Histogram<double> JuiceDuration = JuiceMeter.Meter.CreateHistogram<double>(
            "juice.mediator.identified_commands.duration", unit: "s", description: "Identified command processing duration.");

        // ─── delivery.metrics (obsolete names, unchanged) ──────────────────────

        /// <summary>
        /// identified_commands_received
        /// </summary>
        private static readonly Counter<long> IdentifiedCommandReceivedCounter =
            Meter.CreateCounter<long>(
                "identified_commands_received",
                description: "Total identified command received");

        /// <summary>
        /// Counts a received identified command.
        /// <para>Records <c>juice.mediator.identified_commands.received</c> on the <c>Juice</c> meter and the obsolete
        /// <c>identified_commands_received</c> on <c>delivery.metrics</c>.</para>
        /// </summary>
        public static void IncrementIdentifiedCommandReceived(string commandName)
        {
            var tag = new KeyValuePair<string, object?>("command", commandName);
            IdentifiedCommandReceivedCounter.Add(1, tag);
            JuiceReceived.Add(1, tag);
        }

        /// <summary>
        /// identified_commands_duplicated
        /// </summary>
        private static readonly Counter<long> IdentifiedCommandDuplicatedCounter =
            Meter.CreateCounter<long>(
                "identified_commands_duplicated",
                description: "Total identified command duplicates");

        /// <summary>
        /// Counts a duplicate identified command (<c>juice.mediator.identified_commands.duplicated</c>; the obsolete
        /// <c>identified_commands_duplicated</c> on <c>delivery.metrics</c>).
        /// </summary>
        public static void IncrementIdentifiedCommandDuplicated(string commandName)
        {
            var tag = new KeyValuePair<string, object?>("command", commandName);
            IdentifiedCommandDuplicatedCounter.Add(1, tag);
            JuiceDuplicated.Add(1, tag);
        }

        /// <summary>
        /// identified_commands_processed
        /// </summary>
        private static readonly Counter<long> IdentifiedCommandProcessedCounter =
            Meter.CreateCounter<long>(
                "identified_commands_processed",
                description: "Total identified command processed");

        /// <summary>
        /// Counts a processed identified command (<c>juice.mediator.identified_commands.processed</c>; the obsolete
        /// <c>identified_commands_processed</c> on <c>delivery.metrics</c>).
        /// </summary>
        public static void IncrementIdentifiedCommandProcessed(string commandName)
        {
            var tag = new KeyValuePair<string, object?>("command", commandName);
            IdentifiedCommandProcessedCounter.Add(1, tag);
            JuiceProcessed.Add(1, tag);
        }

        ///<summary>
        /// identified_commands_failed
        /// </summary>
        private static readonly Counter<long> IdentifiedCommandFailedCounter =
            Meter.CreateCounter<long>(
                "identified_commands_failed",
                description: "Total identified command failed");

        /// <summary>
        /// Counts a failed identified command (<c>juice.mediator.identified_commands.failed</c>; the obsolete
        /// <c>identified_commands_failed</c> on <c>delivery.metrics</c>).
        /// </summary>
        public static void IncrementIdentifiedCommandFailed(string commandName)
        {
            var tag = new KeyValuePair<string, object?>("command", commandName);
            IdentifiedCommandFailedCounter.Add(1, tag);
            JuiceFailed.Add(1, tag);
        }

        /// <summary>
        /// identified_commands_latency_ms
        /// </summary>
        private static readonly Histogram<double> IdentifiedCommandLatencyHistogram =
            Meter.CreateHistogram<double>(
                "identified_commands_latency_ms",
                unit: "ms",
                description: "Identified command processing latency in milliseconds");

        /// <summary>
        /// Records an identified command's processing time: <c>juice.mediator.identified_commands.duration</c> in seconds, and the
        /// obsolete <c>identified_commands_latency_ms</c> in milliseconds on <c>delivery.metrics</c>.
        /// </summary>
        public static void RecordIdentifiedCommandLatency(
            string commandName,
            TimeSpan elapsed)
        {
            var tag = new KeyValuePair<string, object?>("command", commandName);
            IdentifiedCommandLatencyHistogram.Record(elapsed.TotalMilliseconds, tag);
            JuiceDuration.Record(elapsed.TotalSeconds, tag);
        }

    }
}
