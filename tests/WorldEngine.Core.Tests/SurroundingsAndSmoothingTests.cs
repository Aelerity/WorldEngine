using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Copernicus;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The terrain around the playable square (the game's world heightmap) and the smoothing setting.
    /// </summary>
    internal static class SurroundingsAndSmoothingTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += SmoothingCalmsNoisyGround();
            checks += SmoothingKeepsFlatGroundFlat();
            checks += await DavisSurroundingsJoinThePlayableSquareWithoutAStep();
            checks += await LowerInlandSurroundingsAreNotFlattened();
            checks += await FailedSurroundingsDownloadKeepsThePlayableTerrain();
            checks += await SanFranciscoSurroundingsHoldTheOceanAndTheEastBayHills();
            Console.WriteLine("Surroundings and smoothing tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int SmoothingCalmsNoisyGround()
        {
            // A 3.5 m grid of gently rolling ground with up to +-1.5 m of noise, like blocky source data.
            const int size = 256;
            const double spacing = 3.5d;
            var random = new Random(37);
            float[] values = new float[size * size];
            for (int row = 0; row < size; row++)
                for (int column = 0; column < size; column++)
                    values[row * size + column] = (float)(30d + 8d * Math.Sin(row / 60d) + (random.NextDouble() * 3d - 1.5d));
            var noisy = new TerrainGrid(size, size, spacing, values);

            double before = Roughness(noisy);
            double off = Roughness(TerrainSmoothing.Apply(noisy, Smoothing.Off, 30d));
            double light = Roughness(TerrainSmoothing.Apply(noisy, Smoothing.Light, 30d));
            double strong = Roughness(TerrainSmoothing.Apply(noisy, Smoothing.Strong, 30d));

            Check(off == before, "smoothing off leaves the heights as they are");
            Check(light < before * 0.5d, "light smoothing at least halves the local roughness: " + before + " -> " + light);
            Check(strong < light, "strong smoothing calms the ground more than light: " + light + " -> " + strong);
            return 3;
        }

        private static int SmoothingKeepsFlatGroundFlat()
        {
            const int size = 128;
            float[] values = Enumerable.Repeat(12.3f, size * size).ToArray();
            var flat = new TerrainGrid(size, size, 3.5d, values);
            foreach (Smoothing level in new[] { Smoothing.Light, Smoothing.Strong })
            {
                TerrainGrid smoothed = TerrainSmoothing.Apply(flat, level, 30d);
                for (int row = 0; row < size; row++)
                    for (int column = 0; column < size; column++)
                        Check(smoothed[row, column] == 12.3f, level + " smoothing keeps flat ground exactly flat");
            }
            return 2;
        }

        private static async Task<int> DavisSurroundingsJoinThePlayableSquareWithoutAStep()
        {
            ISourceData? recorded = OpenDavis("Davis surroundings");
            if (recorded == null) return 0;

            // A world area three times the playable width shows the size comes from the request.
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain },
                TestPlaces.Davis.MapSizeMetres, 1d, surroundingsSizeMetres: 3d * TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);

            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Terrain);
            Check(report.Skipped == 0, "Davis terrain and surroundings are built: " + string.Join("; ", report.Entries.Select(e => e.Feature + " " + e.Reason)));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Davis terrain plan is missing.");
            SurroundingsPlan surroundings = terrain.Surroundings ?? throw new Exception("Davis surroundings are missing.");

            Check(surroundings.Resolution == terrain.Resolution, "the surroundings grid has the playable grid's resolution, as the game requires");
            Check(Math.Abs(surroundings.SizeMetres - 3d * 14336d) < 1e-6, "the surroundings span the requested world width: " + surroundings.SizeMetres);

            // Walk the playable border; the first surroundings sample outside it must continue the edge.
            double half = terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d;
            double worldSpacing = surroundings.SizeMetres / (surroundings.Resolution - 1);
            int n = surroundings.Resolution;
            double worst = 0d;
            for (int i = 0; i < 64; i++)
            {
                double along = -half + (i + 0.5d) / 64d * 2d * half;
                worst = Math.Max(worst, StepAt(terrain, surroundings, along, half, worldSpacing, east: true));
                worst = Math.Max(worst, StepAt(terrain, surroundings, along, half, worldSpacing, east: false));
            }
            Check(worst < 0.5d, "no step where the surroundings meet the playable square (worst " + worst + " m)");

            // Far from the border the surroundings are real ground, not a copy of the edge: the
            // world square reaches the foothills of the Coast Ranges west of Davis.
            float farMax = float.MinValue;
            for (int row = 0; row < n; row += 16)
                for (int column = 0; column < n / 8; column += 4)
                    farMax = Math.Max(farMax, surroundings.HeightMetres(row, column));
            Check(farMax > 100f, "the far west of the surroundings rises into the hills: " + farMax + " m");
            Check(surroundings.HeightScaleMetres == terrain.HeightScaleMetres && surroundings.HeightOffsetMetres == terrain.HeightOffsetMetres,
                "both heightmaps share one vertical fit");
            return 6;
        }

        /// <summary>
        /// Review m4: Davis is inland, and the Sacramento valley and delta in its surroundings lie
        /// lower than the playable square. They keep their shape instead of being held at the bottom
        /// of the height range as one flat plateau, and nothing is below the range.
        /// </summary>
        private static async Task<int> LowerInlandSurroundingsAreNotFlattened()
        {
            ISourceData? recorded = OpenDavis("Davis lower surroundings");
            if (recorded == null) return 0;
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain },
                TestPlaces.Davis.MapSizeMetres, surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(TestPlaces.Davis));
            TerrainPlan terrain = (await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None)).Plan.Terrain
                ?? throw new Exception("Davis terrain plan is missing.");
            SurroundingsPlan surroundings = terrain.Surroundings ?? throw new Exception("Davis surroundings are missing.");
            int n = surroundings.Resolution, atBottom = 0, total = 0;
            float playableLowest = float.MaxValue, surroundingsLowest = float.MaxValue;
            for (int row = 0; row < n; row += 4)
                for (int column = 0; column < n; column += 4)
                {
                    float h = surroundings.HeightMetres(row, column);
                    surroundingsLowest = Math.Min(surroundingsLowest, h);
                    if (h <= surroundings.HeightOffsetMetres + 0.05f) atBottom++;
                    total++;
                }
            for (int row = 0; row < terrain.Resolution; row += 4)
                for (int column = 0; column < terrain.Resolution; column += 4)
                    playableLowest = Math.Min(playableLowest, terrain.HeightMetres(row, column));
            Check(surroundingsLowest < playableLowest - 1f, "the surroundings reach lower than the playable square: " + surroundingsLowest + " m against " + playableLowest + " m");
            Check(atBottom < total / 1000 + 1, "no plateau at the bottom of the range: " + atBottom + " of " + total + " samples sit there");
            return 2;
        }

        private static async Task<int> FailedSurroundingsDownloadKeepsThePlayableTerrain()
        {
            ISourceData? recorded = OpenDavis("Davis failed surroundings");
            if (recorded == null) return 0;

            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain }, TestPlaces.Davis.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(TestPlaces.Davis));
            ImportResult result = await ImportPlanner.PlanAsync(request, new NoGlo90(recorded), null, CancellationToken.None);

            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("the playable terrain was lost with the surroundings");
            Check(terrain.Surroundings == null, "failed surroundings leave no surroundings heightmap");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Terrain);
            Check(report.Built == 1, "the playable elevation is still built");
            ReportEntry skipped = report.Entries.Single(e => e.Outcome == Outcome.Skipped);
            Check(skipped.Reason.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0,
                "the surroundings skip names the failed download: " + skipped.Reason);
            return 3;
        }

        /// <summary>
        /// The San Francisco world square: the Pacific to the west is at sea level, the hills
        /// across the bay to the east rise above 300 m, and the surroundings meet the playable
        /// square without a step.
        /// </summary>
        private static async Task<int> SanFranciscoSurroundingsHoldTheOceanAndTheEastBayHills()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place));
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("San Francisco terrain plan is missing: " + result.Report.ToText());
            SurroundingsPlan surroundings = terrain.Surroundings ?? throw new Exception("San Francisco surroundings are missing: " + result.Report.ToText());
            int n = surroundings.Resolution;

            // The westmost eighth of the world square, level with the city, is open Pacific
            // (further north it reaches the Marin coast).
            double westSum = 0d; int westCount = 0;
            for (int row = 3 * n / 8; row < 5 * n / 8; row += 8)
                for (int column = 0; column < n / 8; column += 8) { westSum += surroundings.HeightMetres(row, column); westCount++; }
            double westMean = westSum / westCount;
            Check(westMean < 1d, "the far west of the San Francisco surroundings is the ocean: mean " + westMean.ToString("0.0") + " m");

            // 14 to 21 km east of the city, across the bay: the Berkeley and Oakland hills.
            float eastMax = float.MinValue;
            for (int row = n / 4; row < 5 * n / 8; row += 4)
                for (int column = 3 * n / 4; column < 7 * n / 8; column += 4) eastMax = Math.Max(eastMax, surroundings.HeightMetres(row, column));
            Check(eastMax > 300f, "the East Bay hills rise above 300 m in the surroundings: " + eastMax + " m");

            double half = terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d;
            double worldSpacing = surroundings.SizeMetres / (surroundings.Resolution - 1);
            double worst = 0d;
            for (int i = 0; i < 64; i++)
            {
                double along = -half + (i + 0.5d) / 64d * 2d * half;
                worst = Math.Max(worst, StepAt(terrain, surroundings, along, half, worldSpacing, east: true));
                worst = Math.Max(worst, StepAt(terrain, surroundings, along, half, worldSpacing, east: false));
            }
            Check(worst < 0.5d, "no step where the San Francisco surroundings meet the playable square (worst " + worst.ToString("0.00") + " m)");
            return 3;
        }

        private static double StepAt(TerrainPlan terrain, SurroundingsPlan surroundings, double along, double half, double worldSpacing, bool east)
        {
            // The first surroundings sample outside the east (or north) border, against the playable
            // height on the border straight across from it.
            double worldHalf = surroundings.SizeMetres / 2d;
            int outside = (int)Math.Ceiling((half + worldHalf) / worldSpacing) + 1;
            int alongWorld = (int)Math.Round((along + worldHalf) / worldSpacing);
            float beyond = east
                ? surroundings.HeightMetres(surroundings.Resolution - 1 - alongWorld, outside)
                : surroundings.HeightMetres(surroundings.Resolution - 1 - outside, alongWorld);
            double alongExact = -worldHalf + alongWorld * worldSpacing;
            double edge = east ? PlayableAt(terrain, half, half, alongExact) : PlayableAt(terrain, half, alongExact, half);
            return Math.Abs(beyond - edge);
        }

        /// <summary>Bilinear playable height at CS2 position (x east, z north) inside the playable square.</summary>
        private static double PlayableAt(TerrainPlan terrain, double half, double x, double z)
        {
            int last = terrain.Resolution - 1;
            double column = Math.Min(last, Math.Max(0d, (x + half) / terrain.GridSpacingMetres));
            double row = Math.Min(last, Math.Max(0d, (half - z) / terrain.GridSpacingMetres));
            int c0 = Math.Min(last - 1, (int)column), r0 = Math.Min(last - 1, (int)row);
            double tc = column - c0, tr = row - r0;
            double north = terrain.HeightMetres(r0, c0) * (1 - tc) + terrain.HeightMetres(r0, c0 + 1) * tc;
            double south = terrain.HeightMetres(r0 + 1, c0) * (1 - tc) + terrain.HeightMetres(r0 + 1, c0 + 1) * tc;
            return north * (1 - tr) + south * tr;
        }

        private static double Roughness(TerrainGrid grid)
        {
            // Mean distance of each sample from the average of its four neighbours.
            double sum = 0d;
            int count = 0;
            for (int row = 1; row < grid.Height - 1; row++)
                for (int column = 1; column < grid.Width - 1; column++)
                {
                    double around = (grid[row - 1, column] + grid[row + 1, column] + grid[row, column - 1] + grid[row, column + 1]) / 4d;
                    sum += Math.Abs(grid[row, column] - around);
                    count++;
                }
            return sum / count;
        }

        // A missing recording is printed and listed as skipped by OpenRecording.
        private static ISourceData? OpenDavis(string test) => TestPlaces.OpenRecording(TestPlaces.Davis);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        /// <summary>The Davis recording with every Copernicus GLO-90 download failing.</summary>
        private sealed class NoGlo90 : ISourceData
        {
            private readonly ISourceData _inner;
            public NoGlo90(ISourceData inner) { _inner = inner; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                string glo90 = new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo90).Descriptor.DatasetId.Value;
                return request.Identity.Provider.DatasetId.Value == glo90
                    ? Task.FromResult(SourceResponse.Failed(null, "network unreachable"))
                    : _inner.FetchAsync(request, token);
            }
        }
    }
}
