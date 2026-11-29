using System;
using System.Collections.Generic;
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
    /// Lakes, rivers, canals and streams through the plan seam, on recorded places: Amsterdam's
    /// canals hold water, the Inn runs downhill through Innsbruck, lakes sit above their carved
    /// beds, streams are dry channels, and every water feature ends in the Import report.
    /// </summary>
    internal static class InlandWaterPlaceTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AmsterdamCanalsHaveWaterSources();
            checks += await InnsbruckInnDescendsThroughTheMap();
            checks += await LakesLieAboveTheirCarvedBeds();
            checks += await StreamsAreDryChannelsAndSkippedWaterIsCounted();
            checks += await EveryPlannedWaterBodyIsInTheReport();
            checks += await FailedWaterDownloadLeavesInnsbruckTerrainIntact();
            foreach (TestPlace place in new[] { TestPlaces.Monaco, TestPlaces.Innsbruck, TestPlaces.Yosemite, TestPlaces.SanFrancisco, TestPlaces.Davis, TestPlaces.Amsterdam, TestPlaces.MountHoreb })
                checks += await RiversFollowTheirValleys(place);
            Console.WriteLine("Inland water place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> AmsterdamCanalsHaveWaterSources()
        {
            Planned? planned = await Plan(TestPlaces.Amsterdam);
            if (planned == null) return 0;
            WaterPlan water = planned.Water;
            MapCoordinateContext context = Context(TestPlaces.Amsterdam);

            List<WaterBody> canals = water.Bodies.Where(b => b.Kind == WaterBodyKind.Canal).ToList();
            Check(canals.Count >= 10, "Amsterdam has many canals: " + canals.Count);
            int sources = canals.Sum(c => c.Sources.Count);
            Check(sources >= 10, "Amsterdam's canals have water sources: " + sources);

            // The three main canals of the canal ring hold water along their whole length.
            foreach (string name in new[] { "Herengracht", "Keizersgracht", "Prinsengracht" })
            {
                List<WaterBody> canal = canals.Where(c => c.Feature == "Canal " + name).ToList();
                int points = canal.Sum(c => c.Course.Count);
                int wet = canal.Sum(c => c.Course.Count(p => water.IsWaterAt(p.X, p.Z) && water.SeedDepthAt(p.X, p.Z) > 0.5));
                Check(canal.Sum(CourseLength) >= 1500 && wet >= points * 0.9, "the " + name + " is water along its course: " + wet + " of " + points + " points");
            }
            Check(canals.Where(c => c.Feature == "Canal Herengracht" || c.Feature == "Canal Keizersgracht" || c.Feature == "Canal Prinsengracht").Sum(c => c.Sources.Count) >= 3,
                "the canal ring has water sources of its own");
            // Dam square is dry land.
            Cs2HorizontalCoordinate dam = context.RealToCS2(new Wgs84Coordinate(52.37310, 4.89270));
            Check(water.SeedDepthAt(dam.X, dam.Z) == 0 && !water.IsWaterAt(dam.X, dam.Z), "Dam square is dry");
            return 7;
        }

        private static async Task<int> InnsbruckInnDescendsThroughTheMap()
        {
            Planned? planned = await Plan(TestPlaces.Innsbruck);
            if (planned == null) return 0;
            WaterBody? inn = planned.Water.Bodies.Where(b => b.Kind == WaterBodyKind.River && b.Feature == "River Inn")
                .OrderByDescending(b => b.Course.Count).FirstOrDefault();
            Check(inn != null, "Innsbruck has the river Inn: " + string.Join(", ", planned.Water.Bodies.Select(b => b.Feature)));
            IReadOnlyList<CoursePoint> course = inn!.Course;
            double length = CourseLength(inn);
            Check(length > 10000, "the Inn crosses the map: " + length.ToString("0") + " m of course");
            // The Inn flows from the west (Zirl) to the east (Hall in Tirol) through Innsbruck.
            Check(course[0].X < course[course.Count - 1].X - 5000, "the course runs from west to east, as the Inn flows");
            int rises = 0;
            for (int i = 1; i < course.Count; i++) if (course[i].SurfaceMetres > course[i - 1].SurfaceMetres + 1e-6) rises++;
            Check(rises == 0, "the Inn never runs uphill: " + rises + " rises");
            Check(course[0].SurfaceMetres - course[course.Count - 1].SurfaceMetres > 10, "the Inn falls through the map: "
                + course[0].SurfaceMetres.ToString("0.0") + " to " + course[course.Count - 1].SurfaceMetres.ToString("0.0") + " m");
            Check(inn.Sources.Count >= 5, "the Inn has sources along its length: " + inn.Sources.Count);

            // The water surface lies above the carved bed along the river.
            TerrainPlan terrain = planned.Terrain;
            int dry = 0, checkedPoints = 0;
            for (int i = 0; i < course.Count; i += 10)
            {
                checkedPoints++;
                if (TerrainAt(terrain, course[i].X, course[i].Z) > course[i].SurfaceMetres - 0.5) dry++;
            }
            Check(dry * 20 <= checkedPoints, "the Inn's bed lies below its surface: dry at " + dry + " of " + checkedPoints);
            return 7;
        }

        private static async Task<int> LakesLieAboveTheirCarvedBeds()
        {
            int checks = 0;
            foreach (TestPlace place in new[] { TestPlaces.Amsterdam, TestPlaces.Innsbruck, TestPlaces.Davis })
            {
                Planned? planned = await Plan(place);
                if (planned == null) continue;
                List<WaterBody> lakes = planned.Water.Bodies.Where(b => b.Kind == WaterBodyKind.Lake).ToList();
                Check(lakes.Count > 0, place.Name + " has lakes");
                int badSources = 0, sources = 0, offGround = 0;
                foreach (WaterBody lake in lakes)
                    foreach (WaterSource s in lake.Sources)
                    {
                        sources++;
                        double ground = TerrainAt(planned.Terrain, s.X, s.Z);
                        if (!(s.BedMetres < s.SurfaceMetres - 1 && ground < lake.SurfaceMetres - 1 && Math.Abs(s.SurfaceMetres - lake.SurfaceMetres) < 1e-6)) badSources++;
                        // The game puts a source on the ground under it and keeps the water at its height above that
                        // (WaterSystem.UpdateWaterSourcesHeights), so the bed must be the planned ground there.
                        if (Math.Abs(s.BedMetres - ground) > 0.5) offGround++;
                    }
                Check(sources >= lakes.Count, place.Name + " lakes have sources: " + sources + " for " + lakes.Count + " lakes");
                Check(badSources == 0, place.Name + " lake beds lie at least 1 m below the surface at every source: " + badSources + " do not");
                Check(offGround == 0, place.Name + " lake sources sit on the planned ground: " + offGround + " are more than 0.5 m off it");
                checks += 4;
            }
            Planned? amsterdam = await Plan(TestPlaces.Amsterdam);
            if (amsterdam != null)
            {
                // The Sloterplas, a 90 ha lake in the west of Amsterdam.
                Cs2HorizontalCoordinate p = Context(TestPlaces.Amsterdam).RealToCS2(new Wgs84Coordinate(52.3667, 4.8200));
                Check(amsterdam.Water.SeedDepthAt(p.X, p.Z) > 1, "the Sloterplas is seeded with water");
                checks++;
            }
            return checks;
        }

        private static async Task<int> StreamsAreDryChannelsAndSkippedWaterIsCounted()
        {
            Planned? planned = await Plan(TestPlaces.Innsbruck);
            if (planned == null) return 0;
            List<ReportEntry> streams = planned.Report.Entries.Where(e => e.Feature.StartsWith("Stream", StringComparison.Ordinal)).ToList();
            Check(streams.Any(e => e.Outcome == Outcome.Approximated && e.Reason.IndexOf("dry", StringComparison.OrdinalIgnoreCase) >= 0),
                "Innsbruck's streams are carved as dry channels and reported as approximated");
            Check(planned.Water.Bodies.All(b => !b.Feature.StartsWith("Stream at", StringComparison.Ordinal)), "unnamed streams that join no water get no water");
            Check(planned.Water.Bodies.Any(b => b.Feature == "Stream Geroldsbach"), "named creeks get water (ticket #77)");
            // Ticket-123: Höttinger Bach runs into a culvert under the city; CS2 water would fill its end and run down the streets.
            Check(planned.Water.Bodies.All(b => b.Feature != "Stream Höttinger Bach")
                && streams.Any(e => e.Feature == "Stream Höttinger Bach" && e.Reason.Contains("where its water could leave")),
                "a named creek that ends in a culvert is a dry channel and says why (ticket-123)");
            Check(planned.Report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Reason.IndexOf("tunnel", StringComparison.OrdinalIgnoreCase) >= 0),
                "tunnelled water is skipped and counted");
            Check(planned.Report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Reason.IndexOf("intermittent", StringComparison.OrdinalIgnoreCase) >= 0),
                "intermittent water is skipped and counted");
            Check(planned.Report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Feature.StartsWith("Pond", StringComparison.Ordinal)),
                "ponds below the size limit are skipped and counted");
            return 7;
        }

        private static async Task<int> EveryPlannedWaterBodyIsInTheReport()
        {
            int checks = 0;
            foreach (TestPlace place in new[] { TestPlaces.Amsterdam, TestPlaces.Innsbruck, TestPlaces.Davis })
            {
                Planned? planned = await Plan(place);
                if (planned == null) continue;
                var reported = new HashSet<string>(planned.Report.Entries.Where(e => e.Outcome != Outcome.Skipped).Select(e => e.Feature));
                List<string> missing = planned.Water.Bodies.Select(b => b.Feature).Where(f => !reported.Contains(f)).ToList();
                Check(missing.Count == 0, place.Name + ": every planned water body is reported as built or approximated; missing " + string.Join(", ", missing.Take(5)));
                Check(planned.Report.Entries.All(e => e.Outcome == Outcome.Built || e.Reason.Length > 0), place.Name + ": every outcome other than built has a reason");
                int named = planned.Report.Entries.Count(e => e.Feature.Length > 0);
                Check(named == planned.Report.Entries.Count, place.Name + ": every entry names its feature");
                checks += 3;
            }
            return checks;
        }

        /// <summary>
        /// Ticket #89 (Monaco's 110 m trenches): a river or stream follows its valley. Le Fossan and Le
        /// Borrigo enter Monaco's map at its north edge and end in culverts short of the sea; the edge
        /// was taken for their outlet, the whole stream filled to the edge's level, then laid flat at
        /// its low end's, carving a trench 70-110 m deep up to the map edge with roads left on its rim.
        /// The window medians and averages along a course also reached only downhill at a run's end
        /// (Innsbruck's Ramsbach was 184 m under its valley at its head). Along every course the planned
        /// surface stays within <see cref="DeepestUnderValleyMetres"/>
        /// under the ground the terrain alone plans there.
        /// </summary>
        private static async Task<int> RiversFollowTheirValleys(TestPlace place)
        {
            Planned? planned = await Plan(place);
            if (planned == null) return 0;
            ISourceData source = TestPlaces.OpenRecording(place)!;
            var terrainOnly = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain }, place.MapSizeMetres);
            TerrainPlan dry = (await ImportPlanner.PlanAsync(terrainOnly, source, null, CancellationToken.None)).Plan.Terrain
                ?? throw new Exception(place.Name + " terrain plan is missing.");
            double worst = double.NegativeInfinity;
            string where = string.Empty;
            foreach (WaterBody body in planned.Water.Bodies.Where(b => b.Kind == WaterBodyKind.River || b.Kind == WaterBodyKind.Canal))
                foreach (CoursePoint p in body.Course)
                {
                    double under = dry.HeightAt(p.X, p.Z) - p.SurfaceMetres;
                    if (under > worst) { worst = under; where = body.Feature + " at (" + p.X.ToString("0") + ", " + p.Z.ToString("0") + ")"; }
                }
            Console.WriteLine("  " + place.Name + " rivers: deepest surface under the terrain-only ground " + worst.ToString("0.0") + " m, " + where
                + " (terrain-only fit offset " + dry.HeightOffsetMetres.ToString("0.00") + ", with water " + planned.Terrain.HeightOffsetMetres.ToString("0.00") + ")");
            // Yosemite's Merced drops 180 m over Nevada Fall: the smoothed profile runs under the lip of the fall.
            double allowed = place == TestPlaces.Yosemite ? 70d : DeepestUnderValleyMetres;
            Check(worst <= allowed, place.Name + ": every river surface lies within " + allowed + " m under its valley: " + worst.ToString("0.0") + " m, " + where);
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 1);
        }

        private const double DeepestUnderValleyMetres = 40d;

        private static async Task<int> FailedWaterDownloadLeavesInnsbruckTerrainIntact()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Innsbruck);
            if (recorded == null) return Skip(TestPlaces.Innsbruck);
            TestPlace place = TestPlaces.Innsbruck;
            var terrainOnly = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain }, place.MapSizeMetres);
            TerrainPlan expected = (await ImportPlanner.PlanAsync(terrainOnly, recorded, null, CancellationToken.None)).Plan.Terrain
                ?? throw new Exception("Innsbruck terrain plan is missing.");
            var withWater = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(withWater, new FailingSource(recorded, IsWaterRequest), null, CancellationToken.None);
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("a failed water download must not cost the terrain");
            Check(terrain.HeightsR16.SequenceEqual(expected.HeightsR16) && terrain.HeightOffsetMetres == expected.HeightOffsetMetres,
                "the terrain is the terrain planned without water");
            LayerReport water = result.Report.Layers.Single(l => l.Layer == Layer.Water);
            Check(water.Entries.Count > 0 && water.Entries.All(e => e.Outcome == Outcome.Skipped && e.Reason.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0),
                "the water report says the download failed: " + string.Join("; ", water.Entries.Select(e => e.Feature + ": " + e.Reason)));
            return 2;
        }

        private static bool IsWaterRequest(DownloadRequestSpec request) =>
            request.Identity.Provider.ProviderId.Value.IndexOf("openfreemap", StringComparison.OrdinalIgnoreCase) >= 0;

        private static double Sq(double v) => v * v;

        private static double CourseLength(WaterBody body)
        {
            double length = 0;
            for (int i = 1; i < body.Course.Count; i++)
                length += Math.Sqrt(Sq(body.Course[i].X - body.Course[i - 1].X) + Sq(body.Course[i].Z - body.Course[i - 1].Z));
            return length;
        }

        private static MapCoordinateContext Context(TestPlace place) =>
            MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);

        /// <summary>The terrain sample nearest a point in CS2 metres from the map centre.</summary>
        private static double TerrainAt(TerrainPlan terrain, double x, double z)
        {
            double half = terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d;
            int column = Math.Max(0, Math.Min(terrain.Resolution - 1, (int)Math.Round((x + half) / terrain.GridSpacingMetres)));
            int row = Math.Max(0, Math.Min(terrain.Resolution - 1, (int)Math.Round((half - z) / terrain.GridSpacingMetres)));
            return terrain.HeightMetres(row, column);
        }

        private static readonly Dictionary<string, Planned> Cache = new Dictionary<string, Planned>();

        private static async Task<Planned?> Plan(TestPlace place)
        {
            if (Cache.TryGetValue(place.Name, out Planned? cached)) return cached;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null)
            {
                Skip(place);
                return null;
            }
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            string reasons = string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Take(20).Select(e => e.Feature + ": " + e.Reason));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception(place.Name + " terrain plan is missing: " + reasons);
            WaterPlan water = result.Plan.Water ?? throw new Exception(place.Name + " water plan is missing: " + reasons);
            var planned = new Planned(terrain, water, result.Report.Layers.Single(l => l.Layer == Layer.Water));
            Cache[place.Name] = planned;
            return planned;
        }

        private static int Skip(TestPlace place)
        {
            Console.WriteLine("SKIP " + place.Name + " inland water: no recording at " + TestPlaces.RecordingFolder(place)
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

        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly Func<DownloadRequestSpec, bool> _fails;

            public FailingSource(ISourceData inner, Func<DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token) =>
                _fails(request) ? Task.FromResult(SourceResponse.Failed(null, "network unreachable")) : _inner.FetchAsync(request, token);
        }
    }
}
