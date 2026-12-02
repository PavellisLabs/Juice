using Xunit;

namespace Juice.Core.Tests
{
    /// <summary>
    /// Tests that rewrite appsettings.Development.json in the output folder. The file store empties the file before it
    /// writes it, and every test that builds its configuration reads that file, so these run on their own, after the
    /// parallel tests, instead of beside a test that may read the file half written.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class AppSettingsWriterCollection
    {
        public const string Name = "Writes appsettings.Development.json";
    }
}
