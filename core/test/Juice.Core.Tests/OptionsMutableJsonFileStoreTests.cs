using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Juice.Extensions.Options.Stores;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Juice.Core.Tests
{
    /// <summary>
    /// The JSON file store must never leave a reader with an empty or partial file, and must not lose an update
    /// when several are made at once (PavellisLabs/Juice#136).
    /// </summary>
    public sealed class OptionsMutableJsonFileStoreTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "juice-store-" + Guid.NewGuid().ToString("N"));

        private sealed class FileStore(string path) : OptionsMutableJsonFileStore
        {
            protected override Task<string> GetPhysicalPathAsync() => Task.FromResult(path);
        }

        [Fact]
        public async Task Concurrent_updates_should_all_be_kept_Async()
        {
            var path = Path.Combine(_dir, "appsettings.json");
            const int writers = 40;

            // a separate store per writer, as each scope or tenant resolves its own
            await Task.WhenAll(Enumerable.Range(0, writers).Select(i =>
                Task.Run(() => new FileStore(path).UpdateAsync("Section:Key" + i, new { Value = i }))));

            var section = (JObject)JObject.Parse(await File.ReadAllTextAsync(path))["Section"]!;
            section.Properties().Should().HaveCount(writers);
            Enumerable.Range(0, writers).Should().OnlyContain(i => (int)section["Key" + i]!["Value"]! == i);
            Directory.GetFiles(_dir).Should().ContainSingle("temporary files must not be left behind");
        }

        [Fact]
        public async Task Reader_should_never_see_an_empty_or_partial_file_Async()
        {
            var path = Path.Combine(_dir, "appsettings.json");
            var store = new FileStore(path);
            await store.UpdateAsync("Section", new { Value = 0, Padding = new string('x', 64 * 1024) });

            using var stop = new CancellationTokenSource();
            var reads = 0;
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    string text;
                    try
                    {
                        // open the way the configuration file provider does (PhysicalFileInfo.CreateReadStream)
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var sr = new StreamReader(stream);
                        text = await sr.ReadToEndAsync();
                    }
                    catch (IOException)
                    {
                        continue; // the file is being replaced at this instant
                    }
                    var json = JObject.Parse(text); // throws on an empty or partial file
                    json["Section"]!["Value"].Should().NotBeNull();
                    reads++;
                    await Task.Delay(1);
                }
            });

            for (var i = 1; i <= 100; i++)
            {
                await store.UpdateAsync("Section", new { Value = i });
            }
            stop.Cancel();
            await reader;

            reads.Should().BePositive();
            ((int)JObject.Parse(await File.ReadAllTextAsync(path))["Section"]!["Value"]!).Should().Be(100);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }
    }
}
