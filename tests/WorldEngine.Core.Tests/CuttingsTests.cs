using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Motorways in cuttings (the owner, 2026-11-14, Honolulu: H-1 runs in a cutting below the streets at
    /// Pali Highway / School Street, exit 21B, and the streets cross it on low bridges). Terrain
    /// smoothing filled the cutting the elevation data shows, so H-1 lay at street level and the
    /// streets were lifted 8.5 m over it onto tall viaducts. The terrain along motorways and trunk
    /// roads is lowered back into the cutting the unsmoothed data shows, so the motorway stays low
    /// and the bridges over it sit near street level.
    /// </summary>
    internal static class CuttingsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AStreetBridgeOverAMotorwayInACuttingStaysLow();
            checks += await HonoluluH1StaysInItsCutting();
            Console.WriteLine("Cuttings tests: PASS (" + checks + " checks)");
            return checks;
        }

        // Flat ground at 20 m with a cutting 7 m deep along x = 0 (floor 50 m wide, 10 m banks), and
        // a groove of the same shape along x = 300.
        private static double Cutting(double x, double z) =>
            20d - 7d * Math.Max(0d, Math.Min(1d, (35d - Math.Abs(x)) / 10d)) - 7d * Math.Max(0d, Math.Min(1d, (35d - Math.Abs(x - 300d)) / 10d));

        /// <summary>
        /// OpenStreetMap as mapped at Pali Highway: the motorway carries no cutting or layer tag; the
        /// street crossing it is bridge=yes, layer=1, over the cutting only. With Strong smoothing
        /// the terrain under the trunk road is lowered back into the cutting, the street's bridge
        /// clears it by the planned clearance and stands no more than a few metres above the street.
        /// A residential street along a groove of the same shape is left on the smoothed ground.
        /// </summary>
        private static async Task<int> AStreetBridgeOverAMotorwayInACuttingStaysLow()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, 0, -900).Node(2, 0, 900)
                .Node(3, -600, 0).Node(4, -45, 0).Node(5, 45, 0).Node(6, 600, 0)
                .Node(7, 300, -900).Node(8, 300, 900)
                .Way(10, new[] { ("highway", "trunk"), ("name", "Freeway") }, 1, 2)
                .Way(11, new[] { ("highway", "secondary"), ("name", "Cross Street") }, 3, 4)
                .Way(12, new[] { ("highway", "secondary"), ("name", "Cross Street"), ("bridge", "yes"), ("layer", "1") }, 4, 5)
                .Way(13, new[] { ("highway", "secondary"), ("name", "Cross Street") }, 5, 6)
                .Way(14, new[] { ("highway", "residential"), ("name", "Groove Lane") }, 7, 8)
                .Terrain(Cutting)
                .Smoothed(Smoothing.Strong);
            ImportResult result = await osm.PlanAllAsync();
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("the synthetic terrain was not planned");
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("the roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);

            double floor = terrain.HeightAt(0, 400), street = terrain.HeightAt(-200, 0), groove = terrain.HeightAt(300, 400), beside = terrain.HeightAt(300, -400);
            Check(floor <= 15d, "the terrain under the trunk road is lowered into its cutting: " + F(floor) + " m (the street around it at " + F(street) + " m)");
            Check(groove >= beside - 1d, "a residential street's groove is not lowered: " + F(groove) + " m beside " + F(beside) + " m");
            Check(plan.Submissions.Where(s => s.SourceId == "osm:way:10").All(s => s.Level == 0), "the trunk road stays at ground level");
            RoadSubmission[] deck = plan.Submissions.Where(s => s.SourceId == "osm:way:12").ToArray();
            Check(deck.Length > 0 && plan.BridgesPlanned == 1, "the bridge is planned: " + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            double top = deck.Max(s => Math.Max(s.StartHeightMetres, s.EndHeightMetres));
            double over = deck.SelectMany(s => s.Crossings).Where(c => c.Beneath.StartsWith("osm:way:10", StringComparison.Ordinal)).Select(c => c.DeckHeightMetres - c.BeneathHeightMetres).DefaultIfEmpty(double.NaN).Min();
            Check(over >= Bridges.RoadClearanceMetres - 0.5d, "the bridge clears the trunk road in its cutting: " + F(over) + " m");
            Check(top <= street + 4d, "the bridge stands near street level: deck up to " + F(top) + " m, street at " + F(street) + " m");
            ReportEntry? note = report.Entries.FirstOrDefault(e => e.Feature == "Road cuttings");
            Check(note != null && note.Reason.Contains("cutting"), "the report says the terrain was lowered into the cutting: " + (note?.Reason ?? "no entry"));
            return 7;
        }

        /// <summary>
        /// Honolulu recording, Strong smoothing as the owner imported it (roads from the map tiles: the
        /// recording was made while Overpass was down). H-1 at the Pali Highway bridges lies in its
        /// cutting, at least 4 m under the street on both sides, and the Pali Highway bridges over it
        /// stand no more than a few metres above the street.
        /// </summary>
        private static async Task<int> HonoluluH1StaysInItsCutting()
        {
            TestPlace place = TestPlaces.Honolulu;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            (ImportRequest request, ImportResult result) = await PlanHonolulu(recorded, Smoothing.Strong);
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Honolulu terrain was not planned");
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Honolulu roads were not planned");
            (double cx, double cz, double dx, double dz) = PaliLine(request);
            double cut = terrain.HeightAt(cx, cz);
            double west = terrain.HeightAt(cx - 50 * dx, cz - 50 * dz), east = terrain.HeightAt(cx + 50 * dx, cz + 50 * dz);
            Check(cut <= Math.Min(west, east) - 4d, "Honolulu: H-1 at Pali Highway lies in its cutting: ground " + F(cut) + " m, the street " + F(west) + " m west and " + F(east) + " m east");

            RoadSubmission[] h1 = plan.Submissions.Where(s => s.Name == "Lunalilo Freeway" && Near(s, cx, cz, 60)).ToArray();
            Check(h1.Length > 0 && h1.All(s => s.Level == 0), "Honolulu: H-1 under Pali Highway stays at ground level: " + string.Join(" ", h1.Select(s => s.SourceId + " L" + s.Level)));
            RoadSubmission[] pali = plan.Submissions.Where(s => s.Name == "Pali Highway" && s.Level > 0 && s.Crossings.Any(c => h1.Any(h => h.PieceId == c.Beneath))).ToArray();
            Check(pali.Length > 0, "Honolulu: Pali Highway crosses H-1 on bridges");
            double top = pali.Max(s => Math.Max(s.StartHeightMetres, s.EndHeightMetres));
            double street = Math.Max(west, east);
            Console.WriteLine("Honolulu: H-1 at Pali Highway on ground " + F(cut) + " m, street " + F(west) + "/" + F(east) + " m, Pali Highway decks up to " + F(top) + " m");
            // Before the cuttings (5668ef33) the decks stood 34-42 m, 17-25 m over the street. The ideal is the
            // clearance over the cutting floor (about 17 m); paired one-way decks still rise a few metres
            // higher because each twin takes the other's height (Bridges.cs), hence the margin.
            Check(top <= street + 10d, "Honolulu: the Pali Highway bridges stand near street level: deck up to " + F(top) + " m, street up to " + F(street) + " m");
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 4);
        }

        private static async Task<(ImportRequest, ImportResult)> PlanHonolulu(ISourceData recorded, Smoothing smoothing)
        {
            TestPlace place = TestPlaces.Honolulu;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place), smoothing: smoothing)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Streets,
                RoadRetryPause = TimeSpan.Zero
            };
            return (request, await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None));
        }

        // The middle of the Pali Highway bridge over H-1 (OpenStreetMap way 12215805) and the direction along it.
        private static (double X, double Z, double Dx, double Dz) PaliLine(ImportRequest request)
        {
            Cs2HorizontalCoordinate a = GoToTargets.ToMap(request, 21.31432, -157.85474), b = GoToTargets.ToMap(request, 21.31465, -157.85439);
            double dx = b.X - a.X, dz = b.Z - a.Z, len = Math.Sqrt(dx * dx + dz * dz);
            return ((a.X + b.X) / 2, (a.Z + b.Z) / 2, dx / len, dz / len);
        }

        private static bool Near(RoadSubmission s, double x, double z, double within)
        {
            for (int k = 0; k <= 8; k++)
            {
                RoadPoint p = Bezier(s, k / 8d);
                if ((p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) <= within * within) return true;
            }
            return false;
        }

        private static RoadPoint Bezier(RoadSubmission s, double t)
        {
            double u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
            return new RoadPoint(a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X,
                a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
        }

        /// <summary>Diagnostic: the terrain across H-1 at the Pali Highway bridge and the planned pieces around it.</summary>
        public static async Task<int> Diagnose(string smoothing)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Honolulu);
            if (recorded == null) { Console.WriteLine("no recording"); return 1; }
            (ImportRequest request, ImportResult result) = await PlanHonolulu(recorded, (Smoothing)Enum.Parse(typeof(Smoothing), smoothing));
            TerrainPlan terrain = result.Plan.Terrain!;
            RoadsPlan plan = result.Plan.Roads!;
            (double cx, double cz, double dx, double dz) = PaliLine(request);
            Console.WriteLine("terrain " + terrain.Source + "; Pali bridge middle " + F(cx) + "," + F(cz));
            for (double s = -150; s <= 150; s += 10)
                Console.WriteLine("  along Pali " + F(s) + ": ground " + F(terrain.HeightAt(cx + dx * s, cz + dz * s)));
            foreach (RoadSubmission p in plan.Submissions)
            {
                if (!Near(p, cx, cz, 250) || p.Level == 0 && !p.Name.Contains("Lunalilo")) continue;
                Console.WriteLine("  " + p.SourceId + " " + p.Name + " " + p.PrefabId + " L" + p.Level + " (" + F(p.Start.X) + "," + F(p.Start.Z) + ")->(" + F(p.End.X) + "," + F(p.End.Z) + ") h "
                    + F(p.StartHeightMetres) + "/" + F(p.EndHeightMetres) + " elev " + F(p.StartElevationMetres) + "/" + F(p.EndElevationMetres)
                    + " ground " + F(terrain.HeightAt(p.Start.X, p.Start.Z)) + "/" + F(terrain.HeightAt(p.End.X, p.End.Z))
                    + string.Concat(p.Crossings.Select(c => " [over " + c.Beneath + " deck " + F(c.DeckHeightMetres) + " beneath " + F(c.BeneathHeightMetres) + "]")));
            }
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            foreach (ReportEntry e in report.Entries.Where(e => e.Feature == "Road cuttings")) Console.WriteLine(e.Outcome + " " + e.Feature + ": " + e.Reason);
            Console.WriteLine("bridges " + plan.BridgesPlanned + "/" + plan.BridgesSkipped + " tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped);
            return 0;
        }

        private static string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
