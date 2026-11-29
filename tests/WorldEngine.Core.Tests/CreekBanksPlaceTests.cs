using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Creeks stay off the streets (ticket-116). The owner's Honolulu Import (9e36bbbd, Strong smoothing)
    /// forced 180 roads "in water": residential streets beside the city's creeks and Pali Highway
    /// along Nu'uanu Stream. Offline the plan already put creek water under 154 ground roads: each
    /// creek point was moved up to 24 m across to the lowest ground, which in a city is often the
    /// street beside a channelled stream, and creeks were levelled on the smoothed ground, which
    /// fills a narrow valley, so the motorway and trunk cuttings (lowered back to the real valley
    /// floor) lay many metres under the creek beside them.
    /// </summary>
    internal static class CreekBanksPlaceTests
    {
        private static int _checks;

        public static async Task<int> Run()
        {
            _checks = 0;
            await HonoluluCreeksStayOffTheStreets();
            Console.WriteLine("Creek banks place tests: PASS (" + _checks + " checks)");
            return _checks;
        }

        private static async Task HonoluluCreeksStayOffTheStreets()
        {
            TestPlace place = TestPlaces.Honolulu;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place), smoothing: Smoothing.Strong)
            {
                RoadCatalogue = catalogue, DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            WaterPlan water = result.Plan.Water ?? throw new Exception("Honolulu water was not planned");
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Honolulu terrain was not planned");
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("Honolulu roads were not planned");
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);

            var wet = new HashSet<string>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roads.Submissions)
                if (s.Level == 0 && WaterRoadsDiagnostics.Wettest(s, width(s) / 2, water, terrain).Depth >= 0.2) wet.Add(s.SourceId);
            float[] spill = WaterRoadsDiagnostics.Spill(water, terrain);
            var flooded = new HashSet<string>(StringComparer.Ordinal);
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2;
            foreach (RoadSubmission s in roads.Submissions)
            {
                if (s.Level != 0) continue;
                int m = Math.Max(4, (int)Math.Ceiling(ShapeModel.LengthOf(s) / 2));
                for (int i = 0; i <= m; i++)
                {
                    RoadPoint p = WaterRoadsDiagnostics.At(s, i / (double)m);
                    int column = (int)Math.Floor((p.X + half) / cell), row = (int)Math.Floor((half - p.Z) / cell);
                    if (column < 0 || row < 0 || column >= water.Resolution || row >= water.Resolution) continue;
                    float level = spill[row * water.Resolution + column];
                    if (!float.IsNaN(level) && level - terrain.HeightAt(p.X, p.Z) >= 0.2) { flooded.Add(s.SourceId); break; }
                }
            }
            int creeks = water.Bodies.Count(b => b.Kind == WaterBodyKind.River && b.Feature.StartsWith("Stream", StringComparison.Ordinal));
            Console.WriteLine("  Honolulu (Strong): " + creeks + " creek runs; ground roads with planned water under their outline " + wet.Count
                + ", ground roads on dry ground under a creek or lake surface beside it " + flooded.Count);
            // Ticket-123: Pauoa Stream ends in a culvert, so the game's water would fill its end
            // and run down the streets below; it is now a dry channel. Nu'uanu Stream reaches the harbour.
            Check(creeks >= 1 && water.Bodies.Any(b => b.Kind == WaterBodyKind.River && b.Feature.Contains("Nuʻuanu")), "Honolulu's Nuʻuanu Stream still holds water: " + creeks + " creek runs");
            Check(!water.Bodies.Any(b => b.Feature.Contains("Pauoa")), "Pauoa Stream, which ends in a culvert, holds no water");
            Check(wet.Count <= 8, "few ground roads lie in planned creek water: " + wet.Count);
            Check(flooded.Count == 0, "few ground roads lie below the water surface of a creek or lake beside them: " + flooded.Count);

            // Ticket-123: the game's water spreads from creeks that end on land or in a culvert and
            // pools behind ground roads; on the full 14 km map b08b7289 predicted 283 inland roads in that water (136 forced in game, 34 inland).
            WaterSpreadResult spread = WaterSpread.Predict(water, terrain.HeightAt, roads.Submissions, width);
            int inland = spread.Flooded.Count(p => p.Value.Cause != "sea");
            Console.WriteLine("  Honolulu (Strong): roads in the predicted spreading water " + spread.Flooded.Count + ", inland " + inland);
            Check(inland <= 10, "few ground roads lie in the creek water the game would spread: " + inland);
            PlaceSuites.Ran(TestPlaces.SuiteName(place), 5);
        }

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
