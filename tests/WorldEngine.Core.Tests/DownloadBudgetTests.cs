using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Downloads cannot hold an Import (ticket #79): the road download has a total budget over every
    /// server and retry, then the map tiles; every other download is bounded too; the cache answers
    /// first for the same area. All through the plan seam with the game's downloader over a fake
    /// network: nothing here touches the real network.
    /// </summary>
    internal static class DownloadBudgetTests
    {
        private const double Latitude = 38.5449, Longitude = -121.7405, MapSize = 2000d;

        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AllRoadServersHangingFallsBackToTilesWithinTheBudget();
            checks += await TheCacheAnswersForTheSameAreaWithoutTheNetwork();
            checks += await AnOlderDownloadOfTheSameAreaStandsInWhenTheServersFail();
            checks += await ACancelDuringAHangReturnsPromptly();
            checks += await AHangingElevationSourceLeavesTerrainOutAndTheImportGoesOn();
            checks += await AnOldOpenStreetMapAnswerIsDownloadedAgain();
            checks += await AnOldAnswerStandsInWhenTheRefreshFails();
            checks += await AnOldAnswerStandsInWhenTheRefreshHangs();
            checks += await AnOldRoadDownloadOfTheSameAreaIsRefreshedAndReportedWhenItFails();
            checks += await OnlyChangingSourcesAreRefreshed();
            checks += await TwoWritersOfTheSameAnswerBothSucceed();
            Console.WriteLine("Download budget tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> AllRoadServersHangingFallsBackToTilesWithinTheBudget()
        {
            // Every Overpass server accepts the connection and never answers, ignoring cancellation
            // like a stalled connection; the map tiles answer at once (with nothing).
            var network = new FakeNetwork((request, token) => IsTiles(request) ? NotFound() : Hang());
            var log = new ConcurrentQueue<string>();
            var steps = new ConcurrentQueue<string>();
            ImportRequest request = Request(Layer.Roads);
            request.RoadDownloadBudget = TimeSpan.FromSeconds(3);
            request.Log = log.Enqueue;

            ImportResult result;
            var timer = Stopwatch.StartNew();
            using (var folder = new TempFolder())
            using (var source = new DownloadedSourceData(folder.Path, network, log.Enqueue))
                result = await ImportPlanner.PlanAsync(request, source, new Steps(steps), CancellationToken.None);
            double seconds = timer.Elapsed.TotalSeconds;

            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            string reasons = string.Join(" | ", roads.Entries.Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason));
            string[] overpassHosts = network.Hosts.Where(h => h != TilesHost).Distinct().ToArray();
            Check(seconds < 6, "a hanging road download ends within its 3 s budget plus the tiles (" + S(seconds) + ")");
            Check(overpassHosts.Length == 1, "only the selected Overpass server is tried inside the budget: " + string.Join(", ", network.Hosts));
            Check(network.Hosts.Contains(TilesHost), "the map tiles are tried after the budget");
            Check(roads.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("within 3 s") && e.Reason.Contains("map tile")),
                "the report says no road server answered within the budget and the tiles failed too: " + reasons);
            Check(steps.Any(s => overpassHosts.Any(s.Contains) && s.Contains(" s left")), "the progress text names the server and the seconds left: " + string.Join(" | ", steps.Distinct().Take(12)));
            Check(overpassHosts.All(h => log.Any(l => l.Contains(h) && l.Contains("no answer"))), "every attempt is logged with its server and outcome: " + string.Join(" | ", log));
            return 6;
        }

        private static async Task<int> TheCacheAnswersForTheSameAreaWithoutTheNetwork()
        {
            // The earlier Import's centre had seven decimals (a place search), this one six (typed):
            // 3 cm apart, the same area. Its road download is in the cache.
            var network = new FakeNetwork((request, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            var log = new ConcurrentQueue<string>();
            ImportResult result;
            using (var folder = new TempFolder())
            {
                await Store(folder.Path, OverpassIdentity(Latitude + 3e-7, Longitude + 1e-7), Streets);
                using (var source = new DownloadedSourceData(folder.Path, network, log.Enqueue))
                    result = await ImportPlanner.PlanAsync(Request(Layer.Roads), source, null, CancellationToken.None);
            }
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(network.Hosts.IsEmpty, "a road download of the same area in the cache sends no request: " + string.Join(", ", network.Hosts));
            Check(result.Plan.Roads != null && result.Plan.Roads.Source == RoadSource.OpenStreetMap && result.Plan.Roads.Submissions.Count > 0,
                "the roads plan from the cached OpenStreetMap download: " + string.Join(" | ", roads.Entries.Select(e => e.Feature + ": " + e.Reason)));
            Check(roads.Notes.Contains("Roads from OpenStreetMap (Overpass)"), "the note names OpenStreetMap, with no stand-in: " + string.Join(" | ", roads.Notes));
            Check(log.Any(l => l.Contains("from the cache, same area and query")), "the log says the cache answered for the same area: " + string.Join(" | ", log));
            return 4;
        }

        private static async Task<int> AnOlderDownloadOfTheSameAreaStandsInWhenTheServersFail()
        {
            // The cache holds this area from an older query version only; every server is busy.
            var network = new FakeNetwork((request, token) => Task.FromResult(new HttpResponseMessage(IsTiles(request) ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable)));
            ImportResult result, unreadable;
            using (var folder = new TempFolder())
            {
                await Store(folder.Path, OlderQuery(OverpassIdentity(Latitude, Longitude)), Streets);
                using (var source = new DownloadedSourceData(folder.Path, network))
                    result = await ImportPlanner.PlanAsync(Request(Layer.Roads), source, null, CancellationToken.None);
            }
            using (var folder = new TempFolder())
            {
                await Store(folder.Path, OlderQuery(OverpassIdentity(Latitude, Longitude)), "<html>not OpenStreetMap</html>");
                using (var source = new DownloadedSourceData(folder.Path, network))
                    unreadable = await ImportPlanner.PlanAsync(Request(Layer.Roads), source, null, CancellationToken.None);
            }
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(network.Hosts.Any(h => h != TilesHost), "the servers are asked first");
            Check(result.Plan.Roads != null && result.Plan.Roads.Source == RoadSource.OpenStreetMap && result.Plan.Roads.Submissions.Count > 0, "the older download plans the roads");
            Check(roads.Notes.Any(n => n.Contains("earlier download of the same area") && n.Contains("osm-transport-overpass-xml/2") && n.Contains("did not answer")),
                "the report says an earlier download of an older query version stood in, and why: " + string.Join(" | ", roads.Notes));
            LayerReport unreadableRoads = unreadable.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(unreadable.Plan.Roads == null && unreadableRoads.Entries.Any(e => e.Reason.Contains("could not be read") && e.Reason.Contains("map tile")),
                "an older download this version cannot read counts as none, and the tiles are tried: " + string.Join(" | ", unreadableRoads.Entries.Select(e => e.Reason)));
            return 4;
        }

        private static async Task<int> ACancelDuringAHangReturnsPromptly()
        {
            var network = new FakeNetwork((request, token) => Hang());
            ImportRequest request = Request(Layer.Roads);
            request.RoadDownloadBudget = TimeSpan.FromSeconds(60);
            using (var folder = new TempFolder())
            using (var source = new DownloadedSourceData(folder.Path, network))
            using (var cancel = new CancellationTokenSource())
            {
                var timer = Stopwatch.StartNew();
                var progress = new ActionProgress(step => { if (step.Contains(" s left")) cancel.CancelAfter(300); });
                bool cancelled = false;
                try { await ImportPlanner.PlanAsync(request, source, progress, cancel.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled && timer.Elapsed.TotalSeconds < 3, "a cancel while every road server hangs ends planning as a cancel at once (" + S(timer.Elapsed.TotalSeconds) + ")");
            }
            return 1;
        }

        private static async Task<int> AHangingElevationSourceLeavesTerrainOutAndTheImportGoesOn()
        {
            // Every server hangs. Elevation is required for the Terrain Layer: it is left out with the
            // reason; the roads go to the tiles; nothing waits beyond its own budget.
            var network = new FakeNetwork((request, token) => IsTiles(request) ? NotFound() : Hang());
            ImportRequest request = Request(Layer.Terrain, Layer.Roads);
            request.RoadDownloadBudget = TimeSpan.FromSeconds(2);
            ImportResult result;
            var timer = Stopwatch.StartNew();
            using (var folder = new TempFolder())
            using (var source = new DownloadedSourceData(folder.Path, network, null, Providers.Networking.DownloadBudget.Within(TimeSpan.FromSeconds(2))))
                result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            double seconds = timer.Elapsed.TotalSeconds;
            LayerReport terrain = result.Report.Layers.Single(l => l.Layer == Layer.Terrain);
            Check(result.Plan.Terrain == null && terrain.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("within 2 s")),
                "the Terrain Layer is left out, saying no elevation server answered in time: " + string.Join(" | ", terrain.Entries.Select(e => e.Reason)));
            Check(result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Any(e => e.Reason.Contains("map tile")), "the Import goes on to the roads");
            Check(seconds < 20, "no download holds the Import beyond its budget (" + S(seconds) + ")");
            return 3;
        }

        // Ticket #105: answers from services whose data changes (OpenStreetMap) are downloaded again
        // once they are more than 30 days old; the old answer stands in when that fails.

        private static async Task<int> AnOldOpenStreetMapAnswerIsDownloadedAgain()
        {
            var network = new FakeNetwork((request, token) => Ok("new"));
            DownloadRequestSpec spec = Spec("openstreetmap");
            using (var folder = new TempFolder())
            {
                await StoreAged(folder.Path, spec.Identity, "old", TimeSpan.FromDays(40));
                string first, second;
                bool standIn;
                using (var source = new DownloadedSourceData(folder.Path, network))
                {
                    SourceResponse response = await source.FetchAsync(spec, CancellationToken.None);
                    first = Read(response); standIn = response.IsStandIn;
                }
                var offline = new FakeNetwork((request, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
                using (var source = new DownloadedSourceData(folder.Path, offline))
                    second = Read(await source.FetchAsync(spec, CancellationToken.None));
                Check(network.Hosts.Count == 1 && first == "new" && !standIn, "an answer saved 40 days ago is downloaded again and the new answer is used: " + first);
                Check(second == "new" && offline.Hosts.IsEmpty, "the new answer is saved, so the next Import reads it from the cache: " + second + ", " + offline.Hosts.Count + " request(s)");
            }
            using (var folder = new TempFolder())
            {
                var unused = new FakeNetwork((request, token) => Ok("new"));
                await StoreAged(folder.Path, spec.Identity, "old", TimeSpan.FromDays(29));
                string answer;
                using (var source = new DownloadedSourceData(folder.Path, unused))
                    answer = Read(await source.FetchAsync(spec, CancellationToken.None));
                Check(answer == "old" && unused.Hosts.IsEmpty, "an answer saved 29 days ago is read from the cache without the network");
            }
            return 3;
        }

        private static async Task<int> AnOldAnswerStandsInWhenTheRefreshFails()
        {
            var network = new FakeNetwork((request, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
            var log = new ConcurrentQueue<string>();
            DownloadRequestSpec spec = Spec("openstreetmap");
            using (var folder = new TempFolder())
            {
                DateTime saved = await StoreAged(folder.Path, spec.Identity, "old", TimeSpan.FromDays(40));
                string date = saved.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                SourceResponse response, again;
                int asked;
                using (var source = new DownloadedSourceData(folder.Path, network, log.Enqueue))
                {
                    response = await source.FetchAsync(spec, CancellationToken.None);
                    asked = network.Hosts.Count;
                    again = await source.FetchAsync(spec, CancellationToken.None);
                }
                Check(asked > 0 && Read(response) == "old" && response.IsStandIn, "the servers are asked, and when they fail the old answer is used");
                Check(response.Note.Contains("saved " + date) && response.Note.Contains("more than 30 days old") && response.Note.Contains("did not answer"),
                    "the note says an older copy was used, with its save date and why: " + response.Note);
                Check(log.Any(l => l.Contains("saved " + date) && l.Contains("more than 30 days old")), "the log says so too: " + string.Join(" | ", log));
                Check(Read(again) == "old" && again.IsStandIn && network.Hosts.Count == asked, "the same request again in this Import uses the old answer without asking the servers again");
            }
            return 4;
        }

        private static async Task<int> AnOldAnswerStandsInWhenTheRefreshHangs()
        {
            var network = new FakeNetwork((request, token) => Hang());
            DownloadRequestSpec spec = Spec("openstreetmap");
            spec.Budget = Providers.Networking.DownloadBudget.Within(TimeSpan.FromSeconds(2));
            using (var folder = new TempFolder())
            {
                await StoreAged(folder.Path, spec.Identity, "old", TimeSpan.FromDays(40));
                var timer = Stopwatch.StartNew();
                SourceResponse response;
                using (var source = new DownloadedSourceData(folder.Path, network))
                    response = await source.FetchAsync(spec, CancellationToken.None);
                Check(timer.Elapsed.TotalSeconds < 5 && Read(response) == "old" && response.IsStandIn,
                    "a refresh that gets no answer within its budget falls back to the old answer (" + S(timer.Elapsed.TotalSeconds) + ")");
            }
            return 1;
        }

        private static async Task<int> AnOldRoadDownloadOfTheSameAreaIsRefreshedAndReportedWhenItFails()
        {
            // The old road download was made with a centre 3 cm off; the servers are busy.
            var network = new FakeNetwork((request, token) => Task.FromResult(new HttpResponseMessage(IsTiles(request) ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable)));
            ImportResult result;
            using (var folder = new TempFolder())
            {
                await StoreAged(folder.Path, OverpassIdentity(Latitude + 3e-7, Longitude + 1e-7), Streets, TimeSpan.FromDays(167));
                using (var source = new DownloadedSourceData(folder.Path, network))
                    result = await ImportPlanner.PlanAsync(Request(Layer.Roads), source, null, CancellationToken.None);
            }
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(network.Hosts.Any(h => h != TilesHost), "an old road download of the same area is downloaded again");
            Check(result.Plan.Roads != null && result.Plan.Roads.Source == RoadSource.OpenStreetMap && result.Plan.Roads.Submissions.Count > 0,
                "the old download plans the roads when the servers fail, not the tiles");
            Check(roads.Notes.Any(n => n.Contains("Roads from OpenStreetMap (Overpass), from a download saved") && n.Contains("more than 30 days old")),
                "the Roads note says an older copy was used and when it was saved: " + string.Join(" | ", roads.Notes));
            return 3;
        }

        private static async Task<int> OnlyChangingSourcesAreRefreshed()
        {
            // Elevation and land-cover rasters are fixed datasets: their answers are kept however old.
            string[] fixedSources = { "usgs", "copernicus", "esa-worldcover", "usgs-mrds", "nominatim" };
            string[] changing = { "openstreetmap", "openstreetmap-hydrology", "openstreetmap-vegetation", "openfreemap" };
            foreach (string provider in fixedSources.Concat(changing))
            {
                var network = new FakeNetwork((request, token) => Ok("new"));
                DownloadRequestSpec spec = Spec(provider);
                string answer;
                using (var folder = new TempFolder())
                {
                    await StoreAged(folder.Path, spec.Identity, "old", TimeSpan.FromDays(400));
                    using (var source = new DownloadedSourceData(folder.Path, network))
                        answer = Read(await source.FetchAsync(spec, CancellationToken.None));
                }
                bool refreshes = changing.Contains(provider);
                Check(refreshes ? answer == "new" && network.Hosts.Count == 1 : answer == "old" && network.Hosts.IsEmpty,
                    provider + (refreshes ? ": an old answer is downloaded again" : ": an old answer is kept") + " (got " + answer + ")");
            }
            return fixedSources.Length + changing.Length;
        }

        private static DownloadRequestSpec Spec(string provider)
        {
            var descriptor = new Providers.Core.ProviderDescriptor(new Providers.Core.ProviderId(provider), new Providers.Core.DatasetId("test-data"), "1",
                new[] { Providers.Core.ProviderLayerKind.Elevation }, Providers.Core.ProviderCoverage.Global, null, Providers.Core.ProviderAuthorityTier.GlobalReference, 0,
                Providers.Credentials.CredentialRequirement.None,
                new Providers.RateLimiting.RateLimitPolicy(1, TimeSpan.Zero, 0, TimeSpan.FromSeconds(30), 1L << 20),
                new Providers.Provenance.LicenseDescriptor("test", Providers.Provenance.LicenseClass.AttributionRequired, "https://example.test", "test"),
                new System.Collections.Generic.Dictionary<string, string>());
            var identity = new Providers.Core.ProviderRequestIdentity(descriptor, "GET", "tile/1/2/3", new System.Collections.Generic.Dictionary<string, string> { { "format", "test" } });
            return new DownloadRequestSpec(identity, _ => new HttpRequestMessage(HttpMethod.Get, "https://data.example.test/tile"));
        }

        /// <summary>
        /// Beta review (bugs 1): the place check, a Go to search and an Import's planning share the
        /// cache folder. Two of them saving the same answer at the same moment must both succeed
        /// rather than one failing its download because the other's file is already there.
        /// </summary>
        private static async Task<int> TwoWritersOfTheSameAnswerBothSucceed()
        {
            Providers.Core.ProviderRequestIdentity identity = Spec("race").Identity;
            using var folder = new TempFolder();
            var failures = new ConcurrentQueue<string>();
            for (int round = 0; round < 40; round++)
            {
                var cache = new Providers.Caching.ContentAddressedCache(Path.Combine(folder.Path, "round" + round));
                string content = "the same answer " + round;
                using var start = new ManualResetEventSlim(false);
                Task[] writers = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
                {
                    start.Wait();
                    try
                    {
                        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(content)))
                            await cache.StoreAsync(identity, stream, 1 << 20, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue(ex.GetType().Name + ": " + ex.Message);
                    }
                })).ToArray();
                start.Set();
                await Task.WhenAll(writers);
            }
            Check(failures.IsEmpty, "cache: two tasks writing the same entry both succeed: " + string.Join(" | ", failures.Take(3)));
            var last = new Providers.Caching.ContentAddressedCache(Path.Combine(folder.Path, "round39"));
            Providers.Caching.CacheLookupResult hit = await last.TryGetAsync(identity, CancellationToken.None);
            string read = hit.Hit ? File.ReadAllText(hit.Entry!.BlobPath) : string.Empty;
            Check(read == "the same answer 39", "cache: the entry both wrote reads back whole: " + read);
            return 2;
        }

        /// <summary>Stores an answer as if it had been saved <paramref name="age"/> ago; returns that time (UTC).</summary>
        private static async Task<DateTime> StoreAged(string folder, Providers.Core.ProviderRequestIdentity identity, string content, TimeSpan age)
        {
            var cache = new Providers.Caching.ContentAddressedCache(folder);
            Providers.Caching.CacheEntry entry;
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(content)))
                entry = await cache.StoreAsync(identity, stream, 1 << 20, CancellationToken.None);
            DateTime saved = DateTime.UtcNow - age;
            File.SetLastWriteTimeUtc(entry.MetadataPath, saved);
            return saved;
        }

        private static string Read(SourceResponse response)
        {
            if (!response.Succeeded) return "failed: " + response.Failure;
            using (var reader = new StreamReader(response.OpenRead())) return reader.ReadToEnd();
        }

        private static Task<HttpResponseMessage> Ok(string content) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });

        /// <summary>The same request as an older version of the query would have made it.</summary>
        private static Providers.Core.ProviderRequestIdentity OlderQuery(Providers.Core.ProviderRequestIdentity current) =>
            new Providers.Core.ProviderRequestIdentity(current.Provider, "POST", current.StableResourceIdentity, new System.Collections.Generic.Dictionary<string, string>
            {
                { "format", "osm-xml-0.6" }, { "queryContract", "osm-transport-overpass-xml/2" }, { "querySha256", "0123" }, { "cacheEpoch", "worldengine-roads/0" }
            });

        /// <summary>Two named residential streets crossing at the map centre.</summary>
        private static readonly string Streets = "<osm version=\"0.6\">"
            + "<node id=\"1\" lat=\"38.5449\" lon=\"-121.7440\"/><node id=\"2\" lat=\"38.5449\" lon=\"-121.7405\"/><node id=\"3\" lat=\"38.5449\" lon=\"-121.7370\"/>"
            + "<node id=\"4\" lat=\"38.5420\" lon=\"-121.7405\"/><node id=\"5\" lat=\"38.5478\" lon=\"-121.7405\"/>"
            + "<way id=\"10\"><nd ref=\"1\"/><nd ref=\"2\"/><nd ref=\"3\"/><tag k=\"highway\" v=\"residential\"/><tag k=\"name\" v=\"First Street\"/></way>"
            + "<way id=\"11\"><nd ref=\"4\"/><nd ref=\"2\"/><nd ref=\"5\"/><tag k=\"highway\" v=\"residential\"/><tag k=\"name\" v=\"B Street\"/></way>"
            + "</osm>";

        /// <summary>The identity the Roads Layer gives its OpenStreetMap download of the map around a centre.</summary>
        private static Providers.Core.ProviderRequestIdentity OverpassIdentity(double latitude, double longitude) =>
            new Providers.OSM.OpenStreetMapTransportProvider().Plan(Geometry.MapCoordinateContext.CreateSquare(new Geodesy.Wgs84Coordinate(latitude, longitude), MapSize), "worldengine-roads/1")
                .Slices[0].Request.Identity;

        private static async Task Store(string folder, Providers.Core.ProviderRequestIdentity identity, string content)
        {
            var cache = new Providers.Caching.ContentAddressedCache(folder);
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(content)))
                await cache.StoreAsync(identity, stream, 1 << 20, CancellationToken.None);
        }

        private const string TilesHost = "tiles.openfreemap.org";
        private static bool IsTiles(HttpRequestMessage request) => request.RequestUri!.Host == TilesHost;

        private static ImportRequest Request(params Layer[] layers) =>
            new ImportRequest(Latitude, Longitude, layers, MapSize) { RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), RoadRetryPause = TimeSpan.Zero };

        /// <summary>A server that never answers and ignores cancellation, as a stalled connection may.</summary>
        private static Task<HttpResponseMessage> Hang() => new TaskCompletionSource<HttpResponseMessage>().Task;

        private static Task<HttpResponseMessage> NotFound() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        private static string S(double seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class FakeNetwork : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _answer;
            public FakeNetwork(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) { _answer = answer; }
            public ConcurrentQueue<string> Hosts { get; } = new ConcurrentQueue<string>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Hosts.Enqueue(request.RequestUri!.Host);
                return _answer(request, cancellationToken);
            }
        }

        private sealed class TempFolder : IDisposable
        {
            public TempFolder() { Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-budget-" + Guid.NewGuid().ToString("N")); }
            public string Path { get; }
            public void Dispose() { try { if (Directory.Exists(Path)) Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private sealed class ActionProgress : IProgress<string>
        {
            private readonly Action<string> _action;
            public ActionProgress(Action<string> action) { _action = action; }
            public void Report(string value) => _action(value);
        }

        private sealed class Steps : IProgress<string>
        {
            private readonly ConcurrentQueue<string> _steps;
            public Steps(ConcurrentQueue<string> steps) { _steps = steps; }
            public void Report(string value) => _steps.Enqueue(value);
        }
    }
}
