using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Motorways and trunk roads in cuttings (the owner, 2026-11-14, Honolulu: H-1 runs about 7 m below
    /// the streets at Pali Highway, and the streets cross it on low bridges). Terrain smoothing
    /// blurs a cutting a few tens of metres wide into the ground around it, so the road was laid at
    /// street level and every bridge over it was lifted the full clearance above the street. Before
    /// the bridges are planned, the terrain along these roads is lowered back to the heights before
    /// smoothing wherever those lie well below the smoothed ground, with banks back up to it: the
    /// road keeps its cutting, and a bridge over it needs only the clearance over the cutting floor.
    /// </summary>
    /// <remarks>
    /// Only motorways and trunk roads (and their links): cuttings are theirs, and other streets in
    /// a hollow of a surface model (rows of buildings either side) must not become trenches. Only
    /// where the unsmoothed ground lies at least <see cref="LeastMetres"/> under the smoothed
    /// ground over at least <see cref="LeastLengthMetres"/> of road. The game lays a ground road on
    /// the terrain under it, so nothing else changes for the road.
    /// </remarks>
    internal static class Cuttings
    {
        /// <summary>The Roads Layer's report entry saying where the terrain was lowered.</summary>
        public const string ReportFeature = "Road cuttings";

        /// <summary>The least depth (smoothed minus unsmoothed ground) worth restoring.</summary>
        public const double LeastMetres = 1.5d;

        /// <summary>The least length of road along which the cutting must run.</summary>
        public const double LeastLengthMetres = 20d;

        /// <summary>The deepest a cutting is restored.</summary>
        public const double DeepestMetres = 15d;

        private const double StepMetres = 4d;
        // The depth is averaged over this much road either way, so a single pit does not dent the road.
        private const double AlongMetres = 20d;
        // Flat beyond the road's edge, then banks this many metres across per metre of depth (at least BankMetres).
        private const double ShoulderMetres = 1.5d;
        private const double BankPerMetre = 1.5d;
        private const double BankMetres = 4d;
        // A cutting and its banks stay this far above the planned surface of any lake, river or creek within
        // their reach plus one water cell, so the water cannot run into the cutting (the channel's own freeboard).
        private const double WaterFreeboardMetres = 0.8d;

        /// <summary>The road classes whose cuttings are restored.</summary>
        public static bool Carries(string highway) =>
            highway == "motorway" || highway == "trunk" || highway == "motorway_link" || highway == "trunk_link";

        /// <summary>
        /// Lowers the terrain along the pieces into their cuttings; returns the length of road (metres)
        /// and the deepest cutting restored. Does nothing when the terrain kept no heights from before smoothing.
        /// With the water plan, a cutting beside planned inland water is restored only down to just above its surface.
        /// </summary>
        public static (double Length, double Deepest) Carve(TerrainPlan terrain, IEnumerable<(RoadSubmission Piece, double HalfWidth)> pieces, WaterPlan? water = null)
        {
            if (terrain == null || !terrain.HasUnsmoothed) return (0d, 0d);
            // Every target first, from the smoothed terrain as planned, so carriageways side by side do not see each other's cut.
            var cuts = new List<(RoadPoint At, double Target, double Depth, double HalfWidth)>();
            double length = 0d, deepest = 0d;
            int reach = (int)Math.Round(AlongMetres / StepMetres);
            foreach ((RoadSubmission piece, double halfWidth) in pieces)
            {
                double total = RoadsFinish.LengthOf(piece);
                int m = Math.Max(1, (int)Math.Ceiling(total / StepMetres));
                var points = new RoadPoint[m + 1];
                var depth = new double[m + 1];
                for (int k = 0; k <= m; k++)
                {
                    points[k] = RoadsFinish.PointAt(piece, k / (double)m);
                    depth[k] = terrain.HeightAt(points[k].X, points[k].Z) - terrain.UnsmoothedHeightAt(points[k].X, points[k].Z);
                }
                var along = new double[m + 1];
                for (int k = 0; k <= m; k++)
                {
                    double sum = 0d;
                    int n = 0;
                    for (int j = Math.Max(0, k - reach); j <= Math.Min(m, k + reach); j++) { sum += depth[j]; n++; }
                    along[k] = Math.Min(DeepestMetres, sum / n);
                }
                double step = total / m;
                int need = Math.Max(1, (int)Math.Ceiling(LeastLengthMetres / step));
                for (int k = 0; k <= m;)
                {
                    if (along[k] < LeastMetres) { k++; continue; }
                    int end = k;
                    while (end + 1 <= m && along[end + 1] >= LeastMetres) end++;
                    if (end - k + 1 >= need)
                        for (int j = k; j <= end; j++)
                        {
                            cuts.Add((points[j], terrain.HeightAt(points[j].X, points[j].Z) - along[j], along[j], halfWidth));
                            deepest = Math.Max(deepest, along[j]);
                            if (j > k) length += step;
                        }
                    k = end + 1;
                }
            }
            foreach ((RoadPoint at, double target, double d, double halfWidth) in cuts)
            {
                double flat = halfWidth + ShoulderMetres, outer = flat + Math.Max(BankMetres, BankPerMetre * d);
                // Ticket-116: never under a lake, river or creek beside it (Honolulu: Pali Highway lowered 12 m under Nu'uanu Stream 10 m away).
                double floor = water != null ? WaterBeside(water, at, outer + water.CellSizeMetres) + WaterFreeboardMetres : double.NegativeInfinity;
                (int r0, int c0) = terrain.SampleOf(at.X - outer, at.Z + outer);
                (int r1, int c1) = terrain.SampleOf(at.X + outer, at.Z - outer);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        (double x, double z) = terrain.PositionOf(r, c);
                        double distance = Math.Sqrt((x - at.X) * (x - at.X) + (z - at.Z) * (z - at.Z));
                        if (distance > outer) continue;
                        terrain.LowerTo(r, c, Math.Max(floor, distance <= flat ? target : target + d * (distance - flat) / (outer - flat)));
                    }
            }
            return (length, deepest);
        }

        // The highest planned lake, river or creek surface within reach of a point, or minus infinity.
        private static double WaterBeside(WaterPlan water, RoadPoint at, double reach)
        {
            double best = double.NegativeInfinity, step = water.CellSizeMetres / 2;
            for (double dx = -reach; dx <= reach; dx += step)
                for (double dz = -reach; dz <= reach; dz += step)
                {
                    if (dx * dx + dz * dz > reach * reach) continue;
                    double s = water.SeedSurfaceAt(at.X + dx, at.Z + dz);
                    if (s > best) best = s;
                }
            return best;
        }

        /// <summary>The report note for what <see cref="Carve"/> did, or null when it lowered nothing.</summary>
        public static ReportEntry? Note(double length, double deepest) =>
            length <= 0d ? null : new ReportEntry(Outcome.Approximated, ReportFeature,
                "the terrain was lowered back into the cuttings the elevation data shows along "
                + (length / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " km of motorways and trunk roads (up to "
                + deepest.ToString("0.0", CultureInfo.InvariantCulture) + " m deep), which the terrain smoothing had filled in; bridges over them stay near street level");
    }
}
