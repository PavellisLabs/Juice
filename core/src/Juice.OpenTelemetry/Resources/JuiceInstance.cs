namespace Juice.OpenTelemetry.Resources
{
    internal static class JuiceInstance
    {
        internal static readonly string ServiceInstanceId = Guid.NewGuid().ToString("D");
        internal static readonly string? SlotId = Compute(Environment.GetEnvironmentVariable, Environment.MachineName);

        internal static readonly IReadOnlyDictionary<string, object> Values = Build();

        private static Dictionary<string, object> Build()
        {
            var values = new Dictionary<string, object>
            {
                ["service.instance.id"] = ServiceInstanceId,
                ["process.pid"] = Environment.ProcessId
            };
            if (SlotId is not null) { values[JuiceResourceAttributes.InstanceSlotId] = SlotId; }
            return values;
        }

        internal static string? Compute(Func<string, string?> env, string machine)
        {
            var pool = env("APP_POOL_ID")?.Trim();
            if (string.IsNullOrEmpty(pool) || pool.Any(char.IsControl)) { return null; }
            var slot = machine + "/" + pool;
            return slot.Length > 256 ? null : slot;
        }
    }
}
