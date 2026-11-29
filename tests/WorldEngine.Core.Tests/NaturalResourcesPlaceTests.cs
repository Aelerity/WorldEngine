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
    /// The Natural resources Layer through the plan seam, on recorded places: fertile land on
    /// Davis's cropland and not on water or downtown, forest following the planted trees, ore from
    /// the USGS mineral records in the USA and none placed elsewhere, groundwater beside mapped
    /// water, every resource reported as approximated with its area, and a failed download costing
    /// only its own resource.
    /// </summary>
    internal static class NaturalResourcesPlaceTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += ResourcesAreAppliedAfterTrees();
            checks += await DavisFertileLandIsOnCroplandOnly();
            checks += await SanFranciscoOreComesFromTheMineralRecords();
            checks += await OutsideTheUsaNoOreOrOilIsPlaced(TestPlaces.Innsbruck);
            checks += await OutsideTheUsaNoOreOrOilIsPlaced(TestPlaces.Amsterdam);
            checks += await DavisForestFollowsThePlantedTrees();
            checks += await GroundwaterLiesUnderMappedInlandWater();
            checks += await AFailedMineralDownloadLeavesEverythingElse();
            Console.WriteLine("Natural resources place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int ResourcesAreAppliedAfterTrees()
        {
            List<Layer> order = ImportPlan.ApplyOrder.ToList();
            Check(order.IndexOf(Layer.Trees) < order.IndexOf(Layer.NaturalResources),
                "natural resources are applied after the trees: " + string.Join(", ", order));
            return 1;
        }

        private static async Task<int> DavisFertileLandIsOnCroplandOnly()
        {
            TestPlace place = TestPlaces.Davis;
            ImportResult? result = await Plan(place, Layer.Water, Layer.NaturalResources);
            if (result == null) return 0;
            NaturalResourcesPlan resources = result.Plan.NaturalResources ?? throw new Exception("Davis has no resources plan: " + TreesPlaceTests.Reasons(result));
            MapCoordinateContext context = Context(place);
            WaterPlan water = result.Plan.Water ?? throw new Exception("Davis has no water plan");
            Check(resources.Resolution == 256 && Math.Abs(resources.CellMetres - 56d) < 1e-9, "the grid is the game's 256 cells of 56 m: " + resources.Resolution + ", " + resources.CellMetres);

            ushort[] fertility = resources.Fertility ?? throw new Exception("Davis plans no fertile land: " + TreesPlaceTests.Reasons(result));
            int fertile = fertility.Count(v => v > 0);
            Console.WriteLine("  davis resources: fertile " + fertile + " of " + fertility.Length + " cells");
            Check(fertile > fertility.Length / 4, "Davis is ringed by fertile cropland: " + fertile + " of " + fertility.Length + " cells");
            Check(At(resources, fertility, context, 38.5880, -121.8080) >= 5000, "the fields north-west of Davis are fertile: " + At(resources, fertility, context, 38.5880, -121.8080));
            Check(At(resources, fertility, context, 38.5440, -121.7400) == 0, "downtown Davis is not fertile: " + At(resources, fertility, context, 38.5440, -121.7400));
            Check(fertility.All(v => v <= 10000), "no cell holds more than the game's 10,000");

            int wet = 0;
            for (int y = 0; y < resources.Resolution; y++)
                for (int x = 0; x < resources.Resolution; x++)
                {
                    (double cx, double cz) = resources.CellCentre(x, y);
                    if (water.IsWaterAt(cx, cz) && fertility[y * resources.Resolution + x] > 0) wet++;
                }
            Check(wet == 0, "no fertile land on water: " + wet + " cells");

            ReportEntry entry = Entry(result, "Fertile land");
            Console.WriteLine("  davis fertile land: " + entry.Reason);
            Check(entry.Outcome == Outcome.Approximated && entry.Count == fertile && entry.Reason.Contains("km²"),
                "fertile land is reported as approximated with its cells and area: " + entry.Outcome + " " + entry.Count + " " + entry.Reason);
            return 7;
        }

        private static async Task<int> SanFranciscoOreComesFromTheMineralRecords()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            ImportResult? result = await Plan(place, Layer.NaturalResources);
            if (result == null) return 0;
            NaturalResourcesPlan resources = result.Plan.NaturalResources ?? throw new Exception("San Francisco has no resources plan: " + TreesPlaceTests.Reasons(result));
            ushort[] ore = resources.Ore ?? throw new Exception("San Francisco plans no ore: " + TreesPlaceTests.Reasons(result));
            int oreCells = ore.Count(v => v > 0);
            ReportEntry entry = Entry(result, "Ore");
            Console.WriteLine("  san-francisco resources: ore " + oreCells + " cells; " + entry.Count + " record(s): " + entry.Reason);
            // The USGS records quarries and mercury, gold and manganese occurrences within the map.
            Check(entry.Outcome == Outcome.Approximated && entry.Count >= 3 && entry.Reason.Contains("USGS") && entry.Reason.Contains("km²"),
                "ore is reported as approximated from the USGS mineral records with its area: " + entry.Outcome + " " + entry.Count + " " + entry.Reason);
            Check(oreCells >= entry.Count && oreCells < 2000, "each record is a small deposit of a few cells: " + oreCells + " cells for " + entry.Count + " records");
            ReportEntry oil = Entry(result, "Oil");
            Check(oil.Outcome == Outcome.Skipped && oil.Reason.Contains("none placed") && resources.Oil != null && resources.Oil.All(v => v == 0),
                "the USGS records no oil in San Francisco, so none is placed: " + oil.Outcome + " " + oil.Reason);
            return 3;
        }

        private static async Task<int> OutsideTheUsaNoOreOrOilIsPlaced(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var requests = new List<string>();
            var source = new WatchingSource(recorded, requests);
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.NaturalResources }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            NaturalResourcesPlan resources = result.Plan.NaturalResources ?? throw new Exception(place.Name + " has no resources plan: " + TreesPlaceTests.Reasons(result));
            foreach (string name in new[] { "Ore", "Oil" })
            {
                ReportEntry entry = Entry(result, name);
                Check(entry.Outcome == Outcome.Skipped && entry.Reason.Contains("no free worldwide source") && entry.Reason.Contains("none placed"),
                    place.Name + ": " + name + " is skipped, there is no free worldwide source: " + entry.Outcome + " " + entry.Reason);
            }
            Check(resources.Ore != null && resources.Ore.All(v => v == 0) && resources.Oil != null && resources.Oil.All(v => v == 0),
                place.Name + ": no ore or oil is invented");
            Check(!requests.Any(p => p == "usgs-mrds"), place.Name + ": the USGS mineral records are not asked outside the USA: " + string.Join(", ", requests.Distinct()));
            return 4;
        }

        private static async Task<int> DavisForestFollowsThePlantedTrees()
        {
            TestPlace place = TestPlaces.Davis;
            ImportResult? result = await Plan(place, Layer.Water, Layer.Roads, Layer.Trees, Layer.NaturalResources);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Davis has no trees: " + TreesPlaceTests.Reasons(result));
            NaturalResourcesPlan resources = result.Plan.NaturalResources ?? throw new Exception("Davis has no resources plan");
            ReportEntry forest = Entry(result, "Forest");
            Console.WriteLine("  davis resources: forest from " + trees.Count + " trees in " + resources.ForestCells + " cells");
            Check(resources.ForestTrees == trees.Count && trees.Count > 1000 && resources.ForestCells > 100,
                "forest is the planted trees: " + resources.ForestTrees + " of " + trees.Count + " trees, " + resources.ForestCells + " cells");
            Check(forest.Outcome == Outcome.Approximated && forest.Count == trees.Count && forest.Reason.Contains("km²"),
                "forest is reported as approximated with the trees and their area: " + forest.Outcome + " " + forest.Count + " " + forest.Reason);

            ImportResult? bare = await Plan(place, Layer.NaturalResources);
            if (bare == null) return 2;
            ReportEntry none = Entry(bare, "Forest");
            Check(none.Outcome == Outcome.Skipped && none.Reason.Contains("Trees Layer"), "without the Trees Layer there is no forest, and the report says why: " + none.Reason);
            return 3;
        }

        private static async Task<int> GroundwaterLiesUnderMappedInlandWater()
        {
            int checks = 0;
            foreach (TestPlace place in new[] { TestPlaces.Amsterdam, TestPlaces.SanFrancisco })
            {
                // With the terrain, as the player imports it: the inland water then has its depths.
                ImportResult? result = await Plan(place, Layer.Terrain, Layer.Water, Layer.NaturalResources);
                if (result == null) continue;
                NaturalResourcesPlan resources = result.Plan.NaturalResources ?? throw new Exception(place.Name + " has no resources plan");
                ushort[] ground = resources.GroundWater ?? throw new Exception(place.Name + " plans no groundwater: " + TreesPlaceTests.Reasons(result));
                WaterPlan water = result.Plan.Water!;
                int under = 0, underFull = 0, sea = 0, seaWet = 0;
                for (int y = 0; y < resources.Resolution; y++)
                    for (int x = 0; x < resources.Resolution; x++)
                    {
                        (double cx, double cz) = resources.CellCentre(x, y);
                        int v = ground[y * resources.Resolution + x];
                        if (water.IsSeaAt(cx, cz)) { sea++; if (v > 0) seaWet++; }
                        else if (water.IsWaterAt(cx, cz)) { under++; if (v == NaturalResourcesPlan.MaximumAmount) underFull++; }
                    }
                int cells = ground.Count(v => v > 0);
                Console.WriteLine("  " + place.Name + " resources: groundwater " + cells + " cells; " + underFull + " of " + under + " inland water cells full; " + seaWet + " of " + sea + " sea cells");
                Check(under > 0 && underFull == under, place.Name + ": groundwater is full under the lakes, rivers and canals: " + underFull + " of " + under);
                Check(seaWet == 0, place.Name + ": no groundwater under the sea: " + seaWet + " of " + sea);
                // Amsterdam's polders are laced with canals and ditches; San Francisco's hills hold little inland water.
                if (place == TestPlaces.Amsterdam) Check(cells > ground.Length / 2, "amsterdam: groundwater under most of the canal city: " + cells + " of " + ground.Length);
                else Check(cells < ground.Length / 4, place.Name + ": groundwater stays near the few lakes and creeks: " + cells + " of " + ground.Length);
                ReportEntry entry = Entry(result, "Groundwater");
                Check(entry.Outcome == Outcome.Approximated && entry.Count == cells && entry.Reason.Contains("km²"),
                    place.Name + ": groundwater is reported as approximated with its cells and area: " + entry.Outcome + " " + entry.Count + " " + entry.Reason);
                checks += 4;
            }
            return checks;
        }

        private static async Task<int> AFailedMineralDownloadLeavesEverythingElse()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Water, Layer.Ground, Layer.NaturalResources }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new FailingSource(recorded, MineralProvider), null, CancellationToken.None);
            NaturalResourcesPlan resources = result.Plan.NaturalResources ?? throw new Exception("Davis has no resources plan: " + TreesPlaceTests.Reasons(result));
            foreach (string name in new[] { "Ore", "Oil" })
            {
                ReportEntry entry = Entry(result, name);
                Check(entry.Outcome == Outcome.Skipped && entry.Reason.Contains("network unreachable"), name + " is skipped with the failed download: " + entry.Reason);
            }
            Check(resources.Ore == null && resources.Oil == null, "the game's own ore and oil are left alone when the records could not be read");
            Check(result.Plan.Water != null && result.Plan.Ground != null && NaturalResourcesPlan.CellsWith(resources.Fertility) > 0 && resources.GroundWater != null,
                "the water, the ground paint, fertile land and groundwater still plan: " + TreesPlaceTests.Reasons(result));
            return 4;
        }

        private const string MineralProvider = "usgs-mrds";

        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly string _provider;

            public FailingSource(ISourceData inner, string provider) { _inner = inner; _provider = provider; }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                request.Identity.Provider.ProviderId.Value == _provider ? Task.FromResult(SourceResponse.Failed(null, "network unreachable")) : _inner.FetchAsync(request, token);
        }

        private sealed class WatchingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly List<string> _providers;

            public WatchingSource(ISourceData inner, List<string> providers) { _inner = inner; _providers = providers; }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token)
            {
                lock (_providers) _providers.Add(request.Identity.Provider.ProviderId.Value);
                return _inner.FetchAsync(request, token);
            }
        }

        internal static ReportEntry Entry(ImportResult result, string feature) =>
            result.Report.Layers.Single(l => l.Layer == Layer.NaturalResources).Entries.SingleOrDefault(e => e.Feature == feature)
            ?? throw new Exception("no report entry " + feature + ": " + TreesPlaceTests.Reasons(result));

        /// <summary>The planned value of the cell holding a point.</summary>
        private static int At(NaturalResourcesPlan plan, ushort[] values, MapCoordinateContext context, double latitude, double longitude)
        {
            Cs2HorizontalCoordinate p = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
            int x = (int)Math.Floor((p.X + plan.MapSizeMetres / 2) / plan.CellMetres), y = (int)Math.Floor((p.Z + plan.MapSizeMetres / 2) / plan.CellMetres);
            return values[y * plan.Resolution + x];
        }

        private static async Task<ImportResult?> Plan(TestPlace place, params Layer[] layers)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return null;
            var request = new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres) { RoadCatalogue = RoadsLayerTests.FixtureCatalogue() };
            return await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
        }

        private static MapCoordinateContext Context(TestPlace place) =>
            MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
