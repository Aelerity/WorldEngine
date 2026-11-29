using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.OSM;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Traffic control Layer through the plan seam: signals, stop and give-way signs mapped in
    /// OpenStreetMap are attached to the planned junctions they belong to, and counted.
    /// </summary>
    internal static class TrafficControlTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await TrafficControlNeedsTheRoadsLayer();
            checks += SignalsAndSignsAttachToTheirJunction();
            checks += NotAppliedJunctionsAreSkippedWithTheReason();
            checks += TurnRestrictionsBecomeTheGamesTurnBans();
            checks += await Davis();
            checks += await SanFrancisco();
            checks += await RoadsFromMapTilesCarryNoControlData();
            Console.WriteLine("Traffic control tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> TrafficControlNeedsTheRoadsLayer()
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.TrafficControl }, TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new NoSourceData(), null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl);
            Check(result.Plan.TrafficControl == null, "without roads there is no traffic control to apply");
            Check(layer.Skipped == 1 && layer.Entries.Single().Reason.Contains("Roads Layer"), "traffic control without the Roads Layer is skipped with a reason: "
                + string.Join("; ", layer.Entries.Select(e => e.Reason)));
            List<Layer> order = ImportPlan.ApplyOrder.ToList();
            Check(order.IndexOf(Layer.Roads) < order.IndexOf(Layer.TrafficControl) && order.IndexOf(Layer.TrafficControl) < order.IndexOf(Layer.RoadNames),
                "traffic control is applied after every road pass and before road names: " + string.Join(", ", ImportPlan.ApplyOrder));
            // Ticket #92: paths split the roads they join, and the game copies the road's upgrade flags
            // (turn bans, crosswalk changes) onto both halves; set after the paths, they stay where meant.
            Check(order.IndexOf(Layer.Paths) < order.IndexOf(Layer.TrafficControl) && order.IndexOf(Layer.Rail) < order.IndexOf(Layer.TrafficControl)
                && order.IndexOf(Layer.Roundabouts) < order.IndexOf(Layer.TrafficControl) && order.IndexOf(Layer.CulDeSacs) < order.IndexOf(Layer.TrafficControl),
                "traffic control is applied after the paths, rail, roundabouts and cul-de-sacs, which split or rebuild road edges: " + string.Join(", ", ImportPlan.ApplyOrder));
            return 4;
        }

        // Main Street (A) runs west to east through J (0,0), K (200,0) and E (400,0); Oak (B) crosses
        // at J, Elm (C) at K, Pine (F) at E.
        private static int SignalsAndSignsAttachToTheirJunction()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("a", "Main Street", "J", 0, 0, "K", 200, 0), Piece("a", "Main Street", "K", 200, 0, "E", 400, 0),
                Piece("b", "Oak Avenue", "S", 0, -100, "J", 0, 0), Piece("b", "Oak Avenue", "J", 0, 0, "N", 0, 100),
                Piece("c", "Elm Street", "K1", 200, -100, "K", 200, 0), Piece("c", "Elm Street", "K", 200, 0, "K2", 200, 100),
                Piece("f", "Pine Street", "E1", 400, -100, "E", 400, 0), Piece("f", "Pine Street", "E", 400, 0, "E2", 400, 100)
            });
            var sources = new[]
            {
                // At J: signals at the stop line 20 m before it, a give-way and a stop sign: the lights win.
                Source(1, TrafficControlKind.TrafficSignals, -20, 0, "a"),
                Source(2, TrafficControlKind.GiveWay, 0, 0, "a", "b"),
                Source(3, TrafficControlKind.Stop, 0, 30, "b"),
                // At K: a stop sign on each of its four approaches.
                Source(4, TrafficControlKind.Stop, 185, 0, "a"), Source(5, TrafficControlKind.Stop, 215, 0, "a"),
                Source(6, TrafficControlKind.Stop, 200, -15, "c"), Source(7, TrafficControlKind.Stop, 200, 15, "c"),
                // Mid-block, 100 m from either junction.
                Source(8, TrafficControlKind.TrafficSignals, 100, 0, "a"),
                // Lights for a pedestrian crossing only.
                Source(9, TrafficControlKind.CrossingSignals, 0, 10, "b"),
                // On Oak Avenue, but 20 m from K, which Oak does not reach: K is not its junction.
                Source(10, TrafficControlKind.GiveWay, 180, 20, "b"),
                // On a carriageway the plan merged away: the nearest junction of any road.
                Source(11, TrafficControlKind.TrafficSignals, 395, 20, "gone"),
                // On a road the Detail level left out.
                Source(12, TrafficControlKind.TrafficSignals, 300, 5)
            };
            var report = new List<ReportEntry>();
            TrafficControlPlan plan = TrafficControlLayer.Attach(roads, sources, 1d, 14336d, report);

            PlannedJunctionControl j = plan.Junctions.Single(x => x.Endpoint == "J");
            Check(j.Control == JunctionControl.TrafficLights && j.Sources.Count == 3, "J takes the strongest of its signals and signs (lights): " + j.Control + " from " + string.Join(", ", j.Sources));
            Check(j.Sources.Contains("osm:node:1"), "signals mapped 20 m before the junction on its road attach to it");
            PlannedJunctionControl k = plan.Junctions.Single(x => x.Endpoint == "K");
            Check(k.Control == JunctionControl.AllWayStop, "stop signs on all four approaches make an all-way stop: " + k.Control);
            PlannedJunctionControl e = plan.Junctions.Single(x => x.Endpoint == "E");
            Check(e.Control == JunctionControl.TrafficLights && e.Sources.SequenceEqual(new[] { "osm:node:11" }), "a signal on a road merged away attaches to the nearest junction of any road");
            Check(plan.Junctions.Count == 3 && plan.JunctionsWithoutData == 0, "three junctions carry a control: " + plan.Junctions.Count + ", without data " + plan.JunctionsWithoutData);
            Check(report.Count(r => r.Outcome == Outcome.Built) == 3, "each controlled junction is one built entry");
            Check(Skipped(report, "Traffic signals", "no junction within") == 1, "the mid-block signal is skipped as away from junctions");
            Check(Skipped(report, "Crossing signals", "pedestrian crossing") == 1, "pedestrian crossing lights are not junction controls");
            Check(Skipped(report, "Give-way signs", "no junction within") == 1, "a sign is not attached to a junction its road does not reach");
            Check(Skipped(report, "Traffic signals", "Detail level") == 1, "signals on roads left out are skipped as such");

            var again = new List<ReportEntry>();
            TrafficControlPlan second = TrafficControlLayer.Attach(roads, sources.Reverse(), 1d, 14336d, again);
            Check(Same(plan, second) && again.Select(Text).SequenceEqual(report.Select(Text)), "attaching is deterministic whatever the source order");

            var none = new List<ReportEntry>();
            TrafficControlPlan empty = TrafficControlLayer.Attach(roads, Array.Empty<TrafficControlSource>(), 1d, 14336d, none);
            Check(empty.Junctions.Count == 0 && empty.JunctionsWithoutData == 3, "junctions with no data are left to the game");
            return 13;
        }

        private static int NotAppliedJunctionsAreSkippedWithTheReason()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a", "Main Street", "W", -200, 0, "J", 0, 0), Piece("a", "Main Street", "J", 0, 0, "E", 200, 0),
                Piece("b", "Oak Avenue", "S", 0, -100, "J", 0, 0)
            });
            var entries = new List<ReportEntry>();
            TrafficControlPlan plan = TrafficControlLayer.Attach(roads, new[] { Source(1, TrafficControlKind.TrafficSignals, 0, 0, "a", "b") }, 1d, 14336d, entries);
            var report = new ImportReport(new[] { new LayerReport(Layer.TrafficControl, entries) });
            ImportReport after = report.WithTrafficControlApplied(plan, new Dictionary<PlannedJunctionControl, string> { { plan.Junctions[0], "not found in the game after the roads were built" } });
            LayerReport layer = after.Layers.Single();
            Check(layer.Skipped == 1 && layer.Built == 0 && layer.Entries[0].Reason.Contains("not found"), "a junction the Mod could not find is skipped with the reason");
            Check(layer.Notes.Any(n => n.StartsWith("1 junction controls not applied", StringComparison.Ordinal)), "a note counts the junctions not applied: " + string.Join("; ", layer.Notes));
            return 2;
        }

        // Four roads end at J (0,0): a1 from the west, a2 from the east, b1 from the south, b2 from
        // the north (Z points north). Driving east on a1, b2 is a left turn.
        private static int TurnRestrictionsBecomeTheGamesTurnBans()
        {
            RoadsPlan roads = new RoadsPlan(new[]
            {
                Piece("a1", "Main Street", "W", -200, 0, "J", 0, 0), Piece("a2", "Main Street", "J", 0, 0, "E", 200, 0),
                Piece("b1", "Oak Avenue", "S", 0, -100, "J", 0, 0), Piece("b2", "Oak Avenue", "J", 0, 0, "N", 0, 100)
            });
            var sources = new[]
            {
                Restriction(1, "no_left_turn", "a1", "b2"),
                Restriction(2, "only_straight_on", "b1", "b2"),
                // From the east, the south road is a left turn, not a right one.
                Restriction(3, "no_right_turn", "a2", "b1"),
                Restriction(4, "no_u_turn", "a1", "a1"),
                new TurnRestrictionSource("osm:relation:5", "no_left_turn", "osm:way:a1", null, new RoadPoint(0, 0), "osm:way:b2"),
                Restriction(6, "no_left_turn", "gone", "b2"),
                Restriction(7, "no_straight_on", "a2", "a1", except: "bicycle")
            };
            var report = new List<ReportEntry>();
            IReadOnlyList<PlannedTurnBan> bans = TurnRestrictionLayer.Attach(roads, sources, 1d, 14336d, report);

            PlannedTurnBan? west = bans.SingleOrDefault(b => b.ApproachPiece == "a1WJ");
            Check(west != null && west.Bans == TurnBans.Left && west.Endpoint == "J" && west.ApproachEndsAtJunction, "no left turn from the west bans left turns on that approach: " + Describe(bans));
            Check(west!.ApproachToward.X < 0 && west.ApproachToward.Z == 0, "the ban says from where the approach comes: " + west.ApproachToward);
            PlannedTurnBan? south = bans.SingleOrDefault(b => b.ApproachPiece == "b1SJ");
            Check(south != null && south.Bans == (TurnBans.Left | TurnBans.Right), "only straight on from the south bans its left and right turns: " + Describe(bans));
            PlannedTurnBan? east = bans.SingleOrDefault(b => b.ApproachPiece == "a2JE");
            Check(east != null && east.Bans == TurnBans.Straight && !east.ApproachEndsAtJunction, "no straight on from the east bans going straight on that approach: " + Describe(bans));
            Check(bans.Count == 3, "one ban per approach: " + Describe(bans));
            Check(Entry(report, "osm:relation:1")?.Outcome == Outcome.Built && Entry(report, "osm:relation:2")?.Outcome == Outcome.Built, "exact bans are built");
            Check(Entry(report, "osm:relation:7") is ReportEntry r7 && r7.Outcome == Outcome.Approximated && r7.Reason.Contains("bicycle"), "a ban with exceptions is approximated: the game bans it for every vehicle");
            Check(Skipped(report, "Turn restrictions", "not a right turn") == 1, "a restriction whose turn runs the other way as planned is skipped");
            Check(Skipped(report, "Turn restrictions", "U-turn") == 1, "a U-turn ban is skipped: CS2 has no U-turn ban of its own");
            Check(Skipped(report, "Turn restrictions", "via a road") == 1, "a restriction via a road is skipped");
            Check(Skipped(report, "Turn restrictions", "not planned") == 1, "a restriction on a road not planned is skipped");
            Check(report.Where(e => e.Outcome != Outcome.Skipped).Count() + report.Where(e => e.Outcome == Outcome.Skipped).Sum(e => e.Count) == sources.Length,
                "every restriction ends with one outcome: " + string.Join("; ", report.Select(Text)));

            // The Mod could not set the ban from the west: its restriction is skipped with the reason.
            var plan = new TrafficControlPlan(Array.Empty<PlannedJunctionControl>(), 1, bans);
            ImportReport after = new ImportReport(new[] { new LayerReport(Layer.TrafficControl, report) })
                .WithTrafficControlApplied(plan, new Dictionary<PlannedJunctionControl, string>(), new Dictionary<PlannedTurnBan, string> { { west, "not applied: the game kept the left turn" } });
            LayerReport layer = after.Layers.Single();
            Check(Entry(layer.Entries, "osm:relation:1") is ReportEntry r1 && r1.Outcome == Outcome.Skipped && r1.Reason.Contains("kept the left turn")
                && Entry(layer.Entries, "osm:relation:2")?.Outcome == Outcome.Built, "a ban the Mod could not set is skipped with the reason, the others stay");
            Check(layer.Notes.Any(n => n.StartsWith("1 turn bans not applied", StringComparison.Ordinal)), "a note counts the bans not applied: " + string.Join("; ", layer.Notes));
            return 14;
        }

        private static ReportEntry? Entry(IEnumerable<ReportEntry> report, string source) => report.SingleOrDefault(e => e.Feature.Contains("(" + source + ")"));

        private static string Describe(IEnumerable<PlannedTurnBan> bans) => string.Join("; ", bans.Select(b => b.ApproachPiece + " " + b.Bans));

        private static TurnRestrictionSource Restriction(long id, string restriction, string from, string to, string except = "") =>
            new TurnRestrictionSource("osm:relation:" + id.ToString(CultureInfo.InvariantCulture), restriction, "osm:way:" + from, 100, new RoadPoint(0, 0), "osm:way:" + to, except);

        private static async Task<int> Davis()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            ImportResult again = await Plan(place, recorded);
            TrafficControlPlan plan = result.Plan.TrafficControl ?? throw new Exception("Davis traffic control was not planned: " + Reasons(result));
            int checks = Counts(place, result);
            // In-game checks (the report lists them): 5th Street / G Street is signalled; 4th Street / University Avenue is a four-way with no data.
            checks += Junction(result, "osm:node:498524158", JunctionControl.TrafficLights, "5th Street / G Street");
            checks += Junction(result, "osm:node:12339663873", JunctionControl.AllWayStop, "3rd Street / C Street (a stop sign mapped on each of its four approaches)");
            Check(result.Plan.Roads!.Submissions.Count(s => s.StartEndpoint == FourthAndUniversity || s.EndEndpoint == FourthAndUniversity) == 4
                && plan.Junctions.All(j => j.Endpoint != FourthAndUniversity), "4th Street / University Avenue is a four-way junction with no control data, left to the game");
            checks++;
            Check(Same(plan, again.Plan.TrafficControl!) && Text(result) == Text(again), "planning Davis twice gives the same junction controls and report");
            checks += 1 + StrongestWins(result);
            checks += await KnownSignalsCarryLights(place, recorded, result);
            checks += await EveryTurnRestrictionEndsWithAnOutcome(place, recorded, result);
            return checks;
        }

        // Independent truth: the type=restriction relations in the recorded XML. Each ends as built,
        // approximated or skipped; U-turn bans are all skipped; some turns are banned in the game.
        private static async Task<int> EveryTurnRestrictionEndsWithAnOutcome(TestPlace place, ISourceData recorded, ImportResult result)
        {
            HashSet<long> relations = await RestrictionRelations(place, recorded);
            TrafficControlPlan plan = result.Plan.TrafficControl!;
            List<ReportEntry> entries = result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl).Entries
                .Where(e => e.Feature == TurnRestrictionLayer.Feature || e.Feature.Contains("(osm:relation:")).ToList();
            int built = entries.Count(e => e.Outcome == Outcome.Built), approximated = entries.Count(e => e.Outcome == Outcome.Approximated);
            int skipped = entries.Where(e => e.Outcome == Outcome.Skipped).Sum(e => e.Count);
            int uTurns = entries.Where(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("U-turn")).Sum(e => e.Count);
            Console.WriteLine("  " + place.Name + " turn restrictions: " + relations.Count + " in the download; " + built + " built, " + approximated + " approximated, "
                + skipped + " skipped (" + uTurns + " U-turn); " + plan.TurnBans.Count + " approaches with bans");
            foreach (PlannedTurnBan ban in plan.TurnBans.Take(3)) Console.WriteLine("    " + ban.Bans + " at " + ban.Position + ": " + string.Join("; ", ban.Features));
            foreach (ReportEntry e in entries.Where(e => e.Outcome == Outcome.Skipped)) Console.WriteLine("    skipped " + e.Count + ": " + e.Reason);
            Check(relations.Count > 50, place.Name + " has turn restrictions in its road download: " + relations.Count);
            Check(built + approximated + skipped == relations.Count, "every turn restriction ends with one outcome (" + built + " + " + approximated + " + " + skipped + " of " + relations.Count + ")");
            Check(built > 10 && plan.TurnBans.Count > 10, "some restrictions become the game's turn bans: " + built + " built, " + plan.TurnBans.Count + " approaches");
            Check(plan.TurnBans.Sum(b => b.Sources.Count) == built + approximated, "each built or approximated restriction is on one planned approach");
            Check(uTurns > 0 && entries.Where(e => e.Outcome != Outcome.Skipped).All(e => !e.Feature.StartsWith("no u turn", StringComparison.Ordinal)), "U-turn bans are skipped: CS2 has none of its own");
            return 5;
        }

        private static async Task<HashSet<long>> RestrictionRelations(TestPlace place, ISourceData recording)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            OsmTransportRequestPlan plan = new OpenStreetMapTransportProvider().Plan(context, "worldengine-roads/1");
            var result = new HashSet<long>();
            foreach (OsmTransportRequestSlice slice in plan.Slices)
            {
                SourceResponse response = await recording.FetchAsync(slice.Request, CancellationToken.None);
                if (!response.Succeeded) throw new Exception(place.Name + " road recording is missing");
                using (Stream stream = response.OpenRead())
                using (XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType != XmlNodeType.Element || reader.Name != "relation" || reader.IsEmptyElement) continue;
                        long id = long.Parse(reader.GetAttribute("id")!, CultureInfo.InvariantCulture);
                        int depth = reader.Depth;
                        while (reader.Read() && reader.Depth > depth)
                            if (reader.NodeType == XmlNodeType.Element && reader.Name == "tag" && reader.GetAttribute("k") == "type" && reader.GetAttribute("v") == "restriction") result.Add(id);
                    }
                }
            }
            return result;
        }

        private static async Task<int> SanFrancisco()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            int checks = Counts(place, result) + StrongestWins(result);
            checks += Junction(result, "osm:node:12587241092", JunctionControl.TrafficLights, "Market Street / Van Ness Avenue");
            checks += Junction(result, "osm:node:258758038", JunctionControl.TrafficLights, "Grove Street / Van Ness Avenue");
            checks += await KnownSignalsCarryLights(place, recorded, result);
            checks += await EveryTurnRestrictionEndsWithAnOutcome(place, recorded, result);
            return checks;
        }

        private static async Task<int> RoadsFromMapTilesCarryNoControlData()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.TrafficControl }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                ForceRoadSource = RoadSource.MapTiles,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl);
            Check(result.Plan.Roads != null && result.Plan.TrafficControl == null, "roads from map tiles plan no junction controls");
            Check(layer.Entries.Count == 1 && layer.Skipped == 1 && layer.Entries[0].Reason.Contains("map tiles"), "the report says the map tiles carry no control data: " + Text(layer));
            Check(layer.Notes.Any(n => n.Contains("0 with traffic lights")), "the junction note counts every junction as without data: " + string.Join("; ", layer.Notes));
            return 3;
        }

        private const string FourthAndUniversity = "osm:node:95719939:family:road";

        private static int Junction(ImportResult result, string source, JunctionControl control, string what)
        {
            PlannedJunctionControl? j = result.Plan.TrafficControl!.Junctions.SingleOrDefault(x => x.Sources.Contains(source));
            Check(j != null && j.Control == control, what + " (" + source + ") is planned with " + control + ": " + (j == null ? "not attached" : j.Control + " " + j.Feature));
            return 1;
        }

        private static Task<ImportResult> Plan(TestPlace place, ISourceData recorded) =>
            ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.TrafficControl }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue()
            }, recorded, null, CancellationToken.None);

        // The counts by control, in the plan and in the report note, printed for the record.
        private static int Counts(TestPlace place, ImportResult result)
        {
            TrafficControlPlan plan = result.Plan.TrafficControl!;
            LayerReport all = result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl);
            // The junction controls' entries; the turn restrictions are counted on their own.
            var layer = new LayerReport(Layer.TrafficControl, all.Entries.Where(e => e.Feature != TurnRestrictionLayer.Feature && !e.Feature.Contains("(osm:relation:") && !CrosswalkLayer.IsCrosswalkEntry(e)), all.Notes);
            string counts = place.Name + " traffic control: " + plan.Count(JunctionControl.TrafficLights) + " lights, " + plan.Count(JunctionControl.AllWayStop) + " all-way stops, "
                + plan.Count(JunctionControl.Stop) + " stop, " + plan.Count(JunctionControl.GiveWay) + " give-way, " + plan.JunctionsWithoutData + " no data; report "
                + layer.Built + " built, " + layer.Approximated + " approximated, " + layer.Skipped + " skipped";
            Console.WriteLine("  " + counts);
            Check(plan.Count(JunctionControl.TrafficLights) > 50, place.Name + " has more than 50 signalled junctions: " + counts);
            Check(plan.JunctionsWithoutData > plan.Junctions.Count, place.Name + " has more junctions without data than with: " + counts);
            Check(layer.Notes.Any(n => n.Contains(plan.Count(JunctionControl.TrafficLights) + " with traffic lights")), "the report note counts the lights: " + string.Join("; ", layer.Notes));
            Check(layer.Built == plan.Count(JunctionControl.TrafficLights) + plan.Count(JunctionControl.AllWayStop)
                && layer.Approximated == plan.Count(JunctionControl.Stop) + plan.Count(JunctionControl.GiveWay), "each controlled junction is one report entry");
            int sources = result.Plan.Roads!.ControlSources.Count;
            int attached = plan.Junctions.Sum(j => j.Sources.Count);
            Check(attached + layer.Skipped == sources, "every mapped signal or sign is attached to a junction or skipped with a reason (" + attached + " + " + layer.Skipped + " of " + sources + ")");
            return 5;
        }

        // Several sources on one junction: the strongest wins.
        private static int StrongestWins(ImportResult result)
        {
            Dictionary<string, TrafficControlSource> sources = result.Plan.Roads!.ControlSources.ToDictionary(s => s.SourceId, StringComparer.Ordinal);
            int merged = 0;
            foreach (PlannedJunctionControl j in result.Plan.TrafficControl!.Junctions)
            {
                TrafficControlKind[] kinds = j.Sources.Select(s => sources[s].Kind).ToArray();
                if (kinds.Contains(TrafficControlKind.TrafficSignals)) Check(j.Control == JunctionControl.TrafficLights, j.Feature + " has a signal, so it gets lights: " + j.Control);
                else if (kinds.Contains(TrafficControlKind.AllWayStop)) Check(j.Control == JunctionControl.AllWayStop, j.Feature + " is an all-way stop: " + j.Control);
                if (kinds.Distinct().Count() > 1) merged++;
            }
            Check(result.Plan.TrafficControl.Junctions.Any(j => j.Sources.Count > 1), "some junctions take several mapped nodes (" + merged + " of mixed kinds)");
            return 2;
        }

        // Independent truth: highway=traffic_signals nodes read straight from the recorded XML that sit
        // on a node shared by two or more main roads well inside the map. Their junction carries lights.
        private static async Task<int> KnownSignalsCarryLights(TestPlace place, ISourceData recorded, ImportResult result)
        {
            List<(long Id, RoadPoint At)> signals = await SignalledMainJunctions(place, recorded);
            Dictionary<string, PlannedJunctionControl> bySource = result.Plan.TrafficControl!.Junctions
                .SelectMany(j => j.Sources.Select(s => (s, j))).ToDictionary(p => p.s, p => p.j, StringComparer.Ordinal);
            int lit = signals.Count(s => bySource.TryGetValue("osm:node:" + s.Id.ToString(CultureInfo.InvariantCulture), out PlannedJunctionControl? j) && j.Control == JunctionControl.TrafficLights);
            Console.WriteLine("  " + place.Name + ": " + lit + " of " + signals.Count + " signals on main-road junction nodes carry lights");
            Check(signals.Count > 30 && lit >= 0.95 * signals.Count, place.Name + ": signals mapped on main-road junctions carry lights (" + lit + " of " + signals.Count + ")");
            return 1;
        }

        private static async Task<List<(long, RoadPoint)>> SignalledMainJunctions(TestPlace place, ISourceData recording)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            OsmTransportRequestPlan plan = new OpenStreetMapTransportProvider().Plan(context, "worldengine-roads/1");
            var signals = new Dictionary<long, Wgs84Coordinate>();
            var uses = new Dictionary<long, int>();
            var main = new HashSet<string>(StringComparer.Ordinal) { "motorway", "trunk", "primary", "secondary", "tertiary" };
            foreach (OsmTransportRequestSlice slice in plan.Slices)
            {
                SourceResponse response = await recording.FetchAsync(slice.Request, CancellationToken.None);
                if (!response.Succeeded) throw new Exception(place.Name + " road recording is missing");
                using (Stream stream = response.OpenRead())
                using (XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType != XmlNodeType.Element || (reader.Name != "node" && reader.Name != "way")) continue;
                        bool node = reader.Name == "node";
                        long id = long.Parse(reader.GetAttribute("id")!, CultureInfo.InvariantCulture);
                        Wgs84Coordinate at = node ? new Wgs84Coordinate(double.Parse(reader.GetAttribute("lat")!, CultureInfo.InvariantCulture), double.Parse(reader.GetAttribute("lon")!, CultureInfo.InvariantCulture)) : default;
                        var refs = new List<long>();
                        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (!reader.IsEmptyElement)
                        {
                            int depth = reader.Depth;
                            while (reader.Read() && reader.Depth > depth)
                            {
                                if (reader.NodeType != XmlNodeType.Element) continue;
                                if (reader.Name == "nd") refs.Add(long.Parse(reader.GetAttribute("ref")!, CultureInfo.InvariantCulture));
                                else if (reader.Name == "tag") tags[reader.GetAttribute("k")!] = reader.GetAttribute("v")!;
                            }
                        }
                        if (node && tags.TryGetValue("highway", out string? h) && h == "traffic_signals" && !tags.ContainsKey("traffic_signals")) signals[id] = at;
                        if (!node && tags.TryGetValue("highway", out string? w) && main.Contains(w))
                            foreach (long r in refs.Distinct()) uses[r] = uses.TryGetValue(r, out int n) ? n + 1 : 1;
                    }
                }
            }
            double inside = place.MapSizeMetres / 2 - 200;
            var result = new List<(long, RoadPoint)>();
            foreach (KeyValuePair<long, Wgs84Coordinate> s in signals.OrderBy(s => s.Key))
            {
                if (!uses.TryGetValue(s.Key, out int n) || n < 2) continue;
                Cs2HorizontalCoordinate p = context.RealToCS2(s.Value);
                if (Math.Abs(p.X) < inside && Math.Abs(p.Z) < inside) result.Add((s.Key, new RoadPoint(p.X, p.Z)));
            }
            return result;
        }

        private static int Skipped(IEnumerable<ReportEntry> report, string feature, string reason) =>
            report.Where(r => r.Outcome == Outcome.Skipped && r.Feature == feature && r.Reason.Contains(reason)).Sum(r => r.Count);

        private static bool Same(TrafficControlPlan a, TrafficControlPlan b) =>
            a.JunctionsWithoutData == b.JunctionsWithoutData && a.Junctions.Count == b.Junctions.Count
            && a.Junctions.Zip(b.Junctions, (x, y) => x.Endpoint == y.Endpoint && x.Control == y.Control && x.Feature == y.Feature
                && x.Position.X == y.Position.X && x.Position.Z == y.Position.Z && x.Sources.SequenceEqual(y.Sources)).All(v => v);

        private static string Text(ReportEntry e) => e.Outcome + "|" + e.Feature + "|" + e.Reason + "|" + e.Count;

        private static string Text(LayerReport layer) => string.Join("; ", layer.Entries.Select(Text));

        private static string Text(ImportResult result) => Text(result.Report.Layers.Single(l => l.Layer == Layer.TrafficControl));

        private static string Reasons(ImportResult result) => string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries.Where(e => e.Outcome == Outcome.Skipped).Select(e => l.Layer + " " + e.Feature + ": " + e.Reason)));

        private static RoadSubmission Piece(string way, string name, string from, double x1, double z1, string to, double x2, double z2) =>
            new RoadSubmission("road osm:way:" + way + " " + name, "osm:way:" + way, way + from + to, "prefab", from, to,
                new RoadPoint(x1, z1), new RoadPoint(x1 + (x2 - x1) / 3, z1 + (z2 - z1) / 3), new RoadPoint(x1 + 2 * (x2 - x1) / 3, z1 + 2 * (z2 - z1) / 3), new RoadPoint(x2, z2), name);

        private static TrafficControlSource Source(long id, TrafficControlKind kind, double x, double z, params string[] ways) =>
            new TrafficControlSource("osm:node:" + id.ToString(CultureInfo.InvariantCulture), kind, new RoadPoint(x, z), ways.Select(w => "osm:way:" + w));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class NoSourceData : ISourceData
        {
            public Task<SourceResponse> FetchAsync(WorldEngine.Core.Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(SourceResponse.Failed(null, "network unreachable"));
        }
    }
}
