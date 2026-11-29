using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class PreviewShapeRepairTests
    {
        public static int Run()
        {
            int checks = 0;
            var road = Piece("ground", 30, 8, 60, -6);
            var pull = PreviewShapeRepair.PullTangent(road, true)!;
            Check(pull.StartEndpoint == road.StartEndpoint && pull.EndEndpoint == road.EndEndpoint
                && pull.Start.Equals(road.Start) && pull.End.Equals(road.End) && pull.Control2.Equals(road.Control2),
                "pulling the tangent keeps both junctions and the other handle");
            Check(pull.Control1.Z > 0 && pull.Control1.Z < 8 && Distance(pull.Control1, road.Control1) <= 5,
                "the first repair only pulls partway within five metres");
            var straight = PreviewShapeRepair.StraightenEnd(road, false)!;
            Check(straight.Control2.Z == 0 && straight.Control1.Equals(road.Control1) && Distance(straight.Control2, road.Control2) <= 10,
                "straightening aligns only the selected end with the chord");
            var straightRoad = Piece("acute", 30, 0, 60, 0);
            var turn = PreviewShapeRepair.PullTangent(straightRoad, true, new RoadPoint(1, 0.1))!;
            Check(turn.Control1.Z < 0 && Distance(turn.Control1, straightRoad.Control1) <= 5,
                "a straight approach still pulls its tangent away from an acute preview arm");
            var hardBend = Piece("bend", 30, 35, 60, 0);
            Check(PreviewShapeRepair.StraightenEnd(hardBend, true) == null
                && Distance(PreviewShapeRepair.PullTangent(hardBend, true)!.Control1, hardBend.Control1) <= 5.000001,
                "a bend cannot move a handle beyond the cap");

            var deck = Piece("bridge", 30, 8, 60, -6);
            deck.Level = 1;
            deck.StartHeightMetres = 10;
            deck.EndHeightMetres = 14;
            deck.StartElevationMetres = 4;
            deck.EndElevationMetres = 6;
            deck.TramTracks = RoadTramTracks.Backward;
            var split = PreviewShapeRepair.Resplit(deck, 34, 10, 0.5, "joint")!.Value;
            var a = split.First;
            var b = split.Last;
            Check(a.StartEndpoint == deck.StartEndpoint && b.EndEndpoint == deck.EndEndpoint
                && a.EndEndpoint == "joint" && b.StartEndpoint == "joint" && a.End.Equals(b.Start),
                "the two courses share the new joint exactly and keep both outer junctions");
            Check(a.Level == deck.Level && b.Level == deck.Level && a.EndHeightMetres == b.StartHeightMetres
                && a.EndHeightMetres == deck.HeightAt(split.Parameter) && a.StartElevationMetres == 4 && b.EndElevationMetres == 6,
                "re-splitting preserves the bridge level and absolute grade");
            Check(new[] { a, b }.All(p => p.Planned == deck && p.SourceId == deck.SourceId && p.PrefabId == deck.PrefabId
                && p.TramTracks == deck.TramTracks && p.MinimumLengthMetres == deck.MinimumLengthMetres),
                "re-splitting preserves source identity, type, tram direction and minimum length");
            Check(Math.Abs(split.Parameter - 0.5) > 0.01 && RoadsFinish.Length(deck, 0.5, split.Parameter) <= 10.001
                && ShapeModel.LengthOf(a) > 34 && ShapeModel.LengthOf(b) > 10,
                "the alternate cut reserves both actual corner lengths and moves at most ten metres");
            Check(Distance(RoadsFinish.PointAt(a, 0.5), RoadsFinish.PointAt(deck, split.Parameter / 2)) < 1e-8
                && Distance(RoadsFinish.PointAt(b, 0.5), RoadsFinish.PointAt(deck, (split.Parameter + 1) / 2)) < 1e-8,
                "a different split follows the same centreline");
            Check(PreviewShapeRepair.Resplit(deck, 55, 40, null, "joint") == null
                && PreviewShapeRepair.Resplit(deck, 34, 10, 0.1, "joint") == null
                && !PreviewShapeRepair.FitsTrim(24, 8, 13, 11) && !PreviewShapeRepair.FitsTrim(7, 8, 1, 1),
                "no cut is offered without room for the trims and existing minimum length");

            var wide = new RoadType("wide", 22, 2, 2, false, false, true, false, null, null, null, null, 0);
            var sameLanes = new RoadType("same lanes", 16, 2, 2, false, false, true, false, null, null, null, null, 0);
            var laneDrop = new RoadType("lane drop", 18, 1, 1, false, false, true, false, null, null, null, null, 0);
            var highway = new RoadType("highway", 22, 2, 0, true, true, true, false, null, null, null, null, 0);
            var carriageway = Piece("highway", 30, 0, 60, 0);
            carriageway.PrefabId = highway.PrefabId;
            var shared = Piece("same block", 30, 0, 60, 0);
            var plan = new RoadsPlan(new[] { road, deck, carriageway, shared, Piece("same block", 30, 0, 60, 0) });
            var catalogue = new RoadCatalogue("fixture", new[] { wide, sameLanes, laneDrop, highway });
            plan.AlternativePlanner = new RoadAlternativePlanner(plan, catalogue, _ => new[] { laneDrop, sameLanes }, _ => false, null, 10000);
            Check(plan.NarrowForShape(road)?.PrefabId == sameLanes.PrefabId && road.PrefabId == wide.PrefabId,
                "the narrow repair favours retaining the lane count and leaves the original available");
            Check(plan.NarrowForShape(shared) == null && plan.NarrowForShape(a) == null
                && plan.NarrowForShape(deck) == null && plan.NarrowForShape(carriageway) == null,
                "the type stays fixed on a multi-course block, retry part, bridge and carriageway");

            var report = new ImportReport(new[] { new LayerReport(Layer.Roads,
                new[] { new ReportEntry(Outcome.Built, road.Feature, ""), new ReportEntry(Outcome.Built, deck.Feature, "") }) });
            var entries = report.WithRoadsRefused(plan, Array.Empty<RoadRefusal>(),
                new[] { new RoadForcing(deck, RoadsReport.ForcedShapeReason, 3) },
                alternatives: new[] { new RoadAlternative(road, pull, "pulls its end tangent after 1 shape repair try") }).Layers.Single().Entries;
            Check(entries[0].Outcome == Outcome.Approximated && entries[0].Reason.Contains("pulls its end tangent"),
                "the report names the applied repair as an approximation");
            Check(entries[1].Outcome == Outcome.Forced && entries[1].Reason.Contains(RoadsReport.ForcedShapeReason)
                && entries[1].Reason.Contains("after 3 tries"), "the report keeps the shape reason and records the attempts before forcing");
            CheckShallowRamp(Check);
            CheckShortSlip(Check);
            Console.WriteLine("Live shape repair geometry and report tests: PASS (" + checks + " checks)");
            return checks;

            void Check(bool condition, string message)
            {
                if (!condition) throw new Exception("Check failed: " + message);
                checks++;
            }
        }

        private static void CheckShortSlip(Action<bool, string> check)
        {
            // Run 7 way 1163863534 is a 46.53 m secondary street with 22.64 degree
            // meeting at the ramp 32005374. Its disturbed-edge mark was only 0.64 m away.
            var street = Captured("1163863534", "merge", "next", 10,
                3564.80615, -1102.636, 3564.325, -1117.92126, 3564.35034, -1133.49609, 3564.48584, -1149.164);
            var ramp = Captured("32005374", "merge", "ramp", 8,
                3564.80615, -1102.636, 3564.10864, -1104.17029, 3559.60669, -1116.48181, 3555.83423, -1120.45288);
            double Width(RoadSubmission s) => s.SourceId == street.SourceId ? 10d : 8d;
            int Rank(RoadSubmission s) => s.SourceId == street.SourceId ? 3 : 1;
            var repair = PreviewShapeRepair.TurnShallowJoin(street, true, new[] { ramp }, Width, Rank, new[] { street.Start, street.End });
            check(repair != null && DivergeStems.OutlineOverlapMetres(ramp, repair.Course, 8, 10)
                <= DivergeStems.OutlineOverlapMetres(ramp, street, 8, 10) - 2, "way 1163863534 gets a turn even though its angle exceeds 15 degrees");
            var plan = new RoadsPlan(new[] { street, ramp });
            var report = new ImportReport(new[] { new LayerReport(Layer.Roads, new[] { new ReportEntry(Outcome.Built, street.Feature, "") }) });
            ReportEntry entry = report.WithRoadsRefused(plan, Array.Empty<RoadRefusal>(), alternatives: new[] { repair! })
                .Layers.Single().Entries.Single();
            check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("32005374")
                && entry.Reason.Contains("m to make room at the junction"), "the accepted turn is an approximation of its named source way");
            RoadPoint Bound(RoadPoint p) => new RoadPoint(p.X - 10, p.Z);
            check(PreviewShapeRepair.TurnShallowJoin(street, true, new[] { ramp }, Width, Rank,
                new[] { Bound(street.Start), Bound(street.End) }) == null, "a turn outside the actual mapped way's ten metre corridor is refused");
        }

        private static void CheckShallowRamp(Action<bool, string> check)
        {
            // Run 7 forced the 177.68 m ramp of way 31983651 at 5.43 degrees, with a
            // disturbed-edge InvalidShape/OverlapExisting mark 1.83 m off the course.
            var ramp = Captured("31983651", "h1", "ramp-end", 8,
                -2479.00415, 3513.959, -2536.218, 3526.29175, -2596.57275, 3534.0564, -2652.33, 3552.495);
            var motorway = Captured("172549501", "h1", "h1-east", 12,
                -2479.00415, 3513.959, -2516.409, 3518.37256, -2553.42627, 3522.752, -2591.84, 3527.08936);
            double Width(RoadSubmission part) => part.PrefabId == "wide" ? 12d : 8d;
            int Rank(RoadSubmission part) => part.SourceId == ramp.SourceId ? 1 : 0;
            RoadPoint[] mapped = { ramp.Start, ramp.End };
            RoadAlternative? repair = PreviewShapeRepair.TurnShallowJoin(ramp, true, new[] { motorway }, Width, Rank, mapped);
            check(repair != null, "run 7 ramp way 31983651 gets a usable wider turn around the Queen Liliʻuokalani Freeway arm");
            RoadSubmission adjusted = repair!.Course;
            check(adjusted.Start.Equals(ramp.Start) && adjusted.End.Equals(ramp.End) && adjusted.StartEndpoint == ramp.StartEndpoint
                && adjusted.EndEndpoint == ramp.EndEndpoint && adjusted.PrefabId == ramp.PrefabId && adjusted.Control2.Equals(ramp.Control2),
                "the wider turn keeps the nodes, far tangent, and divided highway type");
            check(DivergeStems.OutlineOverlapMetres(motorway, adjusted, 12, 8)
                < DivergeStems.OutlineOverlapMetres(motorway, ramp, 12, 8) - 6,
                "the ramp clears more than six metres of outline overlap with the higher-ranked course");
            check(Enumerable.Range(0, 101).All(i => ErrorBlame.DistanceToPiece(ramp, RoadsFinish.PointAt(adjusted, i / 100d).X,
                RoadsFinish.PointAt(adjusted, i / 100d).Z) <= 10), "the wider turn stays within the ten metre cap");
            check(PreviewShapeRepair.TurnShallowJoin(motorway, true, new[] { ramp }, Width, Rank, new[] { motorway.Start, motorway.End }) == null,
                "the higher-ranked freeway does not yield to the ramp");
            check(repair.Change.Contains("m") && repair.Change.Contains("degrees") && repair.Change.Contains("172549501"),
                "the report names the other road, the turn and the amount of movement");

            // This 8.31-degree H-1 pair from run 7 stays within its combined half-width even
            // at the far end of the ramp. A wider tangent alone cannot make enough room.
            var pinned = Captured("31983006", "base", "ramp-end", 8,
                -1694.04993, 3078.3916, -1707.8313, 3096.93872, -1720.83582, 3116.08936, -1735.39417, 3134.03345);
            var alongside = Captured("32004421", "base", "h1-east", 20,
                -1694.04993, 3078.3916, -1729.80164, 3114.23779, -1764.548, 3148.894, -1800.46936, 3182.161);
            check(PreviewShapeRepair.TurnShallowJoin(pinned, true, new[] { alongside }, part => part == pinned ? 8d : 20d,
                part => part == pinned ? 1 : 0, new[] { pinned.Start, pinned.End }) == null,
                "way 31983006 keeps its forcing fallback when its fixed far end stays alongside the mainline");
        }

        private static RoadSubmission Captured(string id, string start, string end, double width,
            double ax, double az, double bx, double bz, double cx, double cz, double dx, double dz) =>
            new RoadSubmission("road osm:way:" + id, "osm:way:" + id, "osm:way:" + id + ":part:000000",
                width > 8 ? "wide" : "narrow", start, end,
                new RoadPoint(ax, az), new RoadPoint(bx, bz), new RoadPoint(cx, cz), new RoadPoint(dx, dz))
            { MinimumLengthMetres = width };

        private static RoadSubmission Piece(string id, double bx, double bz, double cx, double cz) =>
            new RoadSubmission(id, id, id, "wide", id + ":start", id + ":end",
                new RoadPoint(0, 0), new RoadPoint(bx, bz), new RoadPoint(cx, cz), new RoadPoint(90, 0))
            { MinimumLengthMetres = 16 };

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Z - b.Z, 2));
    }
}
