using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Tests
{
    internal static class RoadWaterClearanceTests
    {
        public static int Run()
        {
            const int size = 196, waterSize = 28, terrainSize = 113;
            var sea = new bool[waterSize * waterSize];
            for (int r = 0; r < waterSize; r++)
                for (int c = 0; c < waterSize / 2; c++) sea[r * waterSize + c] = true;
            var channel = new[] { new CoursePoint(3, 35, double.NaN), new CoursePoint(20, 35, double.NaN) };
            var water = new WaterPlan(waterSize, size, sea, new[] { new WaterBody(WaterBodyKind.Sea, "Sea", 0, Array.Empty<WaterSource>()) },
                dryChannels: new[] { channel }, fineSea: CoastMask.FromCells(sea, waterSize, 4));
            var bytes = new byte[terrainSize * terrainSize * 2];
            // With this offset and scale, raw 98 is -2 m and raw 101 is +1 m.
            for (int r = 0; r < terrainSize; r++)
                for (int c = 0; c < terrainSize; c++) bytes[(r * terrainSize + c) * 2] = (byte)(c < terrainSize / 2 ? 98 : 101);
            var terrain = new TerrainPlan(terrainSize, 1.75, bytes, ushort.MaxValue, -100, "fixture");
            TerrainPlan inlandTerrain = terrain.CopyHeights();
            var catalog = RoadsLayerTests.FixtureCatalogue();
            string prefab = catalog.Types.Single(t => t.PrefabId == "RoadPrefab:Alley").PrefabId;
            RoadSubmission shore = Road("Shore Road", new RoadPoint(8, -80), new RoadPoint(8, 80));
            RoadSubmission inland = Road("Inland Road", new RoadPoint(55, -80), new RoadPoint(55, 80));
            RoadSubmission bridge = Road("Harbour Bridge", new RoadPoint(-70, 0), new RoadPoint(60, 0), 1);
            var roads = new RoadsPlan(new[] { shore, inland, bridge });
            const string earlierReason = "the road used a narrower prefab";
            var report = new List<ReportEntry> { new ReportEntry(Outcome.Approximated, shore.Feature, earlierReason) };

            RoadWaterClearance.Apply(roads, catalog, water, terrain, terrain.CopyHeights(), report);

            Check(Enumerable.Range(4, 9).All(x => terrain.HeightAt(x, -35) >= RoadWaterClearance.SeaClearanceMetres),
                "the full dry road outline clears the modeled sea wash");
            Check(terrain.HeightAt(8, 0) == 1 && bridge.Level == 1, "the ground under the mapped bridge stays at its original height");
            Check(terrain.HeightAt(8, 35) == 1 && water.DistanceToDryChannel(8, 35, 1) == 0, "the dry channel keeps its bed and course");
            Check(terrain.HeightAt(-3.5, -35) == -2 && water.IsSeaAt(-3.5, -35), "the sea keeps its bed and mask");
            Check(terrain.HeightAt(55, -35) == 1 && terrain.HeightAt(17.5, -35) == 1, "the bank rejoins the original terrain before inland ground");
            Check(shore.Start.X == 8 && shore.End.X == 8 && roads.Submissions.Count == 3, "the plan keeps the road geometry and all source roads");
            Check(report.Count == 1 && report[0].Feature == shore.Feature && report[0].Outcome == Outcome.Approximated
                && report[0].Reason == earlierReason + "; " + RoadWaterClearance.Reason,
                "the Import report adds the clearance reason to the road's existing outcome");

            var depths = new float[sea.Length];
            float[] surfaces = Enumerable.Repeat(float.NaN, sea.Length).ToArray();
            int wetColumn = waterSize / 2 - 1;
            for (int r = 0; r < waterSize; r++)
            {
                depths[r * waterSize + wetColumn] = 4;
                surfaces[r * waterSize + wetColumn] = 2;
            }
            var river = new WaterBody(WaterBodyKind.River, "River", 2, Array.Empty<WaterSource>());
            var inlandWater = new WaterPlan(waterSize, size, new bool[sea.Length], new[] { river }, depths, surfaces);
            var inlandReport = new List<ReportEntry> { new ReportEntry(Outcome.Built, shore.Feature, string.Empty) };
            RoadWaterClearance.Apply(new RoadsPlan(new[] { shore }), catalog, inlandWater, inlandTerrain, inlandTerrain.CopyHeights(), inlandReport);
            Check(Enumerable.Range(4, 9).All(x => inlandTerrain.HeightAt(x, -35) >= 2 + ChannelGiveWay.FreeboardMetres),
                "an inland road below the adjacent water surface gains freeboard across its outline");
            Check(inlandTerrain.HeightAt(-3.5, -38.5) == -2 && inlandWater.SeedDepthAt(-3.5, -38.5) == 4 && inlandWater.SeedSurfaceAt(-3.5, -38.5) == 2,
                "the river keeps its bed, depth and surface at the seeded cell");
            Check(inlandReport.Count == 1 && inlandReport[0].Outcome == Outcome.Approximated && inlandReport[0].Reason == RoadWaterClearance.Reason,
                "a formerly Built road is reported as Approximated once its ground is raised");
            int checks = 10 + Quays() + Culvert();
            Console.WriteLine($"Road water clearance tests: PASS ({checks} checks)");
            return checks;

            RoadSubmission Road(string name, RoadPoint start, RoadPoint end, int level = 0) => new RoadSubmission(name, name, name, prefab,
                name + " start", name + " end", start, new RoadPoint((2 * start.X + end.X) / 3, (2 * start.Z + end.Z) / 3),
                new RoadPoint((start.X + 2 * end.X) / 3, (start.Z + 2 * end.Z) / 3), end) { Level = level };
        }

        private static int Culvert()
        {
            const int cells = 28, size = 196;
            var creek = new WaterBody(WaterBodyKind.River, "Stream Test Creek", 4,
                new[] { new WaterSource(0, 0, 5, 0, 4), new WaterSource(0, 42, 5, 0, 4) },
                new[] { new CoursePoint(0, -84, 4), new CoursePoint(0, 84, 4) });
            var depths = new float[cells * cells];
            var surfaces = Enumerable.Repeat(float.NaN, depths.Length).ToArray();
            for (int row = 0; row < cells; row++)
                depths[row * cells + cells / 2] = surfaces[row * cells + cells / 2] = 4;
            var water = new WaterPlan(cells, size, new bool[depths.Length], new[] { creek }, depths, surfaces);
            var catalogue = RoadsLayerTests.FixtureCatalogue();
            string prefab = catalogue.Types.First(t => t.Highway).PrefabId;
            var highway = new RoadSubmission("road", "way", "piece", prefab, "a", "b",
                new RoadPoint(-80, 0), new RoadPoint(-27, 0), new RoadPoint(27, 0), new RoadPoint(80, 0));
            var roads = new RoadsPlan(new[] { highway });

            highway.Level = 1;
            RoadsFinish.DryHighwayCulverts(roads, catalogue, water, _ => true);
            Check(water.SeedDepthAt(0, 0) == 4 && water.Bodies.Single().Sources.Count == 2, "a raised highway keeps its stream crossing");
            highway.Level = 0;
            RoadsFinish.DryHighwayCulverts(roads, catalogue, water, _ => true);
            Check(water.SeedDepthAt(0, 0) == 0 && water.SeedDepthAt(0, 42) == 4
                && water.Bodies.Single().Sources.Single().Z == 42, "a ground highway interrupts seed water and sources at its crossing only");
            var report = new List<ReportEntry>();
            ChannelGiveWay.Report(water, report);
            Check(report.Single().Outcome == Outcome.Approximated && report.Single().Feature == creek.Feature, "the stream's outcome explains the dry crossing");
            return 3;
        }

        internal static int Quays()
        {
            const int cells = 28, samples = 57, size = 196;
            var catalog = RoadsLayerTests.FixtureCatalogue();
            var alley = Straight("Shore road", 3, 0, "RoadPrefab:Alley");
            var coast = Run(alley, 0);
            Check(!coast.Water.IsWaterAt(-2.9, 0) && coast.Terrain.HeightAt(-2.9, 0) >= 2, "the sea quay holds the top beyond the full road width and margin");
            Check(coast.Water.IsWaterAt(-7, 0) && coast.Terrain.HeightAt(-7, 0) == -2
                && coast.Water.IsWaterAt(-1, 85) && coast.Terrain.HeightAt(-3.5, 85) == -2, "the sea and shore outside the quay keep their masks and beds");
            Check(Enumerable.Range(-30, 24).All(x => Enumerable.Range(-40, 81).All(z => coast.Water.IsWaterAt(x, z)
                && coast.Terrain.HeightAt(x, z) == -2)), "the quay has no wet-mask or terrain changes farther than the setback");
            Check(coast.Report.Single().Outcome == Outcome.Approximated && coast.Report.Single().Reason == RoadQuays.Reason,
                "the report says the source road got a quay");
            Check(coast.Roads.Submissions.Single() == alley && alley.Start.X == 3 && alley.End.X == 3, "the quay does not move the road");

            var deep = Run(Straight("Wide road", 3, 0, "RoadPrefab:Alley - Double Sided Parking"), 0);
            Check(deep.Water.IsWaterAt(-1, 0) && deep.Report.Single().Outcome == Outcome.Built, "a quay is declined when its strip would extend too far into the sea");
            var crossing = Run(Straight("Water crossing", -1, 0, "RoadPrefab:Alley"), 0);
            Check(crossing.Water.IsWaterAt(-1, 0) && crossing.Report.Single().Outcome == Outcome.Built, "a wet centreline is not reclaimed");
            var bridge = Run(Straight("Bridge", 3, 1, "RoadPrefab:Alley"), 0);
            Check(bridge.Water.IsWaterAt(-1, 0) && bridge.Report.Single().Outcome == Outcome.Built, "a raised road is not reclaimed");
            var tunnel = Run(Straight("Tunnel", 3, -1, "RoadPrefab:Alley"), 0);
            Check(tunnel.Water.IsWaterAt(-1, 0) && tunnel.Report.Single().Outcome == Outcome.Built, "a lowered road is not reclaimed");
            var approach = Run(alley, 0, mappedBridge: true);
            Check(approach.Water.IsWaterAt(-1, 0) && approach.Report.Single().Outcome == Outcome.Built, "a mapped bridge keeps its shore even at a grounded approach");

            var wide = Run(alley, 4);
            Check(wide.Water.SeedDepthAt(-3.5, 0) == 0 && wide.Terrain.HeightAt(-1, 0) >= 2 + ChannelGiveWay.FreeboardMetres,
                "a wide channel can give up one bank cell to a dry-centred quay");
            Check(Enumerable.Range(1, 3).All(i => wide.Water.SeedDepthAt(-3.5 - 7 * i, 0) == 4)
                && wide.Terrain.HeightAt(-17.5, 0) == -2, "the canal retains its width, seeded bed and source");
            var narrow = Run(alley, 3);
            Check(narrow.Water.SeedDepthAt(-3.5, 0) == 4 && narrow.Report.Single().Outcome == Outcome.Built,
                "a quay is declined if it would leave the channel narrower than the game's water need");
            return 13;

            (WaterPlan Water, TerrainPlan Terrain, RoadsPlan Roads, List<ReportEntry> Report) Run(RoadSubmission road, int inlandWidth, bool mappedBridge = false)
            {
                var sea = new bool[cells * cells];
                var depths = new float[sea.Length];
                var surfaces = Enumerable.Repeat(float.NaN, sea.Length).ToArray();
                for (int r = 0; r < cells; r++)
                    for (int c = 0; c < cells / 2; c++)
                    {
                        if (inlandWidth == 0) sea[r * cells + c] = true;
                        else if (c >= cells / 2 - inlandWidth)
                        {
                            depths[r * cells + c] = 4;
                            surfaces[r * cells + c] = 2;
                        }
                    }
                var body = inlandWidth == 0
                    ? new WaterBody(WaterBodyKind.Sea, "Sea", 0, Array.Empty<WaterSource>())
                    : new WaterBody(WaterBodyKind.Canal, "Canal", 2, new[] { new WaterSource(-17.5, 0, 7, -2, 2) });
                var water = new WaterPlan(cells, size, sea, new[] { body }, depths, surfaces,
                    fineSea: inlandWidth == 0 ? CoastMask.FromCells(sea, cells, 4) : null);
                var bytes = new byte[samples * samples * 2];
                for (int r = 0; r < samples; r++)
                    for (int c = 0; c < samples; c++) bytes[(r * samples + c) * 2] = (byte)(c < samples / 2 ? 98 : 101);
                var terrain = new TerrainPlan(samples, 3.5, bytes, ushort.MaxValue, -100, "fixture");
                var roads = new RoadsPlan(new[] { road });
                if (mappedBridge) roads.SourceLevels = new Dictionary<string, int> { [road.SourceId] = 1 };
                var report = new List<ReportEntry> { new ReportEntry(Outcome.Built, road.Feature, string.Empty) };
                RoadQuays.Apply(roads, catalog, water, terrain, terrain.CopyHeights(), report);
                return (water, terrain, roads, report);
            }

            static RoadSubmission Straight(string name, double x, int level, string prefab) => new RoadSubmission(name, name, name, prefab,
                "start", "end", new RoadPoint(x, -30), new RoadPoint(x, -10), new RoadPoint(x, 10), new RoadPoint(x, 30)) { Level = level };
        }

        private static void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }
    }
}
