using System;
using System.IO;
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
                Console.WriteLine("Cache retention tests: PASS (" + checks + " checks)");
                return checks;
            }
            finally { RemoveScratch(root); }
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
