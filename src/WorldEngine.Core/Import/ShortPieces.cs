using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Joins pieces shorter than the game's shortest edge to the neighbour they meet end to end
    /// (ticket #84, for paths). In the SF Everything run of 2141335f, 3,188 of 17,792 ground path pieces
    /// were shorter than that; 987 were flagged, and the second pass could not force them (a part
    /// shorter than the game's minimum is not forced), so ~960 path pieces were not built and their
    /// neighbours' ends left open. A short piece is joined at an end where exactly one other piece of
    /// the same type continues (no road joins there), when the joined curve keeps both source pieces
    /// within the narrower's half width (at least 1 m); the joined piece keeps the neighbour's identity.
    /// Same rule as the roads' RoadsCleanup.AbsorbShortPieces, for pieces that are not road types.
    /// </summary>
    public static class ShortPieces
    {
        /// <param name="pieces">The pieces, in plan order (the result keeps that order).</param>
        /// <param name="minimum">The shortest piece the game builds of this type.</param>
        /// <param name="halfWidth">Half the piece's width.</param>
        /// <param name="fixedEnd">An endpoint that must stay (a join on a road or track).</param>
        /// <param name="oneWay">Whether the piece's type is one-way.</param>
        /// <param name="joins">The index of each short piece joined and the piece it was joined into (the joined result).</param>
        /// <returns>Aligned with <paramref name="pieces"/>: null where the piece was joined into another, else the piece (joined to its short neighbours).</returns>
        public static RoadSubmission?[] Join(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, double> minimum, Func<RoadSubmission, double> halfWidth,
            Func<string, bool> fixedEnd, Func<RoadSubmission, bool> oneWay, out List<(int Short, RoadSubmission Into)> joins)
        {
            joins = new List<(int, RoadSubmission)>();
            var live = new List<RoadSubmission?>(pieces);
            var at = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
                foreach (string id in Ends(pieces[i]))
                {
                    if (!at.TryGetValue(id, out List<int>? list)) at.Add(id, list = new List<int>());
                    list.Add(i);
                }
            foreach (int i in Enumerable.Range(0, pieces.Count).OrderBy(i => RoadsFinish.LengthOf(pieces[i])).ToList())
            {
                RoadSubmission? piece = live[i];
                if (piece == null || piece.StartEndpoint == piece.EndEndpoint || RoadsFinish.LengthOf(piece) >= minimum(piece)) continue;
                foreach (string joint in new[] { piece.EndEndpoint, piece.StartEndpoint })
                {
                    if (fixedEnd(joint) || !at.TryGetValue(joint, out List<int>? here) || here.Count != 2) continue;
                    int j = here[0] == i ? here[1] : here[0];
                    RoadSubmission? neighbour = live[j];
                    if (j == i || neighbour == null || neighbour.PrefabId != piece.PrefabId) continue;
                    RoadSubmission? joined = TryJoin(piece, neighbour, joint, Math.Max(1.0, Math.Min(halfWidth(piece), halfWidth(neighbour))), oneWay(piece));
                    if (joined == null) continue;
                    live[i] = null;
                    live[j] = joined;
                    at.Remove(joint);
                    string far = piece.StartEndpoint == joint ? piece.EndEndpoint : piece.StartEndpoint;
                    List<int> farList = at[far];
                    farList.Remove(i);
                    farList.Add(j);
                    joins.Add((i, joined));
                    break;
                }
            }
            return live.ToArray();
        }

        private static IEnumerable<string> Ends(RoadSubmission s) => s.StartEndpoint == s.EndEndpoint ? new[] { s.StartEndpoint } : new[] { s.StartEndpoint, s.EndEndpoint };

        private static RoadSubmission? TryJoin(RoadSubmission piece, RoadSubmission neighbour, string joint, double tolerance, bool oneWay)
        {
            string far = piece.StartEndpoint == joint ? piece.EndEndpoint : piece.StartEndpoint;
            string neighbourFar = neighbour.StartEndpoint == joint ? neighbour.EndEndpoint : neighbour.StartEndpoint;
            if (far == neighbourFar || neighbourFar == joint || far == joint) return null;
            // Run the joined piece in the neighbour's direction.
            bool neighbourFirst = neighbour.EndEndpoint == joint;
            bool pieceForward = neighbourFirst ? piece.StartEndpoint == joint : piece.EndEndpoint == joint;
            if (!pieceForward && oneWay) return null; // one-way pieces meeting head to head
            (RoadPoint A, RoadPoint B, RoadPoint C, RoadPoint D) p = pieceForward ? (piece.Start, piece.Control1, piece.Control2, piece.End) : (piece.End, piece.Control2, piece.Control1, piece.Start);
            var n = (neighbour.Start, neighbour.Control1, neighbour.Control2, neighbour.End);
            var first = neighbourFirst ? n : p;
            var second = neighbourFirst ? p : n;
            double firstLength = Length(first), secondLength = Length(second), total = firstLength + secondLength;
            if (total > RoadCurveFit.MaximumLengthMetres) return null;
            RoadPoint start = first.Item1, end = second.Item4;
            RoadPoint b = Along(start, Direction(start, first.Item2, first.Item3, first.Item4), Distance(start, first.Item2) + (total - firstLength) / 3d);
            RoadPoint c = Along(end, Direction(end, second.Item3, second.Item2, second.Item1), Distance(end, second.Item3) + (total - secondLength) / 3d);
            RoadPoint[] merged = Samples(start, b, c, end, 32);
            foreach (RoadPoint s in Samples(first.Item1, first.Item2, first.Item3, first.Item4, 8).Concat(Samples(second.Item1, second.Item2, second.Item3, second.Item4, 8)))
                if (DistanceToPolyline(s, merged) > tolerance) return null;
            string startId = neighbourFirst ? neighbour.StartEndpoint : far, endId = neighbourFirst ? far : neighbour.EndEndpoint;
            return new RoadSubmission(neighbour.Feature, neighbour.SourceId, neighbour.PieceId, neighbour.PrefabId, startId, endId, start, b, c, end, neighbour.Name);
        }

        private static double Length((RoadPoint, RoadPoint, RoadPoint, RoadPoint) c) =>
            RoadsFinish.LengthOf(new RoadSubmission("x", "x", "x", "x", "s", "e", c.Item1, c.Item2, c.Item3, c.Item4));

        private static RoadPoint Direction(RoadPoint origin, RoadPoint p1, RoadPoint p2, RoadPoint p3)
        {
            foreach (RoadPoint p in new[] { p1, p2, p3 })
            {
                double d = Distance(origin, p);
                if (d > 1e-6) return new RoadPoint((p.X - origin.X) / d, (p.Z - origin.Z) / d);
            }
            return new RoadPoint(0, 0);
        }

        private static RoadPoint Along(RoadPoint origin, RoadPoint direction, double length) => new RoadPoint(origin.X + direction.X * length, origin.Z + direction.Z * length);

        private static RoadPoint[] Samples(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, int steps)
        {
            var points = new RoadPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps, u = 1 - t;
                points[i] = new RoadPoint(u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X, u * u * u * a.Z + 3 * u * u * t * b.Z + 3 * u * t * t * c.Z + t * t * t * d.Z);
            }
            return points;
        }

        private static double DistanceToPolyline(RoadPoint p, RoadPoint[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                best = Math.Min(best, Distance(p, new RoadPoint(a.X + dx * t, a.Z + dz * t)));
            }
            return best;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
