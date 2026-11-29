using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Fewer, smoother road pieces (ticket #64), through the plan seam: a road between two real
    /// junctions is handed to the game as one smooth curve where one cubic can follow it, and no
    /// piece has a shape the game refuses as invalid.
    /// </summary>
    internal static class RoadPiecesTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await ACurvingRoadBetweenTwoJunctionsIsOnePiece();
            checks += await NoPieceBendsTighterThanItsRoadIsWide();
            checks += await DavisStreetsNoLongerSubmitsTheRefusedShapes();
            Console.WriteLine("Road pieces tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> ACurvingRoadBetweenTwoJunctionsIsOnePiece()
        {
            // Way 10 bends gently (an arc of radius 300 m, 150 m long) through ten mapped points
            // between two junctions, where ways 20 and 30 leave it.
            var osm = new RoadsCleanupTests.SyntheticOsm();
            const double radius = 300, length = 150;
            int points = 10;
            var ids = new List<long>();
            for (int i = 0; i < points; i++)
            {
                double a = length / radius * i / (points - 1);
                osm.Node(100 + i, radius * Math.Sin(a), radius * (1 - Math.Cos(a)));
                ids.Add(100 + i);
            }
            osm.Node(1, -200, 0).Node(2, 0, -200).Node(3, 200, 0);
            double end = length / radius;
            osm.Node(4, radius * Math.Sin(end), radius * (1 - Math.Cos(end)) - 200);
            osm.Way(10, "secondary", ids.ToArray())
               .Way(11, "secondary", 1, 100)
               .Way(20, "secondary", 100, 2)
               .Way(30, "secondary", 109, 4);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            RoadSubmission[] pieces = plan!.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            Check(pieces.Length == 1, "the curving road between its two junctions is one piece, not " + pieces.Length + ": " + string.Join(", ", pieces.Select(p => p.ToString())));
            RoadSubmission piece = pieces[0];
            for (int i = 0; i < points; i++)
            {
                double a = length / radius * i / (points - 1);
                RoadPoint source = osm.At(radius * Math.Sin(a), radius * (1 - Math.Cos(a)));
                double d = DistanceToCurve(piece, source);
                Check(d < 1.0, "mapped point " + i + " lies within 1 m of the piece (" + d.ToString("0.00", CultureInfo.InvariantCulture) + " m)");
            }
            Check(report.Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal)).Outcome == Outcome.Built, "the road is built as it is");
            return 3;
        }

        private static async Task<int> NoPieceBendsTighterThanItsRoadIsWide()
        {
            // A primary road (Medium Road, 24 m wide) turns back on itself through a U-turn of
            // radius 6 m mapped every 1.5 m, between two straight 150 m legs ending at junctions.
            // The game refuses a road whose outline folds, which happens where it bends tighter
            // than half its width (Game.Net.ValidationHelpers.CheckSegmentShape).
            var osm = new RoadsCleanupTests.SyntheticOsm();
            var ids = new List<long> { 1 };
            osm.Node(1, -150, 6);
            for (int i = 0; i <= 12; i++)
            {
                double a = Math.PI / 2 - Math.PI * i / 12;
                osm.Node(100 + i, 6 * Math.Cos(a), 6 * Math.Sin(a));
                ids.Add(100 + i);
            }
            osm.Node(2, -150, -6);
            ids.Add(2);
            osm.Node(3, -150, 200).Node(4, -150, -200).Node(5, -300, 6).Node(6, -300, -6);
            osm.Way(10, "primary", ids.ToArray()).Way(20, "primary", 3, 1, 5).Way(30, "primary", 4, 2, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            var types = RoadsLayerTests.FixtureCatalogue().Types.ToDictionary(t => t.PrefabId);
            foreach (RoadSubmission s in plan!.Submissions)
            {
                double radius = MinimumRadius(s);
                Check(radius >= types[s.PrefabId].WidthMeters / 2 - 1e-6, "piece " + s + " bends with a radius of " + radius.ToString("0.0", CultureInfo.InvariantCulture)
                    + " m, tighter than half its road's width (" + (types[s.PrefabId].WidthMeters / 2) + " m)");
            }
            ReportEntry road = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal));
            Check(road.Outcome == Outcome.Built || road.Reason.Length > 0, "the U-turn road has a reason if it is not simply built: " + road.Outcome);
            return 2;
        }

        /// <summary>
        /// Roads the game refused as an invalid shape in the in-game Davis Streets run of 2026-11-11
        /// (import-report-20261111-193057), each submitted then with a curve bending tighter than half
        /// its road's width: for example way 10747371, a 67 m Small Road piece with a 1.1 m radius.
        /// </summary>
        private static readonly long[] RefusedTightWays =
        {
            10747371, 250074647, 392707723, 409270035, 784133243, 397726632, 392699162, 328692202,
            390357737, 567255306, 621871835, 1066142152, 1075937013, 710001845, 972999165,
        };

        private static async Task<int> DavisStreetsNoLongerSubmitsTheRefusedShapes()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null) return 0;
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Roads }, TestPlaces.Davis.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Streets
            };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, System.Threading.CancellationToken.None);
            watch.Stop();
            RoadsPlan? plan = result.Plan.Roads;
            if (plan == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");
            var types = RoadsLayerTests.FixtureCatalogue().Types.ToDictionary(t => t.PrefabId);
            IReadOnlyList<RoadSubmission> all = plan.Submissions;

            var refused = new HashSet<string>(RefusedTightWays.Select(w => "osm:way:" + w.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
            Check(all.Count(s => refused.Contains(s.SourceId)) > 0, "the refused roads are still planned");
            foreach (RoadSubmission s in all)
            {
                double radius = MinimumRadius(s), half = types[s.PrefabId].WidthMeters / 2;
                Check(radius >= half - 1e-6, "piece " + s + " bends with a radius of " + radius.ToString("0.0", CultureInfo.InvariantCulture) + " m, tighter than half its road's width (" + half + " m)");
                double length = Length(s);
                // The game's road edges are at most 200 m (NetInitializeSystem), with a 10% allowance in
                // its validation; a junction merge after the fit may move an end a few metres.
                Check(length <= 220, "piece " + s + " is " + length.ToString("0.0", CultureInfo.InvariantCulture) + " m, longer than the game allows a road edge (200 m and 10%)");
            }
            // Before ticket #64 this plan had 9571 submissions for 2695 roads (3.55 each).
            double perRoad = all.Count / (double)all.Select(s => s.SourceId).Distinct(StringComparer.Ordinal).Count();
            Check(perRoad < 3.0, "a road is handed over in fewer, longer pieces (" + perRoad.ToString("0.00", CultureInfo.InvariantCulture) + " per road)");
            Check(watch.Elapsed.TotalSeconds < 15, "Davis Streets roads plan within a few seconds (" + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            Console.WriteLine("davis streets: " + all.Count + " submissions, " + perRoad.ToString("0.00", CultureInfo.InvariantCulture) + " per road, in " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return PlaceSuites.Ran(TestPlaces.SuiteName(TestPlaces.Davis), 4);
        }

        private static double Length(RoadSubmission s)
        {
            double length = 0;
            RoadPoint previous = s.Start;
            for (int i = 1; i <= 64; i++)
            {
                RoadPoint next = At(s, i / 64d);
                length += RoadsCleanupTests.Distance(previous, next);
                previous = next;
            }
            return length;
        }

        /// <summary>The tightest radius of a submission's curve (sampled at 256 points); 0 at a cusp.</summary>
        internal static double MinimumRadius(RoadSubmission s)
        {
            double best = double.MaxValue;
            for (int i = 0; i <= 256; i++)
            {
                double t = i / 256d, u = 1 - t;
                double vx = 3 * u * u * (s.Control1.X - s.Start.X) + 6 * u * t * (s.Control2.X - s.Control1.X) + 3 * t * t * (s.End.X - s.Control2.X);
                double vz = 3 * u * u * (s.Control1.Z - s.Start.Z) + 6 * u * t * (s.Control2.Z - s.Control1.Z) + 3 * t * t * (s.End.Z - s.Control2.Z);
                double ax = 6 * u * (s.Control2.X - 2 * s.Control1.X + s.Start.X) + 6 * t * (s.End.X - 2 * s.Control2.X + s.Control1.X);
                double az = 6 * u * (s.Control2.Z - 2 * s.Control1.Z + s.Start.Z) + 6 * t * (s.End.Z - 2 * s.Control2.Z + s.Control1.Z);
                double speed = Math.Sqrt(vx * vx + vz * vz), cross = Math.Abs(vx * az - vz * ax);
                if (speed < 1e-9) return 0;
                if (cross > 1e-12) best = Math.Min(best, speed * speed * speed / cross);
            }
            return best;
        }

        internal static RoadPoint At(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(
                u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        internal static double DistanceToCurve(RoadSubmission s, RoadPoint p)
        {
            double best = double.MaxValue;
            for (int i = 0; i <= 256; i++) best = Math.Min(best, RoadsCleanupTests.Distance(At(s, i / 256d), p));
            return best;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
