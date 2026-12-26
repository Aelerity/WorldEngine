using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.USGS;

namespace WorldEngine.Core.Tests
{
    internal static class RegionPreparationTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            void Check(bool ok, string why)
            {
                if (!ok) throw new Exception("Region preparation: " + why);
                checks++;
            }

            const string json = "{\"latitude\":\"40.75\",\"longitude\":\"-73.98\",\"scale\":\"1:1 (100%)\",\"layers\":\"Terrain,Water\",\"title\":\"NYC\"}";
            var tile = RegionTile.Parse(json)!;
            var input = new PanelInput { Latitude = "40.7500", Longitude = "-73.98" };
            Check(tile.Matches(input), "numeric coordinates and scale agree");
            input.ScalePercent = 120;
            Check(!tile.Matches(input), "wrong scale");
            input.ScalePercent = 100;
            input.Longitude = "-73.97";
            Check(!tile.Matches(input), "wrong place");
            foreach (var invalid in new[] { "", "{", "{}", json.Replace("40.75", "NaN"), json.Replace("Water", "Road"),
                json.Replace("Water", "Terrain"), json.Replace("Water", "0"), json.Replace("100%", "105%") })
                Check(RegionTile.Parse(invalid) == null, "invalid tile rejected");

            var request = tile.Request(2000);
            Check(request.Layers.Count == 2 && request.Includes(Layer.Terrain) && request.Includes(Layer.Water),
                "only requested layers");
            input.Busy = true;
            input.RunningLayers = request.Layers;
            var view = new PanelModel().View(input);
            Check(view.ToJson().Contains("\"regionPrefetchVersion\":1") && view.Layers.All(l => l.Checked),
                "capability and original layer selection");
            Check(view.Steps.Count == ImportSteps.For(request.Layers, false, false).Count, "running steps use this job");
            input.MapSizeMetres = 2000;
            input.PlaceCheck = new PlaceCheck(PanelModel.PlaceKey(input), null, string.Empty, 200000);
            double? own = PanelModel.EstimateSeconds(input);
            input.RunningLayers = null;
            Check(own > 0 && own < PanelModel.EstimateSeconds(input), "the estimate counts this job, not every ticked layer");


            string root = Path.Combine(Path.GetTempPath(), "we-prep-" + Guid.NewGuid().ToString("N"));
            try
            {
                var network = new Network();
                using var data = new DownloadedSourceData(root, network);
                int ready = await RegionPreparation.WarmAsync(request, data, default);
                int calls = network.Calls.Count;
                Check(calls > 2 && calls == ready && calls <= RegionPreparation.Limit, "bounded requests");
                Check(network.Calls.First().Host == "tiles.openfreemap.org" &&
                    network.Calls.Any(uri => uri.AbsolutePath.EndsWith("exportImage")) &&
                    !network.Calls.Any(uri => uri.AbsolutePath.EndsWith("interpreter")), "water then terrain only");
                var context = MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres, 0d, request.Scale);
                var source = new ImportPlanningTiming.Recorder(data);
                var set = await WaterLayer.DownloadTiles(context, source, null, "Water", "water", default);
                var repeat = await WaterLayer.DownloadTiles(context, source, null, "Trees", "parks", default);
                Check(set.Bytes(0).SequenceEqual(repeat.Bytes(0)) && set.Bytes(0).Length > 0, "independent response streams");
                // The fake tiles all have the same bytes, hence the same underlying
                // blob. Parallel readers must not block each other while touching it.
                var shared = await source.FetchAsync(WaterLayer.TileRequest(WaterLayer.PlanTiles(context), 0,
                    "https://tiles.openfreemap.org/{z}/{x}/{y}"), default);
                Parallel.For(0, 100, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
                {
                    using var stream = shared.OpenRead();
                    if (stream.ReadByte() != '<') throw new IOException("Shared tile changed");
                });
                var usgs = new Usgs3DepTerrainProvider().PlanHighFidelity(context);
                foreach (var part in usgs.ElevationTiles) await data.FetchAsync(part.Request, default);
                Check(network.Calls.Count == calls, "real tile requests exactly reuse prepared blobs");

                var roads = new ImportRequest(40.75, -73.98, new[] { Layer.Roads }, 2000);
                data.Server = OverpassServer.PrivateCoffee;
                network.Status = HttpStatusCode.ServiceUnavailable;
                Check(await RegionPreparation.WarmAsync(roads, data, default) == 0 &&
                    network.Calls.Count == calls + 1 && network.Calls.Last().Host == "overpass.private.coffee",
                    "one pinned attempt on a busy server");
                network.Status = HttpStatusCode.OK;
                var slice = new OpenStreetMapTransportProvider().Plan(context, RoadsLayer.CacheEpoch).Slices[0];
                Check((await data.FetchAsync(slice.Request, default)).Succeeded && network.Calls.Count == calls + 2,
                    "normal download after failed preparation");
                Check(await RegionPreparation.WarmAsync(roads, data, default) == 1 && network.Calls.Count == calls + 2,
                    "exact road hit");
                var other = new ImportRequest(40.81, -73.98, new[] { Layer.Roads }, 2000);
                using var stop = new CancellationTokenSource();
                var otherArea = MapCoordinateContext.CreateSquare(other.Centre, other.RealWorldWidthMetres);
                var absent = WaterLayer.TileRequest(WaterLayer.PlanTiles(otherArea), 0, "https://tiles.openfreemap.org/{z}/{x}/{y}");
                network.Status = HttpStatusCode.NotFound;
                int before = network.Calls.Count;
                var empty = await source.FetchAsync(absent, default);
                var again = await source.FetchAsync(absent, default);
                Check(empty.StatusCode == HttpStatusCode.NotFound && again.StatusCode == HttpStatusCode.NotFound &&
                    network.Calls.Count == before + 1, "missing tile requested once across layers");
                network.Status = HttpStatusCode.OK;
                Check((await new ImportPlanningTiming.Recorder(data).FetchAsync(absent, default)).Succeeded &&
                    network.Calls.Count == before + 2, "no negative cache across imports");
                network.Block = true;
                var pending = RegionPreparation.WarmAsync(other, data, stop.Token);
                await network.Started.Task.WaitAsync(TimeSpan.FromSeconds(6));
                stop.Cancel();
                try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (OperationCanceledException) { }
                // The deadline can return before the canceled handler's finally runs.
                bool canceled = await network.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(canceled && Directory.GetFiles(Path.Combine(root, "tmp")).Length == 0, "cancel stops transfer and clears staging");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
            Console.WriteLine("Region preparation: PASS (" + checks + " checks)");
            return checks;
        }

        private sealed class Network : HttpMessageHandler
        {
            public readonly List<Uri> Calls = new List<Uri>();
            public HttpStatusCode Status = HttpStatusCode.OK;
            public readonly TaskCompletionSource<bool> Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> Stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Block;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Uri uri = request.RequestUri!;
                lock (Calls) Calls.Add(uri);
                if (Block)
                {
                    Started.TrySetResult(true);
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { Stopped.TrySetResult(token.IsCancellationRequested); }
                }
                string text = uri.AbsolutePath.EndsWith("query") ? "{\"features\":[{\"attributes\":{\"Dataset_ID\":\"test\"}}]}" : "<osm/>";
                return new HttpResponseMessage(Status) { Content = new StringContent(text) };
            }
        }
    }
}
