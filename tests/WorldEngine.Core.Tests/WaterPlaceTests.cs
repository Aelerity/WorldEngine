using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The sea through the plan seam, on recorded places: San Francisco gets a sea over the bay and
    /// the Golden Gate and none on its hills, the sea floor is carved below sea level while the land
    /// stays above it, Davis gets no sea, and a failed water download leaves the terrain as it was.
    /// </summary>
    internal static class WaterPlaceTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await FailedWaterDownloadIsReportedNotThrown();
            checks += await SanFranciscoHasSeaOverTheBayAndNoneOnTheHills();
            checks += await SanFranciscoSeaFloorIsCarvedAndTheLandStaysDry();
            checks += await DavisGetsNoSea();
            checks += await FailedWaterDownloadLeavesSanFranciscoTerrainIntact();
            Console.WriteLine("Water place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> FailedWaterDownloadIsReportedNotThrown()
        {
            var request = new ImportRequest(TestPlaces.SanFrancisco.Latitude, TestPlaces.SanFrancisco.Longitude, new[] { Layer.Terrain, Layer.Water }, TestPlaces.SanFrancisco.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new FailingSource(null, _ => true), null, CancellationToken.None);

            Check(result.Plan.Water == null, "a failed water download leaves the water plan empty");
            LayerReport water = result.Report.Layers.Single(l => l.Layer == Layer.Water);
            ReportEntry sea = water.Entries.Single(e => e.Feature == "Sea");
            Check(sea.Outcome == Outcome.Skipped && sea.Reason.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0,
                "the sea is skipped with the failed download as the reason: " + sea.Reason);
            return 2;
        }

        private static async Task<int> SanFranciscoHasSeaOverTheBayAndNoneOnTheHills()
        {
            Planned? planned = await Plan(TestPlaces.SanFrancisco, null);
            if (planned == null) return 0;
            WaterPlan water = planned.Water;

            Check(water.HasSea, "San Francisco has a sea");
            ReportEntry sea = planned.Report.Entries.Single(e => e.Feature == "Sea");
            Check(sea.Outcome == Outcome.Built, "the sea is reported as built: " + sea.Outcome + " " + sea.Reason);

            var context = Context(TestPlaces.SanFrancisco);
            Check(IsSea(water, context, 37.8300, -122.3550), "open bay between Treasure Island and Albany is sea");
            Check(IsSea(water, context, 37.8150, -122.4000), "the bay off Pier 39 is sea");
            Check(IsSea(water, context, 37.8240, -122.4790), "the Golden Gate under the bridge is sea");
            Check(!IsSea(water, context, 37.7544, -122.4477), "Twin Peaks is not sea");
            Check(!IsSea(water, context, 37.7383, -122.4535), "Mount Davidson is not sea");
            Check(!IsSea(water, context, 37.7432, -122.4148), "Bernal Heights is not sea");
            Check(!IsSea(water, context, 37.8024, -122.4058), "Telegraph Hill is not sea");

            int seaCells = 0;
            for (int row = 0; row < water.Resolution; row++)
                for (int column = 0; column < water.Resolution; column++)
                    if (water.IsSea(row, column)) seaCells++;
            double share = (double)seaCells / ((double)water.Resolution * water.Resolution);
            Check(share > 0.15 && share < 0.7, "the bay and strait are a large part of the map but not most of it: " + share.ToString("P1"));
            return 10;
        }

        private static async Task<int> SanFranciscoSeaFloorIsCarvedAndTheLandStaysDry()
        {
            Planned? planned = await Plan(TestPlaces.SanFrancisco, null);
            if (planned == null) return 0;
            TerrainPlan terrain = planned.Terrain;
            WaterPlan water = planned.Water;

            int sea = 0, shallowSea = 0, land = 0, floodedLand = 0;
            float deepest = 0f;
            for (int row = 0; row < terrain.Resolution; row += 5)
                for (int column = 0; column < terrain.Resolution; column += 5)
                {
                    float h = terrain.HeightMetres(row, column);
                    if (water.IsSeaAt(TerrainX(terrain, column), TerrainZ(terrain, row)))
                    {
                        sea++;
                        if (h > -0.5f) shallowSea++;
                        deepest = Math.Min(deepest, h);
                    }
                    else if (!water.IsWaterAt(TerrainX(terrain, column), TerrainZ(terrain, row)))
                    {
                        // Lakes and river channels have beds of their own; everything else is land.
                        land++;
                        if (h <= 0f) floodedLand++;
                    }
                }
            Check(sea > 0 && shallowSea == 0, "every sea cell ends below sea level: " + shallowSea + " of " + sea + " are not");
            Check(deepest < -5f, "the sea floor deepens away from the shore: deepest " + deepest + " m");
            Check(land > 0 && floodedLand == 0, "no land outside the sea lies at or below sea level: " + floodedLand + " of " + land);
            return 3;
        }

        private static async Task<int> DavisGetsNoSea()
        {
            Planned? planned = await Plan(TestPlaces.Davis, null);
            if (planned == null) return 0;
            Check(!planned.Water.HasSea, "inland Davis has no sea");
            ReportEntry sea = planned.Report.Entries.Single(e => e.Feature == "Sea");
            Check(sea.Outcome == Outcome.Skipped && sea.Reason.IndexOf("no sea", StringComparison.OrdinalIgnoreCase) >= 0,
                "Davis reports no sea in the map area: " + sea.Outcome + " " + sea.Reason);
            return 2;
        }

        private static async Task<int> FailedWaterDownloadLeavesSanFranciscoTerrainIntact()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.SanFrancisco);
            if (recorded == null) return Skip(TestPlaces.SanFrancisco);
            var place = TestPlaces.SanFrancisco;

            // Terrain alone sends no water requests: the coast is judged from elevation, as when the water download fails.
            var terrainOnly = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain }, place.MapSizeMetres);
            TerrainPlan expected = (await ImportPlanner.PlanAsync(terrainOnly, recorded, null, CancellationToken.None)).Plan.Terrain
                ?? throw new Exception("San Francisco terrain plan is missing.");

            var withWater = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(withWater, new FailingSource(recorded, IsWaterRequest), null, CancellationToken.None);
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("a failed water download must not cost the terrain");

            Check(terrain.HeightsR16.SequenceEqual(expected.HeightsR16) && terrain.HeightScaleMetres == expected.HeightScaleMetres
                && terrain.HeightOffsetMetres == expected.HeightOffsetMetres, "the terrain is the uncarved terrain, fitted for the coast");
            ReportEntry sea = result.Report.Layers.Single(l => l.Layer == Layer.Water).Entries.Single(e => e.Feature == "Sea");
            Check(sea.Outcome == Outcome.Skipped && sea.Reason.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0,
                "the report says the water download failed: " + sea.Reason);
            return 2;
        }

        private static bool IsWaterRequest(DownloadRequestSpec request) =>
            request.Identity.Provider.ProviderId.Value.IndexOf("openfreemap", StringComparison.OrdinalIgnoreCase) >= 0;

        private static MapCoordinateContext Context(TestPlace place) =>
            MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);

        private static bool IsSea(WaterPlan water, MapCoordinateContext context, double latitude, double longitude)
        {
            Cs2HorizontalCoordinate p = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
            return water.IsSeaAt(p.X, p.Z);
        }

        // Terrain sample positions: row 0 is the north edge, column 0 the west edge, samples on both edges.
        private static double TerrainX(TerrainPlan terrain, int column) =>
            -terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d + column * terrain.GridSpacingMetres;

        private static double TerrainZ(TerrainPlan terrain, int row) =>
            terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d - row * terrain.GridSpacingMetres;

        private static async Task<Planned?> Plan(TestPlace place, ISourceData? source)
        {
            source ??= TestPlaces.OpenRecording(place);
            if (source == null)
            {
                Skip(place);
                return null;
            }
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Water);
            string reasons = string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Select(e => e.Feature + ": " + e.Reason));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception(place.Name + " terrain plan is missing: " + reasons);
            WaterPlan water = result.Plan.Water ?? throw new Exception(place.Name + " water plan is missing: " + reasons);
            return new Planned(terrain, water, report);
        }

        private static int Skip(TestPlace place)
        {
            Console.WriteLine("SKIP " + place.Name + " water: no recording at " + TestPlaces.RecordingFolder(place)
                + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record " + place.Name);
            return 0;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class Planned
        {
            public Planned(TerrainPlan terrain, WaterPlan water, LayerReport report) { Terrain = terrain; Water = water; Report = report; }
            public TerrainPlan Terrain { get; }
            public WaterPlan Water { get; }
            public LayerReport Report { get; }
        }

        /// <summary>Fails the requests <c>fails</c> picks, as a download with no answer; passes the rest to <c>inner</c>.</summary>
        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData? _inner;
            private readonly Func<DownloadRequestSpec, bool> _fails;

            public FailingSource(ISourceData? inner, Func<DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token) =>
                _inner == null || _fails(request)
                    ? Task.FromResult(SourceResponse.Failed(null, "network unreachable"))
                    : _inner.FetchAsync(request, token);
        }
    }
}
