using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Tests
{
    internal static class ShortDeadEndsTests
    {
        public static async Task<int> Run()
        {
            var catalogue = RoadsLayerTests.FixtureCatalogue();
            RoadType Type(string name) => catalogue.Types.Single(t => t.PrefabId == "RoadPrefab:" + name);
            RoadType alley = Type("Alley"), alleyOneWay = Type("Alley Oneway"), small = Type("Small Road");
            RoadType mediumOneWay = Type("Medium Road Oneway");
            var spine = Straight("spine", alley, "west", "junction", -32, 0);
            var dry = new WaterPlan(1, 100, new bool[1], Array.Empty<WaterBody>());
            string original = "a short dead end piece is shorter than the game's minimum";
            var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(45, 7), 100d);

            (RoadSubmission? Stub, ReportEntry Entry) Plan(RoadSubmission stub, RoadType type, RoadType[] choices,
                WaterPlan? water, double mapSize = 100d, RoadSubmission? obstacle = null, TransportDataset? mapped = null,
                bool tipAtStart = false, RoadSubmission? anchor = null)
            {
                var plan = new RoadsPlan(obstacle == null ? new[] { anchor ?? spine } : new[] { anchor ?? spine, obstacle });
                var report = new List<ReportEntry> { new ReportEntry(Outcome.Skipped, stub.Feature, original) };
                var candidate = new ShortDeadEnds.Candidate(stub, type, choices, tipAtStart, true, false, false, original);
                ShortDeadEnds.Restore(plan, new[] { candidate }, catalogue, water, null, mapSize, report, mapped, context);
                return (plan.Submissions.SingleOrDefault(s => s.PieceId == stub.PieceId), report.Single());
            }

            RoadSubmission mappedTip = Straight("stub", small, "junction", "tip", 0, 12);
            var stretch = Plan(mappedTip, small, new[] { alley }, dry);
            RoadSubmission stretched = stretch.Stub ?? throw new Exception(stretch.Entry.Reason);
            Check(stretched.PrefabId == alley.PrefabId && stretch.Entry.Outcome == Outcome.Approximated
                && stretch.Entry.Reason.Contains("lengthened by 4.3 m"), "a dry 12 m stub stretches to the narrowest prefab's minimum");
            Check(stretched.StartEndpoint == mappedTip.StartEndpoint && stretched.Start.X == mappedTip.Start.X
                && stretched.EndEndpoint == mappedTip.EndEndpoint && stretched.End.Z == mappedTip.End.Z
                && Math.Abs(stretched.End.X - 16.32) < 0.001 && Math.Abs(stretched.MinimumLengthMetres - 16.32) < 0.001,
                "stretch keeps the original junction, orientation and free-end identity");
            var turningReport = new List<ReportEntry>();
            var turningSource = new TurningPlaceSource("osm:node:123", TurningPlaceKind.Circle, mappedTip.End, new[] { mappedTip.SourceId });
            PlannedCulDeSac cul = CulDeSacsLayer.Attach(new RoadsPlan(new[] { spine, stretched }), new[] { turningSource }, catalogue, 1, 100, turningReport)
                .CulDeSacs.Single();
            Check(cul.Endpoint == "tip" && cul.Position.X == stretched.End.X, "the turning circle follows the moved free end");

            RoadSubmission oneWay = Straight("stub", mediumOneWay, "tip", "junction", 19, 0);
            var narrow = Plan(oneWay, mediumOneWay, new[] { alley, alleyOneWay }, null, tipAtStart: true);
            Check(narrow.Stub?.PrefabId == alleyOneWay.PrefabId && narrow.Stub.Start.X == oneWay.Start.X
                && narrow.Stub.End.X == oneWay.End.X && narrow.Entry.Outcome == Outcome.Approximated
                && narrow.Entry.Reason.Contains("at its mapped length"), "narrowing keeps the direction rule and mapped length, and precedes stretching");

            var oneWayShort = Straight("stub", mediumOneWay, "tip", "junction", 12, 0);
            var stretchReversed = Plan(oneWayShort, mediumOneWay, new[] { alley, alleyOneWay }, dry, tipAtStart: true);
            Check(stretchReversed.Stub?.PrefabId == alleyOneWay.PrefabId && stretchReversed.Stub.End.X == 0
                && stretchReversed.Stub.Start.X > 16.31 && stretchReversed.Stub.EndEndpoint == "junction",
                "an incoming one-way stub extends at its start only");

            var tooShort = Plan(Straight("stub", small, "junction", "tip", 0, 8), small, new[] { alley }, dry);
            var outside = Plan(mappedTip, small, new[] { alley }, dry, mapSize: 52);
            var unknown = Plan(mappedTip, small, new[] { alley }, null);
            var sea = new bool[100 * 100];
            sea[50 * 100 + 66] = true;
            var wet = Plan(mappedTip, small, new[] { alley }, new WaterPlan(100, 100, sea, Array.Empty<WaterBody>()));
            var crossing = Straight("other", alley, "north", "south", 0, 0, x: 21);
            var overlap = Plan(mappedTip, small, new[] { alley }, dry, obstacle: crossing);
            CheckSkipped(tooShort, "more than 8.0 m");
            CheckSkipped(outside, "leave the playable map");
            CheckSkipped(unknown, "dry ground could not be verified");
            CheckSkipped(wet, "cross planned water");
            CheckSkipped(overlap, "overlap or leave too little clearance");
            var shortAnchor = Straight("spine", alley, "west", "junction", -12, 0);
            CheckSkipped(Plan(mappedTip, small, new[] { alley }, dry, anchor: shortAnchor), "road at its junction would become too short");

            foreach ((string key, string value) in new[] { ("highway", "footway"), ("railway", "rail") })
            {
                var nodes = new[] { new TransportNode(1, context.CS2ToReal(new Cs2HorizontalCoordinate(21, -25))),
                    new TransportNode(2, context.CS2ToReal(new Cs2HorizontalCoordinate(21, 25))) };
                var way = new TransportWay(1, new long[] { 1, 2 }, new[] { new TransportTag(key, value) });
                var dispositions = nodes.Select(n => new TransportSourceDisposition(TransportSourceElementType.Node,
                    n.OsmNodeId, TransportSourceDispositionKind.Represented, "test node"))
                    .Append(new TransportSourceDisposition(TransportSourceElementType.Way, 1, TransportSourceDispositionKind.Represented, "test way"));
                var dataset = new TransportDataset(nodes, new[] { way }, Array.Empty<TransportRelation>(), dispositions);
                CheckSkipped(Plan(mappedTip, small, new[] { alley }, dry, mapped: dataset), "overlap or leave too little clearance");
            }

            var alongside = FoldRepairTests.S("stub", "stub", small.PrefabId, "junction", "tip", 0, 0, 12, 4);
            var otherArm = Straight("east", small, "junction", "east", 0, 32);
            var fold = Plan(alongside, small, new[] { alley }, dry, obstacle: otherArm,
                anchor: Straight("spine", small, "west", "junction", -32, 0));
            CheckSkipped(fold, "increase predicted folds");

            var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -120, 0).Node(2, 0, 0).Node(3, 120, 0)
                .Node(4, 0, 21, ("highway", "turning_circle")).Way(10, "secondary", 1, 2, 3)
                .Way(20, new[] { ("highway", "primary"), ("lanes", "4") }, 2, 4);
            ImportResult imported = await osm.PlanAllAsync(catalogue, Layer.CulDeSacs);
            RoadSubmission planned = imported.Plan.Roads!.Submissions.Single(s => s.SourceId == "osm:way:20");
            ReportEntry entry = imported.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == planned.Feature);
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("at its mapped length")
                && imported.Plan.CulDeSacs!.CulDeSacs.Single().Endpoint == planned.EndEndpoint,
                "Import restores a narrowed stub and plans its mapped turning circle");

            Console.WriteLine("Short dead ends tests: PASS");
            return 15;

            void CheckSkipped((RoadSubmission? Stub, ReportEntry Entry) result, string why)
            {
                Check(result.Stub == null && result.Entry.Outcome == Outcome.Skipped
                    && result.Entry.Reason.StartsWith(original, StringComparison.Ordinal) && result.Entry.Reason.Contains(why),
                    "the original skip includes " + why + ": " + result.Entry.Reason);
            }
        }

        private static RoadSubmission Straight(string id, RoadType type, string start, string end, double from, double to, double? x = null)
        {
            RoadPoint P(double t) => x.HasValue ? new RoadPoint(x.Value, -25d + 50d * t) : new RoadPoint(from + (to - from) * t, 0);
            return new RoadSubmission(id, id, id, type.PrefabId, start, end, P(0), P(1d / 3), P(2d / 3), P(1));
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
    }
}
