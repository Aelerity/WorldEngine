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
    /// its real cause, the requests name the mod, a server that answered is asked first next time and
    /// a server that failed goes last, and answers may come compressed.
    /// </summary>
    internal static class OverpassServerTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AFailedConnectionLogsItsCause();
            checks += await OverpassRequestsNameTheMod();
            checks += await AServerThatAnsweredIsAskedFirstAndAFailedOneLast();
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

        private static async Task<int> AServerThatAnsweredIsAskedFirstAndAFailedOneLast()
        {
            // First download: the main server cannot be reached, the first mirror is busy, the second answers.
            // Second download: the server that answered is asked first; it is busy now, so the server never
            // tried yet comes before the two that failed.
            bool second = false;
            var network = new ScriptedNetwork(r =>
            {
                string host = r.RequestUri!.Host;
                if (host == "overpass-api.de") throw new HttpRequestException("An error occurred while sending the request");
                if (host == "overpass.kumi.systems" && !second) return Answer();
                if (host == "maps.mail.ru") return Answer();
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            });
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-overpass-order-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var downloads = new DownloadedSourceData(folder, network))
                {
                    SourceResponse first = await downloads.FetchAsync(Request(Davis), CancellationToken.None);
                    Check(first.Succeeded, "the first download succeeds from the second mirror");
                    string firstHosts = string.Join(", ", network.Requests.Select(q => q.Host));
                    Check(firstHosts == "overpass-api.de, overpass.private.coffee, overpass.kumi.systems", "the first download tries the servers in the listed order: " + firstHosts);

                    second = true;
                    int before = network.Requests.Count;
                    SourceResponse next = await downloads.FetchAsync(Request(Monaco), CancellationToken.None);
                    Check(next.Succeeded, "the second download succeeds");
                    string nextHosts = string.Join(", ", network.Requests.Skip(before).Select(q => q.Host));
                    Check(nextHosts == "overpass.kumi.systems, maps.mail.ru", "the server that answered goes first, then a server not yet tried before those that failed: " + nextHosts);
                }
            }
            finally
            {
                if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true);
            }
            return 4;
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
