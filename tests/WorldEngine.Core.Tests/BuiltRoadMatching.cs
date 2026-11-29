using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;
using Cubic = WorldEngine.Core.Import.RoadCurveFit.Cubic;

namespace WorldEngine.Core.Tests
{
    internal sealed class BuiltRoadMatching
    {
        private const double ToleranceMetres = 2;
        private const double CellMetres = 32;
        private readonly Dictionary<(long, long), List<RoadSubmission>> _cells = new();

        internal enum Kind { Whole, RetryPart, ExtraSplit }

        internal sealed record Match(RoadSubmission Piece, Cubic Curve, string? StartEndpoint, string? EndEndpoint, Kind Kind);

        public BuiltRoadMatching(IReadOnlyList<RoadSubmission> pieces)
        {
            foreach (RoadSubmission piece in pieces)
            {
                RoadPoint[] points = { piece.Start, piece.Control1, piece.Control2, piece.End };
                for (long x = Cell(points.Min(p => p.X) - ToleranceMetres); x <= Cell(points.Max(p => p.X) + ToleranceMetres); x++)
                    for (long z = Cell(points.Min(p => p.Z) - ToleranceMetres); z <= Cell(points.Max(p => p.Z) + ToleranceMetres); z++)
                    {
                        if (!_cells.TryGetValue((x, z), out var cell)) _cells.Add((x, z), cell = new List<RoadSubmission>());
                        cell.Add(piece);
                    }
            }
        }

        public Match? Find(BuiltRoadsTsv.Edge edge)
        {
            Cubic built = edge.Curve;
            if (!_cells.TryGetValue((Cell(built.A.X), Cell(built.A.Z)), out var cell)) return null;
            RoadPoint middle = RoadCurveFit.Evaluate(built, 0.5);
            var candidates = new List<(Match Match, bool Hint, double Score)>();
            foreach (RoadSubmission piece in cell)
            {
                if (edge.PrefabId.Length != 0 && piece.PrefabId != edge.PrefabId) continue;
                bool hint = piece.PieceId == edge.PlannedPiece;
                if (TryWhole(piece, piece, Kind.Whole, hint)) continue;
                bool retry = false;
                foreach (RoadSubmission part in piece.RetryParts)
                    retry |= TryWhole(piece, part, Kind.RetryPart, hint);
                if (retry) continue;

                Cubic planned = CurveOf(piece);
                var (from, startMiss) = Nearest(planned, built.A);
                if (startMiss > ToleranceMetres) continue;
                var (to, endMiss) = Nearest(planned, built.D);
                if (endMiss > ToleranceMetres || Math.Abs(from - to) < 0.001) continue;
                double middleMiss = Nearest(planned, middle).Distance;
                if (middleMiss > ToleranceMetres) continue;
                // Prefer original endpoints when they are close, even if a snap moved them along the curve.
                if (Distance(built.A, from < to ? planned.A : planned.D) <= ToleranceMetres) from = from < to ? 0 : 1;
                if (Distance(built.D, from < to ? planned.D : planned.A) <= ToleranceMetres) to = from < to ? 1 : 0;
                candidates.Add((new Match(piece, RoadCurveFit.Slice(planned, from, to), Endpoint(piece, from), Endpoint(piece, to), Kind.ExtraSplit),
                    hint, startMiss + endMiss + middleMiss));
            }

            var best = candidates.OrderByDescending(a => a.Hint).ThenBy(a => a.Match.Kind == Kind.ExtraSplit).ThenBy(a => a.Score).Take(2).ToArray();
            if (best.Length == 0) return null;
            // A near tie between pieces (e.g. stacked roads) has no trustworthy owner without a hint.
            if (best.Length > 1 && best[0].Hint == best[1].Hint && (best[0].Match.Kind == Kind.ExtraSplit) == (best[1].Match.Kind == Kind.ExtraSplit)
                && best[1].Score - best[0].Score < 0.02 && best[0].Match.Piece != best[1].Match.Piece) return null;
            return best[0].Match;

            bool TryWhole(RoadSubmission piece, RoadSubmission part, Kind kind, bool hint)
            {
                double a = Distance(built.A, part.Start), d = Distance(built.D, part.End);
                double reverseA = Distance(built.A, part.End), reverseD = Distance(built.D, part.Start);
                bool reversed = Math.Max(reverseA, reverseD) < Math.Max(a, d);
                if (reversed) { a = reverseA; d = reverseD; }
                if (Math.Max(a, d) > ToleranceMetres) return false;
                Cubic c = CurveOf(part);
                Cubic oriented = reversed ? new Cubic(c.D, c.C, c.B, c.A) : c;
                string start = reversed ? part.EndEndpoint : part.StartEndpoint, end = reversed ? part.StartEndpoint : part.EndEndpoint;
                candidates.Add((new Match(piece, oriented, start, end, kind), hint, a + d + Distance(middle, RoadCurveFit.Evaluate(c, 0.5))));
                return true;
            }
        }

        private static (double T, double Distance) Nearest(Cubic curve, RoadPoint point)
        {
            // Project onto a sampled curve, then refine around the nearest span.
            const int steps = 32;
            RoadPoint a = curve.A;
            double best = double.PositiveInfinity, t = 0;
            for (int i = 1; i <= steps; i++)
            {
                RoadPoint b = RoadCurveFit.Evaluate(curve, i / (double)steps);
                double x = b.X - a.X, z = b.Z - a.Z;
                double f = Math.Clamp(((point.X - a.X) * x + (point.Z - a.Z) * z) / Math.Max(x * x + z * z, 1e-12), 0, 1);
                double d = Distance(point, new RoadPoint(a.X + f * x, a.Z + f * z));
                if (d < best) { best = d; t = (i - 1 + f) / steps; }
                a = b;
            }
            double lo = Math.Max(0, t - 1d / steps), hi = Math.Min(1, t + 1d / steps);
            for (int i = 0; i < 18; i++)
            {
                double left = (2 * lo + hi) / 3, right = (lo + 2 * hi) / 3;
                if (Distance(point, RoadCurveFit.Evaluate(curve, left)) < Distance(point, RoadCurveFit.Evaluate(curve, right))) hi = right;
                else lo = left;
            }
            t = (lo + hi) / 2;
            return (t, Distance(point, RoadCurveFit.Evaluate(curve, t)));
        }

        private static long Cell(double value) => (long)Math.Floor(value / CellMetres);
        private static Cubic CurveOf(RoadSubmission s) => new(s.Start, s.Control1, s.Control2, s.End);
        private static string? Endpoint(RoadSubmission s, double t) => t == 0 ? s.StartEndpoint : t == 1 ? s.EndEndpoint : null;
        internal static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
