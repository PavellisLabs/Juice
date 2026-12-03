using System.Collections.Concurrent;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Juice.Extensions.Options.Stores
{
    public abstract class OptionsMutableJsonFileStore : IOptionsMutableStore
    {
        // One writer per file in this process: an update reads, merges and writes the whole file,
        // so two concurrent updates would otherwise lose one of them.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        protected abstract Task<string> GetPhysicalPathAsync();

        public virtual async Task UpdateAsync(string section, object? options)
        {
            var physicalPath = Path.GetFullPath(await GetPhysicalPathAsync());
            var fileLock = _fileLocks.GetOrAdd(physicalPath, _ => new SemaphoreSlim(1, 1));
            await fileLock.WaitAsync();
            try
            {
                var dir = Path.GetDirectoryName(physicalPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var jObject = (File.Exists(physicalPath)
                    ? JsonConvert.DeserializeObject<JObject>(await File.ReadAllTextAsync(physicalPath))
                    : null) ?? new JObject();

                var keys = section.Split(':');
                JObject jSection2 = jObject;
                foreach (var key in keys)
                {
                    if (jSection2.TryGetValue(key, out var section2) && section2 is JObject jObject2)
                    {
                        jSection2 = jObject2;
                    }
                    else
                    {
                        jSection2[key] = new JObject();
                        jSection2 = (JObject)jSection2[key]!;
                    }
                }

                jSection2.Merge(JObject.Parse(JsonConvert.SerializeObject(options ?? new { })), new JsonMergeSettings
                {
                    MergeArrayHandling = MergeArrayHandling.Replace,
                    MergeNullValueHandling = MergeNullValueHandling.Merge
                });

                await WriteAtomicallyAsync(physicalPath, JsonConvert.SerializeObject(jObject, Formatting.Indented));
            }
            finally
            {
                fileLock.Release();
            }
        }

        /// <summary>
        /// Writes the whole file to a temporary file beside it, then moves it over the original, so a reader
        /// (a configuration reload, another process) sees the old content or the new, never an empty or partial file.
        /// </summary>
        private static async Task WriteAtomicallyAsync(string path, string content)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, content);
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        File.Move(temp, path, overwrite: true);
                        return;
                    }
                    catch (Exception ex) when (attempt < 50 && ex is IOException or UnauthorizedAccessException)
                    {
                        // Windows refuses to replace a file another process holds open without delete sharing,
                        // such as a configuration reload reading it (FileShare.ReadWrite); that read is short, so try again (about 2 s in all)
                        await Task.Delay(Math.Min(5 * attempt, 50));
                    }
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
    }
}
