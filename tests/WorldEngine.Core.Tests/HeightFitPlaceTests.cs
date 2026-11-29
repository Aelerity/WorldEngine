using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Height fitting and sea level through the plan seam, on recorded places: mountains fit the
    /// game's height range without a clipped plateau, coasts keep real sea level at the game's sea
    /// level, and inland places sit above it.
    /// </summary>
    internal static class HeightFitPlaceTests
    {
        // A step of the 16-bit heightmap at the largest range is 10000 / 65535, about 0.15 m.
        private const float SeaTolerance = 0.5f;

        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await InnsbruckMountainsFitWithoutAPlateau();
            checks += await SanFranciscoSeaSitsAtTheGameSeaLevel();
            checks += await DavisSitsAboveSeaLevel();
            Console.WriteLine("Height fit place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> InnsbruckMountainsFitWithoutAPlateau()
        {
            Planned? planned = await Plan(TestPlaces.Innsbruck);
            if (planned == null) return 0;
            TerrainPlan terrain = planned.Terrain;
            float[] heights = Sample(terrain);

            Check(terrain.HeightScaleMetres <= 10000d, "the height range is inside the game's maximum: " + terrain.HeightScaleMetres);
            float lowest = heights[0], highest = heights[heights.Length - 1];
            Check(lowest >= terrain.HeightOffsetMetres - 0.01 && highest <= terrain.HeightOffsetMetres + terrain.HeightScaleMetres + 0.01,
                "every height is inside the range: " + lowest + " to " + highest + " m");
            Check(Math.Abs(lowest - HeightFit.InlandMarginMetres) <= SeaTolerance,
                "inland Innsbruck's valley floor sits the inland margin above sea level: lowest " + lowest + " m");
            // Inn valley about 550 m, Nordkette summits above 2300 m: well over 1500 m of relief.
            Check(highest - lowest > 1500f, "the Alps keep their relief: " + lowest + " to " + highest + " m");
            float percentile99 = heights[(int)(heights.Length * 0.99)];
            Check(highest - percentile99 > 10f, "the top percentile is not a flat plateau: 99th percentile " + percentile99 + " m, top " + highest + " m");

            ReportEntry elevation = planned.Report.Entries.Single(e => e.Feature == "Elevation");
            bool squashed = elevation.Outcome == Outcome.Approximated;
            Check(!squashed || elevation.Reason.Contains("factor"), "a squash is reported with its factor: " + elevation.Reason);
            Check(squashed || highest - lowest <= terrain.HeightScaleMetres, "unsquashed relief fits the range 1:1");
            return 7;
        }

        private static async Task<int> SanFranciscoSeaSitsAtTheGameSeaLevel()
        {
            Planned? planned = await Plan(TestPlaces.SanFrancisco);
            if (planned == null) return 0;
            TerrainPlan terrain = planned.Terrain;

            // The north-east corner lies in open bay water between Treasure Island and Albany. USGS
            // 3DEP carries the bay floor there, a few metres below real sea level; with real 0 m at
            // the game's sea level it stays a few metres under the game's sea, so it is flooded.
            float corner = terrain.HeightMetres(0, terrain.Resolution - 1);
            Check(corner < 0f && corner > -20f, "the bay floor at the north-east corner is just under the game's sea level: " + corner + " m");
            float[] heights = Sample(terrain);
            int atOrBelowSea = heights.Count(h => h <= SeaTolerance);
            Check(atOrBelowSea > heights.Length / 10, "a large share of the map is sea, at or under sea level: " + atOrBelowSea + " of " + heights.Length);
            // Twin Peaks and Mount Davidson are close to 280 m: the coast is not lifted.
            Check(heights[heights.Length - 1] > 200f && heights[heights.Length - 1] < 400f,
                "the hills keep their real height above the sea: top " + heights[heights.Length - 1] + " m");
            return 3;
        }

        private static async Task<int> DavisSitsAboveSeaLevel()
        {
            Planned? planned = await Plan(TestPlaces.Davis);
            if (planned == null) return 0;
            float[] heights = Sample(planned.Terrain);
            Check(Math.Abs(heights[0] - HeightFit.InlandMarginMetres) <= SeaTolerance,
                "inland Davis does not flood: lowest land " + heights[0] + " m, the inland margin above sea level");
            Check(planned.Terrain.HeightOffsetMetres == -GameHeightRange.DefaultSeaLevelMetres,
                "Davis is written with the game's height offset 0 (raw 0 at game height 0): plan offset " + planned.Terrain.HeightOffsetMetres);
            return 2;
        }

        private static async Task<Planned?> Plan(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null)
            {
                Console.WriteLine("SKIP " + place.Name + " height fit: no recording at " + TestPlaces.RecordingFolder(place)
                    + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record " + place.Name);
                return null;
            }
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Terrain);
            TerrainPlan terrain = result.Plan.Terrain
                ?? throw new Exception(place.Name + " terrain plan is missing: " + string.Join("; ", report.Entries.Select(e => e.Reason)));
            return new Planned(terrain, report);
        }

        /// <summary>Every fourth sample in each direction, sorted from lowest to highest.</summary>
        private static float[] Sample(TerrainPlan terrain)
        {
            var heights = new List<float>();
            for (int row = 0; row < terrain.Resolution; row += 4)
                for (int column = 0; column < terrain.Resolution; column += 4)
                    heights.Add(terrain.HeightMetres(row, column));
            heights.Sort();
            return heights.ToArray();
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class Planned
        {
            public Planned(TerrainPlan terrain, LayerReport report) { Terrain = terrain; Report = report; }
            public TerrainPlan Terrain { get; }
            public LayerReport Report { get; }
        }
    }
}
