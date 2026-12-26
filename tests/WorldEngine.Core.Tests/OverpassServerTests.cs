using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    /// How the OpenStreetMap (Overpass) downloads reach the public servers: a failed connection logs
    /// its real cause, the requests name the mod, retries stay on the selected server, and answers may come compressed.
    /// </summary>
    internal static class OverpassServerTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AFailedConnectionLogsItsCause();
            checks += await OverpassRequestsNameTheMod();
            checks += await OnlyTheChosenServerReceivesTheQuery();
            checks += TheRealNetworkAcceptsCompressedAnswers();
            Console.WriteLine("Overpass server tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> AFailedConnectionLogsItsCause()
        {
            var network = new ScriptedNetwork(_ => throw new HttpRequestException("An error occurred while sending the request",
                new WebException("Error: TrustFailure (Authentication failed, see inner exception.)",
                    new System.IO.IOException("certificate verify failed at https://overpass-api.de/api/interpreter?data=secret-query"), WebExceptionStatus.TrustFailure, null)));
            var lines = new ConcurrentQueue<string>();
            await Fetch(network, Davis, lines.Enqueue);
            string log = string.Join("\n", lines);
            Check(log.Contains("connection failed: An error occurred while sending the request"), "the log keeps the outer message: " + log);
            Check(log.Contains("WebException") && log.Contains("TrustFailure"), "the log names the inner exception and its status: " + log);
            Check(log.Contains("IOException: certificate verify failed"), "the log names the innermost cause: " + log);
            Check(!log.Contains("secret-query") && log.Contains("overpass-api.de"), "an address in a message keeps its host only: " + log);
            return 4;
        }

        private static async Task<int> OverpassRequestsNameTheMod()
        {
            var network = new ScriptedNetwork(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            await Fetch(network, Davis, null);
            string agent = network.Requests.First().Agent;
            Check(agent == ClientIdentity.UserAgent, "the Overpass request sends the mod's User-Agent: " + agent);
            Check(agent.StartsWith("WorldEngine-CS2-mod/", StringComparison.Ordinal), "the User-Agent names the application and its version: " + agent);
            Check(agent.IndexOf('@') < 0 && agent.IndexOf("http", StringComparison.OrdinalIgnoreCase) < 0 && agent.IndexOf(Environment.UserName, StringComparison.OrdinalIgnoreCase) < 0
                && agent.IndexOf(Environment.MachineName, StringComparison.OrdinalIgnoreCase) < 0, "the User-Agent carries no personal or machine details: " + agent);
            return 3;
        }

        private static async Task<int> OnlyTheChosenServerReceivesTheQuery()
        {
            var network = new ScriptedNetwork(_ => Answer());
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                using var downloads = new DownloadedSourceData(folder, network) { Server = Providers.OSM.OverpassServer.NorthAmerica };
                var first = await downloads.FetchAsync(Request(Davis), CancellationToken.None);
                Check(first.Succeeded && network.Requests.Single().Host == "ovp.dresel.systems", "regional server selected");
                var outside = await downloads.FetchAsync(Request(Monaco), CancellationToken.None);
                Check(!outside.Succeeded && network.Requests.Count == 1, "no silent fallback outside coverage");
                downloads.Server = Providers.OSM.OverpassServer.PrivateCoffee;
                var next = await downloads.FetchAsync(Request(Monaco), CancellationToken.None);
                Check(next.Succeeded && network.Requests.Last().Host == "overpass.private.coffee", "global selection");
                var spec = Providers.OSM.OverpassEndpointPool.Select(Request(Davis), downloads.Server);
                Check(spec.Servers.Count == 1 && spec.Budget != null, "preference preserves the budget");
                using var retry = spec.Build(null, 4);
                Check(retry.RequestUri!.Host == "overpass.private.coffee", "retry stays with selected operator");
                var main = Providers.OSM.OverpassEndpointPool.Select(Request(Davis), Providers.OSM.OverpassServer.Main);
                Check(main.Servers.Count == 1 && main.Servers[0].Host == "overpass-api.de", "main is pinned too");
                var cache = new Providers.Caching.ContentAddressedCache(folder);
                var record = (await cache.TryGetAsync(Request(Monaco).Identity, default)).Entry!;
                var saved = DateTime.UtcNow.AddDays(-31);
                System.IO.File.SetLastWriteTimeUtc(record.MetadataPath, saved);
                downloads.Server = Providers.OSM.OverpassServer.NorthAmerica;
                var stale = await downloads.FetchAsync(Request(Monaco), default);
                Check(stale.Succeeded && stale.IsStandIn && stale.Note.Contains(saved.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
                    && network.Requests.Count == 2, "old out-of-region downloads are dated stand-ins with no network request");
                var nassau = Request((25.04, -77.35));
                var unavailable = await downloads.FetchAsync(nassau, default);
                Check(!unavailable.Succeeded && network.Requests.Count == 2, "regional extract excludes Nassau");
                downloads.Server = Providers.OSM.OverpassServer.Automatic;
                var worldwide = await downloads.FetchAsync(nassau, default);
                // Automatic favours whichever global mirror answered most recently.
                Check(worldwide.Succeeded && network.Requests.Count == 3 &&
                    nassau.Servers.Any(server => server.Host == network.Requests.Last().Host) &&
                    network.Requests.Last().Host != "ovp.dresel.systems",
                    "Automatic still fetches Nassau from a global server");
                Check(Providers.OSM.OverpassEndpointPool.CoveredByNorthAmerica(25.7, -80.3, 25.9, -80.1) &&
                    Providers.OSM.OverpassEndpointPool.CoveredByNorthAmerica(24.48, -81.9, 24.64, -81.7),
                    "Miami and Key West remain covered");
                Check(!Providers.OSM.OverpassEndpointPool.CoveredByNorthAmerica(25.7, -80.3, 25.9, -79.4),
                    "a query that extends beyond the Florida coast must fit in full");
                return 11;
            }
            finally { System.IO.Directory.Delete(folder, true); }
        }

        private static int TheRealNetworkAcceptsCompressedAnswers()
        {
            using (HttpMessageHandler handler = DownloadedSourceData.CreateNetwork())
            {
                var client = handler as HttpClientHandler;
                Check(client != null && (client.AutomaticDecompression & DecompressionMethods.GZip) != 0 && (client.AutomaticDecompression & DecompressionMethods.Deflate) != 0,
                    "the real network asks for gzip/deflate answers and unpacks them");
            }
            return 1;
        }

        private static readonly (double Lat, double Lon) Davis = (TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude);
        private static readonly (double Lat, double Lon) Monaco = (43.7384, 7.4246);

        private static DownloadRequestSpec Request((double Lat, double Lon) at)
        {
            var context = Geometry.MapCoordinateContext.CreateSquare(new Geodesy.Wgs84Coordinate(at.Lat, at.Lon), 2000d);
            DownloadRequestSpec request = new Providers.OSM.OpenStreetMapTransportProvider().Plan(context, "2026-11-14").Slices[0].Request;
            request.Budget = new DownloadBudget(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
            return request;
        }

        private static async Task Fetch(HttpMessageHandler network, (double Lat, double Lon) at, Action<string>? log)
        {
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-overpass-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var downloads = new DownloadedSourceData(folder, network, log))
                    await downloads.FetchAsync(Request(at), CancellationToken.None);
            }
            finally
            {
                if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true);
            }
        }

        private static HttpResponseMessage Answer() =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<?xml version=\"1.0\"?><osm version=\"0.6\"></osm>", Encoding.UTF8, "application/xml") };

        private sealed class Sent
        {
            public Sent(string host, string agent) { Host = host; Agent = agent; }
            public string Host { get; }
            public string Agent { get; }
        }

        private sealed class ScriptedNetwork : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _answer;
            public ScriptedNetwork(Func<HttpRequestMessage, HttpResponseMessage> answer) { _answer = answer; }
            public List<Sent> Requests { get; } = new List<Sent>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string agent = request.Headers.TryGetValues("User-Agent", out IEnumerable<string>? values) ? string.Join(" ", values) : string.Empty;
                lock (Requests) Requests.Add(new Sent(request.RequestUri!.Host, agent));
                return Task.FromResult(_answer(request));
            }
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
