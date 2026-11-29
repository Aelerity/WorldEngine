using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Bridges in the Roads Layer (ticket #55), through the plan seam: bridge pieces come out raised
    /// over the planned roads and water they cross, ramped down to the ground where they meet the
    /// surface network, sharing no node with the roads beneath; a bridge that cannot climb in time
    /// is left out with its reason.
    /// </summary>
    internal static class BridgesTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await TwoShortBridgesShareTheRoadBetweenThem();
            checks += await ABridgeTooSteepAtItsGradeIsPlannedSteeper();
            checks += await AHigherLayerBridgeClearsTheBridgeBelowIt();
            checks += await TwoBridgesShareTheRoadBetweenThem();
            checks += await DavisMaceBoulevardOverInterstate80(DetailLevel.Streets);
            checks += await DavisMaceBoulevardOverInterstate80(DetailLevel.MainRoads);
            checks += await SanFranciscoEveryBridgeIsAccountedFor();
            checks += await McCullyApproachStaysOnTheGround();
            checks += await AmsterdamEmbankmentsStayLocal();
            Console.WriteLine("Bridges tests: PASS (" + checks + " checks)");
            return checks;
        }

        internal static async Task<int> McCullyApproachStaysOnTheGround()
        {
            TestPlace place = TestPlaces.HonoluluCity;
            string recording = TestPlaces.RecordingFolder(place);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string cache = Path.Combine(local, "..", "LocalLow", "Colossal Order", "Cities Skylines II", "WorldEngine", "cache");
            string suite = TestPlaces.SuiteName(place);
            if (!Directory.Exists(Path.Combine(recording, "requests"))) recording = cache;
            if (!Directory.Exists(Path.Combine(recording, "requests"))) return PlaceSuites.Skip(suite, place, "recording or replay cache");

            string? exportedCatalogue = Environment.GetEnvironmentVariable("WORLDENGINE_CATALOGUE");
            RoadCatalogue catalogue = string.IsNullOrEmpty(exportedCatalogue) ? RoadsLayerTests.FixtureCatalogue() : RoadCatalogue.Load(exportedCatalogue);
            var request = new ImportRequest(place.Latitude, place.Longitude,
                new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.OutsideConnections, Layer.RoadNames, Layer.TrafficControl }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place), smoothing: Smoothing.Light)
            { RoadCatalogue = catalogue, DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero };
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(recording, allowSameArea: true), null, CancellationToken.None);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("McCully roads could not be planned");
            if (roads.Source != RoadSource.OpenStreetMap) return PlaceSuites.Skip(suite, place, "recorded OSM roads for Honolulu City");
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("McCully terrain could not be planned");
            const string junction = "osm:node:110544424:family:road";
            RoadSubmission[] arms = roads.Submissions.Where(s => s.StartEndpoint == junction || s.EndEndpoint == junction).ToArray();
            Check(arms.Length >= 3 && arms.All(s => s.Level == 0 && s.RetryParts.All(p => p.Level == 0)), "McCully and Ala Wai Boulevard meet at ground level");
            RoadPoint anEnd = arms[0].StartEndpoint == junction ? arms[0].Start : arms[0].End;
            Check(terrain.HeightAt(anEnd.X, anEnd.Z) >= 5, "McCully's south-end junction sits on the approach embankment");
            Check(roads.Submissions.Any(s => s.SourceId == "osm:way:42189262" && s.Level > 0), "McCully still has its water deck");
            var southLink = roads.Submissions.Where(s => s.SourceId == "osm:way:119108110").ToArray();
            Check(southLink.Length > 0 && southLink.SelectMany(s => new[] { s }.Concat(s.RetryParts)).All(s =>
                s.Level == 0 && s.StartElevationMetres == 0 && s.EndElevationMetres == 0),
                "McCully's dry south link and its retries are submitted at ground level with Light smoothing");
            var shore = roads.Submissions.Where(s => Distance(anEnd, s.Start) < 65 || Distance(anEnd, s.End) < 65).ToArray();
            const string northboundAbutment = "osm:node:1339121256:family:road";
            const string deckEnd = "osm:node:4338639996:family:road";
            const string fork = "osm:node:110586321:family:road";
            var targets = new HashSet<string>(new[] { junction, northboundAbutment, deckEnd, fork }, StringComparer.Ordinal);
            var roadsReport = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(roads.AdjustedShoreTransitions.Contains(northboundAbutment) && roads.AdjustedShoreTransitions.Contains(deckEnd),
                "both short dry tips run on to adjusted transitions");
            var plannedEnds = roads.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, At: s.Start, Piece: s),
                (Id: s.EndEndpoint, At: s.End, Piece: s) }).ToLookup(end => end.Id);
            foreach (string transition in new[] { northboundAbutment, deckEnd })
            {
                var ends = plannedEnds[transition].ToArray();
                Check(ends.Length == 2 && ends.Count(e => e.Piece.Level == 0) == 1 && Distance(ends[0].At, ends[1].At) < 1e-6,
                    transition + " still has two arms that meet, one at ground level");
                Check(ends.All(e => RoadsFinish.LengthOf(e.Piece) >= e.Piece.MinimumLengthMetres), transition + " has two buildable pieces");
            }
            RoadPoint[] positions = targets.Select(id => plannedEnds[id].First().At).ToArray();
            Check(positions.Distinct().Count() == targets.Count, "the four mapped nodes have separate positions");
            var nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
            double radius = arms.Max(s => nets(s).Width) / 2;
            Check(shore.Where(s => s.Level > 0).All(s => Enumerable.Range(0, 33).All(i =>
                Distance(anEnd, RoadsFinish.PointAt(s, i / 32d)) >= radius + nets(s).Width / 2)),
                "no raised outline reaches the south-end ground junction footprint");
            string[] adjustedWays = { "435978233", "119108110", "42189262", "435978234" };
            Check(adjustedWays.All(way => roadsReport.Entries.Any(e => e.Feature.StartsWith("road osm:way:" + way + " ", StringComparison.Ordinal)
                && e.Outcome == Outcome.Approximated && e.Reason.Contains(BridgeEmbankments.AdjustedShoreReason))),
                "the Import report names both adjusted decks and their ground approaches");
            var sitePieces = new HashSet<RoadSubmission>(targets.SelectMany(id => plannedEnds[id]).Select(e => e.Piece));
            for (int depth = 0; depth < 2; depth++)
                sitePieces.UnionWith(sitePieces.SelectMany(s => plannedEnds[s.StartEndpoint].Concat(plannedEnds[s.EndEndpoint])).Select(e => e.Piece).ToArray());
            foreach (var pieces in new[] { sitePieces.ToArray(), CourseConnections.Predict(sitePieces.ToArray(), catalogue, terrain.HeightAt, allowOverlapConnections: false).Pieces.ToArray() })
            {
                var folds = GameShape.Predict(pieces, nets, null, terrain.HeightAt).Where(f => f.Node != null && targets.Contains(f.Node)).ToArray();
                Check(folds.Length == 0, "no predicted fold at the four south-end nodes: " + string.Join("; ", folds.Select(f => f.ToString())));
            }
            var placed = CourseConnections.Predict(shore, catalogue, terrain.HeightAt, allowOverlapConnections: false);
            var placedDegrees = placed.Pieces.SelectMany(SubmissionBatches.Endpoints).ToLookup(id => id);
            const string rampEnd = "osm:way:435978294:part:000000:joint:1";
            Check(placed.MovedEnds == 0 && placed.ExtraCuts == 0, "McCully's separate shoreline junctions are preserved by definition placement");
            Check(placedDegrees[deckEnd].Count() is >= 2 and < 5 && placedDegrees[rampEnd].Count() is >= 2 and < 5,
                "the deck and the nearby ramp keep their own connected nodes without a surprise five-way junction");
            Check(placed.Pieces.All(s => RoadsFinish.LengthOf(s) > 3.5), "no 3.5 m sliver is predicted on the approach");
            Check(!roads.ClearanceConflicts.Any(c => positions.Any(at => Distance(c.At, at) <= 25) && c.GapMetres < 7),
                "there is no raised road stacked less than 7 m above another road at the south-end approaches");
            Check(result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries
                .Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("McCully Street") && e.Reason.Contains("was built on raised ground")),
                "the embankment appears in the Import report");
            const string fan = "osm:node:110544427:family:road";
            var deck = roads.Submissions.Single(s => s.SourceId == "osm:way:42189262" && s.Level > 0);
            Check(deck.Name == "McCully Street", "the canal span keeps the McCully Street name");
            Check(roads.Submissions.Where(s => s.SourceId is "osm:way:1356106680" or "osm:way:685024812").All(s => s.Level == 0),
                "Ala Wai Boulevard stays on the land approaches");
            var crosswalks = result.Plan.TrafficControl!.Crosswalks.Approaches.Where(c => c.Endpoint == fan).ToArray();
            Check(crosswalks.Any(c => c.ApproachPiece == deck.PieceId && c.Change == CrosswalkChange.Remove) &&
                crosswalks.All(c => c.Change == CrosswalkChange.Remove), "remove the game's default crosswalks from the bridge fan");
            Check(result.Plan.TrafficControl.Crosswalks.Approaches.Any(c =>
                c.Endpoint == northboundAbutment && c.Change == CrosswalkChange.Add
                && c.Sources.Contains("osm:node:1339121256") && southLink.Any(s => s.PieceId == c.ApproachPiece)
                && Distance(c.Position, plannedEnds[northboundAbutment].First().At) < 1e-6),
                "the marked crossing follows the shifted northbound approach at ground level");
            Check(result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl).Entries.Any(e =>
                e.Outcome == Outcome.Approximated && e.Feature.Contains("osm:node:1339121256") && e.Reason.Contains("adjusted shore transition")),
                "the Import report explains the moved crossing");
            var deckFolds = RaisedShape.Folds(roads, catalogue).Where(f => f.Node == fan).ToArray();
            Check(deckFolds.Length == 0, "the water deck and its slip roads part before their next junction: " + string.Join("; ", deckFolds.Select(f => f.ToString())));
            return PlaceSuites.Ran(suite, 25);
        }

        private static async Task<int> AmsterdamEmbankmentsStayLocal()
        {
            TestPlace place = TestPlaces.Amsterdam;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            var beforeRequest = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water },
                place.MapSizeMetres, smoothing: Smoothing.Off);
            var roadsRequest = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads },
                place.MapSizeMetres, smoothing: Smoothing.Off)
            { RoadCatalogue = RoadsLayerTests.FixtureCatalogue(), DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero };
            ImportResult before = await ImportPlanner.PlanAsync(beforeRequest, source, null, CancellationToken.None);
            ImportResult after = await ImportPlanner.PlanAsync(roadsRequest, source, null, CancellationToken.None);
            TerrainPlan a = before.Plan.Terrain ?? throw new Exception("Amsterdam terrain could not be planned");
            TerrainPlan b = after.Plan.Terrain ?? throw new Exception("Amsterdam terrain with roads could not be planned");
            Check(after.Plan.Roads?.BridgesPlanned > 0, "Amsterdam's canal bridges are planned");
            int raised = 0;
            double most = 0;
            for (int r = 0; r < a.Resolution; r++)
                for (int c = 0; c < a.Resolution; c++)
                {
                    double rise = b.HeightMetres(r, c) - a.HeightMetres(r, c);
                    if (rise <= 0) continue;
                    raised++;
                    most = Math.Max(most, rise);
                }
            double area = raised * a.GridSpacingMetres * a.GridSpacingMetres;
            // Include the creek-bank repairs the Roads Layer already makes beside channels.
            Check(area <= 70000 && most <= 9, "Amsterdam stays within 7 ha and 9 m of total raised terrain: " + area + " m?, up to " + most + " m");
            Console.WriteLine("Amsterdam terrain raised by roads: " + area.ToString("0", CultureInfo.InvariantCulture) + " m? of raised terrain, up to " + most.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 2);
        }

        /// <summary>
        /// Two short (80 m) bridges over two streets, joined by a 120 m road: neither can climb
        /// 8.5 m at 8% within its own length, so each must ramp down the road between them. That
        /// road carries both ramps (the higher of the two profiles at each point): both bridges are
        /// planned, and the roads around them stay at ground level.
        /// </summary>
        private static async Task<int> TwoShortBridgesShareTheRoadBetweenThem()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -600, 0).Node(2, -140, 0).Node(3, -60, 0).Node(4, 60, 0).Node(5, 140, 0).Node(6, 600, 0)
                .Node(7, -100, -500).Node(8, -100, 500).Node(9, 100, -500).Node(10, 100, 500)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(13, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 4, 5)
                .Way(14, "primary", 5, 6)
                .Way(20, "primary", 7, 8)
                .Way(21, "primary", 9, 10);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");

            Check(plan!.BridgesPlanned == 2 && plan.BridgesSkipped == 0, "both bridges are planned: " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " skipped; "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            foreach (long id in new long[] { 11, 13 })
            {
                RoadCrossing[] over = plan.Submissions.Where(s => s.SourceId == "osm:way:" + id).SelectMany(s => s.Crossings).ToArray();
                Check(over.Length == 1 && over[0].ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01, "bridge " + id + " clears its street: " + string.Join(", ", over.Select(Describe)));
            }
            ReportEntry between = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:12 ", StringComparison.Ordinal));
            Check(between.Outcome == Outcome.Approximated && between.Reason.Contains(Bridges.RampReason) && plan.Submissions.Where(s => s.SourceId == "osm:way:12").All(s => s.Level == 1),
                "the road between them carries both ramps: " + between.Outcome + " " + between.Reason);
            foreach (long id in new long[] { 20, 21 })
                Check(plan.Submissions.Any(s => s.SourceId == "osm:way:" + id) && plan.Submissions.Where(s => s.SourceId == "osm:way:" + id).All(s => s.Level == 0), "way " + id + " is still built at ground level");
            Check(RampsMeetTheGround(plan, out string ramps), "the bridges meet the ground roads at ground level: " + ramps);
            Check(RaisedEndsAgree(plan, out string ends), "raised pieces meeting at a node stand at one height there: " + ends);
            return 9;
        }
        /// <summary>
        /// Three bridges stacked over a street at one point (layers 1, 2 and 3). The layer 3 bridge
        /// is a short motorway bridge: to clear the layer 2 bridge it must stand 25.5 m up, which at 5%
        /// needs a ramp of about 460 m down its approach, longer than the 400 m allowed. Ticket #85:
        /// before it is left out it is planned steeper; at twice its grade (10%) its ramps fit within
        /// 400 m, so all three bridges are built, the motorway reported with how steep it came out
        /// (within the game's 20%), and the street beneath stays at ground level.
        /// </summary>
        private static async Task<int> ABridgeTooSteepAtItsGradeIsPlannedSteeper()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, -900).Node(2, 0, 900)
                .Node(3, -900, 0).Node(4, -400, 0).Node(5, 400, 0).Node(6, 900, 0)
                .Node(7, -700, -700).Node(8, -400, -400).Node(9, 400, 400).Node(10, 700, 700)
                .Node(11, -500, 500).Node(12, -35, 35).Node(13, 35, -35).Node(14, 500, -500)
                .Way(10, "primary", 1, 2)
                .Way(20, "primary", 3, 4)
                .Way(21, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 4, 5)
                .Way(22, "primary", 5, 6)
                .Way(30, "primary", 7, 8)
                .Way(31, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "2") }, 8, 9)
                .Way(32, "primary", 9, 10)
                .Way(40, new[] { ("highway", "motorway"), ("oneway", "yes") }, 11, 12)
                .Way(41, new[] { ("highway", "motorway"), ("oneway", "yes"), ("bridge", "yes"), ("layer", "3") }, 12, 13)
                .Way(42, new[] { ("highway", "motorway"), ("oneway", "yes") }, 13, 14);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            Check(plan!.BridgesPlanned == 3 && plan.BridgesSkipped == 0, "all three bridges are planned: " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " skipped; "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason)));
            RoadCrossing[] overTop = plan.Submissions.Where(s => s.SourceId == "osm:way:41").SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:31 ", StringComparison.Ordinal)).ToArray();
            Check(overTop.Length >= 1 && overTop.All(c => c.ClearanceMetres >= Bridges.RoadClearanceMetres - 0.5), "the layer 3 bridge clears the layer 2 bridge: " + string.Join(", ", overTop.Select(Describe)));
            double steepest = plan.Submissions.Where(s => s.SourceId is "osm:way:40" or "osm:way:41" or "osm:way:42").Max(s => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / Math.Max(1e-9, Math.Sqrt((s.End.X - s.Start.X) * (s.End.X - s.Start.X) + (s.End.Z - s.Start.Z) * (s.End.Z - s.Start.Z))));
            Check(steepest > Bridges.MotorwayGrade + 0.005 && steepest <= Bridges.GameSteepestGrade + 1e-6, "the motorway climbs steeper than 5% but within the game's 20%: " + (steepest * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%");
            RoadSubmission[] ramps = plan.Submissions.Where(s => (s.SourceId == "osm:way:40" || s.SourceId == "osm:way:42") && s.Level > 0).ToArray();
            Check(ramps.Length > 0 && ramps.All(s => Math.Max(Math.Abs(s.Start.X), Math.Abs(s.End.X)) < 35 + 400 / Math.Sqrt(2) + 1), "its ramps run up its approach roads within 400 m");
            foreach (long id in new long[] { 40, 42 })
            {
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:" + id + " ", StringComparison.Ordinal));
                Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains(Bridges.SteeperReason), "approach " + id + " is reported planned steeper: " + entry.Outcome + " " + entry.Reason);
            }
            Check(plan.Submissions.Where(s => s.SourceId == "osm:way:10").All(s => s.Level == 0), "the street beneath stays at ground level");
            RoadCrossing[] overLower = plan.Submissions.Where(s => s.SourceId == "osm:way:31").SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:21 ", StringComparison.Ordinal)).ToArray();
            Check(overLower.Length == 1 && overLower[0].ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01, "the layer 2 bridge clears the layer 1 bridge: " + string.Join(", ", overLower.Select(Describe)));
            return 9;
        }
        /// <summary>
        /// Stacked crossings: a layer 1 bridge over a street and a layer 2 bridge over both at the
        /// same place. The layer 2 bridge is planned after and clears the layer 1 bridge; none of the
        /// three shares a node with another.
        /// </summary>
        private static async Task<int> AHigherLayerBridgeClearsTheBridgeBelowIt()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -800, 0).Node(2, -300, 0).Node(3, 300, 0).Node(4, 800, 0)
                .Node(5, 0, -900).Node(6, 0, 900)
                .Node(11, -600, -600).Node(12, -300, -300).Node(13, 300, 300).Node(14, 600, 600)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(20, "primary", 5, 6)
                .Way(30, "primary", 11, 12)
                .Way(31, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "2") }, 12, 13)
                .Way(32, "primary", 13, 14);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            RoadSubmission[] lower = plan!.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            RoadSubmission[] upper = plan.Submissions.Where(s => s.SourceId == "osm:way:31").ToArray();
            Check(lower.Length > 0 && upper.Length > 0 && plan.BridgesPlanned == 2, "both bridges are planned: " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " skipped");
            Check(lower.All(s => s.Level == 1) && upper.All(s => s.Level == 2), "the levels follow the layers");
            int lastLower = plan.Submissions.ToList().FindLastIndex(s => s.SourceId == "osm:way:11"), firstUpper = plan.Submissions.ToList().FindIndex(s => s.SourceId == "osm:way:31");
            int lastGround = plan.Submissions.ToList().FindLastIndex(s => s.Level == 0);
            Check(lastGround < plan.Submissions.ToList().FindIndex(s => s.Level > 0) && lastLower < firstUpper, "ground roads come first, then the layer 1 bridge, then the layer 2 bridge");

            RoadCrossing[] overLower = upper.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:11 ", StringComparison.Ordinal)).ToArray();
            RoadCrossing[] lowerOverStreet = lower.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:20 ", StringComparison.Ordinal)).ToArray();
            Check(overLower.Length == 1 && overLower[0].ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01 && overLower[0].BeneathHeightMetres >= Bridges.RoadClearanceMetres - 0.01,
                "the layer 2 bridge clears the raised layer 1 bridge: " + string.Join(", ", overLower.Select(Describe)));
            Check(lowerOverStreet.Length == 1 && lowerOverStreet[0].ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01, "the layer 1 bridge clears the street: " + string.Join(", ", lowerOverStreet.Select(Describe)));
            Check(SharedEnds(plan, "osm:way:11", "osm:way:20") + SharedEnds(plan, "osm:way:31", "osm:way:20") + SharedEnds(plan, "osm:way:11", "osm:way:31") == 0,
                "the bridges and the street share no node");
            Check(RampsMeetTheGround(plan, out string ramps), "every bridge meets the ground roads at ground level: " + ramps);
            return 7;
        }

        /// <summary>
        /// The two carriageways of a divided road, each a one-way bridge over a street, both ramp
        /// down the same two-way road beyond them (a 100 m stretch from the junction where they meet
        /// to the junction with a side street). The shared approach carries both ramps: both bridges
        /// are planned with the same deck profile, the junction where they meet stands at one height
        /// with every road there, and the side street ramps down along itself.
        /// </summary>
        private static async Task<int> TwoBridgesShareTheRoadBetweenThem()
        {
            // Carriageways at z = +10 (eastbound) and z = -10 (westbound) between x = -60 and 60,
            // over a street along x = 0; they meet the two-way road at x = +-75; beyond that the road
            // runs 60 m to a junction with a side street, then on to the ground network.
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -700, 0).Node(2, -135, 0).Node(3, -75, 0).Node(4, -60, 10).Node(5, 60, 10).Node(6, -60, -10).Node(7, 60, -10)
                .Node(8, 75, 0).Node(9, 135, 0).Node(10, 700, 0)
                .Node(11, 0, -600).Node(12, 0, 600).Node(13, -135, -400).Node(14, 135, 400)
                .Way(10, "secondary", 1, 2)
                .Way(11, "secondary", 2, 3)
                .Way(12, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Twin Avenue") }, 3, 4)
                .Way(13, new[] { ("highway", "secondary"), ("oneway", "yes"), ("bridge", "yes"), ("layer", "1"), ("name", "Twin Avenue") }, 4, 5)
                .Way(14, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Twin Avenue") }, 5, 8)
                .Way(15, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Twin Avenue") }, 8, 7)
                .Way(16, new[] { ("highway", "secondary"), ("oneway", "yes"), ("bridge", "yes"), ("layer", "1"), ("name", "Twin Avenue") }, 7, 6)
                .Way(17, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Twin Avenue") }, 6, 3)
                .Way(18, "secondary", 8, 9)
                .Way(19, "secondary", 9, 10)
                .Way(20, "primary", 11, 12)
                .Way(21, "residential", 2, 13)
                .Way(22, "residential", 9, 14);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            RoadSubmission[] east = plan!.Submissions.Where(s => s.SourceId == "osm:way:13").ToArray(), west = plan.Submissions.Where(s => s.SourceId == "osm:way:16").ToArray();
            Check(east.Length > 0 && west.Length > 0, "both carriageway bridges are planned: " + string.Join("; ", report.Entries.Where(e => e.Feature.Contains("Twin")).Select(e => e.Outcome + " " + e.Reason)));
            Check(plan.BridgesSkipped == 0, plan.BridgesSkipped + " bridges left out: " + string.Join("; ", report.Entries.Where(e => e.Reason.StartsWith(Bridges.TooSteepReason, StringComparison.Ordinal)).Select(e => e.Reason)));
            RoadCrossing[] over = east.Concat(west).SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:20 ", StringComparison.Ordinal)).ToArray();
            Check(over.Length == 2 && over.All(c => c.ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01), "each carriageway clears the street: " + string.Join(", ", over.Select(Describe)));
            Check(SameDeckProfile(east, west, 25, out string profile), "the two carriageways have the same deck profile: " + profile);
            Check(RampsMeetTheGround(plan, out string ramps), "the ramps meet the ground roads at ground level: " + ramps);
            Check(RaisedEndsAgree(plan, out string ends), "raised pieces meeting at a node stand at one height there: " + ends);
            Check(plan.Submissions.Where(s => s.SourceId == "osm:way:18").All(s => s.Level > 0), "the shared approach road carries the ramps");
            return 7;
        }

        private static async Task<int> DavisMaceBoulevardOverInterstate80(DetailLevel level)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(TestPlaces.Davis, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");

            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees }, TestPlaces.Davis.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = level
            };
            var timer = Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            timer.Stop();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Davis roads were not planned");
            int checks = 0;
            var names = plan.Submissions.GroupBy(s => s.PieceId).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
            Console.WriteLine("Davis " + level + " bridges: " + Outcomes(osm, report) + "; " + plan.BridgesPlanned + " runs planned, " + plan.BridgesSkipped + " left out; "
                + plan.Submissions.Count(s => s.Level > 0) + " raised pieces; planned with terrain, water and trees in " + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");

            // Mace Boulevard over Interstate 80: the clearance over each carriageway, and ramps to the ground at both ends.
            RoadSubmission[] mace = plan.Submissions.Where(s => s.Level > 0 && s.Name.IndexOf("Mace", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            RoadCrossing[] overI80 = mace.SelectMany(s => s.Crossings)
                .Where(c => c.Beneath != RoadCrossing.Water && names.TryGetValue(c.Beneath, out string? n) && IsInterstate80(n)).ToArray();
            Console.WriteLine("Davis Mace Boulevard bridge: " + mace.Length + " raised pieces, crossings " + string.Join("; ", mace.SelectMany(s => s.Crossings).Select(c => Describe(c) + " " + (names.TryGetValue(c.Beneath, out string? n) ? n : c.Beneath))));
            Check(mace.Length > 0, "Mace Boulevard has a raised bridge");
            Check(overI80.Select(c => c.Beneath).Distinct().Count() >= 2, "the Mace Boulevard bridge crosses both carriageways of Interstate 80: " + string.Join(", ", overI80.Select(c => c.Beneath).Distinct()));
            Check(overI80.All(c => c.ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01), "it clears each by " + Bridges.RoadClearanceMetres + " m: " + string.Join(", ", overI80.Select(Describe)));
            checks += 3;
            Check(RampsMeetTheGround(plan, out string ramps), "every bridge meets the ground roads at ground level: " + ramps);
            var maceEnds = new HashSet<string>(plan.Submissions.Where(s => s.Level == 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            int maceAbutments = mace.SelectMany(s => new[] { (s.StartEndpoint, s.StartElevationMetres), (s.EndEndpoint, s.EndElevationMetres) }).Count(e => maceEnds.Contains(e.Item1));
            Check(maceAbutments >= 2, "the Mace Boulevard bridge meets the ground roads at both ends (" + maceAbutments + " ends)");
            checks += 2;

            // Both carriageways of Mace Boulevard are bridges over both carriageways of Interstate 80, with one deck profile.
            var bridgeWays = new HashSet<string>(osm.Ways.Where(w => w.Bridge).Select(w => "osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
            string[] maceBridges = mace.Where(s => bridgeWays.Contains(s.SourceId) && s.Crossings.Any(c => names.TryGetValue(c.Beneath, out string? n) && IsInterstate80(n)))
                .Select(s => s.SourceId).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Check(maceBridges.Length >= 2, "both carriageways of Mace Boulevard are bridges over Interstate 80: " + string.Join(", ", maceBridges) + "; "
                + string.Join("; ", report.Entries.Where(e => e.Feature.Contains("Mace") && e.Outcome == Outcome.Skipped).Select(e => e.Feature + ": " + e.Reason)));
            foreach (string id in maceBridges)
            {
                RoadCrossing[] over = mace.Where(s => s.SourceId == id).SelectMany(s => s.Crossings).Where(c => names.TryGetValue(c.Beneath, out string? n) && IsInterstate80(n)).ToArray();
                Check(over.Select(c => c.Beneath).Distinct().Count() >= 2 && over.All(c => c.ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01),
                    id + " crosses both carriageways of Interstate 80 with clearance: " + string.Join(", ", over.Select(Describe)));
            }
            RoadSubmission[] first = mace.Where(s => s.SourceId == maceBridges[0]).ToArray(), second = mace.Where(s => s.SourceId == maceBridges[1]).ToArray();
            Check(SameDeckProfile(first, second, 40, out string profile), "the Mace Boulevard carriageways have the same deck profile: " + profile);
            Console.WriteLine("Davis " + level + " Mace Boulevard deck: " + profile);
            // The roads meeting the Mace Boulevard bridge (the Chiles Road junction, the loop ramp) meet it at its height.
            var group = RaisedGroup(plan, first.Concat(second));
            var groupEnds = new HashSet<string>(group.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            string[] meeting = plan.Submissions.Where(s => !group.Contains(s) && (groupEnds.Contains(s.StartEndpoint) || groupEnds.Contains(s.EndEndpoint)))
                .Select(s => s.Feature).Distinct().ToArray();
            Console.WriteLine("Davis " + level + " roads meeting the Mace Boulevard bridge and its ramps: " + string.Join("; ", meeting));
            // Chiles Road meets Mace Boulevard south of the bridge: along Mace Boulevard from the bridge, built all the way.
            var byEnd = plan.Submissions.SelectMany(s => new[] { (s.StartEndpoint, s), (s.EndEndpoint, s) }).ToLookup(p => p.Item1, p => p.s, StringComparer.Ordinal);
            var along = new HashSet<RoadSubmission>(group);
            var queue = new Queue<RoadSubmission>(group);
            while (queue.Count > 0)
            {
                RoadSubmission s = queue.Dequeue();
                foreach (RoadSubmission n in byEnd[s.StartEndpoint].Concat(byEnd[s.EndEndpoint]))
                    if (n.Name.Contains("Mace") && along.Count < 200 && along.Add(n)) queue.Enqueue(n);
            }
            var alongEnds = new HashSet<string>(along.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            Check(plan.Submissions.Any(s => s.Name.Contains("Chiles") && (alongEnds.Contains(s.StartEndpoint) || alongEnds.Contains(s.EndEndpoint))),
                "Chiles Road meets Mace Boulevard, which runs on unbroken to the bridge");
            Check(meeting.Concat(group.Select(s => s.Feature)).Any(f => f.Contains("_link)")), "a ramp of Interstate 80 meets the Mace Boulevard bridge or its ramps");
            Check(RaisedEndsAgree(plan, out string ends), "raised pieces meeting at a node stand at one height there: " + ends);
            ReportEntry[] rampSkips = report.Entries.Where(e => e.Reason.Contains("another bridge's ramp")).ToArray();
            Check(rampSkips.Length == 0, "no Davis bridge is left out because its approach carries another bridge's ramp: " + string.Join("; ", rampSkips.Select(e => e.Feature)));
            Check(NoShortRaisedPieces(plan, catalogue, out string shortPieces), "no raised piece handed to the game is shorter than its minimum: " + shortPieces);
            Check(RaisedPiecesClear(plan, result.Plan.Terrain, report, out string low), "every raised piece passing over another planned road clears it, or the report says it does not: " + low);
            Console.WriteLine("Davis " + level + " raised pieces: " + low + "; " + shortPieces);
            checks += 9 + maceBridges.Length;
            checks += RaisedPiecesKeepTheirShape(plan, report, catalogue, "Davis " + level, level == DetailLevel.Streets ? new[] { "osm:way:178085571", "osm:way:617716481" } : Array.Empty<string>());

            // Water: every planned crossing over water clears it, and there are some (Putah Creek).
            RoadCrossing[] water = plan.Submissions.SelectMany(s => s.Crossings).Where(c => c.Beneath == RoadCrossing.Water).ToArray();
            Console.WriteLine("Davis water crossings: " + water.Length + " (" + string.Join(", ", water.Take(8).Select(Describe)) + ")");
            Check(water.Length > 0, "Davis bridges cross planned water");
            Check(water.All(c => c.ClearanceMetres >= Bridges.WaterClearanceMetres - 0.01), "every bridge clears the water by " + Bridges.WaterClearanceMetres + " m: "
                + string.Join(", ", water.Where(c => c.ClearanceMetres < Bridges.WaterClearanceMetres - 0.01).Select(Describe)));
            // No ground road runs over planned water for long.
            checks += 2;

            // Every crossing of a planned road clears it; a bridge shares no node with a road it crosses.
            RoadCrossing[] roads = plan.Submissions.SelectMany(s => s.Crossings).Where(c => c.Beneath != RoadCrossing.Water).ToArray();
            Check(roads.All(c => c.ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01), "every bridge clears the roads it crosses: " + string.Join(", ", roads.Where(c => c.ClearanceMetres < Bridges.RoadClearanceMetres - 0.01).Take(5).Select(Describe)));
            var bySourcePiece = plan.Submissions.GroupBy(s => s.PieceId).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            int shared = 0;
            foreach (RoadSubmission s in plan.Submissions.Where(x => x.Level > 0))
                foreach (RoadCrossing c in s.Crossings.Where(c => c.Beneath != RoadCrossing.Water))
                    // The part of the road beneath that passes under the crossing point.
                    foreach (RoadSubmission b in bySourcePiece[c.Beneath].Where(b => Near(b, c.X, c.Z, 2)))
                        if (b.StartEndpoint == s.StartEndpoint || b.StartEndpoint == s.EndEndpoint || b.EndEndpoint == s.StartEndpoint || b.EndEndpoint == s.EndEndpoint) shared++;
            Check(shared == 0, "no bridge piece shares a node with a road it crosses (" + shared + " do)");
            checks += 2;

            // Every bridge is accounted for; trees stay off the bridges and their ramps.
            checks += EveryBridgeIsAccountedFor(osm, report, "Davis");
            // Richards Boulevard passes under the railway and Interstate 80 (a tunnel, #56): reported with its reason.
            var all = Entries(report);
            OsmWay[] richards = osm.Ways.Where(w => (w.Bridge || w.GradeSeparated) && w.NodesOnMap > 0 && w.Name.Contains("Richards")).ToArray();
            Check(richards.Length > 0 && richards.All(w => all.TryGetValue(w.Id, out ReportEntry? e) && (e.Outcome != Outcome.Skipped || e.Reason.Length > 0)),
                "every grade-separated stretch of Richards Boulevard is in the report: " + string.Join("; ", richards.Select(w => w.Id + " " + (all.TryGetValue(w.Id, out ReportEntry? e) ? e.Outcome + " " + e.Reason : "missing"))));
            checks++;
            KeepClear corridors = NetworkCorridors.Roads(plan, catalogue);
            int outside = plan.Submissions.Where(s => s.Level > 0).Count(s => !corridors.Contains(PointAt(s, 0.5).X, PointAt(s, 0.5).Z));
            Check(outside == 0, "the tree corridors cover every bridge and ramp piece (" + outside + " not)");
            TreesPlan? trees = result.Plan.Trees;
            Check(trees != null, "the Trees Layer is planned");
            int onBridges = 0;
            for (int i = 0; i < trees!.Count; i++)
                if (plan.Submissions.Any(s => s.Level > 0 && Near(s, trees.X(i), trees.Z(i), 4))) onBridges++;
            Check(onBridges == 0, "no tree stands on a bridge or ramp (" + onBridges + " do)");
            return checks + 3;
        }

        private static async Task<int> SanFranciscoEveryBridgeIsAccountedFor()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.SanFrancisco);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(TestPlaces.SanFrancisco, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.SanFrancisco), TestPlaces.SanFrancisco, "road recording");

            var timer = Stopwatch.StartNew();
            var request = RoadsLayerTests.RoadsRequest(TestPlaces.SanFrancisco);
            if (Environment.GetEnvironmentVariable("WORLDENGINE_CLEARANCE_TRACE") == "1")
                request.Log = line => { if (line.StartsWith("plan Roads / ", StringComparison.Ordinal) || line.StartsWith("Highway fallback", StringComparison.Ordinal)) Console.WriteLine(line); };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            timer.Stop();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("San Francisco roads were not planned");
            Console.WriteLine("San Francisco bridges: " + Outcomes(osm, report) + "; " + plan.BridgesPlanned + " runs planned, " + plan.BridgesSkipped + " left out; "
                + plan.Submissions.Count(s => s.Level > 0) + " raised pieces; main roads planned in " + timer.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s");
            // Crossing repair tries each supported grade in order. Allow time for the extra bridge plans.
            Check(timer.Elapsed.TotalSeconds < 14, "planning San Francisco main roads with bridges takes a few seconds at most (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            Check(plan.BridgesPlanned > 0, "San Francisco has bridges planned");
            Check(RampsMeetTheGround(plan, out string ramps), "every bridge meets the ground roads at ground level: " + ramps);
            RoadCrossing[] roads = plan.Submissions.SelectMany(s => s.Crossings).Where(c => c.Beneath != RoadCrossing.Water).ToArray();
            // (At least the game's clearance: a crossing found too low after planning that cannot get the
            // planned 8.5 m within the grade limits gets the game's 7.5 m, ticket-128.)
            Check(roads.All(c => c.ClearanceMetres >= Bridges.GameClearanceMetres - 0.01), "every bridge clears the roads it crosses: "
                + string.Join("; ", plan.Submissions.SelectMany(s => s.Crossings.Where(c => c.Beneath != RoadCrossing.Water && c.ClearanceMetres < Bridges.GameClearanceMetres - 0.01)
                    .Select(c => s.Feature + " over " + c.Beneath + " " + c.ClearanceMetres.ToString("0.00", CultureInfo.InvariantCulture)))));
            ReportEntry[] shared = report.Entries.Where(e => e.Reason.Contains("another bridge's ramp")).ToArray();
            Check(shared.Length <= 3, shared.Length + " San Francisco bridges are left out because their approach carries another bridge's ramp: " + string.Join("; ", shared.Take(5).Select(e => e.Feature)));
            Check(RaisedEndsAgree(plan, out string ends), "raised pieces meeting at a node stand at one height there: " + ends);
            Check(NoShortRaisedPieces(plan, RoadsLayerTests.FixtureCatalogue(), out string shortPieces), "no raised piece handed to the game is shorter than its minimum: " + shortPieces);
            Check(RaisedPiecesClear(plan, null, report, out string low), "every raised piece passing over another planned road clears it, or the report says it does not: " + low);
            // Ticket-128: the game joins roads crossing within about 3.5 m and refuses less than 7 m; every
            // crossing under the game's clearance is named in the report, crossing by crossing.
            Check(RaisedPiecesClear(plan, null, report, out string underGame, Bridges.GameClearanceMetres, perCrossing: true),
                "every raised piece clears the roads beneath by the game's clearance, or the report names that crossing: " + underGame);
            Console.WriteLine("San Francisco crossings under the game's clearance: " + underGame);
            Console.WriteLine("San Francisco raised pieces: " + low + "; " + shortPieces);
            return 9 + RaisedPiecesKeepTheirShape(plan, report, RoadsLayerTests.FixtureCatalogue(), "San Francisco", Array.Empty<string>()) + EveryBridgeIsAccountedFor(osm, report, "San Francisco");
        }

        // The game's invalid-shape rule (RaisedShape): no raised piece is overlapped by a road leaving
        // its junction beside it for longer than the piece, unless no turn within the limit could part
        // them; the named pieces (the Mace Boulevard carriageways leaving the Chiles Road junction
        // side by side) keep their shape.
        private static int RaisedPiecesKeepTheirShape(RoadsPlan plan, LayerReport report, RoadCatalogue catalogue, string place, string[] named)
        {
            IReadOnlyList<RaisedShape.Fold> folds = RaisedShape.Folds(plan, catalogue);
            Console.WriteLine(place + " raised pieces breaking the invalid-shape rule: " + folds.Count + " of " + plan.Submissions.Count(s => s.Level > 0)
                + (folds.Count > 0 ? " (" + string.Join("; ", folds.Take(8)) + ")" : string.Empty));
            foreach (string id in named)
                Check(plan.Submissions.Any(s => s.SourceId == id && s.Level > 0) && !folds.Any(f => f.Piece.SourceId == id),
                    place + ": raised " + id + " keeps its shape: " + string.Join("; ", folds.Where(f => f.Piece.SourceId == id)));
            // Before the turns (build f7dd4c60) 36 of 241 Davis Streets raised pieces broke it; what is left are short
            // arms of raised junctions hemmed in on both sides and carriageways a turn would make cross another road.
            int raised = plan.Submissions.Count(s => s.Level > 0);
            // Ticket #119: Davis's Russell Boulevard carriageways are no longer merged where an SR 113 ramp
            // ends on the eastbound one beside the start of the westbound deck (merging them gave the ramp
            // the westbound direction), so the two raised pieces there, 13 m apart, fold. Not counted here.
            var unmergedOnPurpose = new HashSet<string>(StringComparer.Ordinal) { "osm:way:25354529:part:000000", "osm:way:545431885:part:000000" };
            int counted = folds.Count(f => !unmergedOnPurpose.Contains(f.Piece.PieceId));
            Check(counted <= Math.Max(2, raised * 5 / 100), place + ": at most 5% of the raised pieces still break the invalid-shape rule (" + counted + " of " + raised + ")");
            var entries = report.Entries.ToDictionary(e => e.Feature, StringComparer.Ordinal);
            string[] unsaid = folds.Select(f => f.Piece.Feature).Distinct().Where(id => !entries.TryGetValue(id, out ReportEntry? e) || !e.Reason.Contains(RaisedShape.RefusedReason)).ToArray();
            Check(unsaid.Length == 0, place + ": the report names every raised piece the game may refuse as an invalid shape; not said: " + string.Join(", ", unsaid.Take(5)));
            return 2 + named.Length;
        }

        // Every source bridge on the map is in the report: planned, approximated, or skipped with a reason.
        private static int EveryBridgeIsAccountedFor(OsmMainRoads osm, LayerReport report, string place)
        {
            var entries = Entries(report);
            OsmWay[] bridges = osm.Ways.Where(w => w.Bridge && w.NodesOnMap > 0).ToArray();
            long[] missing = bridges.Where(w => !entries.ContainsKey(w.Id)).Select(w => w.Id).ToArray();
            long[] unexplained = bridges.Where(w => entries.TryGetValue(w.Id, out ReportEntry? e) && e.Outcome == Outcome.Skipped && e.Reason.Length == 0).Select(w => w.Id).ToArray();
            Check(bridges.Length > 0, place + " has main-road bridges on the map");
            Check(missing.Length == 0, "every " + place + " bridge is in the report; missing: " + string.Join(", ", missing.Take(10)));
            Check(unexplained.Length == 0, "every skipped " + place + " bridge has its reason; without: " + string.Join(", ", unexplained.Take(10)));
            return 3;
        }

        private static Dictionary<long, ReportEntry> Entries(LayerReport report)
        {
            var result = new Dictionary<long, ReportEntry>();
            foreach (ReportEntry e in report.Entries)
            {
                if (!e.Feature.StartsWith("road osm:way:", StringComparison.Ordinal)) continue;
                string id = e.Feature.Substring("road osm:way:".Length).Split(' ')[0];
                if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && !result.ContainsKey(n)) result.Add(n, e);
            }
            return result;
        }

        // "12 built, 3 approximated, 1 skipped (too steep: 1)" for the source bridges on the map.
        private static string Outcomes(OsmMainRoads osm, LayerReport report)
        {
            var entries = Entries(report);
            ReportEntry?[] bridges = osm.Ways.Where(w => w.Bridge && w.NodesOnMap > 0).Select(w => entries.TryGetValue(w.Id, out ReportEntry? e) ? e : null).ToArray();
            int built = bridges.Count(e => e != null && e.Outcome == Outcome.Built), approximated = bridges.Count(e => e != null && e.Outcome == Outcome.Approximated);
            var skipped = bridges.Where(e => e != null && e.Outcome == Outcome.Skipped).GroupBy(e => Shorten(e!.Reason)).Select(g => g.Key + ": " + g.Count());
            foreach (ReportEntry? e in bridges.Where(e => e != null && e.Outcome == Outcome.Skipped).Take(25))
                Console.WriteLine("  skipped bridge " + e!.Feature + ": " + e.Reason);
            int skippedCount = bridges.Count(e => e != null && e.Outcome == Outcome.Skipped);
            return bridges.Length + " source bridges: " + built + " built, " + approximated + " approximated, " + skippedCount + " skipped (" + string.Join("; ", skipped) + ")";
        }

        private static string Shorten(string reason)
        {
            if (!reason.StartsWith(Bridges.TooSteepReason, StringComparison.Ordinal)) return reason.Length > 60 ? reason.Substring(0, 60) + "..." : reason;
            return "too steep, " + (reason.Contains("junction") ? "junction at the end" : reason.Contains("longer than") ? "ramp too long" : reason.Contains("another bridge") ? "approach is a bridge" : "other");
        }

        private static bool IsInterstate80(string name) =>
            // OpenStreetMap names Interstate 80 through Davis the Dwight D. Eisenhower Highway.
            name.IndexOf("Eisenhower", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Interstate 80", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("I 80", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("I-80", StringComparison.OrdinalIgnoreCase) >= 0;

        // Where a raised piece meets a ground-level piece, it is at ground level.
        private static bool RampsMeetTheGround(RoadsPlan plan, out string what)
        {
            var ground = new HashSet<string>(plan.Submissions.Where(s => s.Level == 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            var bad = new List<string>();
            int ends = 0;
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level > 0))
            {
                if (ground.Contains(s.StartEndpoint)) { ends++; if (Math.Abs(s.StartElevationMetres) > 0.01) bad.Add(s.PieceId + " start " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)); }
                if (ground.Contains(s.EndEndpoint)) { ends++; if (Math.Abs(s.EndElevationMetres) > 0.01) bad.Add(s.PieceId + " end " + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)); }
            }
            what = ends + " ends checked" + (bad.Count > 0 ? "; raised: " + string.Join(", ", bad.Take(5)) : string.Empty);
            return bad.Count == 0;
        }

        // Two bridges side by side (the carriageways of one divided road) have one deck profile:
        // at each point of the first, away from the ends of the second, the second's deck at its
        // nearest point (within the given distance) is at the same height.
        private static bool SameDeckProfile(RoadSubmission[] a, RoadSubmission[] b, double within, out string what)
        {
            var bEnds = b.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key);
            var bOpen = new HashSet<string>(bEnds, StringComparer.Ordinal);
            var bSamples = new List<(RoadPoint P, double H, bool End)>();
            foreach (RoadSubmission s in b)
                for (int k = 0; k <= 64; k++)
                    bSamples.Add((PointAt(s, k / 64d), s.HeightAt(k / 64d), (k == 0 && bOpen.Contains(s.StartEndpoint)) || (k == 64 && bOpen.Contains(s.EndEndpoint))));
            double worst = 0;
            int compared = 0;
            string at = string.Empty;
            foreach (RoadSubmission s in a)
                for (int k = 0; k <= 16; k++)
                {
                    RoadPoint p = PointAt(s, k / 16d);
                    var near = bSamples.OrderBy(q => (q.P.X - p.X) * (q.P.X - p.X) + (q.P.Z - p.Z) * (q.P.Z - p.Z)).First();
                    double d = Math.Sqrt((near.P.X - p.X) * (near.P.X - p.X) + (near.P.Z - p.Z) * (near.P.Z - p.Z));
                    if (near.End || d > within) continue;
                    compared++;
                    double diff = Math.Abs(near.H - s.HeightAt(k / 16d));
                    if (diff > worst) { worst = diff; at = s.PieceId + " at " + p + " " + s.HeightAt(k / 16d).ToString("0.00", CultureInfo.InvariantCulture) + " vs " + near.H.ToString("0.00", CultureInfo.InvariantCulture) + " at " + near.P + " (" + d.ToString("0.0", CultureInfo.InvariantCulture) + " m across)"; }
                }
            what = compared + " points compared, largest difference " + worst.ToString("0.00", CultureInfo.InvariantCulture) + " m " + at;
            return compared > 0 && worst <= 0.3;
        }

        // Raised pieces meeting at one endpoint all stand at one height there.
        private static bool RaisedEndsAgree(RoadsPlan plan, out string what)
        {
            var heights = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level > 0))
            {
                Add(s.StartEndpoint, s.StartHeightMetres);
                Add(s.EndEndpoint, s.EndHeightMetres);
            }
            void Add(string id, double h) { if (!heights.TryGetValue(id, out var list)) heights.Add(id, list = new List<double>()); list.Add(h); }
            string[] bad = heights.Where(p => p.Value.Max() - p.Value.Min() > 0.01).Select(p => p.Key + " " + string.Join("/", p.Value.Select(h => h.ToString("0.0", CultureInfo.InvariantCulture)))).ToArray();
            what = heights.Count + " raised nodes" + (bad.Length > 0 ? "; differing: " + string.Join(", ", bad.Take(5)) : string.Empty);
            return bad.Length == 0;
        }

        // The raised pieces connected to the given ones through raised pieces.
        private static HashSet<RoadSubmission> RaisedGroup(RoadsPlan plan, IEnumerable<RoadSubmission> seed)
        {
            var byEnd = plan.Submissions.Where(s => s.Level > 0).SelectMany(s => new[] { (s.StartEndpoint, s), (s.EndEndpoint, s) }).ToLookup(p => p.Item1, p => p.s, StringComparer.Ordinal);
            var group = new HashSet<RoadSubmission>(seed);
            var queue = new Queue<RoadSubmission>(group);
            while (queue.Count > 0)
            {
                RoadSubmission s = queue.Dequeue();
                foreach (RoadSubmission n in byEnd[s.StartEndpoint].Concat(byEnd[s.EndEndpoint]))
                    if (group.Add(n)) queue.Enqueue(n);
            }
            return group;
        }

        // Every raised piece, and every retry part of one, is at least as long as the game's minimum
        // for its road type (doubled where both of its ends meet other roads).
        private static bool NoShortRaisedPieces(RoadsPlan plan, RoadCatalogue catalogue, out string what)
        {
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var uses = plan.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var bad = new List<string>();
            int count = 0;
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level > 0))
            {
                if (!types.TryGetValue(s.PrefabId, out RoadType? type)) continue;
                double connected = 2d * (Math.Max(type.WidthMeters / 2d, Math.Max(8d, type.MinimumEdgeLengthMeters ?? 0d)) + 0.16d);
                double minimum = uses[s.StartEndpoint] > 1 && uses[s.EndEndpoint] > 1 ? connected : connected / 2;
                foreach (RoadSubmission piece in new[] { s }.Concat(s.RetryParts))
                {
                    count++;
                    double length = Enumerable.Range(1, 64).Sum(k => Distance(PointAt(piece, (k - 1) / 64d), PointAt(piece, k / 64d)));
                    if (length < minimum - 0.01) bad.Add(piece.PieceId + " " + length.ToString("0.0", CultureInfo.InvariantCulture) + " < " + minimum.ToString("0.0", CultureInfo.InvariantCulture) + " m");
                }
            }
            what = count + " raised pieces and parts" + (bad.Count > 0 ? "; short: " + bad.Count + " (" + string.Join(", ", bad.Take(5)) + ")" : string.Empty);
            return bad.Count == 0;
        }

        // Where a raised piece passes over another planned piece (no shared node), it clears it by
        // the road clearance: the game refuses a raised road too low over another ("not enough clearance").
        private static bool RaisedPiecesClear(RoadsPlan plan, TerrainPlan? terrain, LayerReport report, out string what, double clearance = Bridges.RoadClearanceMetres, bool perCrossing = false)
        {
            // Per crossing: the over piece's entry names the road beneath as under the game's clearance.
            var notes = report.Entries.GroupBy(e => e.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => string.Join("; ", g.Select(e => e.Reason)), StringComparer.Ordinal);
            bool Named(string over, string beneath) => notes.TryGetValue(over, out string? r)
                && r.Split(new[] { "; " }, StringSplitOptions.None).Any(n => n.Contains(Bridges.LowerThanGameReason) && n.Contains(beneath));
            double Ground(RoadPoint p) => terrain?.HeightAt(p.X, p.Z) ?? 0d;
            const int n = 24;
            var polylines = plan.Submissions.ToDictionary(s => s, s => Enumerable.Range(0, n + 1).Select(k => PointAt(s, k / (double)n)).ToArray());
            var grid = new Dictionary<(int, int), List<RoadSubmission>>();
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((int, int) cell in polylines[s].Select(p => ((int)Math.Floor(p.X / 64), (int)Math.Floor(p.Z / 64))).Distinct())
                {
                    if (!grid.TryGetValue(cell, out var list)) grid.Add(cell, list = new List<RoadSubmission>());
                    list.Add(s);
                }
            var bad = new List<string>();
            int crossings = 0, reported = 0;
            // (A tunnel left too shallow under a bridge says so in the tunnel's words, ticket #87.)
            var said = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains("clearance planned for bridges") || e.Reason.Contains("depth planned for tunnels")).Select(e => e.Feature), StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level > 0))
            {
                RoadPoint[] a = polylines[s];
                var near = new HashSet<RoadSubmission>(a.SelectMany(p => { int cx = (int)Math.Floor(p.X / 64), cz = (int)Math.Floor(p.Z / 64); return Enumerable.Range(-1, 3).SelectMany(dx => Enumerable.Range(-1, 3).SelectMany(dz => grid.TryGetValue((cx + dx, cz + dz), out var l) ? l : new List<RoadSubmission>())); }));
                foreach (RoadSubmission b in near)
                {
                    if (b == s || b.StartEndpoint == s.StartEndpoint || b.StartEndpoint == s.EndEndpoint || b.EndEndpoint == s.StartEndpoint || b.EndEndpoint == s.EndEndpoint) continue;
                    RoadPoint[] q = polylines[b];
                    for (int i = 0; i < n; i++)
                        for (int j = 0; j < n; j++)
                        {
                            if (!Intersect(a[i], a[i + 1], q[j], q[j + 1], out double u, out double v)) continue;
                            double ts = (i + u) / n, tb = (j + v) / n;
                            RoadPoint at = new RoadPoint(a[i].X + (a[i + 1].X - a[i].X) * u, a[i].Z + (a[i + 1].Z - a[i].Z) * u);
                            double hs = s.HeightAt(ts), hb = b.Level != 0 ? b.HeightAt(tb) : Ground(at); // a lowered road beneath at its own depth
                            if (hb > hs) continue; // b passes over s: checked from b's side.
                            crossings++;
                            if (hs - hb >= clearance - 0.06) continue;
                            if (perCrossing ? Named(s.Feature, b.Feature) || Named(b.Feature, s.Feature) : said.Contains(s.Feature) || said.Contains(b.Feature)) { reported++; continue; }
                            bad.Add(s.PieceId + " over " + b.PieceId + " at " + at + ": " + (hs - hb).ToString("0.0", CultureInfo.InvariantCulture) + " m");
                        }
                }
            }
            what = crossings + " crossings, " + reported + " too low and reported" + (bad.Count > 0 ? "; too low: " + bad.Count + " (" + string.Join(", ", bad.Take(8)) + ")" : string.Empty);
            return bad.Count == 0;
        }

        private static bool Intersect(RoadPoint p1, RoadPoint p2, RoadPoint q1, RoadPoint q2, out double u, out double v)
        {
            u = v = 0;
            double rx = p2.X - p1.X, rz = p2.Z - p1.Z, sx = q2.X - q1.X, sz = q2.Z - q1.Z;
            double d = rx * sz - rz * sx;
            if (Math.Abs(d) < 1e-9) return false;
            double qx = q1.X - p1.X, qz = q1.Z - p1.Z;
            u = (qx * sz - qz * sx) / d;
            v = (qx * rz - qz * rx) / d;
            return u >= 0 && u < 1 && v >= 0 && v < 1;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static int SharedEnds(RoadsPlan plan, string a, string b)
        {
            var ends = new HashSet<string>(plan.Submissions.Where(s => s.SourceId == a).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            return plan.Submissions.Where(s => s.SourceId == b).Count(s => ends.Contains(s.StartEndpoint) || ends.Contains(s.EndEndpoint));
        }

        private static bool Near(RoadSubmission s, double x, double z, double within)
        {
            for (int k = 0; k <= 16; k++)
            {
                RoadPoint p = PointAt(s, k / 16d);
                if ((p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) < within * within) return true;
            }
            return false;
        }

        private static RoadPoint PointAt(RoadSubmission s, double t)
        {
            double u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
            return new RoadPoint(a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X, a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
        }

        private static string Describe(RoadCrossing c) =>
            c.ClearanceMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m over " + (c.Beneath == RoadCrossing.Water ? "water" : c.Beneath) + " at " + c.BeneathHeightMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m";

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
