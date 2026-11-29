using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>The starting tiles are extended to planned water (ticket 185).</summary>
    internal static class StartTilesTests
    {
        public static int Run()
        {
            int checks = 0;
            void Check(bool condition, string what)
            {
                if (!condition) throw new Exception("Check failed: " + what);
                checks++;
            }

            Check(StartTiles.Default.Count == 9 && StartTiles.Default.Contains((11, 11)), "a new map starts with the nine tiles round the centre");
            Check(StartTiles.TileAt(0, 0) == (11, 11) && StartTiles.TileAt(-7168 + 1, 7168 - 1) == (0, 22), "points map to the game's 23 x 23 tile grid");

            var none = new HashSet<(int X, int Z)>();
            Check(StartTiles.ToWater(StartTiles.Default, none).Count == 0, "a map with no water adds no tiles");
            Check(StartTiles.ToWater(StartTiles.Default, new HashSet<(int X, int Z)> { (12, 10), (20, 20) }).Count == 0, "a wet starting tile adds no tiles");

            var east = StartTiles.ToWater(StartTiles.Default, new HashSet<(int X, int Z)> { (15, 11), (2, 2) });
            Check(east.SequenceEqual(new[] { (13, 11), (14, 11), (15, 11) }), "the tiles run in a line to the nearest wet tile: " + string.Join(" ", east));
            var corner = StartTiles.ToWater(StartTiles.Default, new HashSet<(int X, int Z)> { (14, 14) });
            Check(corner.SequenceEqual(new[] { (13, 12), (14, 12), (14, 13), (14, 14) }), "a diagonal goes east or west first, then north or south: " + string.Join(" ", corner));

            // Sea over the east third of a 14,336 m map; a lake with too few points; a lake with enough.
            const int n = 64;
            const double size = StartTiles.Grid * StartTiles.TileMetres;
            var sea = new bool[n * n];
            for (int r = 0; r < n; r++)
                for (int c = 2 * n / 3; c < n; c++) sea[r * n + c] = true;
            WaterBody Lake(double x, double z, int points) => new WaterBody(WaterBodyKind.Lake, "lake", 10, Array.Empty<WaterSource>(), Array.Empty<CoursePoint>(),
                Enumerable.Range(0, points).Select(i => new WaterCheckPoint(x + i, z, 2)), Array.Empty<WaterCheckPoint>(), points);
            var plan = new WaterPlan(n, size, sea, new[] { Lake(-6000, -6000, 2), Lake(-6000, 6000, 5) });
            var wet = StartTiles.WetTiles(plan);
            Check(wet.Contains((22, 0)) && wet.Contains((16, 11)) && !wet.Contains((14, 11)), "sea tiles are wet, land tiles are not");
            Check(!wet.Contains(StartTiles.TileAt(-6000, -6000)) && wet.Contains(StartTiles.TileAt(-6000, 6000)), "a lake counts once several planned points lie in the tile");
            var toSea = StartTiles.ToWater(StartTiles.Default, wet);
            Check(toSea.Count > 0 && wet.Contains(toSea.Last()) && toSea.All(t => t.Z >= 10 && t.Z <= 12), "the starting tiles reach the sea by the shortest line: " + string.Join(" ", toSea));

            Console.WriteLine("Start tiles tests: PASS (" + checks + " checks)");
            return checks;
        }
    }
}