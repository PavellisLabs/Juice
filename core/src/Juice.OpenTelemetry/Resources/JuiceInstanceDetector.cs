using OpenTelemetry.Resources;

namespace Juice.OpenTelemetry.Resources
{
    /// <summary>
    /// Supplies the Juice values, minus the keys <c>OTEL_RESOURCE_ATTRIBUTES</c> names: the SDK's environment detector sits below
    /// Juice's layer, so the environment would otherwise lose to Juice.
    /// </summary>
    internal sealed class JuiceInstanceDetector(IReadOnlyDictionary<string, object> values, string? otelResourceAttributes) : IResourceDetector
    {
        public Resource Detect()
        {
            var result = new Dictionary<string, object>(values);
            foreach (var pair in (otelResourceAttributes ?? "").Split(','))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0) { result.Remove(Uri.UnescapeDataString(pair[..eq].Trim())); }
            }
            return new Resource(result);
        }
    }
}
