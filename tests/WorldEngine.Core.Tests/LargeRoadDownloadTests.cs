using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Tests
{
    internal static class LargeRoadDownloadTests
    {
        private const string Through = "<node id='1' lat='34.63' lon='135.39'/><node id='2' lat='34.64' lon='135.40'/>"
            + "<way id='7'><nd ref='1'/><nd ref='2'/><tag k='highway' v='primary'/><tag k='oneway' v='yes'/><tag k='lanes' v='3'/></way>";
        private const string Branch = "<node id='3' lat='34.65' lon='135.41'/>"
            + "<way id='8'><nd ref='2'/><nd ref='3'/><tag k='highway' v='primary_link'/></way>";
        private const string Turn = "<relation id='9'><member type='way' ref='7' role='from'/><member type='node' ref='2' role='via'/>"
            + "<member type='way' ref='8' role='to'/><tag k='type' v='restriction'/><tag k='restriction' v='no_left_turn'/></relation>";
        private static string Xml(string body) => "<osm version='0.6'>" + body + "</osm>";

        public static async Task<int> Run()
        {
            int checks = 0;
            void Check(bool ok, string why)
            {
                if (!ok) throw new Exception("Large road download: " + why);
                checks++;
            }

            var request = new ImportRequest(34.638179, 135.397204, new[] { Layer.Roads }, 57000)
                { DetailLevel = DetailLevel.MainRoads, ForceRoadSource = RoadSource.OpenStreetMap };
            var context = MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres);
            var small = MapCoordinateContext.CreateSquare(request.Centre, 14336);
            var provider = new OpenStreetMapTransportProvider();
            var single = provider.Plan(context, RoadsLayer.CacheEpoch).Slices.Single();
            var standard = provider.Plan(small, RoadsLayer.CacheEpoch).Slices.Single();
            Check(RoadsLayer.DownloadPlan(small, true).Slices.Single().Request.Identity.CanonicalMetadata ==
                standard.Request.Identity.CanonicalMetadata, "standard query and cache unchanged");

            var sections = RoadsLayer.DownloadPlan(context).Slices;
            var advice = RoadsLayer.DownloadPlan(context, true).Slices;
            Check(sections.Count == 16 && sections[0].SouthDegrees == single.SouthDegrees && sections[0].WestDegrees == single.WestDegrees
                && sections[15].NorthDegrees == single.NorthDegrees && sections[15].EastDegrees == single.EastDegrees, "Osaka extent");
            Check(sections.All(s => (s.Index % 4 == 0 || s.WestDegrees == sections[s.Index - 1].EastDegrees)
                && (s.Index < 4 || s.SouthDegrees == sections[s.Index - 4].NorthDegrees)), "no gaps");
            Check(sections.All(s => s.Query == provider.BuildQuery(s.SouthDegrees, s.WestDegrees, s.NorthDegrees, s.EastDegrees)),
                "Generate always keeps paths, tracks, side roads and relations");
            Check(advice.Count == 4 && advice.All(s => s.Query.Contains("primary_link") && s.Query.Contains("tertiary_link")
                && !s.Query.Contains("way[\"railway\"]") && s.Query.Contains(".restrictionRelations >")), "scale check narrows only main roads");
            Check(sections.Concat(advice).Select(s => s.Request.Identity.StableResourceIdentity).Distinct().Count() == 20
                && sections.Concat(advice).All(s => !s.Request.Identity.StableResourceIdentity.StartsWith("overpass-bbox/", StringComparison.Ordinal)),
                "separate cache keys, no same-area substitution");

            var across = new ImportRequest(0, 179.95, new[] { Layer.Roads }, 57344);
            var split = RoadsLayer.DownloadPlan(MapCoordinateContext.CreateSquare(across.Centre, 57344)).Slices;
            Check(split.Any(s => s.WestDegrees == -180) && split.Any(s => s.EastDegrees == 180)
                && split.All(s => s.LongitudeSpanDegrees > 0 && s.LongitudeSpanDegrees < 1), "no wrapped antimeridian section");

            var source = new Sections();
            var result = await RoadsLayer.Acquire(request, context, source, null, default);
            using var baseline = new MemoryStream(Encoding.UTF8.GetBytes(Xml(Through + Branch + Turn)));
            var singleData = new OsmXmlTransportParser().Parse(baseline, default);
            var merged = result.Dataset!;
            Check(source.Count == 16 && merged.Ways.Count == 2 && merged.Nodes.Count == 3 && merged.Relations.Count == 1,
                "complete ways and restriction deduplicated across seam");
            string Graph(WorldEngine.Core.Transport.TransportDataset data) =>
                new TransportTopologyCompiler().Compile(RoadsLayer.AtGroundLevel(data, data.Ways, out _), context).ToCanonicalMetadata();
            Check(Graph(singleData) == Graph(merged), "identical directed graph and geometry");
            source = new Sections { FailAt = 13 };
            result = await RoadsLayer.Acquire(request, context, source, null, default);
            Check(result.Dataset == null && source.Count == 13 && result.Failure.Contains("13 of 16"), "no partial map after a failed section");
            result = await RoadsLayer.Acquire(request, context, new Sections { Conflict = true }, null, default);
            Check(result.Dataset == null && result.Failure.Contains("disagree"), "inconsistent snapshots never silently merged");

            using (var stream = new GuardedStream(new MemoryStream(Encoding.UTF8.GetBytes("<remark>")), TimeSpan.FromSeconds(1),
                () => { }, _ => { }, checkRemarks: true))
            {
                bool rejected = false;
                var bytes = new byte[12];
                await stream.ReadAsync(bytes, 2, 4, default);
                try { await stream.ReadAsync(bytes, 3, 4, default); }
                catch (DownloadReadException) { rejected = true; }
                Check(rejected, "remark straddling two network reads rejected");
            }

            string folder = Path.Combine(Path.GetTempPath(), "we-large-roads-" + Guid.NewGuid().ToString("N"));
            try
            {
                var server = new Server();
                using var data = new DownloadedSourceData(folder, server);
                var first = await data.FetchAsync(advice[0].Request, default);
                Check(first.Succeeded && server.Calls == 2, "HTTP 200 with an Overpass remark retried");
                var cached = await data.FetchAsync(advice[0].Request, default);
                using (var reader = new StreamReader(cached.OpenRead()))
                    Check(server.Calls == 2 && reader.ReadToEnd() == Xml(Through), "only complete answer cached");
                await data.FetchAsync(sections[0].Request, default);
                Check(server.Calls == 3, "a scale check cannot answer a full download");
                await data.FetchAsync(single.Request, default);
                result = await RoadsLayer.Acquire(request, context, new ImportPlanningTiming.Recorder(data), null, default);
                Check(server.Calls == 4 && result.Dataset?.Ways.Count == 1, "existing whole-map download reused once");
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

            Console.WriteLine("Large road downloads: " + checks + " checks passed");
            return checks;
        }

        private sealed class Sections : ISourceData
        {
            internal int Count, FailAt;
            internal bool Conflict;
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                if (++Count == FailAt) return Task.FromResult(SourceResponse.Failed(null, "busy"));
                string body = Count == 6 ? Through : Count == 11 ? Through + Branch + Turn : "";
                if (Count == 11 && Conflict) body = body.Replace("34.63", "34.62");
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(Xml(body)))));
            }
        }

        private sealed class Server : HttpMessageHandler
        {
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Xml(++Calls == 1 ? Through + "<remark>runtime error</remark>" : Through), Encoding.UTF8, "application/xml")
                });
        }
    }
}
