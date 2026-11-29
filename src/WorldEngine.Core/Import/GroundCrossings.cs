using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    internal static class GroundCrossings
    {
        private const int Steps = 8;
        private const double CellMetres = 32;

        private readonly struct Span
        {
            public Span(RoadSubmission piece, RoadPoint start, RoadPoint end)
            { Piece = piece; Start = start; End = end; }

            public RoadSubmission Piece { get; }
            public RoadPoint Start { get; }
            public RoadPoint End { get; }

            public IEnumerable<(int, int)> Cells()
            {
                int Cell(double x) => (int)Math.Floor(x / CellMetres);
                for (int x = Cell(Math.Min(Start.X, End.X)); x <= Cell(Math.Max(Start.X, End.X)); x++)
                    for (int z = Cell(Math.Min(Start.Z, End.Z)); z <= Cell(Math.Max(Start.Z, End.Z)); z++)
                        yield return (x, z);
            }
        }

        public static int Report(IReadOnlyList<RoadSubmission> pieces, List<ReportEntry> report)
        {
            var grid = new Dictionary<(int, int), List<Span>>();
            var clashes = new Dictionary<string, Dictionary<string, RoadPoint>>(StringComparer.Ordinal);
            var pairs = new HashSet<(RoadSubmission, RoadSubmission)>();
            foreach (RoadSubmission piece in pieces)
            {
                if (piece.Level != 0) continue;
                RoadPoint start = piece.Start;
                for (int step = 1; step <= Steps; step++)
                {
                    RoadPoint end = RoadsFinish.PointAt(piece, step / (double)Steps);
                    var span = new Span(piece, start, end);
                    foreach (var cell in span.Cells())
                    {
                        if (!grid.TryGetValue(cell, out var seen)) grid.Add(cell, seen = new List<Span>());
                        foreach (Span other in seen)
                        {
                            if (other.Piece == piece || !Crosses(span, other, out RoadPoint at)) continue;
                            pairs.Add((other.Piece, piece));
                            if (other.Piece.Feature == piece.Feature) continue;
                            Add(piece.Feature, other.Piece.Feature, at);
                            Add(other.Piece.Feature, piece.Feature, at);
                        }
                        seen.Add(span);
                    }
                    start = end;
                }
            }

            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !clashes.TryGetValue(e.Feature, out var others)) continue;
                string note = string.Join("; ", others.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
                    string.Format(CultureInfo.InvariantCulture, "crosses {0} at ground level near ({1:0}, {2:0}) without a junction",
                        p.Key, p.Value.X, p.Value.Z)));
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature,
                    e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
            }

            return pairs.Count;

            void Add(string feature, string other, RoadPoint at)
            {
                if (!clashes.TryGetValue(feature, out var roads))
                    clashes.Add(feature, roads = new Dictionary<string, RoadPoint>(StringComparer.Ordinal));
                if (!roads.ContainsKey(other)) roads.Add(other, at);
            }
        }

        private static bool Crosses(Span a, Span b, out RoadPoint at)
        {
            at = default;
            double ux = a.End.X - a.Start.X, uz = a.End.Z - a.Start.Z;
            double vx = b.End.X - b.Start.X, vz = b.End.Z - b.Start.Z;
            double det = ux * vz - uz * vx;
            if (Math.Abs(det) < 1e-8) return false;
            double x = b.Start.X - a.Start.X, z = b.Start.Z - a.Start.Z;
            double t = (x * vz - z * vx) / det, s = (x * uz - z * ux) / det;
            if (t < 0 || t > 1 || s < 0 || s > 1) return false;
            at = new RoadPoint(a.Start.X + t * ux, a.Start.Z + t * uz);
            return !JoinedAt(a.Piece, b.Piece, at);
        }

        private static bool JoinedAt(RoadSubmission a, RoadSubmission b, RoadPoint at) =>
            ((a.StartEndpoint == b.StartEndpoint || a.StartEndpoint == b.EndEndpoint) && Near(a.Start, at))
            || ((a.EndEndpoint == b.StartEndpoint || a.EndEndpoint == b.EndEndpoint) && Near(a.End, at));

        private static bool Near(RoadPoint a, RoadPoint b) =>
            (a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z) <= 1;
    }
}
