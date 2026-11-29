using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal static class BuiltRoadComparisonTests
    {
        public static int Run()
        {
            const string header = "entity_index\tentity_version\tprefab\tprefab_id\tplanned_piece\tcurve_a\tcurve_b\tcurve_c\tcurve_d\tlength_m"
                + "\tstart_node\tstart_position\tstart_degree\tend_node\tend_position\tend_degree\televation"
                + "\tedge_start_left\tedge_start_right\tedge_start_lengths\tedge_end_left\tedge_end_right\tedge_end_lengths";
            const string left = "1,2,1;0.7,2,1;0.3,2,1;0,2,1";
            const string right = "0,2,-1;1,2,-1;2,2,-1;3,2,-1";
            string tsv = header + "\n" + string.Join('\t', "10", "2", "Test", "RoadPrefab:Test", "", "15,2,0", "10,3,1", "5,2,0", "0.5,2,0", "15.2",
                "3:1", "15,2,0", "3", "1:2", "0.5,2,0", "1", "0,1.5", left, right, "1,3", left, right, "1,3") + "\n"
                + string.Join('\t', "11", "1", "Test", "RoadPrefab:Test", "", "15,2,0", "20,2,0", "25,2,0", "30,2,0", "15",
                    "3:1", "15,2,0", "3", "2:1", "30,2,0", "2", "", "", "", "", "", "", "") + "\n"
                + string.Join('\t', "12", "1", "Test", "RoadPrefab:Test", "p2", "60,2,0", "50,2,0", "40,2,0", "30,2,0", "30",
                    "4:1", "60,2,0", "1", "2:1", "30,2,0", "2", "", "", "", "", "", "", "") + "\n";
            using var reader = new StringReader(tsv);
            var edges = BuiltRoadsTsv.Read(reader);
            int checks = 0;
            Check(edges.Count == 3 && edges[0].Id == "10:2" && edges[0].B.Y == 3 && edges[0].Length == 15.2, "reads entity, curve and length");
            Check(edges[0].Start.Id == "3:1" && edges[0].Start.Degree == 3 && edges[0].End.Position?.X == 0.5 && edges[0].Elevation == (0, 1.5), "reads nodes and elevation");
            Check(edges[0].StartOutline?.Left.A.Z == 1 && edges[0].EndOutline?.RightLength == 3 && edges[1].StartOutline == null, "reads outline curves, lengths and empty values");
            using var malformed = new StringReader(header + "\n10\t2");
            bool diagnosed = false;
            try { BuiltRoadsTsv.Read(malformed); }
            catch (InvalidDataException ex) { diagnosed = ex.Message.Contains("line 2", StringComparison.Ordinal); }
            Check(diagnosed, "malformed rows identify the input line");

            var p1 = Piece("p1", "1", "a", "b", 0, 30);
            var p2 = Piece("p2", "2", "b", "c", 30, 60);
            var plan = new[] { p1, p2 };
            var matcher = new BuiltRoadMatching(plan);
            var first = matcher.Find(edges[0]);
            Check(first?.Piece == p1 && first.Kind == BuiltRoadMatching.Kind.ExtraSplit && first.StartEndpoint == null && first.EndEndpoint == "a", "matches reversed split to original piece");
            Check(matcher.Find(edges[1])?.Piece == p1, "matches both halves to the same piece");
            var whole = matcher.Find(edges[2]);
            Check(whole?.Piece == p2 && whole.Kind == BuiltRoadMatching.Kind.Whole && whole.StartEndpoint == "c" && whole.EndEndpoint == "b", "matches reversed whole edge and its endpoints");
            Check(matcher.Find(edges[2] with { D = new BuiltRoadsTsv.Point(30, 2, 4) }) == null, "rejects endpoints outside the tolerance even with a piece ID");
            var duplicate = Piece("parallel", "3", "e", "f", 30, 60);
            var ambiguous = new BuiltRoadMatching(new[] { p2, duplicate });
            Check(ambiguous.Find(edges[2] with { PlannedPiece = "" }) == null && ambiguous.Find(edges[2])?.Piece == p2, "a hint can resolve a geometric tie");

            using var report = new StringWriter(CultureInfo.InvariantCulture);
            BuiltRoadComparison.Write(report, edges, plan, s => GameShape.Net.Road(s.PrefabId, 8, false),
                new HashSet<string> { "1", "missing" }, new HashSet<string> { "1" });
            string result = report.ToString();
            Check(result.Contains("3 edges, 3 matched, 1/2 game-flagged ways matched", StringComparison.Ordinal), "summarizes matching coverage");
            Check(result.Contains("1/4 nodes with recorded degree have a different degree", StringComparison.Ordinal), "reports a missing arm without replacing the exported degree");
            Check(result.Contains("2 extra-split edges on 1 planned pieces", StringComparison.Ordinal) && result.Contains("2->3 (2 ends)", StringComparison.Ordinal), "groups splits and changes in degree");
            Check(result.Contains("endpoint moves 0.00/0.50", StringComparison.Ordinal) && result.Contains("1 endpoint moves", StringComparison.Ordinal), "measures snapped endpoints");
            Check(result.Contains("1/1 edges fold, on 1 matched game-flagged ways", StringComparison.Ordinal), "checks the actual edge outlines");
            Check(result.Contains("Recall on the same 1 matched flagged ways: planned 100.0", StringComparison.Ordinal) && result.Contains(", built ", StringComparison.Ordinal), "compares recall using the same matched ways");
            var catalogue = RoadsLayerTests.FixtureCatalogue();
            var main = Straight("main", "a", "b", new RoadPoint(-30, 0), new RoadPoint(30, 0));
            var feeder = Straight("feeder", "b", "c", new RoadPoint(30, 0), new RoadPoint(55, 0));
            var stub = Straight("stub", "d", "e", new RoadPoint(0, 4), new RoadPoint(0, 30));
            var sameBatch = CourseConnections.Predict(new[] { main, stub }, catalogue, null, allowOverlapConnections: true);
            Check(sameBatch.Pieces.Count == 2 && sameBatch.SameBatchContacts > 0,
                "same-batch footprint overlap cannot create a junction");
            var lateStub = Straight("late", "b", "d", new RoadPoint(30, 0), new RoadPoint(0, 4));
            var legacy = CourseConnections.Predict(new[] { main, feeder, lateStub }, catalogue, null, allowOverlapConnections: true);
            // The shared trunk end remains explicit. Use a full first batch to test a later unrelated end.
            var earlier = Enumerable.Range(0, SubmissionBatches.Size(cullPatchActive: true) - 1)
                .Select(i => Straight("filler" + i, "from" + i, "to" + i, new RoadPoint(i * 30, 100), new RoadPoint(i * 30 + 16, 100)));
            var earlyMainLateStub = new[] { main }.Concat(earlier).Append(stub).ToArray();
            var before = CourseConnections.Predict(earlyMainLateStub, catalogue, null, allowOverlapConnections: true);
            var after = CourseConnections.Predict(earlyMainLateStub, catalogue, null, allowOverlapConnections: false);
            Check(before.MovedEnds == 1 && before.ExtraCuts == 1 && before.Pieces.Count == earlyMainLateStub.Length + 1,
                "an end within the width of a built edge can join and split its interior");
            Check(after.MovedEnds == 0 && after.ExtraCuts == 0 && after.Pieces.Count == earlyMainLateStub.Length,
                "opting out of overlap joins leaves the two mapped roads separate");
            Check(legacy.Pieces.Count(p => p.StartEndpoint == "b" || p.EndEndpoint == "b") == 3, "pieces meeting at a planned endpoint still join");
            var deck = Straight("deck", "f", "g", new RoadPoint(0, -60), new RoadPoint(0, 60));
            deck.Level = 1;
            deck.StartHeightMetres = deck.EndHeightMetres = 9;
            var graded = CourseConnections.Predict(new[] { main, deck }, catalogue, null, allowOverlapConnections: true);
            Check(graded.ExtraCuts == 0 && graded.CourseCuts == 1 && graded.Pieces.Count == 3,
                "a clear grade-separated crossing stays separate and a long elevated course still splits");
            var atBank = CourseConnections.Predict(new[] { deck }, catalogue, (_, z) => z < 0 ? 0 : 6, allowOverlapConnections: false);
            Check(atBank.TerrainCuts.Count == 1 && Math.Abs(atBank.TerrainCuts[0].At.Z) < 1 &&
                atBank.Pieces.Count == 2 && atBank.ExtraCuts == 0, "a sustained change on both sides cuts the course without joining another road");
            Console.WriteLine($"Built-road comparison tests: PASS ({checks} checks)");
            return checks;

            void Check(bool condition, string description)
            {
                if (!condition) throw new InvalidOperationException("Built-road comparison: " + description);
                checks++;
            }
        }

        private static RoadSubmission Piece(string id, string way, string start, string end, double from, double to) =>
            new("road " + way, way, id, "RoadPrefab:Test", start, end, new RoadPoint(from, 0), new RoadPoint((2 * from + to) / 3, 0),
                new RoadPoint((from + 2 * to) / 3, 0), new RoadPoint(to, 0));

        private static RoadSubmission Straight(string id, string start, string end, RoadPoint a, RoadPoint d)
        {
            RoadPoint At(double t) => new(a.X + (d.X - a.X) * t, a.Z + (d.Z - a.Z) * t);
            return new RoadSubmission(id, id, id, "RoadPrefab:Test", start, end, a, At(1d / 3), At(2d / 3), d);
        }
    }
}
