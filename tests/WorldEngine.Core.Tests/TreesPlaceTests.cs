using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Trees Layer through the plan seam, on recorded places: trees stand in the real tree
    /// cover and in parks and orchards, never on water, within the density cap, the same for the
    /// same request; a failed cover download is reported and costs no other Layer.
    /// </summary>
    internal static class TreesPlaceTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await InnsbruckForestsGetTreesAndWaterGetsNone();
            checks += await TheCapHoldsAtEveryDensity();
            checks += ThinningIsEvenAcrossTheMap();
            checks += await TheSameRequestGivesTheSameTrees();
            checks += await DavisParksAndOrchardsGetTrees();
            checks += await AFailedCoverDownloadLeavesTheOtherLayersIntact();
            checks += AKeepClearAreaRemovesTheTreesInside();
            Console.WriteLine("Trees place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> InnsbruckForestsGetTreesAndWaterGetsNone()
        {
            TestPlace place = TestPlaces.Innsbruck;
            ImportResult? result = await Plan(place, TreeDensity.Medium, Layer.Terrain, Layer.Water, Layer.Trees);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Innsbruck has no tree plan: " + Reasons(result));
            WaterPlan water = result.Plan.Water ?? throw new Exception("Innsbruck has no water plan: " + Reasons(result));
            MapCoordinateContext context = Context(place);

            Check(trees.Count > 100000, "Innsbruck's wooded mountainsides yield many trees: " + trees.Count);
            int wet = 0;
            for (int i = 0; i < trees.Count; i++) if (water.IsWaterAt(trees.X(i), trees.Z(i))) wet++;
            Check(wet == 0, "no tree stands on the sea, a lake, a river or a canal: " + wet + " do");

            // The forest on the Paschberg south-east of the city is wooded; the old town is not.
            int forest = Near(trees, context, 47.2470, 11.4220, 250);
            int oldTown = Near(trees, context, 47.2685, 11.3935, 250);
            Check(forest > 200, "the Paschberg forest has trees: " + forest);
            Check(oldTown < forest / 10, "the old town has hardly any: " + oldTown + " against " + forest + " in the forest");
            return 4;
        }

        private static async Task<int> TheCapHoldsAtEveryDensity()
        {
            int checks = 0;
            int previous = 0;
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.Innsbruck })
            foreach (TreeDensity density in new[] { TreeDensity.Low, TreeDensity.Medium, TreeDensity.High })
            {
                if (density == TreeDensity.Low) previous = 0;
                ImportResult? result = await Plan(place, density, Layer.Water, Layer.Trees);
                if (result == null) continue;
                TreesPlan trees = result.Plan.Trees ?? throw new Exception("no tree plan: " + Reasons(result));
                int cap = Trees.TreeScatter.Cap(density);
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
                Check(trees.Count <= cap, density + ": " + trees.Count + " trees within the cap of " + cap);
                Check(trees.Count > previous, density + " places more trees than the density below: " + trees.Count + " against " + previous);
                Check(report.Built == trees.Count, density + ": the report counts every tree as built: " + report.Built + " of " + trees.Count);
                ReportEntry? thinned = report.Entries.SingleOrDefault(e => e.Feature == "Trees over the density cap");
                if (trees.Count == cap)
                    Check(thinned != null && thinned.Outcome == Outcome.Skipped && thinned.Reason.Contains(cap.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)),
                        density + ": the thinned trees are reported with the cap: " + Reasons(result));
                Console.WriteLine("  " + place.Name + " trees at " + density + ": " + trees.Count + (thinned != null ? " (" + thinned.Count + " thinned)" : ""));
                // Decision of 2026-11-12: High allows 1.5 million trees at 6 m spacing. Innsbruck's forested mountains fill the cap.
                if (place == TestPlaces.Innsbruck && density == TreeDensity.High)
                    Check(trees.Count == cap, "Innsbruck reaches the High cap: " + trees.Count);
                previous = trees.Count;
                checks += 3;
            }
            Check(Trees.TreeScatter.Cap(TreeDensity.Medium) == 500000, "the default density caps at 500 thousand trees");
            Check(Trees.TreeScatter.Cap(TreeDensity.High) == 1500000, "the High density caps at 1.5 million trees");
            return checks + 2;
        }

        private static int ThinningIsEvenAcrossTheMap()
        {
            // Trees everywhere except a lake in the north-west quadrant: thinning to a third must
            // take the same share from every quadrant, not clear one part of the map.
            const double size = 4000;
            Func<double, double, TreeOrigin?> ground = (x, z) => x < -1000 && z > 1000 ? (TreeOrigin?)null : TreeOrigin.TreeCover;
            var none = new Trees.KeepClear[0];
            Trees.ScatterResult all = Trees.TreeScatter.Scatter(size, 10, int.MaxValue, ground, none, false, CancellationToken.None);
            int cap = all.Trees.Count / 3;
            Trees.ScatterResult thinned = Trees.TreeScatter.Scatter(size, 10, cap, ground, none, false, CancellationToken.None);
            Check(thinned.Trees.Count == cap && thinned.Thinned == all.Trees.Count - cap, "thinning keeps exactly the cap: " + thinned.Trees.Count + " of " + cap);
            int[] before = Quadrants(all.Trees), after = Quadrants(thinned.Trees);
            for (int q = 0; q < 4; q++)
            {
                double share = after[q] / (double)before[q];
                Check(Math.Abs(share - 1d / 3d) < 0.02, "quadrant " + q + " keeps a third of its trees: " + after[q] + " of " + before[q]);
            }
            // Finer: no 500 m block loses much more than the rest.
            Dictionary<(int, int), int> blocksBefore = Blocks(all.Trees), blocksAfter = Blocks(thinned.Trees);
            double worst = blocksBefore.Max(b => Math.Abs((blocksAfter.TryGetValue(b.Key, out int n) ? n : 0) / (double)b.Value - 1d / 3d));
            Check(worst < 0.08, "every 500 m block keeps about a third of its trees; worst off by " + worst.ToString("0.000"));
            return 6;
        }

        private static async Task<int> TheSameRequestGivesTheSameTrees()
        {
            ImportResult? first = await Plan(TestPlaces.Innsbruck, TreeDensity.High, Layer.Water, Layer.Trees);
            ImportResult? second = await Plan(TestPlaces.Innsbruck, TreeDensity.High, Layer.Water, Layer.Trees);
            if (first == null || second == null) return 0;
            TreesPlan a = first.Plan.Trees!, b = second.Plan.Trees!;
            bool same = a.Count == b.Count;
            for (int i = 0; same && i < a.Count; i++)
                same = a.X(i) == b.X(i) && a.Z(i) == b.Z(i) && a.Species(i, TreeSpeciesPlaceTests.InnsbruckSpecies) == b.Species(i, TreeSpeciesPlaceTests.InnsbruckSpecies) && a.RotationRadians(i) == b.RotationRadians(i) && a.Age(i) == b.Age(i);
            Check(same, "planning Innsbruck twice gives the same trees in the same order, with the same looks");
            return 1;
        }

        private static async Task<int> DavisParksAndOrchardsGetTrees()
        {
            TestPlace place = TestPlaces.Davis;
            ImportResult? result = await Plan(place, TreeDensity.Medium, Layer.Water, Layer.Trees);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Davis has no tree plan: " + Reasons(result));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            int parks = report.Entries.Where(e => e.Feature == "Trees in parks" && e.Outcome == Outcome.Built).Sum(e => e.Count);
            int orchards = report.Entries.Where(e => e.Feature == "Trees in orchards" && e.Outcome == Outcome.Built).Sum(e => e.Count);
            Check(parks > 500, "Davis's parks get trees: " + parks);
            Check(orchards > 5000, "the orchards around Davis get trees: " + orchards);
            Console.WriteLine("  Davis trees at Medium: " + trees.Count + " (" + parks + " in parks, " + orchards + " in orchards)");
            // Central Park in downtown Davis.
            Check(Near(trees, Context(place), 38.5456, -121.7446, 60) > 0, "Davis Central Park has trees");
            return 3;
        }

        private static async Task<int> AFailedCoverDownloadLeavesTheOtherLayersIntact()
        {
            TestPlace place = TestPlaces.Innsbruck;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var without = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult expected = await ImportPlanner.PlanAsync(without, recorded, null, CancellationToken.None);
            var with = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Trees }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(with, new FailingSource(recorded, r => r.Identity.Provider.ProviderId.Value == "esa-worldcover"), null, CancellationToken.None);

            Check(result.Plan.Terrain != null && result.Plan.Terrain.HeightsR16.SequenceEqual(expected.Plan.Terrain!.HeightsR16), "the terrain is unchanged: " + Reasons(result));
            Check(result.Plan.Water != null && result.Plan.Water.Bodies.Count == expected.Plan.Water!.Bodies.Count, "the water is unchanged: " + Reasons(result));
            LayerReport trees = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            Check(trees.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Feature == "Tree cover" && e.Reason.Contains("download failed") && e.Reason.Contains("network unreachable")),
                "the report says the tree cover download failed: " + Reasons(result));
            TreesPlan? plan = result.Plan.Trees;
            Check(plan != null && plan.Count > 0 && Enumerable.Range(0, plan.Count).All(i => plan.Origin(i) != TreeOrigin.TreeCover),
                "parks and orchards still get trees: " + (plan?.Count ?? 0));
            return 4;
        }

        private static int AKeepClearAreaRemovesTheTreesInside()
        {
            // A road corridor 20 m wide crossing a forest from west to east.
            var line = new List<Cs2HorizontalCoordinate> { new Cs2HorizontalCoordinate(-1000, 50), new Cs2HorizontalCoordinate(1000, 50) };
            var road = Trees.KeepClear.Corridors("roads", new[] { ((IReadOnlyList<Cs2HorizontalCoordinate>)line, 10d) });
            var square = new Trees.KeepClear("a test square", (x, z) => x > 300 && x < 500 && z > -500 && z < -300);
            Func<double, double, TreeOrigin?> forest = (x, z) => TreeOrigin.TreeCover;
            Trees.ScatterResult open = Trees.TreeScatter.Scatter(2000, 8, int.MaxValue, forest, new Trees.KeepClear[0], false, CancellationToken.None);
            Trees.ScatterResult cleared = Trees.TreeScatter.Scatter(2000, 8, int.MaxValue, forest, new[] { road, square }, false, CancellationToken.None);

            int insideBefore = Enumerable.Range(0, open.Trees.Count).Count(i => Math.Abs(open.Trees.Z(i) - 50) <= 10);
            int insideAfter = Enumerable.Range(0, cleared.Trees.Count).Count(i => Math.Abs(cleared.Trees.Z(i) - 50) <= 10 || square.Contains(cleared.Trees.X(i), cleared.Trees.Z(i)));
            Check(insideBefore > 100 && insideAfter == 0, "no tree stands in the corridor or the square: " + insideAfter + " (were " + insideBefore + " in the corridor)");
            Check(cleared.KeptClear[0] >= insideBefore - 5 && cleared.KeptClear[1] > 300, "each keep-clear area counts what it removed: " + cleared.KeptClear[0] + ", " + cleared.KeptClear[1]);
            Check(cleared.Trees.Count + cleared.KeptClear.Sum() == open.Trees.Count, "trees outside the areas are untouched");
            return 3;
        }

        private static int[] Quadrants(TreesPlan trees)
        {
            var q = new int[4];
            for (int i = 0; i < trees.Count; i++) q[(trees.X(i) < 0 ? 0 : 1) + (trees.Z(i) < 0 ? 0 : 2)]++;
            return q;
        }

        private static Dictionary<(int, int), int> Blocks(TreesPlan trees)
        {
            var blocks = new Dictionary<(int, int), int>();
            for (int i = 0; i < trees.Count; i++)
            {
                var key = ((int)Math.Floor(trees.X(i) / 500), (int)Math.Floor(trees.Z(i) / 500));
                blocks[key] = (blocks.TryGetValue(key, out int n) ? n : 0) + 1;
            }
            return blocks;
        }

        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly Func<Providers.Networking.DownloadRequestSpec, bool> _fails;

            public FailingSource(ISourceData inner, Func<Providers.Networking.DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                _fails(request) ? Task.FromResult(SourceResponse.Failed(null, "network unreachable")) : _inner.FetchAsync(request, token);
        }

        internal static async Task<ImportResult?> Plan(TestPlace place, TreeDensity density, params Layer[] layers)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null)
            {
                Console.WriteLine("SKIP " + place.Name + " trees: no recording at " + TestPlaces.RecordingFolder(place)
                    + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record " + place.Name);
                return null;
            }
            var request = new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres) { TreeDensity = density };
            return await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
        }

        private static int Near(TreesPlan trees, MapCoordinateContext context, double latitude, double longitude, double radius)
        {
            Cs2HorizontalCoordinate p = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
            int n = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                double dx = trees.X(i) - p.X, dz = trees.Z(i) - p.Z;
                if (dx * dx + dz * dz <= radius * radius) n++;
            }
            return n;
        }

        private static MapCoordinateContext Context(TestPlace place) =>
            MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);

        internal static string Reasons(ImportResult result) =>
            string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries.Select(e => l.Layer + " " + e.Outcome + " " + e.Feature + " (" + e.Count + "): " + e.Reason)));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
