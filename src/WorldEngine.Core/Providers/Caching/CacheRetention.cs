using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace WorldEngine.Core.Providers.Caching
{
    /// <summary>
    /// One per live cache. A downloaded response opens its file lazily, sometimes much later
    /// in planning. Evict only after the last overlapping operation releases its responses.
    /// All calls run on the download workers, never the game's UI thread.
    /// </summary>
    public sealed class CacheRetention
    {
        private readonly object _gate = new object();
        private readonly Func<long> _limit;
        private readonly Action<string> _log;
        private int _active;

        public CacheRetention(Func<long> limit, Action<string> log)
        {
            _limit = limit;
            _log = log;
        }

        public IDisposable Begin(string root)
        {
            lock (_gate) _active++;
            return new Session(this, root);
        }

        private sealed class Session : IDisposable
        {
            private CacheRetention? _owner;
            private readonly string _root;

            public Session(CacheRetention owner, string root) { _owner = owner; _root = root; }

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                if (owner == null) return;
                lock (owner._gate)
                {
                    if (--owner._active != 0) return;
                    try
                    {
                        long limit = owner._limit();
                        long remaining = new ContentAddressedCache(_root).TrimTo(limit);
                        if (remaining > limit) owner._log("Cache still over limit. Some files are in use.");
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        owner._log("Could not trim the download cache: " + ex.Message);
                    }
                }
            }
        }
    }

    public sealed partial class ContentAddressedCache
    {
        // The on-disk database has one index record per request and one blob per distinct
        // response. Rebuild the reverse index when idle so old databases need no migration.
        internal long TrimTo(long limit)
        {
            if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
            var blobs = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
            var index = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);
            long bytes = 0;
            foreach (var dir in new DirectoryInfo(_blobRoot).EnumerateDirectories())
            {
                if (dir.Name.Length != 2 || (dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var file in dir.EnumerateFiles("*.blob"))
                {
                    string hash = Path.GetFileNameWithoutExtension(file.Name);
                    if (!IsKey(hash) || !hash.StartsWith(dir.Name, StringComparison.Ordinal)) continue;
                    blobs[hash] = file;
                    bytes += file.Length;
                }
            }

            var records = new DirectoryInfo(_requestRoot).GetFiles("*.meta")
                .Where(file => IsKey(Path.GetFileNameWithoutExtension(file.Name))).ToArray();
            bytes += records.Sum(file => file.Length);
            // Leftover partial files from an interrupted import are never readable entries.
            var partials = new DirectoryInfo(_tempRoot).GetFiles("*.part")
                .Where(file => Guid.TryParseExact(file.Name.Split('.')[0], "N", out _)).ToArray();
            bytes += partials.Sum(file => file.Length);
            if (bytes <= limit) return bytes;
            foreach (var file in partials) Remove(file);
            if (bytes <= limit) return bytes;

            foreach (var file in records)
            {
                try
                {
                    var record = CacheMetadata.Parse(File.ReadAllText(file.FullName));
                    if (file.Name != record.RequestKey + ".meta" || !blobs.ContainsKey(record.ContentSha256))
                    {
                        Remove(file);
                        continue;
                    }
                    if (!index.TryGetValue(record.ContentSha256, out var references))
                        index.Add(record.ContentSha256, references = new List<FileInfo>());
                    references.Add(file);
                }
                catch (Exception ex) when (ex is FormatException || ex is OverflowException) { Remove(file); }
            }

            // Old versions left unreferenced blobs after refresh. Reclaim those before live data.
            foreach (var pair in blobs.OrderBy(p => index.ContainsKey(p.Key)).ThenBy(p => p.Value.LastWriteTimeUtc))
            {
                if (bytes <= limit) break;
                if (index.TryGetValue(pair.Key, out var references))
                {
                    foreach (var file in references) Remove(file);
                }
                Remove(pair.Value);
            }
            return bytes;

            void Remove(FileInfo file)
            {
                long length = file.Length;
                File.Delete(file.FullName);
                bytes -= length;
            }
        }
    }
}
