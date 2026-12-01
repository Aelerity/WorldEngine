using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Where the surfaces of two planned ground roads that share no junction touch (issue #81).
    /// The game refuses such a piece when it checks it again: where the centre lines are closer
    /// than the two half widths, about half to two thirds of the built pieces fail the re-check
    /// (San Francisco, 2026-11-28), against 2% with 6 m between the surfaces.
    /// <see cref="StreetScores.ParallelOverlaps"/> counts only roads running side by side for 8 m
    /// or more; this counts every contact, the ones at a piece's end beside a neighbouring
    /// junction included.
    /// </summary>
    internal static class SurfaceContacts
    {
        private const double CellMetres = 32;
        private const double StepMetres = 4;
        /// <summary>A contact within this distance of a piece's end counts as at its end.</summary>
        internal const double EndMetres = 12;

        internal sealed class Contact
        {
            public Contact(RoadSubmission a, RoadSubmission b, double depth, RoadPoint at, bool aEnd, bool bEnd, double angleDegrees, bool oneApart)
            {
                A = a; B = b; DepthMetres = depth; At = at; AtEndOfA = aEnd; AtEndOfB = bEnd; AngleDegrees = angleDegrees; OneJunctionApart = oneApart;
            }
            public RoadSubmission A { get; }
            public RoadSubmission B { get; }
            /// <summary>How far the two surfaces reach into each other at the closest point.</summary>
            public double DepthMetres { get; }
            public RoadPoint At { get; }
            public bool AtEndOfA { get; }
            public bool AtEndOfB { get; }
            /// <summary>Between the two courses where they touch, 0 to 90.</summary>
            public double AngleDegrees { get; }
            /// <summary>One piece joins an end of A to an end of B.</summary>
            public bool OneJunctionApart { get; }
            public string Where => AtEndOfA && AtEndOfB ? "both ends" : AtEndOfA || AtEndOfB ? "one end" : "mid-piece";
        }

        /// <summary>Every pair of ground pieces sharing no junction whose surfaces touch, deepest first.</summary>
        internal static List<Contact> Find(IReadOnlyList<RoadSubmission> submissions, Func<RoadSubmission, double> width)
        {
            RoadSubmission[] roads = submissions.Where(s => s.Level == 0).ToArray();
            var lines = new RoadPoint[roads.Length][];
            var half = new double[roads.Length];
            var grid = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < roads.Length; i++)
            {
                int steps = Math.Max(2, Math.Min(64, (int)Math.Ceiling(RoadsFinish.LengthOf(roads[i]) / StepMetres)));
                lines[i] = Enumerable.Range(0, steps + 1).Select(k => RoadsFinish.PointAt(roads[i], k / (double)steps)).ToArray();
                half[i] = width(roads[i]) / 2;
                var cells = new HashSet<(int, int)>();
                foreach (RoadPoint p in lines[i])
                    for (int x = Cell(p.X - half[i]); x <= Cell(p.X + half[i]); x++)
                        for (int z = Cell(p.Z - half[i]); z <= Cell(p.Z + half[i]); z++)
                            cells.Add((x, z));
                foreach ((int, int) c in cells)
                {
                    if (!grid.TryGetValue(c, out List<int>? list)) grid.Add(c, list = new List<int>());
                    list.Add(i);
                }
            }
            var at = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < roads.Length; i++)
                foreach (string end in new[] { roads[i].StartEndpoint, roads[i].EndEndpoint })
                {
                    if (!at.TryGetValue(end, out List<int>? list)) at.Add(end, list = new List<int>());
                    list.Add(i);
                }

            var result = new List<Contact>();
            var seen = new HashSet<(int, int)>();
            foreach (List<int> cell in grid.Values)
                for (int m = 0; m < cell.Count; m++)
                    for (int n = m + 1; n < cell.Count; n++)
                    {
                        int i = Math.Min(cell[m], cell[n]), j = Math.Max(cell[m], cell[n]);
                        if (!seen.Add((i, j))) continue;
                        RoadSubmission a = roads[i], b = roads[j];
                        if (a.StartEndpoint == b.StartEndpoint || a.StartEndpoint == b.EndEndpoint || a.EndEndpoint == b.StartEndpoint || a.EndEndpoint == b.EndEndpoint) continue;
                        (double distance, int ka, int kb, RoadPoint where) = Closest(lines[i], lines[j]);
                        double depth = half[i] + half[j] - distance;
                        if (depth <= 0) continue;
                        bool aEnd = Math.Min(ka, lines[i].Length - 1 - ka) * RoadsFinish.LengthOf(a) / (lines[i].Length - 1) < EndMetres;
                        bool bEnd = Math.Min(kb, lines[j].Length - 2 - kb) * RoadsFinish.LengthOf(b) / (lines[j].Length - 1) < EndMetres;
                        var ends = new HashSet<string>(StringComparer.Ordinal) { b.StartEndpoint, b.EndEndpoint };
                        bool oneApart = new[] { a.StartEndpoint, a.EndEndpoint }.Any(e => at[e].Any(k => k != i && (ends.Contains(roads[k].StartEndpoint) || ends.Contains(roads[k].EndEndpoint))));
                        result.Add(new Contact(a, b, depth, where, aEnd, bEnd, Angle(lines[i], ka, lines[j], kb), oneApart));
                    }
            return result.OrderByDescending(c => c.DepthMetres).ThenBy(c => c.A.PieceId, StringComparer.Ordinal).ThenBy(c => c.B.PieceId, StringComparer.Ordinal).ToList();
        }

        private static int Cell(double v) => (int)Math.Floor(v / CellMetres);

        // The closest approach of a's sample points to b's segments.
        private static (double Distance, int A, int B, RoadPoint Where) Closest(RoadPoint[] a, RoadPoint[] b)
        {
            double best = double.MaxValue; int bestA = 0, bestB = 0; RoadPoint where = a[0];
            for (int i = 0; i < a.Length; i++)
                for (int k = 0; k < b.Length - 1; k++)
                {
                    double x = b[k + 1].X - b[k].X, z = b[k + 1].Z - b[k].Z, l = x * x + z * z;
                    double t = l <= 0 ? 0 : Math.Max(0, Math.Min(1, ((a[i].X - b[k].X) * x + (a[i].Z - b[k].Z) * z) / l));
                    double dx = a[i].X - b[k].X - t * x, dz = a[i].Z - b[k].Z - t * z, d = Math.Sqrt(dx * dx + dz * dz);
                    if (d < best) { best = d; bestA = i; bestB = k; where = a[i]; }
                }
            return (best, bestA, bestB, where);
        }

        private static double Angle(RoadPoint[] a, int ka, RoadPoint[] b, int kb)
        {
            int i = Math.Min(ka, a.Length - 2);
            double ax = a[i + 1].X - a[i].X, az = a[i + 1].Z - a[i].Z, bx = b[kb + 1].X - b[kb].X, bz = b[kb + 1].Z - b[kb].Z;
            double la = Math.Sqrt(ax * ax + az * az), lb = Math.Sqrt(bx * bx + bz * bz);
            if (la <= 0 || lb <= 0) return 0;
            double cos = Math.Min(1, Math.Abs(ax * bx + az * bz) / (la * lb));
            return Math.Acos(cos) * 180 / Math.PI;
        }
    }
}
