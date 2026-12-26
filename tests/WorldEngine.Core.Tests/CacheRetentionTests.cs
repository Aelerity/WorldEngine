using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using WorldEngine.Core.Import;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Caching;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Core.Tests
{
    internal static class CacheRetentionTests
    {
        public static async Task<int> Run()
        {
            string root = Path.Combine(Path.GetTempPath(), "we-cache-" + Guid.NewGuid().ToString("N"));
            var cache = new ContentAddressedCache(root);
            int checks = 0;
            void Check(bool ok, string message)
            {
                if (!ok) throw new Exception("Cache: " + message);
                checks++;
            }

            ProviderRequestIdentity At(double lat, double lon)
            {
                var context = Geometry.MapCoordinateContext.CreateSquare(new Geodesy.Wgs84Coordinate(lat, lon), 2000d);
                return new OpenStreetMapTransportProvider().Plan(context, "test").Slices[0].Request.Identity;
            }

            async Task<CacheEntry> Put(ProviderRequestIdentity id, byte value)
            {
                var bytes = new byte[16384];
                bytes[0] = value;
                using var stream = new MemoryStream(bytes);
                return await cache.StoreAsync(id, stream, bytes.Length, CancellationToken.None);
            }

            try
            {
                var florida = At(28.53, -81.36);
                var tampa = At(27.95, -82.46);
                var washington = At(47.60, -122.33);
                var first = await Put(florida, 1);
                var second = await Put(tampa, 2);
                var duplicate = await Put(At(28.54, -81.36), 1);
                Check(first.BlobPath == duplicate.BlobPath, "shared response is stored once");
                var saved = File.GetLastWriteTimeUtc(first.MetadataPath);
                File.SetLastWriteTimeUtc(first.BlobPath, DateTime.UtcNow.AddDays(-4));
                File.SetLastWriteTimeUtc(second.BlobPath, DateTime.UtcNow.AddDays(-2));
                using (var read = cache.OpenRead(first)) Check(read.ReadByte() == 1, "reuse");
                Check(saved == File.GetLastWriteTimeUtc(first.MetadataPath), "use does not reset freshness");
                var retention = new CacheRetention(() => 40000, message => throw new Exception(message));
                using (retention.Begin(root))
                {
                    using (retention.Begin(root)) await Put(washington, 3);
                    Check(cache.CountBlobFiles() == 3, "overlapping import protects pending reads");
                }
                cache = new ContentAddressedCache(root);
                Check(!(await cache.TryGetAsync(tampa, default)).Hit, "least recently used evicted across restart");
                Check((await cache.TryGetAsync(florida, default)).Hit, "recently reused survives");
                Check((await cache.TryGetAsync(washington, default)).Hit, "new download survives");
                Check(cache.CountRequestEntries() == 3, "both shared references survive");
                File.SetLastWriteTimeUtc(first.BlobPath, DateTime.UtcNow.AddDays(-1));
                Check(cache.TrimTo(20000) <= 20000 && cache.CountRequestEntries() == 1, "purge all shared references");
                Check((await cache.TryGetAsync(washington, default)).Hit, "new region remains");
                await Put(washington, 4);
                Check(cache.TrimTo(20000) <= 20000 && cache.CountBlobFiles() == 1, "old refresh blob reclaimed first");
                var refreshed = await cache.TryGetAsync(washington, default);
                using (var read = cache.OpenRead(refreshed.Entry!)) Check(read.ReadByte() == 4, "refresh is discoverable");
                Check(cache.TrimTo(1) == 0, "entry larger than budget");
                await Task.WhenAll(Put(florida, 5), Put(florida, 5), Put(tampa, 5));
                Check(cache.CountBlobFiles() == 1 && cache.CountRequestEntries() == 2, "concurrent publication");
                Check(Directory.GetFiles(Path.Combine(root, "tmp")).Length == 0, "no temporary files left");
                string stale = Path.Combine(root, "tmp", Guid.NewGuid().ToString("N") + ".part");
                File.WriteAllBytes(stale, new byte[65536]);
                Check(cache.TrimTo(40000) <= 40000 && cache.CountBlobFiles() == 1, "interrupted downloads reclaimed first");
                var measurement = new CacheRetention(() => 1, message => throw new Exception(message));
                measurement.Measure(root);
                Check(measurement.UsedBytes > 16384 && cache.CountRequestEntries() == 2, "startup only measures, even with a saved limit");
                var unlimited = new CacheRetention(() => long.MaxValue, message => throw new Exception(message));
                using (unlimited.Begin(root)) { }
                Check(unlimited.UsedBytes == measurement.UsedBytes && cache.CountRequestEntries() == 2, "unlimited preserves the cache");
                if (OperatingSystem.IsWindows())
                {
                    var locked = await Put(washington, 6);
                    File.SetLastWriteTimeUtc(locked.BlobPath, DateTime.UtcNow.AddDays(-5));
                    using (File.OpenRead(locked.BlobPath))
                    {
                        Check(cache.TrimTo(20000) <= 20000, "an open file does not block other evictions");
                        Check((await cache.TryGetAsync(washington, default)).Hit && cache.CountBlobFiles() == 1,
                            "locked response keeps its index");
                    }
                }
                await Contention(Path.Combine(root, "writers"), florida, 4, 200, 0, false, Check);
                await Contention(Path.Combine(root, "lookups"), florida, 1, 300, 2, false, Check);
                await Contention(Path.Combine(root, "held"), florida, 1, 1, 0, true, Check);
                await MissingBlob(Path.Combine(root, "missing"), florida, Check);
                await CanceledCaller(Path.Combine(root, "cancel"), Check);
                Console.WriteLine("Cache retention tests: PASS (" + checks + " checks)");
                return checks;
            }
            finally { RemoveScratch(root); }
        }

        private static async Task Contention(string root, ProviderRequestIdentity id, int writers, int iterations,
            int readers, bool holdRecord, Action<bool, string> check)
        {
            var cache = new ContentAddressedCache(root);
            async Task<CacheEntry> Save(ContentAddressedCache writer, int value)
            {
                using var stream = new MemoryStream(BitConverter.GetBytes(value));
                return await writer.StoreAsync(id, stream, stream.Length, default);
            }

            var seed = await Save(cache, 0);
            using var stop = new CancellationTokenSource();
            int saved = 0;
            int misses = 0;
            var lookups = Enumerable.Range(0, readers).Select(_ => Task.Run(async () =>
            {
                do
                {
                    if (!(await cache.TryGetAsync(id, default)).Hit) Interlocked.Increment(ref misses);
                } while (!stop.IsCancellationRequested);
            })).ToArray();
            try
            {
                using var held = holdRecord ? File.OpenRead(seed.MetadataPath) : null;
                await Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
                {
                    var writer = new ContentAddressedCache(root);
                    for (int i = 1; i <= iterations; i++)
                    {
                        int value = w * iterations + i;
                        var entry = await Save(writer, value);
                        if (BitConverter.ToInt32(File.ReadAllBytes(entry.BlobPath), 0) == value)
                            Interlocked.Increment(ref saved);
                    }
                })));
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(lookups);
            }
            var final = await cache.TryGetAsync(id, default);
            int temporary = Directory.GetFiles(Path.Combine(root, "tmp")).Length;
            string name = Path.GetFileName(root);
            Console.WriteLine($"Cache {name}: {saved}/{writers * iterations} saved, record={final.Hit}, tmp={temporary}");
            check(saved == writers * iterations, name + " returned each new blob");
            check(misses == 0 && final.Hit, name + " record remained readable");
            if (!holdRecord)
            {
                int value = BitConverter.ToInt32(File.ReadAllBytes(final.Entry!.BlobPath), 0);
                check(value > 0 && value % iterations == 0, name + " record points to a writer's final save");
            }
            check(temporary == 0, name + " removed staging files");
        }

        private static async Task MissingBlob(string root, ProviderRequestIdentity id, Action<bool, string> check)
        {
            var cache = new ContentAddressedCache(root);
            foreach (bool removeDirectory in new[] { false, true })
            {
                using var stream = new MemoryStream(new byte[] { 42 });
                var entry = await cache.StoreAsync(id, stream, 1, default);
                File.Delete(entry.BlobPath);
                if (removeDirectory) Directory.Delete(Path.GetDirectoryName(entry.BlobPath)!);
                var timer = Stopwatch.StartNew();
                var lookup = await cache.TryGetAsync(id, default);
                timer.Stop();
                Console.WriteLine($"Missing blob (directory removed={removeDirectory}): {timer.ElapsedMilliseconds} ms");
                check(!lookup.Hit && timer.ElapsedMilliseconds < 300, "missing blob skips the busy-file retry budget");
            }
        }

        private static async Task CanceledCaller(string root, Action<bool, string> check)
        {
            var retention = new CacheRetention(() => 1, message => throw new Exception(message));
            var network = new PausedNetwork();
            using var cancel = new CancellationTokenSource();
            var context = Geometry.MapCoordinateContext.CreateSquare(new Geodesy.Wgs84Coordinate(38.54, -121.74), 2000d);
            var request = new OpenStreetMapTransportProvider().Plan(context, "test").Slices[0].Request;
            try
            {
                using (retention.Begin(root))
                using (var data = new DownloadedSourceData(root, network) { Retention = retention })
                {
                    var fetch = data.FetchAsync(request, cancel.Token);
                    await network.Body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    cancel.Cancel();
                    try { await fetch; throw new Exception("Expected a canceled caller"); }
                    catch (OperationCanceledException) { }
                }
                check(retention.UsedBytes == -1, "canceling the waiter leaves the active writer protected");
            }
            finally { network.Body.Resume.TrySetResult(true); }
            for (int i = 0; i < 500 && retention.UsedBytes < 0; i++) await Task.Delay(10);
            check(retention.UsedBytes == 0 && Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 0,
                "the last writer triggers cleanup after completing publication");
        }

        private sealed class PausedNetwork : HttpMessageHandler
        {
            public readonly PausedBody Body = new PausedBody();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(Body) });
        }

        private sealed class PausedBody : MemoryStream
        {
            public readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> Resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public PausedBody() : base(new byte[16384]) { }
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            {
                Started.TrySetResult(true);
                await Resume.Task;
                return await base.ReadAsync(buffer, offset, count, token);
            }
        }

        // Recursive Directory.Delete can fail on empty subdirectories on Unity Mono under Wine.
        private static void RemoveScratch(string path)
        {
            foreach (var file in Directory.GetFiles(path)) File.Delete(file);
            foreach (var directory in Directory.GetDirectories(path)) RemoveScratch(directory);
            Directory.Delete(path);
        }
    }
}
