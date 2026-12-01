using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket #109 (the owner, San Diego jetties at Strong smoothing: stair steps with square notches):
    /// the planned shoreline, where the terrain crosses sea level between two samples, must follow
    /// the mapped water polygons, read here at 1.75 m (four times finer than the 7 m water map),
    /// instead of the 7 m cell edges. Measured on San Francisco (Embarcadero piers) and Monaco
    /// (harbour jetties). Diagnostic pictures: coast-pictures place folder.
    /// </summary>
    internal static class CoastlineTests
    {
        private const int TruthResolution = 8192;
        private const double SearchMetres = 7d;

        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await ShoreFollowsThePolygons(TestPlaces.SanFrancisco);
            checks += await ShoreFollowsThePolygons(TestPlaces.Monaco);
            Console.WriteLine("Coastline tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> ShoreFollowsThePolygons(TestPlace place)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null)
            {
                Console.WriteLine("SKIP " + place.Name + " coastline: no recording at " + TestPlaces.RecordingFolder(place));
                return 0;
            }
            (TerrainPlan terrain, WaterMap truth) = await Plan(place, source);
            Shore shore = Measure(terrain, truth);
            Console.WriteLine("  " + place.Name + " shoreline: " + shore);
            Check(shore.Crossings > 1000, place.Name + " has a measurable coast: " + shore);
            // Before #109: San Francisco mean 2.28 m, 29.8% 3 m or more off; Monaco 2.38 m, 32.7%. After: 0.82 m, 0.1%;
            // 1.10 m, 0.6%. What is left on Monaco is where cliffs (kept at their height) meet the sea: the line
            // between a high land sample and the first sea sample sits close to the sea sample, smooth but up to a
            // sample off.
            Check(shore.MeanMetres < 1.25, place.Name + " shoreline lies on average within 1.25 m of the mapped shore: " + shore);
            Check(shore.NotchShare < 0.02, place.Name + " shoreline has almost no crossings 3 m or more off the mapped shore (stair-step notches): " + shore);
            return 3;
        }

        internal static async Task<(TerrainPlan, WaterMap)> Plan(TestPlace place, ISourceData source)
        {
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres, smoothing: Smoothing.Strong);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception(place.Name + " terrain plan is missing");
            var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            WaterMap truth = await VectorTileWater.ReadAsync(context, source, TruthResolution, CancellationToken.None);
            return (terrain, truth);
        }

        internal sealed class Shore
        {
            public int Crossings, Unmatched, Notches;
            public double MeanMetres, NotchShare;
            public override string ToString() =>
                Crossings + " sea-level crossings next to the ocean, mean " + MeanMetres.ToString("0.00") + " m from the mapped shore, "
                + Notches + " (" + NotchShare.ToString("P1") + ") 3 m or more off, " + Unmatched + " with no mapped shore within " + SearchMetres + " m";
        }

        /// <summary>
        /// Every place where the terrain crosses sea level between two neighbouring samples next to
        /// the ocean, against the nearest mapped shore along the same line.
        /// </summary>
        internal static Shore Measure(TerrainPlan terrain, WaterMap truth)
        {
            int n = terrain.Resolution;
            double spacing = terrain.GridSpacingMetres, half = spacing * (n - 1) / 2d;
            var errors = new List<double>();
            int unmatched = 0;
            object gate = new object();
            Parallel.For(0, n, row =>
            {
                var local = new List<double>();
                int lost = 0;
                for (int column = 0; column < n; column++)
                    for (int dir = 0; dir < 2; dir++)
                    {
                        int r2 = row + dir, c2 = column + 1 - dir;
                        if (r2 >= n || c2 >= n) continue;
                        float a = terrain.HeightMetres(row, column), b = terrain.HeightMetres(r2, c2);
                        if ((a < 0f) == (b < 0f)) continue;
                        double t = a / (double)(a - b);
                        double x0 = -half + column * spacing, z0 = half - row * spacing;
                        double dx = (c2 - column), dz = -(r2 - row);
                        double px = x0 + dx * t * spacing, pz = z0 + dz * t * spacing;
                        if (!NearOcean(truth, px, pz)) continue;
                        double best = double.NaN;
                        const double step = 0.25;
                        for (double s = 0; s <= SearchMetres && double.IsNaN(best); s += step)
                            foreach (double sign in new[] { 1d, -1d })
                            {
                                double s0 = sign * s, s1 = sign * (s + step);
                                if (IsWater(truth, px + dx * s0, pz + dz * s0) != IsWater(truth, px + dx * s1, pz + dz * s1)) { best = s + step / 2; break; }
                            }
                        if (double.IsNaN(best)) lost++; else local.Add(best);
                    }
                lock (gate) { errors.AddRange(local); unmatched += lost; }
            });
            int notches = errors.Count(e => e >= 3d);
            return new Shore
            {
                Crossings = errors.Count, Unmatched = unmatched, Notches = notches,
                MeanMetres = errors.Count == 0 ? double.NaN : errors.Average(), NotchShare = errors.Count == 0 ? 0 : (double)notches / errors.Count
            };
        }

        private static int Cell(WaterMap map, double x, double z, int dc = 0, int dr = 0)
        {
            double half = map.MapSizeMetres / 2d;
            int c = (int)Math.Floor((x + half) / map.CellSizeMetres) + dc, r = (int)Math.Floor((half - z) / map.CellSizeMetres) + dr;
            if (c < 0 || r < 0 || c >= map.Resolution || r >= map.Resolution) return -1;
            return r * map.Resolution + c;
        }

        private static bool IsWater(WaterMap map, double x, double z)
        {
            int c = Cell(map, x, z);
            return c >= 0 && map.Classes[c] != WaterClass.None;
        }

        private static bool NearOcean(WaterMap map, double x, double z)
        {
            for (int dr = -4; dr <= 4; dr++)
                for (int dc = -4; dc <= 4; dc++)
                {
                    int c = Cell(map, x, z, dc, dr);
                    if (c >= 0 && map.Classes[c] == WaterClass.Ocean) return true;
                }
            return false;
        }

        /// <summary>
        /// Diagnostic: the measure for San Francisco and Monaco, and pictures of the terrain as the
        /// game interpolates it (4 pixels per sample) around the Embarcadero piers and Monaco's
        /// harbour, sea blue, land shaded, the mapped shore in red.
        /// </summary>
        public static async Task<int> Pictures(string name, string folder, string? latitude = null, string? longitude = null)
        {
            TestPlace place = name == "monaco" ? TestPlaces.Monaco : TestPlaces.SanFrancisco;
            (double lat, double lon) = name == "monaco" ? (43.7350, 7.4250) : (37.7930, -122.3900);
            if (latitude != null && longitude != null)
                (lat, lon) = (double.Parse(latitude, System.Globalization.CultureInfo.InvariantCulture), double.Parse(longitude, System.Globalization.CultureInfo.InvariantCulture));
            ISourceData source = TestPlaces.OpenRecording(place) ?? throw new Exception("no recording of " + place.Name);
            (TerrainPlan terrain, WaterMap truth) = await Plan(place, source);
            Console.WriteLine(place.Name + " shoreline: " + Measure(terrain, truth));
            var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            Cs2HorizontalCoordinate centre = context.RealToCS2(new Wgs84Coordinate(lat, lon));
            // COAST_SIZE (metres across) and COAST_CONTOUR (metres between contour lines) change the picture.
            double size = double.TryParse(Environment.GetEnvironmentVariable("COAST_SIZE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double asked) ? asked : 600d;
            double contour = double.TryParse(Environment.GetEnvironmentVariable("COAST_CONTOUR"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double step) ? step : 0d;
            const int pixels = 800;
            int n = terrain.Resolution;
            double spacing = terrain.GridSpacingMetres, half = spacing * (n - 1) / 2d, metresPerPixel = size / pixels;
            double Height(double x, double z)
            {
                double u = (x + half) / spacing, v = (half - z) / spacing;
                int c = Math.Max(0, Math.Min(n - 2, (int)Math.Floor(u))), r = Math.Max(0, Math.Min(n - 2, (int)Math.Floor(v)));
                double fu = u - c, fv = v - r;
                return (terrain.HeightMetres(r, c) * (1 - fu) + terrain.HeightMetres(r, c + 1) * fu) * (1 - fv)
                    + (terrain.HeightMetres(r + 1, c) * (1 - fu) + terrain.HeightMetres(r + 1, c + 1) * fu) * fv;
            }
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, place.Name + (latitude == null ? string.Empty : "-" + latitude + "_" + longitude) + "-coast.png");
            GroundPictures.WritePng(path, pixels, pixels, (px, py) =>
            {
                double x = centre.X - size / 2 + (px + 0.5) * metresPerPixel, z = centre.Z + size / 2 - (py + 0.5) * metresPerPixel;
                bool w = IsWater(truth, x, z);
                if (w != IsWater(truth, x + metresPerPixel, z) || w != IsWater(truth, x, z - metresPerPixel)) return new double[] { 230, 30, 30 };
                double h = Height(x, z);
                if (h < 0) return new double[] { 20, 60 + 4 * Math.Max(-25, h), 150 + 3 * Math.Max(-25, h) };
                if (contour > 0 && (Math.Floor(h / contour) != Math.Floor(Height(x + metresPerPixel, z) / contour) || Math.Floor(h / contour) != Math.Floor(Height(x, z - metresPerPixel) / contour))) return new double[] { 60, 50, 30 };
                double shade = (Height(x + 1, z + 1) - Height(x - 1, z - 1)) * 40;
                return new double[] { 150 + shade, 160 + shade, 120 + shade };
            });
            Console.WriteLine("wrote " + path);
            return 0;
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
