using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Import;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Tests
{
    internal static class FinalRoadWaterTests
    {
        private const int Cells = 28, Size = 196, Samples = 113;
        private const double Step = 1.75;

        internal static int Run()
        {
            var catalogue = RoadsLayerTests.FixtureCatalogue();
            var sea = new bool[Cells * Cells];
            for (int r = 0; r < Cells; r++)
                for (int c = 0; c < Cells / 2; c++)
                    sea[r * Cells + c] = true;
            var ocean = new WaterPlan(Cells, Size, sea, new[] { new WaterBody(WaterBodyKind.Sea, "Sea", 0, Array.Empty<WaterSource>()) },
                fineSea: CoastMask.FromCells(sea, Cells, 4));
            var coast = Terrain((x, z) => x < 0 ? -2 : 0.5);
            var coastReport = new List<ReportEntry>();
            var park = Road("Ala Moana Beach Park", 6, -60, 60);
            var pier = Road("Harbour Pier", -5, 40, 85);
            var plan = new RoadsPlan(new[] { park, pier });
            FinalRoadWater.Apply(plan, catalogue, ocean, coast, coastReport, CancellationToken.None);
            Check(coast.HeightAt(3.5, 28) > WaterSpread.SeaSurfaceMetres, "Ala Moana park shoulder is above the coastal wash");
            Check(coast.HeightAt(-5.25, 64) == -2 && ocean.IsSeaAt(-5.25, 64), "harbour pier keeps the water under it");
            Check(coast.HeightAt(-3.5, -24.5) is > -0.2 and < 0
                && coast.HeightAt(-10.5, -24.5) == -2 && ocean.IsSeaAt(-3.5, -24.5),
                "the first sea cell cannot bleed 0.20 m onto a land sample and the sea remains at the shore");
            Check(coast.HeightAt(35, 28) == 0.5, "coastal margin ends near the road");
            Check(plan.Submissions[0] == park && plan.Submissions[1] == pier, "the geometry of the park road and pier is identical");
            Check(coastReport.Any(e => e.Outcome == Outcome.Approximated && e.Feature == "Sea" && e.Reason.Contains(" m")),
                "the shoreline approximation records metres");

            var depths = new float[sea.Length];
            var surfaces = Enumerable.Repeat(float.NaN, sea.Length).ToArray();
            for (int r = 6; r < 20; r++)
            {
                int i = r * Cells + Cells / 2;
                depths[i] = 4;
                surfaces[i] = 4;
            }
            const string creekName = "Stream Kahauiki Stream";
            var creek = new WaterBody(WaterBodyKind.River, creekName, 4, new[] { new WaterSource(3.5, 3.5, 5, 0, 4) },
                new[] { new CoursePoint(3.5, -35, 4), new CoursePoint(3.5, 50, 4) },
                new[] { new WaterCheckPoint(3.5, 3.5, 4) });
            var inland = new WaterPlan(Cells, Size, new bool[sea.Length], new[] { creek }, depths, surfaces);
            var bank = Terrain((x, z) => x < 7 ? 0 : x > 23 || x >= 7 && x < 15 && Math.Abs(z - 3.5) > 3.5 ? 6 : 2);
            var street = Road("Moanalua Freeway frontage", 21, -32, 40);
            var roads = new RoadsPlan(new[] { street });
            var widths = ShapeModel.Widths(catalogue);
            var before = WaterSpread.Forecast(inland, bank.HeightAt, roads.Submissions, widths);
            Check(before.SurfaceAt(17.5, 3.5) >= 2.2, "fixture spills through the low post-grade bank onto the road");
            var waterReport = new List<ReportEntry>();
            FinalRoadWater.Apply(roads, catalogue, inland, bank, waterReport, CancellationToken.None);
            var after = WaterSpread.Forecast(inland, bank.HeightAt, roads.Submissions, widths);
            Check(double.IsNaN(after.SurfaceAt(17.5, 3.5)), $"raising the spill entrance keeps water off the road ({before.BankAt(17.5, 3.5)} -> {after.BankAt(17.5, 3.5)}, {bank.HeightAt(10.5, 3.5)} m at the bank, {waterReport.Count} repairs)");
            Check(bank.HeightAt(3.5, 3.5) == 0 && inland.SeedDepthAt(3.5, 3.5) == 4 && inland.Bodies[0].Sources.Count == 1,
                "the creek retains its monitored bed, seed depth and source");
            Check(waterReport.Any(e => e.Feature == creekName && e.Outcome == Outcome.Approximated && e.Reason.Contains(" m")),
                "the creek approximation records metres");
            // The lower reach is separated by the mapped culvert. Reducing the source at its
            // blocked outlet must retain water at the existing checkpoints.
            var cells = Enumerable.Range(6, 14).Select(r => r * Cells + Cells / 2).ToArray();
            creek.SeedCells = cells;
            var outlet = Terrain((x, z) => 0);
            double reduction = inland.LowerOutlet(creek, creek.Course[1], 2.5, 90, outlet);
            WaterBody fed = inland.Bodies[0];
            Check(reduction == 2.5 && inland.Bodies[0].Sources[0].SurfaceMetres == 1.5,
                "the constant-level source feeding the backed-up outlet is reduced");
            Check(inland.Bodies[0].CheckPoints[0].PlannedDepthMetres == 1.5 && inland.SeedDepthAt(3.5, 3.5) == 1.5,
                "the existing creek check still has planned water over its bed");
            Check(!inland.TryDryOutlet(fed, fed.Course[1], 10d, () => false) && inland.SeedDepthAt(3.5, 45.5) > 0,
                "an outlet change that still spills restores the original seed");
            Check(inland.TryDryOutlet(fed, fed.Course[1], 10d, () => true) && inland.SeedDepthAt(3.5, 45.5) == 0
                && inland.SeedDepthAt(3.5, 3.5) == 1.5 && inland.Bodies[0].Sources.Count == 1,
                "only the dry end of the carved outlet loses its seed, with the upstream water intact");
            Console.WriteLine("Final road water tests: PASS (14 checks)");
            return 14;
        }

        internal static int Honolulu(ImportPlan plan)
        {
            TerrainPlan terrain = plan.Terrain!;
            WaterPlan water = plan.Water!;
            RoadsPlan roads = plan.Roads!;
            var context = roads.SourceContext!;
            CheckShore("Ala Moana Beach Park and Magic Island", "osm:way:316262911", 21.2842, -157.8420);
            CheckShore("Honolulu harbour piers", "osm:way:1242501454", 21.3102, -157.8704);
            // The fixture replay before the final Water pass holds 273 and 287 of the 300
            // probes after road grading. At Kahauiki up to 14 probes move to the dry outlet.
            CheckCreek("Stream Kamanaiki Stream", 273, 300);
            WaterBody kahauiki = CheckCreek("Stream Kahauiki Stream", 273, 286);
            CoursePoint outlet = kahauiki.Course[kahauiki.Course.Count - 1];
            Check(water.SeedDepthAt(outlet.X, outlet.Z) == 0d && kahauiki.OutsidePoints.Count >= 114,
                "the Kahauiki culvert at Fort Shafter has a dry approach and the former wet points are still monitored");
            return 5;

            void CheckShore(string name, string way, double latitude, double longitude)
            {
                var at = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
                RoadSubmission[] pieces = roads.Submissions.Where(r => r.SourceId == way).ToArray();
                bool Dry(RoadSubmission r)
                {
                    RoadPoint p = RoadsFinish.PointAt(r, 0.5);
                    return !water.IsSeaAt(p.X, p.Z) && terrain.HeightAt(p.X, p.Z) > 0d;
                }
                bool seaReachesShore = Enumerable.Range(-10, 21).Any(n => Enumerable.Range(-10, 21).Any(m =>
                {
                    double x = at.X + n * 28d, z = at.Z + m * 28d;
                    return water.IsSeaAt(x, z) && terrain.HeightAt(x, z) < 0d;
                }));
                Check(pieces.Any(Dry) && seaReachesShore, name + " keeps the road on land and the nearby sea below its shoreline");
            }

            WaterBody CheckCreek(string name, int baselineWet, int minimumProbes)
            {
                WaterBody creek = water.Bodies.Where(b => b.Feature == name && b.Sources.Count > 0)
                    .OrderByDescending(b => b.CheckPoints.Count).First();
                int wet = creek.CheckPoints.Count(p => water.SeedDepthAt(p.X, p.Z) == p.PlannedDepthMetres
                    && water.SeedSurfaceAt(p.X, p.Z) - terrain.HeightAt(p.X, p.Z) >= 0.25d);
                Check(creek.CheckPoints.Count >= minimumProbes && wet >= baselineWet,
                    $"{name} preserves seeded water at its monitored points ({wet}/{creek.CheckPoints.Count})");
                return creek;
            }
        }

        private static RoadSubmission Road(string name, double x, double from, double to) => new RoadSubmission(name, name, name,
            "RoadPrefab:Alley", name + " start", name + " end", new RoadPoint(x, from),
            new RoadPoint(x, (2 * from + to) / 3), new RoadPoint(x, (from + 2 * to) / 3), new RoadPoint(x, to));

        private static TerrainPlan Terrain(Func<double, double, double> height)
        {
            var terrain = new TerrainPlan(Samples, Step, new byte[Samples * Samples * 2], ushort.MaxValue / 100d, -10, "fixture");
            for (int r = 0; r < Samples; r++)
                for (int c = 0; c < Samples; c++)
                {
                    (double x, double z) = terrain.PositionOf(r, c);
                    terrain.RaiseTo(r, c, height(x, z));
                }
            return terrain;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException(what);
        }
    }
}
