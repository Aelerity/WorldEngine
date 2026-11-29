using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The offline model of the game's invalid-shape rule for every planned piece (roads, tracks and
    /// paths, at any level): which pieces the game will flag as "folding back on itself".
    /// </summary>
    /// <remarks>
    /// <para>The game's rule (Game.Net.ValidationHelpers.ValidateEdge with CheckGeometryShape and
    /// CheckSegmentShape, Game.dll 1.6.4f1; see the overhaul notes, roads.md, ticket #81): an edge
    /// is flagged when, in its own edge geometry or in the node geometry at either end (unless that
    /// end is internal to a building or other owner), the left or the right outline steps backwards
    /// across the road at any of eight samples along a segment (a horizontal cross-product test, so
    /// heights never count). The edge geometry is what is left of the edge between the two node
    /// cuts (Game.Net.GeometrySystem: each end is cut where its outlines meet the outlines of the
    /// other roads at that node, widened by the node's offset). So an edge folds when its two cuts
    /// together are longer than the edge (the remaining stretch runs backwards), when the node
    /// geometry it spans folds, or when it bends tighter than its half width.</para>
    /// <para>Where the earlier model (RaisedShape: overlap (w1 + w2) / 2 / sin(angle) against the
    /// whole piece, at one end, angles under 90 degrees only, path widths unknown) visibly differs:
    /// the cut along an arm for a neighbour at angle a is where the arm's outline meets the
    /// neighbour's, (h_other + h_own cos a) / sin a, for every angle (a kink at a two-way node too);
    /// both ends' cuts are summed against the piece; and paths and tracks have their own widths.</para>
    /// <para>The game also flags a piece when a junction it meets folds: an error on a node or on an
    /// existing edge the preview changes is put on the batch's pieces meeting it. <see cref="Predict"/>
    /// says for each fold at which node it lies, so the pieces meeting it can be counted too.</para>
    /// </remarks>
    public static class ShapeModel
    {
        /// <summary>A piece the model expects the game to flag.</summary>
        public sealed class Fold
        {
            internal Fold(RoadSubmission piece, double startCut, double endCut, double length, double radius, string reason)
            {
                Piece = piece; StartCutMetres = startCut; EndCutMetres = endCut; LengthMetres = length; RadiusMetres = radius; Reason = reason;
            }

            public RoadSubmission Piece { get; }
            /// <summary>How far the node cut at the start reaches along the piece.</summary>
            public double StartCutMetres { get; }
            public double EndCutMetres { get; }
            public double LengthMetres { get; }
            /// <summary>The tightest bend radius of the piece.</summary>
            public double RadiusMetres { get; }
            public string Reason { get; }
            /// <summary>The ends where the fold lies (the node cut reaching furthest when the cuts overlap).</summary>
            public IReadOnlyList<string> Nodes => Reason == BendReason ? Array.Empty<string>()
                : StartCutMetres >= EndCutMetres ? new[] { Piece.StartEndpoint } : new[] { Piece.EndEndpoint };

            public override string ToString() => Piece.PieceId + ": " + Reason;
        }

        /// <summary>The reason of a fold from the node cuts.</summary>
        public const string CutReason = "the junction cuts at its two ends overlap";
        /// <summary>The reason of a fold from a bend.</summary>
        public const string BendReason = "it bends tighter than half its width";

        /// <summary>The prefab width of a piece from the catalogue's road, track and path types (16 m when unknown).</summary>
        public static Func<RoadSubmission, double> Widths(RoadCatalogue catalogue)
        {
            var widths = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (RoadType t in catalogue.Types) if (!widths.ContainsKey(t.PrefabId)) widths.Add(t.PrefabId, t.WidthMeters);
            foreach (TrackType t in catalogue.Tracks) if (!widths.ContainsKey(t.PrefabId)) widths.Add(t.PrefabId, t.WidthMeters);
            foreach (PathType t in catalogue.Paths) if (!widths.ContainsKey(t.PrefabId)) widths.Add(t.PrefabId, t.WidthMeters);
            return s => widths.TryGetValue(s.PrefabId, out double w) ? w : 16d;
        }

        /// <summary>
        /// The node cut along an arm of half width <paramref name="own"/> for a neighbour of half width
        /// <paramref name="other"/> leaving the same node at <paramref name="angle"/> radians from it:
        /// where the arm's outline meets the neighbour's, or 0 where they part at once.
        /// </summary>
        public static double Cut(double own, double other, double angle)
        {
            double sine = Math.Sin(angle);
            if (sine < 1e-6) return angle < Math.PI / 2 ? double.PositiveInfinity : 0d;
            // Nearly straight on (a kink): the inner outlines meet; the game blends a change of width
            // over a transition rather than cutting it where nearly parallel outlines would meet.
            if (angle > KinkRadians) { double h = Math.Min(own, other); return h * (1 + Math.Cos(angle)) / sine; }
            return Math.Max(0d, (other + own * Math.Cos(angle)) / sine);
        }

        /// <summary>A piece's length along its curve.</summary>
        public static double LengthOf(RoadSubmission s) => RoadsFinish.LengthOf(s);

        /// <summary>Arms further apart than this (120 degrees) meet as a kink.</summary>
        private const double KinkRadians = 2d * Math.PI / 3d;

        /// <summary>Every piece of <paramref name="pieces"/> the model expects the game to flag as an invalid shape.</summary>
        /// <param name="pieces">Every piece the game will hold at once (several networks may be passed together: paths meet roads).</param>
        public static IReadOnlyList<Fold> Predict(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, double> width)
        {
            var arms = new Dictionary<string, List<(RoadSubmission Piece, bool AtStart, double Dx, double Dz, double Half)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
            {
                if (s.StartEndpoint == s.EndEndpoint) continue;
                double half = width(s) / 2d;
                foreach (bool atStart in new[] { true, false })
                {
                    string id = atStart ? s.StartEndpoint : s.EndEndpoint;
                    (double dx, double dz) = Direction(s, atStart);
                    if (!arms.TryGetValue(id, out var list)) arms.Add(id, list = new List<(RoadSubmission, bool, double, double, double)>());
                    list.Add((s, atStart, dx, dz, half));
                }
            }
            double CutAt(RoadSubmission s, bool atStart)
            {
                string id = atStart ? s.StartEndpoint : s.EndEndpoint;
                var here = arms[id];
                var me = here.First(a => ReferenceEquals(a.Piece, s) && a.AtStart == atStart);
                double cut = 0;
                foreach (var b in here)
                {
                    if (ReferenceEquals(b.Piece, s) && b.AtStart == atStart) continue;
                    double angle = Math.Acos(Math.Max(-1d, Math.Min(1d, me.Dx * b.Dx + me.Dz * b.Dz)));
                    cut = Math.Max(cut, Cut(me.Half, b.Half, angle));
                }
                return cut;
            }
            var result = new List<Fold>();
            foreach (RoadSubmission s in pieces)
            {
                if (s.StartEndpoint == s.EndEndpoint) continue;
                double length = RoadsFinish.LengthOf(s);
                double start = CutAt(s, true), end = CutAt(s, false);
                double radius = RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End);
                if (start + end > length) result.Add(new Fold(s, start, end, length, radius, CutReason));
                else if (radius < width(s) / 2d) result.Add(new Fold(s, start, end, length, radius, BendReason));
            }
            return result;
        }

        private static (double, double) Direction(RoadSubmission s, bool atStart)
        {
            RoadPoint o = atStart ? s.Start : s.End;
            foreach (RoadPoint p in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                double d = Math.Sqrt((p.X - o.X) * (p.X - o.X) + (p.Z - o.Z) * (p.Z - o.Z));
                if (d > 1e-6) return ((p.X - o.X) / d, (p.Z - o.Z) / d);
            }
            return (1d, 0d);
        }
    }
}
