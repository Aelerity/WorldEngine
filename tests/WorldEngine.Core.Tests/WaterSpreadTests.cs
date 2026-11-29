using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket-123: the game's water spreads past the planned shore. Honolulu (b08b7289) forced 136
    /// roads "in water" where the plan had water under 32: Pauoa Stream's channel ended at a culvert
    /// under Pali Highway, so its water ran out of the channel's end and down over the streets below,
    /// and a ground road laid across a creek is a dam the water stands behind and runs over.
    /// </summary>
    internal static class WaterSpreadTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            WaterRunsOutOfAChannelThatEndsAndDownOverTheRoadBelow();
            AChannelThatDrainsToTheMapEdgeStaysInsideItsBanks();
            AGroundRoadAcrossAChannelDamsIt();
            RepairsKeepFreeboardOffThePlannedChannel();
            Console.WriteLine("Water spread tests: PASS (" + _checks + " checks)");
            return _checks;
        }

        // A 2000 m map in 10 m cells, ground falling 1% to the south (10 m at the centre). A creek
        // channel 30 m wide, 3 m deep with its surface 1 m under the ground, runs from the north edge
        // south to z = end (to the south edge when end is -1000).
        private static (WaterPlan Water, Func<double, double, double> Ground) Creek(double end)
        {
            const int n = 200;
            var depths = new float[n * n];
            var surfaces = new float[n * n];
            double Base(double z) => 10 + 0.01 * z;
            bool InChannel(double x, double z) => Math.Abs(x) < 15 && z > end;
            for (int c = 0; c < surfaces.Length; c++)
            {
                double x = -1000 + (c % n + 0.5) * 10, z = 1000 - (c / n + 0.5) * 10;
                surfaces[c] = float.NaN;
                if (!InChannel(x, z)) continue;
                surfaces[c] = (float)(Base(z) - 1);
                depths[c] = 2f;
            }
            var course = Enumerable.Range(0, 100).Select(k => new CoursePoint(0, 1000 - k * (1000 - end) / 99d, Base(1000 - k * (1000 - end) / 99d) - 1)).ToArray();
            var body = new WaterBody(WaterBodyKind.River, "Stream Pauoa Stream", Base(end) - 1, Array.Empty<WaterSource>(), course);
            double Ground(double x, double z) => Base(z) - (InChannel(x, z) ? 3 : 0);
            return (new WaterPlan(n, 2000d, new bool[n * n], new[] { body }, depths, surfaces), Ground);
        }

        private static RoadSubmission Street(string id, double x0, double z0, double x1, double z1)
        {
            RoadType type = RoadsLayerTests.FixtureCatalogue().Types.First(t => !t.Highway && !t.OneWay && t.BuildsOnGround && !t.UpgradeOnly && t.WidthMeters <= 16);
            return new RoadSubmission("road " + id, id, id + ":part:0", type.PrefabId, id + ":a", id + ":b",
                new RoadPoint(x0, z0), new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));
        }

        private static WaterSpreadResult Predict(WaterPlan water, Func<double, double, double> ground, params RoadSubmission[] roads) =>
            WaterSpread.Predict(water, ground, roads, ShapeModel.Widths(RoadsLayerTests.FixtureCatalogue()));

        private static void WaterRunsOutOfAChannelThatEndsAndDownOverTheRoadBelow()
        {
            (WaterPlan water, Func<double, double, double> ground) = Creek(0);
            WaterSpreadResult result = Predict(water, ground, Street("osm:way:1", -300, -200, 300, -200), Street("osm:way:2", 200, 300, 200, 600));
            Check(result.Flooded.ContainsKey("osm:way:1"), "the street 200 m below the channel's end is in water: " + string.Join(", ", result.Flooded.Keys));
            Check(!result.Flooded.ContainsKey("osm:way:2"), "the street beside the channel, upstream, stays dry");
            Check(!(water.SeedDepthAt(0, -200) > 0), "the plan has no water on the street (only the spreading puts it there)");
        }

        private static void AChannelThatDrainsToTheMapEdgeStaysInsideItsBanks()
        {
            (WaterPlan water, Func<double, double, double> ground) = Creek(-1000);
            // A street on each bank, 40 m from the channel's middle, and a street west-east cut back 30 m from each bank.
            WaterSpreadResult result = Predict(water, ground, Street("osm:way:1", 40, 600, 40, -600), Street("osm:way:2", -40, 600, -40, -600),
                Street("osm:way:3", -400, -200, -45, -200), Street("osm:way:4", 45, -200, 400, -200));
            Check(result.Flooded.Count == 0, "no street is in water: " + string.Join(", ", result.Flooded.Keys));
            Check(Math.Abs(result.SurfaceAt(0, -200) - 7) < 0.3, "the channel holds its planned surface: " + result.SurfaceAt(0, -200));
        }

        private static void AGroundRoadAcrossAChannelDamsIt()
        {
            (WaterPlan water, Func<double, double, double> ground) = Creek(-1000);
            WaterSpreadResult result = Predict(water, ground, Street("osm:way:1", -400, -200, 400, -200));
            Check(result.Flooded.ContainsKey("osm:way:1"), "the water stands behind the street across the channel and runs over it");
            Check(result.SurfaceAt(0, -150) > 8.0,"the creek above the street fills to the street's surface: " + result.SurfaceAt(0, -150));
        }

        private static void RepairsKeepFreeboardOffThePlannedChannel()
        {
            var (water, ground) = Creek(0);
            RoadSubmission original = Street("dry", 200, -200, 300, -200);
            RoadSubmission trial = Street("dry", -40, -200, 40, -200);
            var guard = new RoadRepairWater(water, ground, new[] { original }, _ => 8, recordFlowOrder: true);
            Check(!guard.KeepsFreeboard(original, trial), "a move into the forecast spill is refused even off the planned channel");

            trial.Level = 1;
            trial.StartHeightMetres = trial.EndHeightMetres = 12;
            Check(guard.KeepsFreeboard(trial, 10, 10), "a deck above the forecast water and freeboard can be lowered");
            Check(!guard.KeepsFreeboard(trial, 8.4, 8.4), "a deck cannot be lowered into the forecast water's freeboard");
            var before = WaterSpread.Forecast(water, ground, new[] { original }, _ => 8);
            guard.KeepFlowOrder();
            var replay = WaterSpread.Forecast(water, ground, new[] { original }, _ => 8);
            bool same = Enumerable.Range(0, water.Resolution * water.Resolution).All(i =>
            {
                RoadPoint at = water.CellCentre(i / water.Resolution, i % water.Resolution, water.Resolution);
                return before.SurfaceAt(at.X, at.Z).Equals(replay.SurfaceAt(at.X, at.Z));
            });
            Check(same, "reusing an equal-level order leaves the spill forecast in place");
        }

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Water spread check failed: " + what);
        }
    }
}
