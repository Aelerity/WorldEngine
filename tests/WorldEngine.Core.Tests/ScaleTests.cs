using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket 180: the Import scale. Distances for matching mapped points to planned junctions follow
    /// the scale without falling below the planner's own junction moves; built objects keep their
    /// game size; and the recommended scale per place (scale study 2026-11-26).
    /// </summary>
    internal static class ScaleTests
    {
        private static readonly double[] Scales = { 0.5d, 1d, 1.5d, 2d };

        public static async Task<int> Run()
        {
            int checks = 0;
            checks += MatchDistancesFollowTheScaleAboveTheJunctionMoves();
            checks += SignalsSnapToJunctionsAtEveryScale();
            checks += CrosswalksAtTheJunctionNodeStayAtEveryScale();
            checks += CulDeSacsKeepTheirGameSizeAndSnap();
            checks += MiniRoundaboutsSnapAndKeepTheirSize();
            checks += RecommendationFromPieces();
            checks += await RecommendationFromSyntheticGrids();
            checks += await TheSuggestedDownloadServesTheImport();
            checks += await RecordedPlaces();
            Console.WriteLine("Scale tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int MatchDistancesFollowTheScaleAboveTheJunctionMoves()
        {
            double[] thresholds = { TrafficControlLayer.SnapMetres, TrafficControlLayer.NearMetres, CrosswalkLayer.ApproachMetres, CrosswalkLayer.OnRoadMetres,
                CrosswalkLayer.AtJunctionMetres, CrosswalkLayer.MidBlockNodeMetres, CulDeSacsLayer.SnapMetres, CulDeSacsLayer.NearMetres, RoundaboutsLayer.MiniSnapMetres };
            foreach (double t in thresholds)
            {
                Check(MatchDistance.At(t, 1d) == t, "at 1:1 a match distance is unchanged: " + t);
                foreach (double s in Scales)
                    Check(MatchDistance.At(t, s) >= Math.Min(t, StreetScores.MaximumEndMove) - 1e-12,
                        "at " + s + " the " + t + " m match distance (" + MatchDistance.At(t, s) + ") is never below what a 10 m junction move needs");
                Check(MatchDistance.At(t, 0.5d) <= MatchDistance.At(t, 1d) && MatchDistance.At(t, 1d) <= MatchDistance.At(t, 1.5d) && MatchDistance.At(t, 1.5d) <= MatchDistance.At(t, 2d),
                    "a match distance never shrinks as the scale grows: " + t);
            }
            Check(Near(MatchDistance.At(35d, 0.5d), 22.5d) && Near(MatchDistance.At(35d, 1.5d), 47.5d) && Near(MatchDistance.At(35d, 2d), 60d),
                "the 35 m signal snap: 10 m of junction moves plus 25 m scaled (22.5, 47.5, 60 m): " + string.Join(", ", Scales.Select(s => MatchDistance.At(35d, s))));
            Check(Scales.All(s => MatchDistance.At(3d, s) == 3d), "the 3 m crosswalk-at-junction tolerance (a crossing on the junction node itself) is junction moves only, so it stays 3 m (was 1.5 m at 50%)");
            Check(Near(MatchDistance.At(12d, 0.5d), 11d) && Near(MatchDistance.At(12d, 2d), 14d), "the 12 m near-junction distance: 11 m at 50% (was 6 m), 14 m at 200%");
            return thresholds.Length * 2 + thresholds.Length * Scales.Length + 3;
        }

        // Main Street (a) runs W-J-E, Oak Avenue (b) leaves J north. The planner moved the junction J
        // 8 m east of its mapped node (0, 0); a signal is mapped on Main Street west of the node.
        private static int SignalsSnapToJunctionsAtEveryScale()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -400, 0, "J", 8, 0), Piece("a", "Main Street", "J", 8, 0, "E", 400, 0), Piece("b", "Oak Avenue", "J", 8, 0, "N", 8, 400)
            });
            bool Attached(double scale, double distanceFromJunction)
            {
                var source = new TrafficControlSource("osm:node:1", TrafficControlKind.TrafficSignals, new RoadPoint(8 - distanceFromJunction, 0), new[] { "osm:way:a" });
                TrafficControlPlan plan = TrafficControlLayer.Attach(roads, new[] { source }, scale, 14336d, new List<ReportEntry>());
                return plan.Junctions.Any(j => j.Endpoint == "J" && j.Sources.Contains("osm:node:1"));
            }
            Check(Attached(1d, 34.5d) && !Attached(1d, 35.5d), "at 1:1 the signal snap is 35 m, as before");
            // 12 m mapped on the approach (6 m at 50%) plus the 8 m junction move: 14 m from the junction.
            Check(Attached(0.5d, 14d) && Attached(0.5d, 22d) && !Attached(0.5d, 23d), "at 50% a signal on the approach of a moved junction still attaches (the old 17.5 m snap was not enough for 25 m real plus the move)");
            Check(Attached(1.5d, 47d) && !Attached(1.5d, 48d), "at 150% the snap is 47.5 m");
            Check(Attached(2d, 59.5d) && !Attached(2d, 61d), "at 200% the snap is 60 m, not 70 m: the 10 m of junction moves are not doubled");
            return 4;
        }

        // A crossroads J of Main Street (a, west-east) and Oak Avenue (b, north); the planner moved J
        // 2.5 m from the crossing node, mapped on the junction itself.
        private static int CrosswalksAtTheJunctionNodeStayAtEveryScale()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -300, 0, "J", 2.5, 0), Piece("a", "Main Street", "J", 2.5, 0, "E", 300, 0), Piece("b", "Oak Avenue", "J", 2.5, 0, "N", 2.5, 300)
            });
            var source = new CrossingSource("osm:node:1", CrossingMarking.Marked, new RoadPoint(0, 0), new[] { "osm:way:a", "osm:way:b" });
            foreach (double s in Scales)
            {
                CrosswalkPlan plan = CrosswalkLayer.Attach(roads, new[] { source }, s, 14336d, new List<ReportEntry>());
                Check(plan.Count(CrosswalkChange.Keep) == 3 && plan.Count(CrosswalkChange.Remove) == 0,
                    "at " + s + " a marked crossing on the junction node of a junction moved 2.5 m keeps the crosswalk on every approach (at 50% it was one approach): "
                    + string.Join(", ", plan.Approaches.Select(a => a.ApproachPiece + " " + a.Change)));
            }
            return Scales.Length;
        }

        // Main Street W-J-E; Oak Court leaves J north to its end N (a mapped 30 m turning circle) and
        // Elm Court leaves J south to its end S, with a turning circle mapped 15 m before it.
        private static int CulDeSacsKeepTheirGameSizeAndSnap()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("a", "Main Street", "J", 0, 0, "E", 200, 0),
                Piece("b", "Oak Court", "J", 0, 0, "N", 0, 150), Piece("c", "Elm Court", "J", 0, 0, "S", 0, -150)
            });
            var sources = new[]
            {
                new TurningPlaceSource("osm:node:1", TurningPlaceKind.Circle, new RoadPoint(0, 150), new[] { "osm:way:b" }, 30d),
                new TurningPlaceSource("osm:node:2", TurningPlaceKind.Circle, new RoadPoint(0, -135), new[] { "osm:way:c" })
            };
            foreach (double s in Scales)
            {
                CulDeSacsPlan plan = CulDeSacsLayer.Attach(roads, sources, null, s, 14336d, new List<ReportEntry>());
                PlannedCulDeSac? oak = plan.CulDeSacs.SingleOrDefault(c => c.Endpoint == "N");
                PlannedCulDeSac? elm = plan.CulDeSacs.SingleOrDefault(c => c.Endpoint == "S");
                Check(oak != null && oak.Size == CulDeSacSize.Large && Near(oak.RadiusMetres, 15d),
                    "at " + s + " the mapped 30 m turning circle stays the game's Large cul-de-sac of radius 15 m (it was scaled: Small at 50%, XL at 200%): " + oak?.Size + " " + oak?.RadiusMetres);
                Check(elm != null && elm.Size == CulDeSacSize.Medium && Near(elm.RadiusMetres, 12d),
                    "at " + s + " a turning circle 15 m before its road end attaches (snap " + MatchDistance.At(CulDeSacsLayer.SnapMetres, s) + " m) and keeps the 12 m default radius: " + elm?.Size + " " + elm?.RadiusMetres);
            }
            Check(CulDeSacsLayer.Radius(null, 30d) == 18d, "a wide road still gets a turning circle a car can turn in (half its width plus 3 m)");
            return 2 * Scales.Length + 1;
        }

        // Four streets meet at J; the mini-roundabout is mapped 9 m from it (the planner moved J).
        private static int MiniRoundaboutsSnapAndKeepTheirSize()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("b", "Main Street", "J", 0, 0, "E", 200, 0),
                Piece("c", "Oak Avenue", "S", 0, -200, "J", 0, 0), Piece("d", "Oak Avenue", "J", 0, 0, "N", 0, 200)
            });
            var mini = new RoundaboutSource("osm:node:5", RoundaboutKind.Mini, new RoadPoint(9, 0), 0d, new[] { "osm:way:a", "osm:way:b", "osm:way:c", "osm:way:d" },
                new[] { "Main Street" }, RoundaboutHandling.OnNode);
            foreach (double s in Scales)
            {
                RoundaboutsPlan plan = RoundaboutsLayer.Attach(roads, new[] { mini }, null, s, new List<ReportEntry>());
                PlannedRoundabout? r = plan.Roundabouts.SingleOrDefault();
                Check(r != null && r.Endpoint == "J" && Near(r.RadiusMetres, RoundaboutsLayer.MiniRadiusMetres),
                    "at " + s + " a mini-roundabout 9 m from its moved junction attaches (was 6 m at 50%) and keeps the game's small radius: " + r?.Endpoint + " " + r?.RadiusMetres);
            }
            return Scales.Length;
        }

        private static int RecommendationFromPieces()
        {
            // A grid of 15 m blocks against a 16.32 m minimum: every piece needs 109%.
            ScaleAdvice grid = ScaleAdvice.FromPieces(Enumerable.Repeat((15d, 16.32d), 100)) ?? throw new Exception("no advice");
            Check(grid.Scale == 1.1d && !grid.DenseGrid && grid.ShortShare(1d) == 1d && grid.ShortShare(1.1d) == 0d,
                "15 m blocks with a 16.32 m minimum: 110% (all short at 1:1, none at 110%): " + grid.Scale);
            // 85% long pieces and 15% that need 116%: 120%.
            ScaleAdvice mixed = ScaleAdvice.FromPieces(Enumerable.Repeat((100d, 16.32d), 85).Concat(Enumerable.Repeat((14d, 16.32d), 15))) ?? throw new Exception("no advice");
            Check(mixed.Scale == 1.2d && Near(mixed.ShortShare(1d), 0.15d) && Near(mixed.ShortShare(1.1d), 0.15d) && mixed.ShortShare(1.2d) == 0d, "15% of pieces needing 116%: 120%: " + mixed.Scale);
            // At most 10% short at 1:1 already: 1:1.
            ScaleAdvice fine = ScaleAdvice.FromPieces(Enumerable.Repeat((100d, 16.32d), 90).Concat(Enumerable.Repeat((5d, 16.32d), 10))) ?? throw new Exception("no advice");
            Check(fine.Scale == 1d && Near(fine.ShortShare(1d), 0.1d), "10% short at 1:1 is accepted: 1:1");
            Check(fine.ReportLine(14336d).StartsWith("Recommended scale for this place: 1:1 (100%)", StringComparison.Ordinal), "the 1:1 report line: " + fine.ReportLine(14336d));
            // 30% need twice the size: a dense grid, 150% with a note.
            ScaleAdvice dense = ScaleAdvice.FromPieces(Enumerable.Repeat((100d, 16.32d), 70).Concat(Enumerable.Repeat((8.16d, 16.32d), 30))) ?? throw new Exception("no advice");
            string line = dense.ReportLine(14336d);
            Check(dense.Scale == 1.5d && dense.DenseGrid && line.Contains("dense street grid") && line.Contains("even at 150% 30% are") && line.Contains("9.6 km instead of 14.3 km") && line.Contains("(44% of the area)"),
                "30% needing 200% is a dense grid: 150% with a note: " + line);
            string mixedLine = mixed.ReportLine(14336d);
            Check(mixedLine == "Recommended scale for this place: 120%. At 100% about 15% of street pieces between junctions are shorter than the game allows; at 120% 0%. The map would show 11.9 km instead of 14.3 km across (69% of the area).",
                "the report line names the scale, the short share at 100% and at the scale, and what the map would show: " + mixedLine);
            Check(mixed.PanelLine() == "Suggested 120%: 15% of street pieces too short at 100%, 0% at 120%." && dense.PanelLine().Contains("dense street grid") && fine.PanelLine().StartsWith("Suggested 1:1 (100%)", StringComparison.Ordinal),
                "the panel line is short: " + mixed.PanelLine() + " | " + dense.PanelLine() + " | " + fine.PanelLine());
            // The game font has no dash: every line stays ASCII.
            Check(new[] { mixed, dense, fine }.SelectMany(a => new[] { a.ReportLine(14336d), a.PanelLine() }).All(s => s.All(c => c < 128)), "the report and panel lines are ASCII");
            Check(ScaleAdvice.FromPieces(Array.Empty<(double, double)>()) == null, "no piece, no advice");
            Check(Monotonic(dense) && Monotonic(mixed) && Monotonic(grid), "the short share never rises with the scale");
            Check(ScaleAdvice.FromPieces(new[] { (0d, 16.32d) })!.ShortShare(4d) == 1d, "a piece of no length is too short at every scale");
            return 11;
        }

        // Synthetic grids of tertiary streets through the planner: the recommendation is in the plan and in the Roads report.
        private static async Task<int> RecommendationFromSyntheticGrids()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            (RoadsPlan? probe, _) = await Grid(100d).PlanAsync(catalogue);
            string prefab = probe!.Submissions.First().PrefabId;
            double minimum = RoadsCleanup.ConnectedMinimumMeters(catalogue.Types.First(t => t.PrefabId == prefab));
            int checks = 0;
            foreach ((double needs, double expected) in new[] { (0.95d, 1d), (1.05d, 1.1d), (1.15d, 1.2d), (1.25d, 1.3d), (1.45d, 1.5d), (1.7d, 1.5d) })
            {
                ImportResult result = await Grid(minimum / needs).PlanAllAsync(catalogue);
                ScaleAdvice advice = result.Plan.Roads?.ScaleAdvice ?? throw new Exception("no scale advice for a grid needing " + needs);
                string note = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Notes.FirstOrDefault(n => n.StartsWith("Recommended scale", StringComparison.Ordinal)) ?? "";
                Check(advice.Scale == expected && advice.DenseGrid == (needs > 1.5d) && advice.Pieces > 50,
                    "a grid whose blocks need " + needs + " of their length gets " + expected + ": " + advice.Scale + " over " + advice.Pieces + " pieces");
                Check(note.Contains(ScaleAdvice.Label(expected)), "the Roads report says it: " + note);
                // The Import measures its own map area with its Detail level and road types, and says so.
                Check(note.Contains(" Measured with ") && note.Contains(", the game's own roads, ") && !note.Contains("vanilla") && note.Contains(" km area.") && note.All(c => c < 128), "the Roads report says what it measured: " + note);
                Check(Monotonic(advice), "the short share never rises with the scale");
                checks += 4;
            }
            return checks;
        }

        // Suggest scale downloads the 1:1 road area; the Import at 120% asks for the smaller area inside it,
        // which the download cache answers from that download without the network. A place elsewhere is not.
        private static async Task<int> TheSuggestedDownloadServesTheImport()
        {
            string xml = Grid(200d).Xml();
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-scale-" + Guid.NewGuid().ToString("N"));
            try
            {
                ImportRequest Request(double longitude, double scale) => new ImportRequest(45.0, longitude, new[] { Layer.Roads }, 2000d, scale)
                {
                    RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), DetailLevel = DetailLevel.MainRoads, RoadRetryPause = TimeSpan.Zero, RoadDownloadBudget = TimeSpan.FromSeconds(5)
                };
                var serving = new OverpassNetwork(xml);
                ScaleAdvice? advice;
                using (var downloads = new DownloadedSourceData(folder, serving))
                    (advice, _) = await ScaleAdvice.SuggestAsync(Request(7.0, 1.2d), downloads, null, CancellationToken.None);
                Check(advice != null && serving.Requests == 1, "Suggest scale downloads the 1:1 roads once: " + serving.Requests + " request(s)");

                var lines = new List<string>();
                var offline = new OverpassNetwork(null);
                ImportResult result;
                using (var downloads = new DownloadedSourceData(folder, offline, lines.Add))
                    result = await ImportPlanner.PlanAsync(Request(7.0, 1.2d), downloads, null, CancellationToken.None);
                LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
                Check(offline.Requests == 0 && result.Plan.Roads != null && result.Plan.Roads.Submissions.Count > 0 && roads.Notes.Any(n => n.StartsWith(RoadSources.OpenStreetMapNote, StringComparison.Ordinal)),
                    "the Import at 120% plans its OpenStreetMap roads from the 1:1 download without the network: " + offline.Requests + " request(s); " + string.Join("; ", roads.Notes));
                Check(lines.Any(l => l.Contains("inside a larger area")), "the download log says the roads came from a larger area: " + string.Join(" | ", lines));
                Check(result.Plan.Roads.Submissions.All(s => Math.Abs(s.Start.X) <= 1000d + 1e-6 && Math.Abs(s.End.X) <= 1000d + 1e-6),
                    "the roads outside the 120% map are left out");

                var elsewhere = new OverpassNetwork(null);
                using (var downloads = new DownloadedSourceData(folder, elsewhere))
                    await ImportPlanner.PlanAsync(Request(7.02, 1.2d), downloads, null, CancellationToken.None);
                Check(elsewhere.Requests > 0, "a place whose area is not inside the earlier download asks the network");
            }
            finally
            {
                if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true);
            }
            return 5;
        }

        /// <summary>A network on which the Overpass servers answer with a fixed download, or fail when it is null; counts the Overpass requests.</summary>
        private sealed class OverpassNetwork : System.Net.Http.HttpMessageHandler
        {
            private readonly string? _xml;
            private int _requests;
            public OverpassNetwork(string? xml) { _xml = xml; }
            public int Requests => _requests;

            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                bool overpass = request.RequestUri!.AbsolutePath.Contains("interpreter");
                if (overpass) Interlocked.Increment(ref _requests);
                if (!overpass || _xml == null) throw new System.Net.Http.HttpRequestException("no network in this test");
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(_xml, System.Text.Encoding.UTF8, "application/xml")
                });
            }
        }

        // A 10 x 10 grid of tertiary streets with this spacing, centred on the map.
        private static RoadsCleanupTests.SyntheticOsm Grid(double spacing)
        {
            var osm = new RoadsCleanupTests.SyntheticOsm();
            const int n = 10;
            double origin = -spacing * (n - 1) / 2d;
            for (int i = 0; i < n; i++)
                for (int k = 0; k < n; k++)
                    osm.Node(1 + i * n + k, origin + i * spacing, origin + k * spacing);
            for (int i = 0; i < n; i++)
            {
                osm.Way(1 + i, "tertiary", Enumerable.Range(0, n).Select(k => (long)(1 + i * n + k)).ToArray());
                osm.Way(101 + i, "tertiary", Enumerable.Range(0, n).Select(k => (long)(1 + k * n + i)).ToArray());
            }
            return osm;
        }

        // The study's four places (14.3 km at 1:1, Everything): Davis 110%, San Francisco 120%, Amsterdam and Monaco 150% as dense grids.
        private static async Task<int> RecordedPlaces()
        {
            int checks = 0;
            foreach ((TestPlace place, double expected, bool dense) in new[] { (TestPlaces.Davis, 1.1d, false), (TestPlaces.SanFrancisco, 1.2d, false), (TestPlaces.Amsterdam, 1.5d, true), (TestPlaces.Monaco, 1.5d, true) })
            {
                ISourceData? recorded = TestPlaces.OpenRecording(place);
                if (recorded == null) continue;
                // A larger scale asks for the same 1:1 area: the suggestion measures the place, not the map at that scale.
                var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads }, place.MapSizeMetres, 1.5d)
                {
                    RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero
                };
                (ScaleAdvice? advice, string failure) = await ScaleAdvice.SuggestAsync(request, recorded, null, CancellationToken.None);
                if (advice == null) throw new Exception(place.Name + ": no scale advice: " + failure);
                string shares = string.Join(", ", ScaleAdvice.Steps.Select(s => ScaleAdvice.Label(s) + " " + (100 * advice.ShortShare(s)).ToString("0.0", CultureInfo.InvariantCulture) + "%"));
                Console.WriteLine("  " + place.Name + ": " + advice.Pieces + " pieces between junctions; short " + shares + "; " + advice.ReportLine(place.MapSizeMetres));
                Check(advice.Scale == expected && advice.DenseGrid == dense, place.Name + " is recommended " + ScaleAdvice.Label(expected) + (dense ? " as a dense grid" : "") + ": " + advice.ReportLine(place.MapSizeMetres));
                Check(Monotonic(advice), place.Name + ": the short share never rises with the scale");
                Check(advice.MeasuredWith == "Everything, the game's own roads, 14.3 km area" && advice.PanelLine().Contains("(Everything, the game's own roads, 14.3 km area)"),
                    place.Name + ": the suggestion says it measured the 1:1 area at Everything with the game's own roads: " + advice.PanelLine());
                // Ticket #93: the length of road the time estimate works from (San Francisco planned 31243 pieces in the game from 2261 km).
                double kilometres = advice.RoadMetres / 1000d;
                Check(place != TestPlaces.SanFrancisco ? kilometres > 0d : kilometres > 2100d && kilometres < 2400d,
                    place.Name + ": the check measures " + kilometres.ToString("0.0", CultureInfo.InvariantCulture) + " km of road for the time estimate");
                checks += 4;
            }
            return checks;
        }

        private static bool Monotonic(ScaleAdvice advice)
        {
            double previous = double.MaxValue;
            for (double s = 0.25d; s <= 4d; s += 0.05d)
            {
                double share = advice.ShortShare(s);
                if (share > previous) return false;
                previous = share;
            }
            return true;
        }

        private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

        private static RoadSubmission Piece(string way, string name, string from, double x1, double z1, string to, double x2, double z2) =>
            new RoadSubmission("road osm:way:" + way + " " + name, "osm:way:" + way, way + from + to, "prefab", from, to,
                new RoadPoint(x1, z1), new RoadPoint(x1 + (x2 - x1) / 3, z1 + (z2 - z1) / 3), new RoadPoint(x1 + 2 * (x2 - x1) / 3, z1 + 2 * (z2 - z1) / 3), new RoadPoint(x2, z2), name);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
