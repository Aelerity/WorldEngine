using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #84: the game refused 217 SF path pieces "in water" (2141335f, Everything). Of the
    /// ground path pieces whose plan ground is under 1 m above sea level and lie within half width + 6 m
    /// of the planned sea, 84% were refused (90 of 107); away from the sea, or higher, 0-8%. Those
    /// stretches are left out in the plan, and a path left without its continuation is trimmed back to
    /// the last junction instead of being left dangling.
    /// </summary>
    internal static class PathShoreTests
    {
        public static int Run()
        {
            int checks = 0;
            checks += AShorePathUnderAMetreIsLeftOut();
            checks += APathLeftWithoutItsContinuationIsTrimmedToTheJunction();
            Console.WriteLine("Path shore tests: PASS (" + checks + " checks)");
            return checks;
        }

        // A 400 m map in 10 m cells; the sea is everything north of z = 10.
        private static WaterPlan Sea()
        {
            var sea = new bool[40 * 40];
            for (int row = 0; row < 19; row++) for (int col = 0; col < 40; col++) sea[row * 40 + col] = true;
            return new WaterPlan(40, 400d, sea, Array.Empty<WaterBody>());
        }

        private static RoadsPlan Finish(IEnumerable<RoadSubmission> pieces, Func<double, double, double> ground, List<ReportEntry> report) =>
            PathsFinish.Run(new RoadsPlan(pieces), new RoadCatalogue("1.6.4f1", Array.Empty<RoadType>()), Sea(), report, ground, 400d, s => (4.32, 3d));

        private static int AShorePathUnderAMetreIsLeftOut()
        {
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "path shore", ""), new ReportEntry(Outcome.Built, "path inland", ""), new ReportEntry(Outcome.Built, "path high", "") };
            var shore = Piece("path shore", "a", "b", -50, 3, 50, 3);
            var inland = Piece("path inland", "c", "d", -50, -40, 50, -40);
            RoadsPlan low = Finish(new[] { shore, inland }, (x, z) => 0.8, report);
            Check(low.Submissions.Count == 1 && low.Submissions[0].Feature == "path inland", "the shore path at 0.8 m is left out, the one 43 m inland stays: " + string.Join(", ", low.Submissions.Select(s => s.Feature)));
            Check(report[0].Outcome == Outcome.Skipped && report[0].Reason.Contains("water's edge"), "and the report says why: " + report[0].Reason);
            var high = Piece("path high", "e", "f", -50, 3, 50, 3);
            Check(Finish(new[] { high }, (x, z) => 2.5, report).Submissions.Count == 1, "at 2.5 m above the sea it stays");
            return 3;
        }

        private static int APathLeftWithoutItsContinuationIsTrimmedToTheJunction()
        {
            // Junction J (three paths) inland; a chain J - K - L runs north to the shore at z = 3, where its last piece is left out.
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, "path chain", ""), new ReportEntry(Outcome.Built, "path other", "") };
            double Ground(double x, double z) => z > -5 ? 0.8 : 5;
            var j1 = Piece("path chain", "J", "K", 0, -60, 0, -40);
            var j2 = Piece("path chain", "K", "L", 0, -40, 0, -20);
            var j3 = Piece("path chain", "L", "M", 0, -20, 30, 3);  // ends on the shore
            var w = Piece("path other", "W", "J", -40, -60, 0, -60);
            var e = Piece("path other", "J", "E", 0, -60, 40, -60);
            var s = Piece("path other", "J", "S", 0, -60, 0, -100);
            RoadsPlan plan = Finish(new[] { j1, j2, j3, w, e, s }, Ground, report);
            Check(plan.Submissions.All(p => p.Feature == "path other"), "the chain from J to the shore is trimmed back to J: " + string.Join(", ", plan.Submissions.Select(p => p.StartEndpoint + "-" + p.EndEndpoint)));
            Check(plan.Submissions.Count == 3, "the three paths at J stay");
            Check(report[0].Outcome == Outcome.Skipped && report[0].Reason.Contains("trimmed back"), "the chain's entry says it was trimmed: " + report[0].Reason);
            return 3;
        }

        private static RoadSubmission Piece(string feature, string s, string e, double x0, double z0, double x1, double z1) =>
            new RoadSubmission(feature, "osm:way:" + feature.Length, "osm:way:" + feature.Length + ":part:0", "PathwayPrefab:Pavement Path", s, e,
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Path shore: " + message);
        }
    }
}
