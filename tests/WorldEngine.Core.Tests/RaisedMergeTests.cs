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
    /// Raised highway carriageways retain their mapped direction and joins through the plan seam.
    /// </summary>
    internal static class RaisedMergeTests
    {
        private static readonly (string, string)[] Deck2 = { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2"), ("bridge", "yes"), ("layer", "1") };
        private static readonly (string, string)[] Ground2 = { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2") };

        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await FourNearbyHighwayDecksStaySeparate();
            checks += await OppositeDecksStaySeparateDespiteTheGap();
            checks += await AHighwayDeckKeepsItsMappedFork();
            checks += await StackedDecksAreNotMerged();
            checks += await DecksWithABuildableGapStayApart();
            checks += await ShortStreetBridgesSideBySideStayApart();
            checks += await ThreeBridgeArmsPartBeforeTheirNextJunction();
            checks += await SanFranciscoCentralFreewayDecks();
            checks += await DavisRaisedCarriageways();
            checks += await MonacoRaisedCarriageways();
            Console.WriteLine("Raised merge tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> FourNearbyHighwayDecksStaySeparate()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -200, 0).Node(2, 200, 0)
                .Node(3, 200, -10).Node(4, -200, -10)
                .Node(5, -200, 11).Node(6, 200, 11)
                .Node(7, 200, 21).Node(8, -200, 21)
                .Way(10, Deck2, 1, 2).Way(20, Deck2, 3, 4)
                .Way(30, Deck2, 5, 6).Way(40, Deck2, 7, 8);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "both deck pairs can be planned: " + Describe(report));
            var decks = plan!.Submissions.Where(s => s.Level > 0).ToArray();
            Check(decks.Select(s => s.SourceId).Distinct().Count() == 4 &&
                decks.All(s => s.PrefabId == "RoadPrefab:Highway Oneway - 2 lanes"), "each deck keeps its own source and direction");
            Check(decks.All(s => !s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)), "no nearby decks were combined");
            return 3;
        }

        private static async Task<int> ThreeBridgeArmsPartBeforeTheirNextJunction()
        {
            // McCully Street: a two-way approach and three nearly parallel bridge arms, one incoming.
            (string, string)[] Deck(string highway, string lanes) =>
                new[] { ("highway", highway), ("oneway", "yes"), ("lanes", lanes), ("bridge", "yes"), ("layer", "1") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, 0).Node(2, 10, 26).Node(3, 70, 180)
                .Node(4, -17, -36).Node(5, -80, -165)
                .Node(6, -17, -19).Node(7, -150, -65)
                .Node(8, -7, -50).Node(9, 45, -170)
                .Node(10, -100, 14).Node(11, 100, 14)
                .Way(10, new[] { ("highway", "secondary"), ("bridge", "yes"), ("layer", "1") }, 2, 1)
                .Way(20, Deck("secondary", "3"), 1, 4)
                .Way(30, Deck("secondary_link", "1"), 1, 6)
                .Way(40, Deck("secondary_link", "1"), 8, 1)
                .Way(11, "secondary", 3, 2).Way(21, "secondary", 4, 5)
                .Way(31, "secondary", 6, 7).Way(41, "secondary", 9, 8)
                .Way(50, "tertiary", 10, 11);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the bridge fan is planned: " + Describe(report));
            const string node = "osm:node:1:family:road";
            var arms = plan!.Submissions.Where(s => s.Level > 0 && (s.StartEndpoint == node || s.EndEndpoint == node)).ToArray();
            Check(arms.Length == 4 && arms.Count(s => s.StartEndpoint == node) == 2, "all four arms keep their directions at the mapped node");
            var ramps = arms.Where(s => s.SourceId is "osm:way:30" or "osm:way:40").ToArray();
            Check(ramps.Length == 2 && ramps.All(s => s.PrefabId == "RoadPrefab:Small Road Oneway - 1 lane"),
                "raised secondary links keep their one-lane street type: " + string.Join(", ", ramps.Select(s => s.PrefabId)));
            Check(ramps.Single(s => s.SourceId == "osm:way:30").StartEndpoint == node
                && ramps.Single(s => s.SourceId == "osm:way:40").EndEndpoint == node, "one ramp leaves and one arrives as mapped");
            Check(arms.Select(s => s.StartEndpoint == node ? (s.Start.X, s.Start.Z, s.StartHeightMetres)
                : (s.End.X, s.End.Z, s.EndHeightMetres)).Distinct().Count() == 1, "the four ends share one 3D position");
            Check(!RaisedShape.Folds(plan, RoadsLayerTests.FixtureCatalogue()).Any(f => f.Node == node), "the model predicts no overlapping bridge arms at the node");
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            Check(!GameShape.Predict(plan.Submissions, GameShape.Nets(catalogue, 0.5)).Any(f => ramps.Contains(f.Piece)),
                "neither ramp has a modeled outline fold");
            return 7;
        }

        /// <summary>Opposite motorway decks keep their own approaches even when their outlines overlap.</summary>
        private static async Task<int> OppositeDecksStaySeparateDespiteTheGap()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 30).Node(2, -450, 5).Node(3, 450, 5).Node(4, 900, 30)
                .Node(11, 900, -30).Node(12, 450, -5).Node(13, -450, -5).Node(14, -900, -30)
                .Node(21, 0, -400).Node(22, 0, 400)
                .Way(10, Ground2, 1, 2).Way(11, Deck2, 2, 3).Way(12, Ground2, 3, 4)
                .Way(20, Ground2, 11, 12).Way(21, Deck2, 12, 13).Way(22, Ground2, 13, 14)
                .Way(30, "primary", 21, 22);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.BridgesSkipped == 0, "the bridge is planned: " + Describe(report));
            var decks = plan!.Submissions.Where(s => s.SourceId is "osm:way:11" or "osm:way:21").ToArray();
            Check(decks.Select(s => s.SourceId).Distinct().Count() == 2 &&
                decks.All(s => s.Level > 0 && s.PrefabId == "RoadPrefab:Highway Oneway - 2 lanes"), "both decks remain one-way and raised");
            var counts = plan.Submissions.SelectMany(SubmissionBatches.Endpoints).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
            foreach (var deck in decks.GroupBy(s => s.SourceId))
            {
                Check(deck.Sum(ShapeModel.LengthOf) > 800, deck.Key + " spans the crossing");
                var ends = deck.SelectMany(SubmissionBatches.Endpoints).GroupBy(id => id).Where(g => g.Count() == 1).ToArray();
                Check(ends.Length == 2 && ends.All(g => counts[g.Key] == 2), deck.Key + " joins its own two approaches");
            }
            Check(OneHeight(plan), "every join stands at one height");
            return 7;
        }

        /// <summary>Two branches of a highway fork retain their own source and leave from the mapped split.</summary>
        private static async Task<int> AHighwayDeckKeepsItsMappedFork()
        {
            double s5 = Math.Sin(5 * Math.PI / 180), c5 = Math.Cos(5 * Math.PI / 180);
            var deck4 = new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "4"), ("bridge", "yes"), ("layer", "1") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -500, 0).Node(3, 0, 0)
                .Node(4, 500 * c5, 500 * s5).Node(5, 900 * c5, 900 * s5)
                .Node(6, 500 * c5, -500 * s5).Node(7, 900 * c5, -900 * s5)
                .Node(8, -250, -300).Node(9, -250, 300).Node(10, 250, -300).Node(11, 250, 300)
                .Way(10, new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "4") }, 1, 2)
                .Way(11, deck4, 2, 3)
                .Way(12, Deck2, 3, 4)
                .Way(13, Ground2, 4, 5)
                .Way(14, Deck2, 3, 6)
                .Way(15, Ground2, 6, 7)
                .Way(20, "primary", 8, 9)
                .Way(21, "primary", 10, 11);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.BridgesSkipped == 0, "the decks are planned: " + Describe(report));
            const string split = "osm:node:3:family:road";
            Check(plan!.Submissions.Any(s => s.SourceId == "osm:way:11" && s.EndEndpoint == split), "the incoming deck reaches the mapped split");
            foreach (string way in new[] { "osm:way:12", "osm:way:14" })
                Check(plan.Submissions.Any(s => s.SourceId == way && s.StartEndpoint == split && s.PrefabId == "RoadPrefab:Highway Oneway - 2 lanes"),
                    way + " leaves the mapped split as its own one-way deck");
            Check(OneHeight(plan), "every join stands at one height");
            return 5;
        }

        /// <summary>
        /// Two one-way decks of opposite directions on top of each other, one on layer 1 and one on
        /// layer 2: nothing on a bridge is merged with what runs beneath it.
        /// </summary>
        private static async Task<int> StackedDecksAreNotMerged()
        {
            var upper = new[] { ("highway", "motorway"), ("oneway", "yes"), ("lanes", "2"), ("bridge", "yes"), ("layer", "2") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 30).Node(2, -450, 2).Node(3, 450, 2).Node(4, 900, 30)
                .Node(11, 900, -30).Node(12, 450, -2).Node(13, -450, -2).Node(14, -900, -30)
                .Node(21, 0, -400).Node(22, 0, 400)
                .Way(10, Ground2, 1, 2).Way(11, Deck2, 2, 3).Way(12, Ground2, 3, 4)
                .Way(20, Ground2, 11, 12).Way(21, upper, 12, 13).Way(22, Ground2, 13, 14)
                .Way(30, "primary", 21, 22);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            Check(!plan!.Submissions.Any(s => s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)), "decks on different levels are not merged");
            Check(!report.Entries.Any(e => e.Reason.Contains(RoadsReport.RaisedMergedMarker)), "nothing is reported merged");
            return 2;
        }

        /// <summary>
        /// Two one-way street bridges 60 m long side by side, 6 m apart (Amsterdam's Kattenburgerstraat
        /// canal bridges 450655246 / 450655254): a short bridge on its own is not an elevated
        /// carriageway, and merging such bridges left bridges out that were built before.
        /// </summary>
        private static async Task<int> ShortStreetBridgesSideBySideStayApart()
        {
            var street = new[] { ("highway", "secondary"), ("oneway", "yes"), ("lanes", "2") };
            var bridge = new[] { ("highway", "secondary"), ("oneway", "yes"), ("lanes", "2"), ("bridge", "yes"), ("layer", "1") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -400, 60).Node(2, -30, 3).Node(3, 30, 3).Node(4, 400, 60)
                .Node(11, 400, -60).Node(12, 30, -3).Node(13, -30, -3).Node(14, -400, -60)
                .Node(21, 0, -300).Node(22, 0, 300)
                .Way(10, street, 1, 2).Way(11, bridge, 2, 3).Way(12, street, 3, 4)
                .Way(20, street, 11, 12).Way(21, bridge, 12, 13).Way(22, street, 13, 14)
                .Way(30, "residential", 21, 22);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            Check(!report.Entries.Any(e => e.Reason.Contains(RoadsReport.RaisedMergedMarker)), "short street bridges are not merged: " + Describe(report));
            return 2;
        }

        /// <summary>Two opposite 2-lane decks 16 m apart (4 m between their surfaces): buildable, left as they are.</summary>
        private static async Task<int> DecksWithABuildableGapStayApart()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 30).Node(2, -450, 8).Node(3, 450, 8).Node(4, 900, 30)
                .Node(11, 900, -30).Node(12, 450, -8).Node(13, -450, -8).Node(14, -900, -30)
                .Node(21, 0, -400).Node(22, 0, 400)
                .Way(10, Ground2, 1, 2).Way(11, Deck2, 2, 3).Way(12, Ground2, 3, 4)
                .Way(20, Ground2, 11, 12).Way(21, Deck2, 12, 13).Way(22, Ground2, 13, 14)
                .Way(30, "primary", 21, 22);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && !plan.Submissions.Any(s => s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)), "decks 4 m apart are not merged");
            return 1;
        }

        /// <summary>The Central Freeway stays divided where clearance allows it and reports each retained merge.</summary>
        private static async Task<int> SanFranciscoCentralFreewayDecks()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("San Francisco roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            var map = GoToTargets.ToMap(request, 37.7694, -122.4178);
            var centre = new RoadPoint(map.X, map.Z);
            bool Near(RoadSubmission s) => Math.Min(Distance(s.Start, centre), Distance(s.End, centre)) < 400;

            ReportEntry Entry(string way) => report.Entries.Single(e => e.Feature.StartsWith("road osm:way:" + way + " ", StringComparison.Ordinal));
            foreach (string way in new[] { "222603227", "222603229", "119237653", "33111467", "25337748", "198651498" })
            {
                ReportEntry entry = Entry(way);
                bool merged = entry.Reason.Contains(RoadsReport.RaisedMergedMarker);
                Check(merged ? ReportedHighwayFallback(entry)
                    : plan.Submissions.Any(s => s.SourceId == "osm:way:" + way && s.PrefabId.Contains("Oneway")),
                    way + " keeps its own one-way pieces or reports why its older deck shape is required: " + entry.Reason);
            }
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First());
            RoadSubmission[] raisedOneWay = plan.Submissions.Where(s => s.Level > 0 && types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay).ToArray();
            var overlaps = RaisedMergeDiagnostics.Overlaps(raisedOneWay, ShapeModel.Widths(catalogue)).Where(o => Near(o.A)).ToList();
            Check(OneHeight(plan), "every join stands at one height");

            var ends = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                {
                    if (!ends.TryGetValue(id, out var list)) ends.Add(id, list = new List<RoadSubmission>());
                    list.Add(s);
                }
            var open = ends.Where(p => p.Value.Count == 1 && Near(p.Value[0]) && Math.Abs(p.Key == p.Value[0].StartEndpoint ? p.Value[0].StartElevationMetres : p.Value[0].EndElevationMetres) > 0.5).ToArray();
            Check(open.Length == 0, open.Length + " raised ends join nothing near the interchange: " + string.Join(", ", open.Select(p => p.Value[0].Feature)));
            Console.WriteLine("San Francisco raised merges: " + RaisedMergeDiagnostics.RaisedStretches(plan) + "; " + overlaps.Count + " raised one-way pairs overlapping near the interchange; bridges "
                + plan.BridgesPlanned + "/" + plan.BridgesSkipped + " left out, tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped + " left out");
            return 15;
        }

        /// <summary>The I-80 and CA-113 decks in Davis keep their own directions.</summary>
        private static async Task<int> DavisRaisedCarriageways()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Davis roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadSubmission[] merged = plan.Submissions.Where(s => s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)).ToArray();
            Check(merged.Where(s => s.Feature.Contains("(motorway")).All(s =>
                report.Entries.Any(e => e.Feature == s.Feature && ReportedHighwayFallback(e))),
                "each retained motorway merge reports the geometry that required it");
            Check(OneHeight(plan), "every join stands at one height");
            Console.WriteLine("Davis raised merges: " + RaisedMergeDiagnostics.RaisedStretches(plan) + ": "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Contains(RoadsReport.RaisedMergedMarker)).Select(e => e.Feature)) + "; bridges " + plan.BridgesPlanned + "/" + plan.BridgesSkipped);
            return 2;
        }

        /// <summary>La Provencale and A 500 remain divided through their raised stretches.</summary>
        private static async Task<int> MonacoRaisedCarriageways()
        {
            TestPlace place = TestPlaces.Monaco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Monaco roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            string[] merged = report.Entries.Where(e => e.Reason.Contains(RoadsReport.RaisedMergedMarker)).Select(e => e.Feature).ToArray();
            Check(merged.All(f => !f.Contains("(motorway")), "Monaco motorway decks stay separate: " + string.Join("; ", merged));
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First());
            RoadSubmission[] raisedOneWay = plan.Submissions.Where(s => s.Level > 0 && types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay).ToArray();
            int overlaps = RaisedMergeDiagnostics.Overlaps(raisedOneWay, ShapeModel.Widths(catalogue)).Count;
            Check(plan.BridgesSkipped <= 3 && plan.TunnelsSkipped <= 24, "no more bridges or tunnels are left out: " + plan.BridgesSkipped + " bridges, " + plan.TunnelsSkipped + " tunnels");
            Check(OneHeight(plan), "every join stands at one height");
            Console.WriteLine("Monaco raised merges: " + RaisedMergeDiagnostics.RaisedStretches(plan) + "; " + overlaps + " raised one-way pairs overlapping; bridges "
                + plan.BridgesPlanned + "/" + plan.BridgesSkipped + ", tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped);
            return 4;
        }

        private static bool OneHeight(RoadsPlan plan)
        {
            var ends = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((string id, double e) in new[] { (s.StartEndpoint, s.StartElevationMetres), (s.EndEndpoint, s.EndElevationMetres) })
                {
                    if (!ends.TryGetValue(id, out var list)) ends.Add(id, list = new List<double>());
                    list.Add(e);
                }
            return ends.Values.All(v => v.Max() - v.Min() <= 0.05);
        }

        private static string Describe(LayerReport report) => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));

        private static bool ReportedHighwayFallback(ReportEntry entry) => entry.Outcome == Outcome.Approximated
            && entry.Reason.Contains("kept the pre-ticket merge at ")
            && (entry.Reason.Contains("to clear ") || entry.Reason.Contains("20% limit") || entry.Reason.Contains("over-grade tunnels"));

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Raised merge check failed: " + what);
        }
    }
}
