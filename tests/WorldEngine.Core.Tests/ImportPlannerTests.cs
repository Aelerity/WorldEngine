using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Tests through the plan seam: an Import request plus source data in, an Import plan plus an
    /// Import report out.
    /// </summary>
    internal static class ImportPlannerTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await FailedElevationDownloadIsReportedNotThrown();
            checks += await DavisTerrainCoversThePlayableSquare();
            checks += ScaleOutsideTheSupportedRangeIsRejected();
            checks += await DavisAtTwoScalesCoversTheExpectedRealWorldWidth();
            Console.WriteLine("Import planner tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> FailedElevationDownloadIsReportedNotThrown()
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain }, TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new UnreachableSourceData(), null, CancellationToken.None);

            Check(result.Plan.Terrain == null, "a failed elevation download leaves the terrain plan empty");
            LayerReport terrain = result.Report.Layers.Single(l => l.Layer == Layer.Terrain);
            Check(terrain.Built == 0 && terrain.Skipped == 1, "the terrain Layer is reported as skipped");
            Check(terrain.Entries.Single().Reason.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0,
                "the skip reason names the failed download: " + terrain.Entries.Single().Reason);
            Check(result.Timing != null && result.Timing.Planning.Keys.SequenceEqual(new[] { Layer.Terrain }),
                "timing includes attempted Layers even when the source fails");
            var report = result.Report.WithTiming(result.Timing!, new System.Collections.Generic.Dictionary<Layer, TimeSpan>(), TimeSpan.FromSeconds(2));
            Check(report.ToText().Contains("Layer                  Planning") && report.ToSummaryText(0).EndsWith("Total  2.0 s\n", StringComparison.Ordinal),
                "the full and panel reports end with the timing table");
            Check(report.ToJson().Contains("\"totalSeconds\":2"), "the saved JSON also carries timing");
            return 6;
        }

        private static async Task<int> DavisTerrainCoversThePlayableSquare()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null)
            {
                Console.WriteLine("SKIP Davis terrain: no recording at " + TestPlaces.RecordingFolder(TestPlaces.Davis)
                    + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record davis");
                return 0;
            }

            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain }, TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);

            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Terrain);
            Check(report.Built == 1 && report.Skipped == 0, "Davis terrain is built: " + string.Join("; ", report.Entries.Select(e => e.Reason)));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Davis terrain plan is missing.");

            Check(terrain.Resolution == 4096, "the terrain grid is the game's 4096 x 4096 heightmap");
            Check(Math.Abs(terrain.GridSpacingMetres * (terrain.Resolution - 1) - 14336d) < 1e-6,
                "the grid spans the 14336 m playable square in CS2 metres (spacing " + terrain.GridSpacingMetres + ")");

            // Davis sits on the flat Sacramento Valley floor, roughly 5 to 40 m above sea level.
            float min = float.MaxValue, max = float.MinValue;
            for (int row = 0; row < terrain.Resolution; row += 7)
                for (int column = 0; column < terrain.Resolution; column += 7)
                {
                    float h = terrain.HeightMetres(row, column);
                    if (h < min) min = h;
                    if (h > max) max = h;
                }
            Check(min > -5f && max < 80f, "Davis heights are plausible: " + min + " to " + max + " m");
            Check(max - min > 3f, "Davis has some relief rather than a flat plate: " + min + " to " + max + " m");
            return 5;
        }

        private static int ScaleOutsideTheSupportedRangeIsRejected()
        {
            foreach (double scale in new[] { 0.2, 5d })
            {
                string? message = null;
                try
                {
                    new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain }, TestPlaces.Davis.MapSizeMetres, scale);
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    message = ex.Message;
                }
                Check(message != null && message.Contains("25%") && message.Contains("400%"),
                    "a scale of " + scale + " is rejected with the supported range in the message: " + message);
            }
            Check(new ImportRequest(0, 0, new[] { Layer.Terrain }, 14336d, 0.25).RealWorldWidthMetres == 57344d,
                "at 25% the 14336 m map covers 57.344 km of the real world");
            Check(new ImportRequest(0, 0, new[] { Layer.Terrain }, 14336d, 4d).RealWorldWidthMetres == 3584d,
                "at 400% the 14336 m map covers 3.584 km of the real world");
            return 4;
        }

        private static async Task<int> DavisAtTwoScalesCoversTheExpectedRealWorldWidth()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null)
            {
                Console.WriteLine("SKIP Davis at two scales: no recording at " + TestPlaces.RecordingFolder(TestPlaces.Davis));
                return 0;
            }

            TerrainPlan full = await PlanDavisTerrain(recorded, 1d);
            TerrainPlan doubled = await PlanDavisTerrain(recorded, 2d);
            double spacing = TestPlaces.Davis.MapSizeMetres / (full.Resolution - 1);
            Check(Math.Abs(full.GridSpacingMetres - spacing) < 1e-9 && Math.Abs(doubled.GridSpacingMetres - spacing) < 1e-9,
                "grid spacing stays in CS2 metres at both scales: " + full.GridSpacingMetres + " and " + doubled.GridSpacingMetres);

            // At 200% the map covers the middle half of the 1:1 map's real-world square, at unscaled heights:
            // doubled sample (r, c) is the real-world spot of 1:1 position (m + (r - m) / 2, m + (c - m) / 2).
            // Each plan carries its own vertical fit (an inland place sits a fixed margin above the sea, measured from the
            // lowest land inside ITS square), so the two plans differ by one constant lift; compare with that removed.
            double middle = (full.Resolution - 1) / 2d;
            var matchedDiffs = new System.Collections.Generic.List<double>();
            var sameIndexDiffs = new System.Collections.Generic.List<double>();
            for (int row = 64; row < doubled.Resolution - 64; row += 61)
                for (int column = 64; column < doubled.Resolution - 64; column += 61)
                {
                    float h = doubled.HeightMetres(row, column);
                    matchedDiffs.Add(h - Bilinear(full, middle + (row - middle) / 2d, middle + (column - middle) / 2d));
                    sameIndexDiffs.Add(h - full.HeightMetres(row, column));
                }
            double lift = matchedDiffs.Average();
            double matched = matchedDiffs.Average(d => Math.Abs(d - lift));
            double sameIndex = sameIndexDiffs.Average(d => Math.Abs(d - lift));
            Check(matched < 0.5d, "200% heights match 1:1 heights at the same real-world spots (mean difference " + matched + " m)");
            Check(matched * 3d < sameIndex, "200% does not repeat the 1:1 map (same-index difference " + sameIndex + " m vs " + matched + " m)");
            return 3;
        }

        private static async Task<TerrainPlan> PlanDavisTerrain(ISourceData source, double scale)
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Terrain }, TestPlaces.Davis.MapSizeMetres, scale);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            return result.Plan.Terrain ?? throw new Exception("Davis terrain at scale " + scale + " is missing (record it with: -- record davis): "
                + string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Select(e => e.Reason)));
        }

        private static double Bilinear(TerrainPlan plan, double row, double column)
        {
            int r = (int)Math.Floor(row), c = (int)Math.Floor(column);
            double tr = row - r, tc = column - c;
            double top = plan.HeightMetres(r, c) * (1 - tc) + plan.HeightMetres(r, c + 1) * tc;
            double bottom = plan.HeightMetres(r + 1, c) * (1 - tc) + plan.HeightMetres(r + 1, c + 1) * tc;
            return top * (1 - tr) + bottom * tr;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class UnreachableSourceData : ISourceData
        {
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                return Task.FromResult(SourceResponse.Failed(null, "network unreachable"));
            }
        }
    }
}
