using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The sizes a parking lot is laid out with, in metres. The defaults are an assumption (a common
    /// 2.5 m by 5 m stall on a 6 m two-way aisle) until the game's own stall decal has been measured.
    /// </summary>
    public sealed class ParkingSpec
    {
        public double StallWidth = 2.5d;
        public double StallDepth = 5d;
        public double AisleWidth = 6d;
        /// <summary>Clear strip kept between the lot's outline and anything laid inside it.</summary>
        public double Edge = 0.5d;
        /// <summary>A lot with fewer stalls than this is not worth an aisle and is left to the report.</summary>
        public int MinimumStalls = 4;
    }

    /// <summary>One stall: its centre and the direction a car drives into it (unit vector, away from the aisle).</summary>
    public readonly struct ParkingStall
    {
        public ParkingStall(RoadPoint centre, double headingX, double headingZ) { Centre = centre; HeadingX = headingX; HeadingZ = headingZ; }
        public RoadPoint Centre { get; }
        public double HeadingX { get; }
        public double HeadingZ { get; }
    }

    /// <summary>A drive lane inside a lot, as a straight piece.</summary>
    public readonly struct ParkingAisle
    {
        public ParkingAisle(RoadPoint a, RoadPoint b, bool mapped) { A = a; B = b; Mapped = mapped; }
        public RoadPoint A { get; }
        public RoadPoint B { get; }
        /// <summary>True when the aisle is a mapped one, false when the layout drew it.</summary>
        public bool Mapped { get; }
    }

    /// <summary>A lot laid out: its outline, aisles and stalls, or why nothing was laid out.</summary>
    public sealed class ParkingLotLayout
    {
        internal ParkingLotLayout(IReadOnlyList<RoadPoint> outline, IReadOnlyList<ParkingAisle> aisles, IReadOnlyList<ParkingStall> stalls, string skipped)
        {
            Outline = outline; Aisles = aisles; Stalls = stalls; Skipped = skipped;
        }

        public IReadOnlyList<RoadPoint> Outline { get; }
        public IReadOnlyList<ParkingAisle> Aisles { get; }
        public IReadOnlyList<ParkingStall> Stalls { get; }
        /// <summary>Empty when the lot was laid out; otherwise the reason it was not.</summary>
        public string Skipped { get; }
    }

    /// <summary>
    /// Lays a mapped parking area (OpenStreetMap amenity=parking, any shape) out as aisles with stalls on
    /// both sides, the way a surface car park is built: the mapped aisles when the area has them, otherwise
    /// parallel aisles along the area's longest side, joined at their ends. Every stall lies wholly inside
    /// the outline and clear of every aisle and every other stall. Independent of the game.
    /// </summary>
    public static class ParkingLots
    {
        public static ParkingLotLayout Layout(IReadOnlyList<RoadPoint> outline, IReadOnlyList<IReadOnlyList<RoadPoint>>? mappedAisles = null, ParkingSpec? spec = null)
        {
            spec ??= new ParkingSpec();
            RoadPoint[] ring = Ring(outline);
            if (ring.Length < 3) return Skip(outline, "its outline is not a closed shape");

            var aisles = new List<ParkingAisle>();
            if (mappedAisles != null)
                foreach (IReadOnlyList<RoadPoint> line in mappedAisles)
                    for (int i = 1; i < line.Count; i++)
                        if (Distance(line[i - 1], line[i]) >= spec.StallWidth && (Inside(ring, line[i - 1]) || Inside(ring, line[i])))
                            aisles.Add(new ParkingAisle(line[i - 1], line[i], true));
            if (aisles.Count == 0) aisles.AddRange(DrawAisles(ring, spec));
            if (aisles.Count == 0) return Skip(outline, "it is too small or too narrow for an aisle with stalls");

            var stalls = new List<ParkingStall>();
            double reach = spec.AisleWidth / 2d + spec.StallDepth / 2d;
            for (int a = 0; a < aisles.Count; a++)
            {
                ParkingAisle aisle = aisles[a];
                double length = Distance(aisle.A, aisle.B);
                double ux = (aisle.B.X - aisle.A.X) / length, uz = (aisle.B.Z - aisle.A.Z) / length;
                int count = (int)Math.Floor(length / spec.StallWidth);
                double start = (length - count * spec.StallWidth) / 2d + spec.StallWidth / 2d;
                for (int side = -1; side <= 1; side += 2)
                {
                    double nx = -uz * side, nz = ux * side;
                    for (int k = 0; k < count; k++)
                    {
                        double along = start + k * spec.StallWidth;
                        var centre = new RoadPoint(aisle.A.X + ux * along + nx * reach, aisle.A.Z + uz * along + nz * reach);
                        if (!StallFits(ring, centre, ux, uz, nx, nz, spec)) continue;
                        if (TouchesAisle(aisles, a, centre, ux, uz, nx, nz, spec)) continue;
                        if (stalls.Any(s => Overlaps(s, centre, ux, uz, spec))) continue;
                        stalls.Add(new ParkingStall(centre, nx, nz));
                    }
                }
            }
            if (stalls.Count < spec.MinimumStalls)
                return Skip(outline, "fewer than " + spec.MinimumStalls + " stalls fit inside it");
            return new ParkingLotLayout(ring, aisles, stalls, string.Empty);
        }

        private static ParkingLotLayout Skip(IReadOnlyList<RoadPoint> outline, string reason) =>
            new ParkingLotLayout(outline, Array.Empty<ParkingAisle>(), Array.Empty<ParkingStall>(), reason);

        /// <summary>
        /// Parallel aisles along the longest side, one module (aisle and a stall row each side) apart, cut to
        /// the outline; neighbouring aisles are joined across their ends where the join stays inside the lot.
        /// </summary>
        private static List<ParkingAisle> DrawAisles(RoadPoint[] ring, ParkingSpec spec)
        {
            double ux = 1d, uz = 0d, longest = 0d;
            for (int i = 0; i < ring.Length; i++)
            {
                RoadPoint p = ring[i], q = ring[(i + 1) % ring.Length];
                double d = Distance(p, q);
                if (d > longest) { longest = d; ux = (q.X - p.X) / d; uz = (q.Z - p.Z) / d; }
            }
            double vx = -uz, vz = ux;
            double vMin = ring.Min(p => p.X * vx + p.Z * vz), vMax = ring.Max(p => p.X * vx + p.Z * vz);
            double module = spec.AisleWidth + 2d * spec.StallDepth;
            double inset = spec.Edge + spec.AisleWidth / 2d;
            double width = vMax - vMin - 2d * spec.Edge;

            // As many whole modules as fit, centred; a lot narrower than a module but wide enough for an
            // aisle with one row of stalls still gets one aisle along its middle.
            int rows = (int)Math.Floor(width / module);
            var offsets = new List<double>();
            if (rows >= 1)
            {
                double first = vMin + spec.Edge + (width - rows * module) / 2d + module / 2d;
                for (int r = 0; r < rows; r++) offsets.Add(first + r * module);
            }
            else if (width >= spec.AisleWidth + spec.StallDepth) offsets.Add(vMin + spec.Edge + spec.AisleWidth / 2d);

            var rowsOut = new List<List<ParkingAisle>>();
            foreach (double v in offsets)
            {
                var row = new List<ParkingAisle>();
                List<double> cuts = Crossings(ring, ux, uz, vx, vz, v);
                for (int i = 0; i + 1 < cuts.Count; i += 2)
                {
                    double from = cuts[i] + inset, to = cuts[i + 1] - inset;
                    if (to - from < 2d * spec.StallWidth) continue;
                    var a = new RoadPoint(ux * from + vx * v, uz * from + vz * v);
                    var b = new RoadPoint(ux * to + vx * v, uz * to + vz * v);
                    // The aisle's own width has to fit as well: sample both edges along it.
                    if (!CorridorInside(ring, a, b, spec.AisleWidth / 2d)) continue;
                    row.Add(new ParkingAisle(a, b, false));
                }
                rowsOut.Add(row);
            }

            var result = rowsOut.SelectMany(r => r).ToList();
            for (int r = 0; r + 1 < rowsOut.Count; r++)
                foreach (ParkingAisle lower in rowsOut[r])
                {
                    // Join to the nearest aisle of the next row at whichever end pair gives a join inside the lot.
                    ParkingAisle? best = null;
                    double bestLength = double.MaxValue;
                    foreach (ParkingAisle upper in rowsOut[r + 1])
                        foreach (ParkingAisle join in new[] { new ParkingAisle(lower.A, upper.A, false), new ParkingAisle(lower.B, upper.B, false) })
                        {
                            double d = Distance(join.A, join.B);
                            if (d < bestLength && d <= 2d * module && CorridorInside(ring, join.A, join.B, spec.AisleWidth / 2d)) { best = join; bestLength = d; }
                        }
                    if (best.HasValue) result.Add(best.Value);
                }
            return result;
        }

        /// <summary>Where the line at cross offset v meets the outline, as sorted along-distances (pairs are inside spans).</summary>
        private static List<double> Crossings(RoadPoint[] ring, double ux, double uz, double vx, double vz, double v)
        {
            var cuts = new List<double>();
            for (int i = 0; i < ring.Length; i++)
            {
                RoadPoint p = ring[i], q = ring[(i + 1) % ring.Length];
                double pv = p.X * vx + p.Z * vz - v, qv = q.X * vx + q.Z * vz - v;
                if ((pv < 0d) == (qv < 0d)) continue;
                double t = pv / (pv - qv);
                double x = p.X + (q.X - p.X) * t, z = p.Z + (q.Z - p.Z) * t;
                cuts.Add(x * ux + z * uz);
            }
            cuts.Sort();
            return cuts;
        }

        private static bool CorridorInside(RoadPoint[] ring, RoadPoint a, RoadPoint b, double half)
        {
            double length = Distance(a, b);
            if (length < 1e-6) return false;
            double ux = (b.X - a.X) / length, uz = (b.Z - a.Z) / length, nx = -uz, nz = ux;
            int steps = Math.Max(1, (int)Math.Ceiling(length / 2d));
            for (int i = 0; i <= steps; i++)
            {
                double along = length * i / steps;
                for (int side = -1; side <= 1; side++)
                    if (!Inside(ring, new RoadPoint(a.X + ux * along + nx * half * side, a.Z + uz * along + nz * half * side))) return false;
            }
            return true;
        }

        private static bool StallFits(RoadPoint[] ring, RoadPoint centre, double ux, double uz, double nx, double nz, ParkingSpec spec)
        {
            double hw = spec.StallWidth / 2d, hd = spec.StallDepth / 2d;
            for (int i = -1; i <= 1; i++)
                for (int j = -1; j <= 1; j++)
                    if (!Inside(ring, new RoadPoint(centre.X + ux * hw * i + nx * hd * j, centre.Z + uz * hw * i + nz * hd * j))) return false;
            return true;
        }

        /// <summary>True when the stall's rectangle reaches into the drive width of any aisle other than its own.</summary>
        private static bool TouchesAisle(List<ParkingAisle> aisles, int own, RoadPoint centre, double ux, double uz, double nx, double nz, ParkingSpec spec)
        {
            double hw = spec.StallWidth / 2d, hd = spec.StallDepth / 2d, clear = spec.AisleWidth / 2d - 0.01d;
            for (int a = 0; a < aisles.Count; a++)
            {
                if (a == own) continue;
                for (int i = -1; i <= 1; i++)
                    for (int j = -1; j <= 1; j++)
                    {
                        var p = new RoadPoint(centre.X + ux * hw * i + nx * hd * j, centre.Z + uz * hw * i + nz * hd * j);
                        if (DistanceToSegment(p, aisles[a].A, aisles[a].B) < clear) return true;
                    }
            }
            return false;
        }

        /// <summary>Two stalls overlap when their rectangles do; checked in the new stall's frame, which is exact for parallel rows.</summary>
        private static bool Overlaps(ParkingStall other, RoadPoint centre, double ux, double uz, ParkingSpec spec)
        {
            double dx = other.Centre.X - centre.X, dz = other.Centre.Z - centre.Z;
            if (dx * dx + dz * dz >= spec.StallDepth * spec.StallDepth + spec.StallWidth * spec.StallWidth) return false;
            double along = Math.Abs(dx * ux + dz * uz), across = Math.Abs(-dx * uz + dz * ux);
            // The other stall's half extents seen in this frame (it may be turned).
            double cos = Math.Abs(other.HeadingX * -uz + other.HeadingZ * ux), sin = Math.Sqrt(Math.Max(0d, 1d - cos * cos));
            double otherAlong = spec.StallWidth / 2d * cos + spec.StallDepth / 2d * sin, otherAcross = spec.StallDepth / 2d * cos + spec.StallWidth / 2d * sin;
            return along < spec.StallWidth / 2d + otherAlong - 0.01d && across < spec.StallDepth / 2d + otherAcross - 0.01d;
        }

        private static RoadPoint[] Ring(IReadOnlyList<RoadPoint> outline)
        {
            var ring = new List<RoadPoint>();
            foreach (RoadPoint p in outline)
                if (ring.Count == 0 || Distance(ring[ring.Count - 1], p) > 1e-6) ring.Add(p);
            if (ring.Count > 1 && Distance(ring[0], ring[ring.Count - 1]) <= 1e-6) ring.RemoveAt(ring.Count - 1);
            return ring.ToArray();
        }

        internal static bool Inside(RoadPoint[] ring, RoadPoint p)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
                if ((ring[i].Z > p.Z) != (ring[j].Z > p.Z)
                    && p.X < (ring[j].X - ring[i].X) * (p.Z - ring[i].Z) / (ring[j].Z - ring[i].Z) + ring[i].X) inside = !inside;
            return inside;
        }

        private static double DistanceToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = l2 < 1e-12 ? 0d : Math.Max(0d, Math.Min(1d, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return Distance(p, new RoadPoint(a.X + dx * t, a.Z + dz * t));
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
