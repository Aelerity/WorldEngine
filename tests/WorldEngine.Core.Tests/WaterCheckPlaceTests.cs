using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Davis through the plan seam: every lake and river carries check points on its own planned
    /// water for the end-of-Import check, and every planned lake's basin holds its surface on the
    /// planned terrain, so water placed there stays in the lake instead of spreading thin.
    /// </summary>
    internal static class WaterCheckPlaceTests
    {
        private static int _checks;

        public static async Task<int> Run()
        {
            _checks = 0;
            ISourceData? source = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (source == null)
            {
                Console.WriteLine("SKIP davis water check: no recording at " + TestPlaces.RecordingFolder(TestPlaces.Davis));
                return 0;
            }
            TestPlace place = TestPlaces.Davis;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Davis terrain plan is missing");
            WaterPlan water = result.Plan.Water ?? throw new Exception("Davis water plan is missing");

            EveryBodyHasCheckPointsOnItsWater(water);
            TheWesternLakesAreCheckedWhereTheyAre(water, place);
            EveryLakeBasinHoldsItsSurface(terrain, water);
            Console.WriteLine("Water check place tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static void EveryBodyHasCheckPointsOnItsWater(WaterPlan water)
        {
            List<WaterBody> inland = water.Bodies.Where(b => b.Kind != WaterBodyKind.Sea).ToList();
            Check(inland.Count >= 6, "Davis has lakes and Putah Creek: " + inland.Count);
            foreach (WaterBody body in inland)
            {
                Check(body.CheckPoints.Count > 0 && body.CheckPoints.Count <= WaterCoverage.MaximumPointsPerBody,
                    body.Feature + " has 1 to 300 check points: " + body.CheckPoints.Count);
                Check(body.PlannedCells >= body.CheckPoints.Count, body.Feature + " samples its planned cells");
                Check(body.CheckPoints.All(p => water.IsWaterAt(p.X, p.Z) && p.PlannedDepthMetres > 0 && Math.Abs(water.SeedDepthAt(p.X, p.Z) - p.PlannedDepthMetres) < 1e-6),
                    body.Feature + " check points lie on its planned water");
            }
            Check(WaterCoverage.Points(water).Count == inland.Sum(b => b.CheckPoints.Count + b.OutsidePoints.Count), "the check reads every body's points");
            foreach (WaterBody lake in inland.Where(b => b.Kind == WaterBodyKind.Lake))
            {
                Check(lake.OutsidePoints.Count >= 20 && lake.OutsidePoints.All(p => !water.IsWaterAt(p.X, p.Z)),
                    lake.Feature + " has dry points outside its shore to see it spill: " + lake.OutsidePoints.Count);
                Check(lake.CheckPoints.All(p => Math.Abs(water.SeedSurfaceAt(p.X, p.Z) - lake.SurfaceMetres) < 1e-3),
                    lake.Feature + " is filled up to its own surface");
            }
            Check(inland.Where(b => b.Kind == WaterBodyKind.Lake).All(b => b.OutsidePoints.All(p => double.IsNaN(water.SeedSurfaceAt(p.X, p.Z)))),
                "dry ground has no planned surface");
            WaterBody creek = inland.Where(b => b.Feature == "River Putah Creek").OrderByDescending(b => b.CheckPoints.Count).First();
            Check(creek.CheckPoints.Count >= 100, "Putah Creek is checked along its channel: " + creek.CheckPoints.Count);
        }

        private static void TheWesternLakesAreCheckedWhereTheyAre(WaterPlan water, TestPlace place)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            foreach (string name in new[] { "Lake at 38.5577, -121.7830", "Lake at 38.5520, -121.7899" })
            {
                WaterBody lake = water.Bodies.Single(b => b.Feature == name);
                string[] parts = name.Substring("Lake at ".Length).Split(',');
                Cs2HorizontalCoordinate at = context.RealToCS2(new Wgs84Coordinate(double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture)));
                double far = lake.CheckPoints.Max(p => Math.Sqrt((p.X - at.X) * (p.X - at.X) + (p.Z - at.Z) * (p.Z - at.Z)));
                Check(far < 800, name + " check points lie around it: farthest " + far.ToString("0") + " m");
            }
        }

        /// <summary>
        /// From each lake, water spreads over every connected 7 m cell whose planned ground lies
        /// below the lake's surface. A basin that holds its lake reaches little beyond the lake's own
        /// cells; one whose rim is lower than the surface spills.
        /// </summary>
        private static void EveryLakeBasinHoldsItsSurface(TerrainPlan terrain, WaterPlan water)
        {
            var lines = new List<string>();
            var spilling = new List<string>();
            foreach (WaterBody lake in water.Bodies.Where(b => b.Kind == WaterBodyKind.Lake))
            {
                Basin basin = Flood(terrain, water, lake);
                string line = lake.Feature + ": surface " + F(lake.SurfaceMetres) + " m, " + lake.PlannedCells + " planned cells, water reaches "
                    + basin.Reached + " cells" + (basin.Capped ? " (capped)" : string.Empty) + ", lowest ground just outside the lake "
                    + F(basin.LowestRim) + " m, ground under the lake " + F(basin.LowestBed) + " to " + F(basin.HighestBed) + " m";
                lines.Add(line);
                if (basin.Reached > lake.PlannedCells * 1.25 + 30) spilling.Add(line);
            }
            Console.WriteLine("  Davis lake basins:\n    " + string.Join("\n    ", lines));
            Check(spilling.Count == 0, "every Davis lake basin holds its surface; spilling: " + string.Join(" | ", spilling));
        }

        private sealed class Basin
        {
            public int Reached;
            public bool Capped;
            public double LowestRim = double.MaxValue, LowestBed = double.MaxValue, HighestBed = double.MinValue;
        }

        private static Basin Flood(TerrainPlan terrain, WaterPlan water, WaterBody lake)
        {
            int n = water.Resolution;
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2d;
            int cap = lake.PlannedCells * 20 + 2000;
            var basin = new Basin();
            var seen = new HashSet<int>();
            var queue = new Queue<int>();
            foreach (WaterCheckPoint p in lake.CheckPoints)
            {
                int c = Math.Min(n - 1, (int)((half - p.Z) / cell)) * n + Math.Min(n - 1, (int)((p.X + half) / cell));
                if (seen.Add(c)) queue.Enqueue(c);
            }
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                double h = Ground(terrain, water, c);
                basin.Reached++;
                bool own = water.SeedDepthAt(X(c), Z(c)) > 0;
                if (own) { basin.LowestBed = Math.Min(basin.LowestBed, h); basin.HighestBed = Math.Max(basin.HighestBed, h); }
                if (basin.Reached >= cap) { basin.Capped = true; break; }
                int r = c / n, k = c % n;
                foreach (int v in new[] { k > 0 ? c - 1 : -1, k < n - 1 ? c + 1 : -1, r > 0 ? c - n : -1, r < n - 1 ? c + n : -1 })
                {
                    if (v < 0 || seen.Contains(v)) continue;
                    double hv = Ground(terrain, water, v);
                    if (hv >= lake.SurfaceMetres)
                    {
                        if (own) basin.LowestRim = Math.Min(basin.LowestRim, hv);
                        continue;
                    }
                    seen.Add(v);
                    queue.Enqueue(v);
                }
            }
            return basin;

            double X(int c) => -half + (c % n + 0.5) * cell;
            double Z(int c) => half - (c / n + 0.5) * cell;
        }

        /// <summary>Planned ground at a water cell's centre, bilinear between terrain samples.</summary>
        private static double Ground(TerrainPlan terrain, WaterPlan water, int c)
        {
            int n = water.Resolution;
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2d;
            double x = -half + (c % n + 0.5) * cell, z = half - (c / n + 0.5) * cell;
            double gridHalf = terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d;
            double fc = Math.Max(0, Math.Min(terrain.Resolution - 1.001, (x + gridHalf) / terrain.GridSpacingMetres));
            double fr = Math.Max(0, Math.Min(terrain.Resolution - 1.001, (gridHalf - z) / terrain.GridSpacingMetres));
            int c0 = (int)fc, r0 = (int)fr;
            double ax = fc - c0, ay = fr - r0;
            double top = terrain.HeightMetres(r0, c0) * (1 - ax) + terrain.HeightMetres(r0, c0 + 1) * ax;
            double bottom = terrain.HeightMetres(r0 + 1, c0) * (1 - ax) + terrain.HeightMetres(r0 + 1, c0 + 1) * ax;
            return top * (1 - ay) + bottom * ay;
        }

        private static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
