using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Finds the planned road pieces a built game edge lies on, for the Road names Layer. The game
    /// gives no handle from a submission to the edges it built: later roads split earlier edges at
    /// new junctions, and the game merges two edges of one road type meeting at an existing node
    /// into one edge of up to 200 m (Game.Tools NodeReductionSystem, 1.6.4f1), so one edge can run
    /// along two planned pieces. Each stretch of the edge (between consecutive points of its
    /// polyline) belongs to the piece passing nearest its middle, within
    /// <see cref="MatchMetres"/>; a piece is credited with the length of the edge along it.
    /// </summary>
    public sealed class BuiltEdgeMatcher
    {
        /// <summary>How far a built edge may lie from the planned curve it was built from.</summary>
        public const double MatchMetres = 1.5d;

        /// <summary>Shorter stretches along a piece are where the edge only touches it at a junction.</summary>
        public const double MinimumStretchMetres = 2d;

        private const double CellMetres = 32d;

        private readonly IReadOnlyList<RoadSubmission> _submissions;
        private readonly RoadPoint[][] _polylines;
        private readonly Dictionary<(long, long), List<int>> _cells = new Dictionary<(long, long), List<int>>();

        public BuiltEdgeMatcher(IReadOnlyList<RoadSubmission> submissions)
        {
            _submissions = submissions ?? throw new ArgumentNullException(nameof(submissions));
            _polylines = new RoadPoint[submissions.Count][];
            for (int i = 0; i < submissions.Count; i++)
            {
                RoadSubmission s = submissions[i];
                // Points about every 2 m, so the polyline stays within centimetres of the curve.
                double hull = Distance(s.Start, s.Control1) + Distance(s.Control1, s.Control2) + Distance(s.Control2, s.End);
                int count = Math.Max(4, Math.Min(512, (int)Math.Ceiling(hull / 2d)));
                var points = new RoadPoint[count + 1];
                for (int k = 0; k <= count; k++) points[k] = At(s, k / (double)count);
                _polylines[i] = points;

                double minX = Math.Min(Math.Min(s.Start.X, s.Control1.X), Math.Min(s.Control2.X, s.End.X)) - MatchMetres;
                double maxX = Math.Max(Math.Max(s.Start.X, s.Control1.X), Math.Max(s.Control2.X, s.End.X)) + MatchMetres;
                double minZ = Math.Min(Math.Min(s.Start.Z, s.Control1.Z), Math.Min(s.Control2.Z, s.End.Z)) - MatchMetres;
                double maxZ = Math.Max(Math.Max(s.Start.Z, s.Control1.Z), Math.Max(s.Control2.Z, s.End.Z)) + MatchMetres;
                for (long x = Cell(minX); x <= Cell(maxX); x++)
                    for (long z = Cell(minZ); z <= Cell(maxZ); z++)
                    {
                        if (!_cells.TryGetValue((x, z), out List<int>? list)) _cells.Add((x, z), list = new List<int>());
                        list.Add(i);
                    }
            }
        }

        /// <summary>
        /// The pieces the built edge (as a polyline along its curve, a few metres between points)
        /// lies on, each with the length of the edge along it; empty when it lies on none.
        /// </summary>
        public IReadOnlyList<StreetPiece> Match(IReadOnlyList<RoadPoint> edge)
        {
            if (edge == null) throw new ArgumentNullException(nameof(edge));
            var lengths = new Dictionary<int, double>();
            var order = new List<int>();
            for (int k = 0; k + 1 < edge.Count; k++)
            {
                RoadPoint a = edge[k], b = edge[k + 1];
                var middle = new RoadPoint((a.X + b.X) / 2d, (a.Z + b.Z) / 2d);
                if (!_cells.TryGetValue((Cell(middle.X), Cell(middle.Z)), out List<int>? candidates)) continue;
                int best = -1;
                double bestDistance = MatchMetres;
                foreach (int i in candidates)
                {
                    double d = DistanceToPolyline(_polylines[i], middle);
                    if (d <= bestDistance) { bestDistance = d; best = i; }
                }
                if (best < 0) continue;
                if (!lengths.ContainsKey(best)) { lengths.Add(best, 0); order.Add(best); }
                lengths[best] += Distance(a, b);
            }
            return order.Where(i => lengths[i] >= MinimumStretchMetres).Select(i => new StreetPiece(_submissions[i], lengths[i])).ToArray();
        }

        private static long Cell(double v) => (long)Math.Floor(v / CellMetres);

        private static double DistanceToPolyline(RoadPoint[] line, RoadPoint p)
        {
            double best = double.MaxValue;
            for (int k = 0; k + 1 < line.Length; k++)
            {
                RoadPoint a = line[k];
                double abx = line[k + 1].X - a.X, abz = line[k + 1].Z - a.Z;
                double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * abx + (p.Z - a.Z) * abz) / Math.Max(abx * abx + abz * abz, 1e-12)));
                best = Math.Min(best, Distance(p, new RoadPoint(a.X + abx * t, a.Z + abz * t)));
            }
            return best;
        }

        private static RoadPoint At(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(
                u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        private static double Distance(RoadPoint a, RoadPoint b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }
    }
}
