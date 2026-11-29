using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// An offline model of the game's invalid-shape test for planned pieces (roads, tracks and paths
    /// at once): it rebuilds the outlines the game gives each edge and each edge end at a junction,
    /// and applies the game's fold test to them.
    /// </summary>
    /// <remarks>
    /// <para>What the game does (Cities: Skylines II 1.6.4f1, Game.Net.GeometrySystem and
    /// Game.Net.ValidationHelpers; written down in the overhaul notes, roads.md, ticket #93):</para>
    /// <list type="bullet">
    /// <item>Every edge is split at the point where its direction is half-way between its start and
    /// end directions; each half is offset by half the width to the left and the right (a smooth
    /// offset fitted through the offset start, middle and end, so a tight curve's inner outline
    /// can loop).</item>
    /// <item>At each end the edge is cut back (a parameter along the two halves, 0..2, per side):
    /// where its outline meets the outline (or the rounded cap behind the node) of every other edge
    /// at the node, widened by twice the composition's node offset; for every non-straight node,
    /// node with three or more edges, or edge of another layer, at least the prefab's minimum node
    /// offset along the outline (highways 2 m + half their width, train tracks 10 m, tram tracks 8 m,
    /// roads and paths 0). Grade changes between arms also require more trim, and an arm's own
    /// grade widens the outlines it has to clear. The shorter side is then pulled towards the longer one so the cut
    /// stays roughly square. The two ends' cuts together are limited to 1.98 of the 2.0.</item>
    /// <item>The rest of the edge becomes two segments (start half and end half). Each edge end
    /// gets two node segments: from its left corner (and its centre) half-way along a curve to the
    /// facing corner (and centre) of the nearest edge on that side; a path meeting a road runs to
    /// a curve along the road's side instead.</item>
    /// <item>A segment folds when, at any of eight steps along it, its left or right outline steps
    /// backwards across the line between the two outlines (heights never count). The edge is
    /// flagged ErrorType.InvalidShape when its two edge segments or the node segments at either
    /// end fold.</item>
    /// </list>
    /// <para>Not modelled: lane-layout transitions between different prefabs, crosswalk widths,
    /// roundabout and fixed-size nodes, straight node ends, middle connections, asymmetric roads
    /// and prefabs with symmetrical edges (bridges built as one span). Composition node offsets are
    /// not in the catalogue export; <see cref="Net.NodeOffset"/> carries them when known.</para>
    /// </remarks>
    public static class GameShape
    {
        /// <summary>The layers of the game's nets (Game.Net.Layer, as far as the model needs them).</summary>
        [Flags]
        public enum Layers
        {
            None = 0,
            Road = 1,
            TrainTrack = 2,
            Pathway = 4,
            TramTrack = 8,
            PublicTransportRoad = 16,
            SubwayTrack = 32,
        }

        /// <summary>What the model needs to know of a piece's prefab.</summary>
        public sealed class Net
        {
            public Net(double width, double minNodeOffset, double nodeOffset, Layers merge, Layers intersect, string prefab)
            {
                Width = width; MinNodeOffset = minNodeOffset; NodeOffset = nodeOffset; Merge = merge; Intersect = intersect; Prefab = prefab;
            }

            public double Width { get; }
            /// <summary>NetGeometryData.m_MinNodeOffset.</summary>
            public double MinNodeOffset { get; }
            /// <summary>The composition's node offset (the largest node offset of its pieces).</summary>
            public double NodeOffset { get; }
            public Layers Merge { get; }
            public Layers Intersect { get; }
            public string Prefab { get; }

            public static Net Road(string prefab, double width, bool highway, double nodeOffset = 0d) =>
                new Net(width, highway ? 2d + width / 2d : 0d, nodeOffset, Layers.Road | Layers.TramTrack | Layers.PublicTransportRoad,
                    Layers.Road | Layers.TrainTrack | Layers.Pathway | Layers.TramTrack | Layers.PublicTransportRoad, prefab);

            public static Net Path(string prefab, double width, double nodeOffset = 0d) =>
                new Net(width, 0d, nodeOffset, Layers.Pathway, Layers.Pathway, prefab);

            public static Net Track(string prefab, double width, TrackKind kind, double nodeOffset = 0d) => kind switch
            {
                TrackKind.Train => new Net(width, 10d, nodeOffset, Layers.TrainTrack, Layers.TrainTrack | Layers.Pathway, prefab),
                TrackKind.Tram => new Net(width, 8d, nodeOffset, Layers.TramTrack, Layers.TramTrack, prefab),
                _ => new Net(width, 9d, nodeOffset, Layers.SubwayTrack, Layers.SubwayTrack, prefab),
            };
        }

        /// <summary>Where on a piece the fold lies.</summary>
        public enum Part
        {
            Edge,
            StartNode,
            EndNode,
        }

        /// <summary>A piece the model expects the game to flag as an invalid shape.</summary>
        public sealed class Fold
        {
            internal Fold(RoadSubmission piece, Part part, double x, double z)
            {
                Piece = piece; Part = part; X = x; Z = z;
            }

            public RoadSubmission Piece { get; }
            /// <summary>The first part found folding (edge before the start node before the end node).</summary>
            public Part Part { get; }
            /// <summary>The middle of the folding steps, as the game places its error mark.</summary>
            public double X { get; }
            public double Z { get; }
            /// <summary>The node the fold lies at, or null for a fold in the edge itself.</summary>
            public string? Node => Part == Part.StartNode ? Piece.StartEndpoint : Part == Part.EndNode ? Piece.EndEndpoint : null;

            public override string ToString() => Piece.PieceId + ": " + Part;
        }

        /// <summary>The model's view of the catalogue's prefabs (roads, tracks, paths); unknown prefabs are 16 m roads. <paramref name="nodeOffset"/> stands in where the catalogue has no node offset.</summary>
        public static Func<RoadSubmission, Net> Nets(RoadCatalogue catalogue, double nodeOffset = 0d)
        {
            var nets = new Dictionary<string, Net>(StringComparer.Ordinal);
            foreach (RoadType t in catalogue.Types) if (!nets.ContainsKey(t.PrefabId)) nets.Add(t.PrefabId, Net.Road(t.PrefabId, t.WidthMeters, t.Highway, t.NodeOffsetMeters ?? nodeOffset));
            foreach (TrackType t in catalogue.Tracks) if (!nets.ContainsKey(t.PrefabId)) nets.Add(t.PrefabId, Net.Track(t.PrefabId, t.WidthMeters, t.Kind, nodeOffset));
            foreach (PathType t in catalogue.Paths) if (!nets.ContainsKey(t.PrefabId)) nets.Add(t.PrefabId, Net.Path(t.PrefabId, t.WidthMeters, nodeOffset));
            return s => nets.TryGetValue(s.PrefabId, out Net? n) ? n : Net.Road(s.PrefabId, 16d, false, nodeOffset);
        }

        /// <summary>Every piece of <paramref name="pieces"/> the model expects the game to flag as an invalid shape.</summary>
        /// <param name="pieces">Every piece the game holds at once (roads split where paths join them, tracks, paths).</param>
        public static IReadOnlyList<Fold> Predict(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, Net> nets) => Predict(pieces, nets, null);

        /// <summary>
        /// A node carrying one of the game's roundabout objects: the game cuts every road there back
        /// to its ring and builds the node's outlines as arcs round the centre.
        /// </summary>
        public sealed class RoundaboutNode
        {
            /// <param name="position">The node (the roundabout's centre).</param>
            /// <param name="middleRadius">The object's footprint radius plus 1 m (GeometrySystem.CalculateMiddleRadius).</param>
            /// <param name="laneRadius">How far the ring reaches out past the middle radius (NetCompositionHelpers.CalculateRoundaboutSize).</param>
            public RoundaboutNode(RoadPoint position, double middleRadius, double laneRadius)
            {
                Position = position; MiddleRadius = middleRadius; LaneRadius = laneRadius;
            }

            public RoadPoint Position { get; }
            public double MiddleRadius { get; }
            public double LaneRadius { get; }
        }

        /// <summary>As <see cref="Predict(IReadOnlyList{RoadSubmission}, Func{RoadSubmission, Net})"/>, with roundabout objects on the nodes named in <paramref name="roundabouts"/>.</summary>
        /// <param name="ground">Planned terrain height for ground pieces. If absent, only raised and lowered pieces supply grades.</param>
        public static IReadOnlyList<Fold> Predict(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, Net> nets, IReadOnlyDictionary<string, RoundaboutNode>? roundabouts,
            Func<double, double, double>? ground = null) => Predict(Build(pieces, nets, roundabouts, ground));

        internal static IReadOnlyList<Fold> PredictLocal(IReadOnlyList<RoadSubmission> context, HashSet<RoadSubmission> judged,
            Func<RoadSubmission, Net> nets, Func<double, double, double>? ground) => Predict(Build(context, nets, ground: ground, reuseCurves: true), judged);

        /// <summary>Models the built network using its node identities and the vertical rises of its two handles, measured away from each end.</summary>
        internal static IReadOnlyList<Fold> PredictBuilt(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, Net> nets,
            Func<RoadSubmission, (double StartRise, double EndRise, int Level)> placement) => Predict(Build(pieces, nets, placement: placement));

        // The game tests each pair of trimmed edge halves except the two at their shared end.
        // Sample the horizontal strips, with a tolerance for seams between consecutive halves.
        internal static bool JoinOverlaps(IReadOnlyList<RoadSubmission> context, Func<RoadSubmission, Net> nets,
            IReadOnlyCollection<RoadSubmission> firstRoads, IReadOnlyCollection<RoadSubmission> secondRoads,
            Func<double, double, double>? ground)
        {
            var edges = Build(context, nets, ground: ground);
            Edge[] others = edges.Where(e => secondRoads.Contains(e.Piece) && e.GeometryVisible).ToArray();
            return edges.Any(e => firstRoads.Contains(e.Piece) && e.GeometryVisible && others.Any(o => e != o && Intersects(e, o)));

            bool Intersects(Edge first, Edge second)
            {
                RoadSubmission a = first.Piece, b = second.Piece;
                var x = RoadsFinish.Bounds(a, first.Net.Width / 2d); var y = RoadsFinish.Bounds(b, second.Net.Width / 2d);
                if (x.MaxX < y.MinX || x.MinX > y.MaxX || x.MaxZ < y.MinZ || x.MinZ > y.MaxZ) return false;
                return a.StartEndpoint != b.StartEndpoint && Cross(first.StartHalf, second.StartHalf)
                    || a.StartEndpoint != b.EndEndpoint && Cross(first.StartHalf, second.EndHalf)
                    || a.EndEndpoint != b.StartEndpoint && Cross(first.EndHalf, second.StartHalf)
                    || a.EndEndpoint != b.EndEndpoint && Cross(first.EndHalf, second.EndHalf);
            }

            bool Cross(Seg left, Seg right)
            {
                V[][] other = Strips(right).ToArray();
                return Strips(left).Any(p => other.Any(q => !Separate(p, q) && !Separate(q, p)));
            }

            IEnumerable<V[]> Strips(Seg segment)
            {
                int n = Math.Max(1, (int)Math.Ceiling(Math.Max(segment.LengthR, segment.LengthL) / 4d));
                V l = segment.L.A, r = segment.R.A;
                for (int i = 1; i <= n; i++)
                {
                    V nextL = segment.L.At(i / (double)n), nextR = segment.R.At(i / (double)n);
                    if ((nextL - l).Length > 0.05 && (nextR - r).Length > 0.05)
                        yield return new[] { l, r, nextR, nextL };
                    l = nextL; r = nextR;
                }
            }

            bool Separate(V[] aStrip, V[] bStrip)
            {
                for (int i = 0; i < aStrip.Length; i++)
                {
                    V d = aStrip[(i + 1) % aStrip.Length] - aStrip[i];
                    if (d.Length < 0.001) continue;
                    double Across(V p) => (p.Z * d.X - p.X * d.Z) / d.Length;
                    if (aStrip.Max(Across) <= bStrip.Min(Across) + 0.20 || bStrip.Max(Across) <= aStrip.Min(Across) + 0.20)
                        return true;
                }
                return false;
            }
        }

        internal static double? CourseTurnCut(RoadCurveFit.Cubic curve, double start, double end)
        {
            var c = new Bz(new V(curve.A), new V(curve.B), new V(curve.C), new V(curve.D));
            return Dot(c.TangentAt(start).Normalized, c.TangentAt(end).Normalized) < -0.001
                ? MiddleTangent(c, start, end) : (double?)null;
        }

        /// <summary>Checks one exported segment's horizontal outlines for a fold.</summary>
        internal static bool OutlineFolds(RoadCurveFit.Cubic left, RoadCurveFit.Cubic right)
        {
            var bounds = new Box();
            Bz Curve(RoadCurveFit.Cubic c) => new Bz(new V(c.A), new V(c.B), new V(c.C), new V(c.D));
            return Folds(new Seg(Curve(left), Curve(right)), ref bounds);
        }

        private static IReadOnlyList<Fold> Predict(List<Edge> edges, HashSet<RoadSubmission>? judged = null)
        {
            var result = new List<Fold>();
            foreach (Edge e in edges)
            {
                if (judged != null && !judged.Contains(e.Piece)) continue;
                var bad = new Box();
                bool edgeFolds = false, startFolds = false, endFolds = false;
                if (e.GeometryVisible) { edgeFolds |= Folds(e.StartHalf, ref bad); edgeFolds |= Folds(e.EndHalf, ref bad); }
                (Seg left, Seg right) = e.Start.NodeGeometry();
                if (Visible(left, right)) { startFolds |= Folds(left, ref bad); startFolds |= Folds(right, ref bad); }
                (left, right) = e.EndAt.NodeGeometry();
                if (Visible(left, right)) { endFolds |= Folds(left, ref bad); endFolds |= Folds(right, ref bad); }
                if (edgeFolds || startFolds || endFolds)
                    result.Add(new Fold(e.Piece, edgeFolds ? Part.Edge : startFolds ? Part.StartNode : Part.EndNode, bad.CentreX, bad.CentreZ));
            }
            return result;
        }

        /// <summary>The outlines the model builds for one piece and whether each folds (for diagnosis).</summary>
        public static IReadOnlyList<string> Describe(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, Net> nets, string pieceId)
        {
            var lines = new List<string>();
            List<Edge> edges = Build(pieces, nets);
            string P(V v) => v.X.ToString("0.00") + "," + v.Z.ToString("0.00");
            string B(Bz b) => "(" + P(b.A) + " " + P(b.B) + " " + P(b.C) + " " + P(b.D) + ")";
            foreach (Edge e in edges.Where(x => x.Piece.PieceId == pieceId))
            {
                lines.Add("piece " + e.Piece.PieceId + " " + e.Piece.PrefabId + " w" + e.Net.Width + " len " + e.Length.ToString("0.0") + " offsets " + e.Offsets);
                var bad = new Box();
                lines.Add("  edge start L" + B(e.StartHalf.L) + " R" + B(e.StartHalf.R) + " fold " + Folds(e.StartHalf, ref bad));
                lines.Add("  edge end   L" + B(e.EndHalf.L) + " R" + B(e.EndHalf.R) + " fold " + Folds(e.EndHalf, ref bad));
                foreach (End end in new[] { e.Start, e.EndAt })
                {
                    (Seg l, Seg r) = end.NodeGeometry();
                    lines.Add("  node " + (end.AtStart ? "start" : "end") + " arms " + end.Node.Count + " left L" + B(l.L) + " R" + B(l.R) + " fold " + Folds(l, ref bad));
                    lines.Add("  node " + (end.AtStart ? "start" : "end") + "         right L" + B(r.L) + " R" + B(r.R) + " fold " + Folds(r, ref bad));
                }
            }
            return lines;
        }

        // Every piece as an edge joined to its two nodes, with its outlines cut back at both ends.
        private static List<Edge> Build(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, Net> nets, IReadOnlyDictionary<string, RoundaboutNode>? roundabouts = null,
            Func<double, double, double>? ground = null, Func<RoadSubmission, (double StartRise, double EndRise, int Level)>? placement = null,
            bool reuseCurves = false)
        {
            var edges = new List<Edge>(pieces.Count);
            var nodes = new Dictionary<string, List<End>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
            {
                if (placement == null && s.StartEndpoint == s.EndEndpoint) continue;
                var e = new Edge(s, nets(s), ground, placement?.Invoke(s), reuseCurves);
                if (e.Length < 1e-3) continue;
                edges.Add(e);
                e.Start = AddEnd(s.StartEndpoint, e, atStart: true);
                e.EndAt = AddEnd(s.EndEndpoint, e, atStart: false);
            }
            foreach (Edge e in edges) e.BuildEdgeGeometry();
            return edges;

            End AddEnd(string id, Edge edge, bool atStart)
            {
                if (!nodes.TryGetValue(id, out var list)) nodes.Add(id, list = new List<End>());
                var end = new End(edge, atStart, list);
                if (roundabouts != null && roundabouts.TryGetValue(id, out RoundaboutNode? round)) end.Round = round;
                list.Add(end);
                return end;
            }
        }

        // The game's fold test on one segment: eight steps; a step of the left outline must not go
        // backwards across the previous cross line, nor a step of the right outline across the new one.
        private static bool Folds(Seg s, ref Box bad)
        {
            if (ForwardThroughout(s)) return false;
            bool folds = false;
            V a = s.L.A, b = s.R.A, across = b - a;
            for (int i = 1; i <= 8; i++)
            {
                double t = i / 8d;
                V d = s.L.At(t), c = s.R.At(t);
                V left = d - a, right = c - b, next = c - d;
                if (left.LengthSquared < 1e-4) left = default;
                if (right.LengthSquared < 1e-4) right = default;
                if (Cross(left, across) < 0 || Cross(right, next) < 0)
                {
                    bad.Add(a); bad.Add(b); bad.Add(c); bad.Add(d);
                    folds = true;
                }
                a = d; b = c; across = next;
            }
            return folds;
        }

        private static bool ForwardThroughout(Seg s)
        {
            // The derivative of each outline is a positive combination of its three control
            // differences. So is each sampled step. The cross line through the two outlines
            // is a convex combination of their four control-point differences. If every pair
            // has a positive cross product, neither side can fold at any of the sampled steps.
            V a = s.R.A - s.L.A, b = s.R.B - s.L.B, c = s.R.C - s.L.C, d = s.R.D - s.L.D;
            double scale = Math.Max(LargestCoordinate(s.L), LargestCoordinate(s.R));
            double margin = 1e-11 * scale * scale;
            return Forward(s.L.B - s.L.A) && Forward(s.L.C - s.L.B) && Forward(s.L.D - s.L.C)
                && Forward(s.R.B - s.R.A) && Forward(s.R.C - s.R.B) && Forward(s.R.D - s.R.C);

            // Use the original sampled test for near-zero products or non-finite coordinates.
            bool Forward(V step) => Cross(step, a) > margin && Cross(step, b) > margin
                && Cross(step, c) > margin && Cross(step, d) > margin;

            static double LargestCoordinate(Bz curve) => Math.Max(Math.Max(Extent(curve.A), Extent(curve.B)), Math.Max(Extent(curve.C), Extent(curve.D)));
            static double Extent(V point) => Math.Max(Math.Abs(point.X), Math.Abs(point.Z));
        }

        // The y of the 3D cross product of two horizontal vectors (x, z).
        private static double Cross(V p, V q) => p.Z * q.X - p.X * q.Z;

        private static bool Visible(Seg left, Seg right) =>
            ChordExceeds(left.L, 0.05) || ChordExceeds(left.R, 0.05) || ChordExceeds(right.L, 0.05) || ChordExceeds(right.R, 0.05)
            || left.LengthL > 0.05 || left.LengthR > 0.05 || right.LengthL > 0.05 || right.LengthR > 0.05;

        // The endpoint distance is a lower bound on the sampled length. Leave the original
        // 16-segment calculation in charge near the boundary, including rounding at map scale.
        private static bool ChordExceeds(Bz curve, double minimum)
        {
            double padded = minimum + 1e-7;
            return (curve.D - curve.A).LengthSquared > padded * padded;
        }

        private struct Box
        {
            private double _minX, _minZ, _maxX, _maxZ;
            private bool _any;
            public void Add(V p)
            {
                if (!_any) { _minX = _maxX = p.X; _minZ = _maxZ = p.Z; _any = true; return; }
                _minX = Math.Min(_minX, p.X); _maxX = Math.Max(_maxX, p.X); _minZ = Math.Min(_minZ, p.Z); _maxZ = Math.Max(_maxZ, p.Z);
            }
            public double CentreX => (_minX + _maxX) / 2d;
            public double CentreZ => (_minZ + _maxZ) / 2d;
        }

        // A repair tests several arrangements of the same neighbouring pieces. The curve's
        // coordinates are immutable. Width, grade and the neighbours still belong to each trial.
        private static readonly ConditionalWeakTable<RoadSubmission, SavedCurve> Curves = new ConditionalWeakTable<RoadSubmission, SavedCurve>();

        private sealed class SavedCurve
        {
            public SavedCurve(RoadSubmission piece) => Curve = new HorizontalCurve(piece);
            public readonly HorizontalCurve Curve;
        }

        private readonly struct HorizontalCurve
        {
            public HorizontalCurve(RoadSubmission piece)
            {
                Curve = new Bz(new V(piece.Start), new V(piece.Control1), new V(piece.Control2), new V(piece.End));
                Length = Curve.Length();
                Curve.Divide(MiddleTangent(Curve, 0d, 1d), out First, out Second);
            }

            public readonly Bz Curve, First, Second;
            public readonly double Length;
        }

        /// <summary>One planned piece as the game will hold it.</summary>
        private sealed class Edge
        {
            public Edge(RoadSubmission piece, Net net, Func<double, double, double>? ground, (double StartRise, double EndRise, int Level)? placement, bool reuseCurve)
            {
                Piece = piece; Net = net;
                Level = placement?.Level ?? piece.Level;
                HorizontalCurve geometry = reuseCurve ? Curves.GetValue(piece, p => new SavedCurve(p)).Curve : new HorizontalCurve(piece);
                Curve = geometry.Curve; First = geometry.First; Second = geometry.Second; Length = geometry.Length;
                if (placement.HasValue)
                {
                    StartSlope = Slope(placement.Value.StartRise, Curve.StartTangent);
                    EndSlope = Slope(placement.Value.EndRise, Curve.EndTangent);
                }
                else if (piece.Level != 0)
                {
                    double rise = (piece.EndHeightMetres - piece.StartHeightMetres) / 3d;
                    StartSlope = Slope(rise, Curve.StartTangent);
                    EndSlope = Slope(-rise, Curve.EndTangent);
                }
                else if (ground != null)
                {
                    StartSlope = Slope(ground(piece.Control1.X, piece.Control1.Z) - ground(piece.Start.X, piece.Start.Z), Curve.StartTangent);
                    EndSlope = Slope(ground(piece.Control2.X, piece.Control2.Z) - ground(piece.End.X, piece.End.Z), Curve.EndTangent);
                }
            }

            private static double Slope(double rise, V tangent) =>
                tangent.LengthSquared > 1e-12 ? Clamp(rise / tangent.Length, -1d, 1d) : 0d;

            public readonly RoadSubmission Piece;
            public readonly int Level;
            public readonly Net Net;
            public readonly Bz Curve;
            public readonly Bz First, Second;
            public readonly double Length;
            public readonly double StartSlope, EndSlope;
            public End Start = null!, EndAt = null!;
            public Seg StartHalf, EndHalf;
            public bool GeometryVisible => ChordExceeds(StartHalf.L, 0.1) || ChordExceeds(StartHalf.R, 0.1)
                || ChordExceeds(EndHalf.L, 0.1) || ChordExceeds(EndHalf.R, 0.1)
                || StartHalf.LengthL + EndHalf.LengthL > 0.1 || StartHalf.LengthR + EndHalf.LengthR > 0.1;
            private (double StartLeft, double StartRight, double EndLeft, double EndRight) _offsets;
            public string Offsets => $"start {_offsets.StartLeft:0.000}/{_offsets.StartRight:0.000} end {_offsets.EndLeft:0.000}/{_offsets.EndRight:0.000}";

            public void BuildEdgeGeometry()
            {
                double h = Net.Width / 2d;
                Bz l0 = OffsetLeft(First, h), r0 = OffsetLeft(First, -h), l1 = OffsetLeft(Second, h), r1 = OffsetLeft(Second, -h);
                (double sx, double sy, V? slt, V? srt) = Start.CornerOffset(l0, r0, l1, r1);
                (double ey0, double ex0, V? ert, V? elt) = EndAt.CornerOffset(r1.Inverted, l1.Inverted, r0.Inverted, l0.Inverted);
                double ex = ex0, ey = ey0;
                // A straight continuation into the same prefab meets the neighbour's corners half-way.
                if (sx == 0 && sy == 0 && (slt.HasValue || srt.HasValue))
                {
                    if (slt.HasValue) l0.A = (l0.A + slt.Value) * 0.5; if (srt.HasValue) r0.A = (r0.A + srt.Value) * 0.5;
                }
                if (ex == 0 && ey == 0 && (elt.HasValue || ert.HasValue))
                {
                    if (elt.HasValue) l1.D = (l1.D + elt.Value) * 0.5; if (ert.HasValue) r1.D = (r1.D + ert.Value) * 0.5;
                }
                double cap = Math.Min(1.98, 2d - 0.4 / Math.Max(1d, Length));
                sx = Math.Min(sx, cap); sy = Math.Min(sy, cap); ex = Math.Min(ex, cap); ey = Math.Min(ey, cap);
                if (sx + ex > cap) { double k = cap / (sx + ex); sx *= k; ex *= k; }
                if (sy + ey > cap) { double k = cap / (sy + ey); sy *= k; ey *= k; }
                _offsets = (sx, sy, ex, ey);
                double cl = CutOffset(l0, l1, sx, ex, Net.Width), cr = CutOffset(r0, r1, sy, ey, Net.Width);
                StartHalf = new Seg(CutBetween(l0, l1, sx, ex, cl), CutBetween(r0, r1, sy, ey, cr));
                EndHalf = new Seg(CutBetween(l1.Inverted, l0.Inverted, ex, sx, cl).Inverted, CutBetween(r1.Inverted, r0.Inverted, ey, sy, cr).Inverted);
            }

            /// <summary>The edge segment at an end, running out of the node.</summary>
            public Seg Outward(bool atStart) => atStart ? StartHalf : EndHalf.Inverted;

            /// <summary>The piece's own curve halves, running out of the node at an end.</summary>
            public (Bz Near, Bz Far) Halves(bool atStart) => atStart ? (First, Second) : (Second.Inverted, First.Inverted);

            public V CentreAt(bool atStart) => atStart ? (StartHalf.L.A + StartHalf.R.A) * 0.5 : (EndHalf.L.D + EndHalf.R.D) * 0.5;
        }

        /// <summary>One end of an edge at a node.</summary>
        private sealed class End
        {
            public End(Edge edge, bool atStart, List<End> node) { Edge = edge; AtStart = atStart; Node = node; }

            public readonly Edge Edge;
            public readonly bool AtStart;
            public readonly List<End> Node;
            /// <summary>The roundabout object on this end's node, if any.</summary>
            public RoundaboutNode? Round;

            /// <summary>
            /// How far each side is cut back from this node (0..2 along the two halves) and, for a
            /// straight continuation, the neighbour's corners. Curves run out of the node.
            /// </summary>
            public (double Left, double Right, V? LeftTarget, V? RightTarget) CornerOffset(Bz l0, Bz r0, Bz l1, Bz r1)
            {
                Net me = Edge.Net;
                V tl = l0.StartTangent.Normalized, tr = r0.StartTangent.Normalized, across = (l0.A - r0.A).Normalized;
                double offL = 0, offR = 0;
                V? leftTarget = null, rightTarget = null;
                V hitL = default, hitR = default;
                double lenL = double.MinValue, lenR = double.MinValue, extra = 0d;
                double minNode = me.MinNodeOffset;
                bool notStraight = false, first = true;
                double nodeOffset = me.NodeOffset; // the edge and node compositions are taken as one
                double slope = AtStart ? Edge.StartSlope : Edge.EndSlope;
                double slopePadding = nodeOffset + Math.Abs(slope) * me.Width * 0.25;
                V origin = Edge.Halves(AtStart).Near.A;
                foreach (End o in Node)
                {
                    if (ReferenceEquals(o, this)) continue;
                    Net other = o.Edge.Net;
                    if ((other.Intersect & me.Intersect) == 0) continue;
                    (Bz near, Bz far) = o.Edge.Halves(o.AtStart);
                    double widened = other.Width;
                    bool transition = false;
                    if ((other.Merge & me.Merge) != 0)
                    {
                        minNode = Math.Max(minNode, other.MinNodeOffset);
                        V dir = near.StartTangent.Normalized;
                        lenL = Math.Max(lenL, Dot(near.A - l0.A, tl) * 0.5);
                        lenR = Math.Max(lenR, Dot(near.A - r0.A, tr) * 0.5);
                        double offset = Dot(origin - near.A, across);
                        double change = Math.Max(Math.Abs(me.Width / 2d - other.Width / 2d + offset), Math.Abs(me.Width / 2d - other.Width / 2d - offset));
                        double narrow = Math.Max(0.1, Math.Min(me.Width, other.Width));
                        change *= narrow / (narrow + change * 0.75);
                        change *= Math.Max(0d, Dot(dir, -tl));
                        double otherSlope = o.AtStart ? o.Edge.StartSlope : o.Edge.EndSlope;
                        // Compare a grade leaving this node with the grade arriving on the other arm.
                        double gradeTrim = Math.Abs(slope + otherSlope) * me.Width;
                        if (gradeTrim > 0.2) extra = Math.Max(extra, gradeTrim);
                        if (!string.Equals(other.Prefab, me.Prefab, StringComparison.Ordinal)) { extra = Math.Max(extra, nodeOffset); }
                        if (change > 0.1) { extra = Math.Max(extra, change); transition = true; }
                        if ((near.A - origin).LengthSquared > 0.01 || Dot(dir, -tl) < 0.9995) { transition = true; notStraight = true; }
                        else if (!string.Equals(other.Prefab, me.Prefab, StringComparison.Ordinal) || Math.Sign(o.Edge.Level) != Math.Sign(Edge.Level)) transition = true;
                        if (transition) widened += slopePadding * 2d;
                        if (!first) notStraight = true;
                    }
                    else
                    {
                        transition = true; notStraight = true;
                        widened += nodeOffset * 2d;
                    }
                    Bz oL0 = OffsetLeft(near, widened / 2d), oL1 = OffsetLeft(far, widened / 2d);
                    Bz oR0 = OffsetLeft(near, -widened / 2d), oR1 = OffsetLeft(far, -widened / 2d);
                    V tOL = oL0.StartTangent.Normalized, tOR = oR0.StartTangent.Normalized;
                    if (transition)
                    {
                        double reach = Math.Max(me.Width, widened * 0.5);
                        double reachL = Math.Max(slopePadding, reach * Sat(Dot(tr, tOL) + 1d));
                        double reachR = Math.Max(slopePadding, reach * Sat(Dot(tl, tOR) + 1d));
                        // The rounded cap behind the other edge, from its left corner round to its right corner.
                        var capCurve = new Bz(oL0.A, oL0.A - tOL * (reachL * 4d / 3d), oR0.A - tOR * (reachR * 4d / 3d), oR0.A);
                        (double t1, double t2) = Hit(l0, l1, capCurve, oR0, oR1);
                        (double u1, double u2) = Hit(r0, r1, capCurve, oL0, oL1);
                        if (t1 > 0) { offL = Math.Max(offL, t1); tOR = TangentAlong(oR0, oR1, t2).Normalized; }
                        if (u1 > 0) { offR = Math.Max(offR, u1); tOL = TangentAlong(oL0, oL1, u2).Normalized; }
                    }
                    else
                    {
                        leftTarget = oR0.A; rightTarget = oL0.A;
                    }
                    // The tangents of the outlines this end's left and right sides meet.
                    if (first) hitL = tOR;
                    else if (Dot(tOR, across) > 0) { if (Dot(hitL, across) <= 0 || Dot(tOR, tl) >= Dot(hitL, tl)) hitL = tOR; }
                    else if (Dot(hitL, across) <= 0 && Dot(tOR, tl) <= Dot(hitL, tl)) hitL = tOR;
                    if (first) hitR = tOL;
                    else if (Dot(tOL, across) < 0) { if (Dot(hitR, across) >= 0 || Dot(tOL, tr) >= Dot(hitR, tr)) hitR = tOL; }
                    else if (Dot(hitR, across) >= 0 && Dot(tOL, tr) <= Dot(hitR, tr)) hitR = tOL;
                    first = false;
                }
                if (Round != null) notStraight = true;
                if (lenL > 0.1 || lenR > 0.1 || extra > 0.1 || notStraight)
                {
                    if (notStraight) extra = Math.Max(extra, minNode);
                    lenL += extra; lenR += extra;
                    if (Round != null)
                    {
                        // Every road at a roundabout is cut back to the ring, measured along each side.
                        V centre = new V(Round.Position);
                        double ring = Round.MiddleRadius + Round.LaneRadius + nodeOffset;
                        lenL = Math.Max(lenL, ring + Dot(centre - l0.A, tl));
                        lenR = Math.Max(lenR, ring + Dot(centre - r0.A, tr));
                    }
                    if (lenL > 0) offL = Math.Max(offL, AlongLength(l0, l1, lenL));
                    if (lenR > 0) offR = Math.Max(offR, AlongLength(r0, r1, lenR));
                    if (offR > offL) offL = OppositeSide(l0, l1, r0, r1, hitL, hitR, offL, offR);
                    else if (offR < offL) offR = OppositeSide(r0, r1, l0, l1, hitR, hitL, offR, offL);
                    leftTarget = null; rightTarget = null;
                }
                return (offL, offR, leftTarget, rightTarget);
            }

            /// <summary>The node segments (left, right) of this end, running from the edge into the node.</summary>
            public (Seg Left, Seg Right) NodeGeometry()
            {
                Net me = Edge.Net;
                // The middle of the node: the centre of the box round every edge's centre at its cut.
                double minX = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxZ = double.MinValue;
                foreach (End o in Node)
                {
                    V c = o.Edge.CentreAt(o.AtStart);
                    minX = Math.Min(minX, c.X); maxX = Math.Max(maxX, c.X); minZ = Math.Min(minZ, c.Z); maxZ = Math.Max(maxZ, c.Z);
                }
                var middle = new V((minX + maxX) / 2d, (minZ + maxZ) / 2d);
                Seg own = Edge.Outward(AtStart);
                V offset = Away(own, middle);
                V across = offset.Right;
                double best = -2d, least = 2d;
                Seg leftTarget = default, rightTarget = default;
                bool side = false;
                foreach (End o in Node)
                {
                    Seg seg = o.Edge.Outward(o.AtStart);
                    if (ReferenceEquals(o, this))
                    {
                        if (best < -1d) leftTarget = new Seg(seg.L, Bz.Lerp(seg.L, seg.R, 0.5));
                        if (least > 1d) rightTarget = new Seg(Bz.Lerp(seg.L, seg.R, 0.5), seg.R);
                        continue;
                    }
                    Net other = o.Edge.Net;
                    if ((other.Merge & me.Merge) == 0)
                    {
                        if ((me.Merge & Layers.Pathway) == 0 || (other.Merge & Layers.Road) == 0) continue;
                        side = true;
                    }
                    V y = Away(seg, middle);
                    double rank, d = Dot(across, y);
                    if (Dot(offset, y) < 0) rank = d * 0.5;
                    else rank = (d >= 0 ? 1d : -1d) - d * 0.5;
                    if (rank > best) { best = rank; leftTarget = new Seg(seg.L, Bz.Lerp(seg.L, seg.R, 0.5)); }
                    if (rank < least) { least = rank; rightTarget = new Seg(Bz.Lerp(seg.L, seg.R, 0.5), seg.R); }
                }
                Seg inward = own.Inverted;
                var leftHalf = new Seg(inward.L, Bz.Lerp(inward.L, inward.R, 0.5));
                var rightHalf = new Seg(Bz.Lerp(inward.L, inward.R, 0.5), inward.R);
                if (Round != null)
                {
                    // GeometrySystem.CalculateSegments: each side's outline sweeps round the centre to
                    // half-way to the neighbour on that side; the node's two segments are the first
                    // and second halves of those sweeps.
                    V centre = new V(Round.Position);
                    double radius = Round.MiddleRadius + Round.LaneRadius;
                    (Bz l0, Bz l1) = RingCurves(inward.L, leftTarget.L, centre, radius, false);
                    (Bz r0, Bz r1) = RingCurves(inward.R, rightTarget.R, centre, radius, true);
                    return (new Seg(l0, r0), new Seg(l1, r1));
                }
                if (side)
                    return (SideConnection(leftHalf, leftTarget, rightTarget, me.NodeOffset, false), SideConnection(rightHalf, leftTarget, rightTarget, me.NodeOffset, true));
                return (new Seg(HalfCorner(leftHalf.L, leftTarget.L), HalfCorner(leftHalf.R, leftTarget.R)),
                        new Seg(HalfCorner(rightHalf.L, rightTarget.L), HalfCorner(rightHalf.R, rightTarget.R)));
            }
        }

        // The direction from the node's middle out along a segment that runs out of the node.
        private static V Away(Seg s, V middle) =>
            ((s.L.A + s.R.A) * 0.5 - middle + (s.L.StartTangent + s.R.StartTangent).Normalized).NormalizedOr(new V(0, 1));

        // The first half of the curve from the end of one outline into the start of another.
        private static Bz HalfCorner(Bz from, Bz to)
        {
            V t0 = from.EndTangent.Normalized, t1 = to.StartTangent.Normalized;
            Bz whole = Fit(from.D, t0, t1, to.A);
            double m = MiddleTangent(whole, 0d, 1d);
            return Fit(from.D, t0, whole.TangentAt(m).Normalized, whole.At(m));
        }

        // GeometrySystem.CalculateMiddleCurves: from the end of one outline round the centre at the
        // ring's radius to half-way to the start of the next, in two halves.
        private static (Bz First, Bz Second) RingCurves(Bz from, Bz to, V centre, double radius, bool right)
        {
            V a = (from.D - centre).NormalizedOr(default), b = (to.A - centre).NormalizedOr(default);
            double half, early;
            V mid, quarter, endTangent, quarterTangent;
            if (right)
            {
                half = AngleLeft(a, b) * 0.5;
                early = Math.Max(Math.Min(half * 0.5, Math.PI / 8d), half - Math.PI / 2d);
                mid = RotateLeft(a, half); quarter = RotateLeft(a, early);
                endTangent = mid.Left; quarterTangent = quarter.Left;
            }
            else
            {
                half = AngleRight(a, b) * 0.5;
                early = Math.Max(Math.Min(half * 0.5, Math.PI / 8d), half - Math.PI / 2d);
                mid = RotateRight(a, half); quarter = RotateRight(a, early);
                endTangent = mid.Right; quarterTangent = quarter.Right;
            }
            V startTangent = from.EndTangent.Normalized;
            // The plain node's corner curve, blended in where it runs well outside the ring.
            Bz whole = Fit(from.D, startTangent, to.StartTangent.Normalized, to.A);
            double middleDistance = whole.Distance(centre, out _);
            double m = MiddleTangent(whole, 0d, 1d);
            Bz corner = Fit(from.D, startTangent, whole.TangentAt(m).Normalized, whole.At(m));
            corner.Divide(0.5, out Bz c0, out Bz c1);
            if (Dot(corner.D - centre, mid) <= 0) middleDistance = 0;
            double blend = SmoothStep(radius, radius * 1.2, middleDistance);
            double r = Math.Max(radius, middleDistance);
            V endPos = centre + mid * r, quarterPos = centre + quarter * r;
            Bz first = Fit(from.D, startTangent, quarterTangent, quarterPos);
            Bz second = Fit(quarterPos, quarterTangent, endTangent, endPos);
            double k = Math.Max(0d, (early - Math.PI / 8d) * 0.84882635);
            first.B = first.B + (first.A - first.B) * (k * 0.5);
            first.C = first.C + (first.C - first.D) * k;
            return (Bz.Lerp(first, c0, blend), Bz.Lerp(second, c1, blend));
        }

        private static double AngleLeft(V from, V to)
        {
            double a = Math.Acos(Math.Max(-1d, Math.Min(1d, Dot(from, to))));
            return Dot(from.Left, to) < 0 ? 2d * Math.PI - a : a;
        }

        private static double AngleRight(V from, V to)
        {
            double a = Math.Acos(Math.Max(-1d, Math.Min(1d, Dot(from, to))));
            return Dot(from.Right, to) < 0 ? 2d * Math.PI - a : a;
        }

        private static V RotateLeft(V v, double angle) => v * Math.Cos(angle) + v.Left * Math.Sin(angle);
        private static V RotateRight(V v, double angle) => v * Math.Cos(angle) + v.Right * Math.Sin(angle);

        private static double SmoothStep(double lo, double hi, double x)
        {
            double t = Sat((x - lo) / (hi - lo));
            return t * t * (3d - 2d * t);
        }

        // A path end meeting a road: its outlines run to a curve along the road's side.
        private static Seg SideConnection(Seg start, Seg leftTarget, Seg rightTarget, double nodeOffset, bool right)
        {
            V t0 = (-leftTarget.L.StartTangent).Normalized, t1 = rightTarget.R.StartTangent.Normalized;
            Bz along = Fit(leftTarget.L.A, t0, t1, rightTarget.R.A);
            along.Distance(start.L.D, out double tl);
            along.Distance(start.R.D, out double tr);
            V endL, endR;
            if (right)
            {
                endL = along.TangentAt(tl).Left.Normalized;
                V q = along.TangentAt(tr);
                endR = (q.Left + q).Normalized;
            }
            else
            {
                V q = along.TangentAt(tr);
                endL = (q.Left - q).Normalized;
                endR = along.TangentAt(tr).Left.Normalized;
            }
            return new Seg(Fit(start.L.D, start.L.EndTangent.Normalized, endL, along.At(tl)), Fit(start.R.D, start.R.EndTangent.Normalized, endR, along.At(tr)));
        }

        // How far along two consecutive curves (0..2) a length reaches.
        private static double AlongLength(Bz first, Bz second, double length)
        {
            if (first.ClampLength(0d, 1d, length, out double t)) return t;
            double rest = Math.Max(0d, length - first.Length());
            second.ClampLength(0d, 1d, rest, out t);
            return 1d + t;
        }

        // The largest parameter (0..2 on the first pair, -1..0 on the cap) where outline a0/a1 meets the cap or b0/b1.
        private static (double, double) Hit(Bz a0, Bz a1, Bz cap, Bz b0, Bz b1)
        {
            double best1 = 0, best2 = 0;
            void Try(Bz p, Bz q, double o1, double o2)
            {
                if (Intersect(p, q, 4, out double s, out double u) && s + o1 > best1) { best1 = s + o1; best2 = u + o2; }
            }
            Try(a0, cap, 0, -1); Try(a0, b0, 0, 0); Try(a0, b1, 0, 1);
            Try(a1, cap, 1, -1); Try(a1, b0, 1, 0); Try(a1, b1, 1, 1);
            return (best1, best2);
        }

        private static V PositionAlong(Bz first, Bz second, double t) => t < 1 ? first.At(Math.Max(0, t)) : second.At(Math.Min(1, t - 1));
        private static V TangentAlong(Bz first, Bz second, double t) => t < 1 ? first.TangentAt(Math.Max(0, t)) : second.TangentAt(Math.Min(1, t - 1));

        // Pull the shorter side's cut towards the longer side's so the end stays roughly square.
        private static double OppositeSide(Bz s0, Bz s1, Bz o0, Bz o1, V hit, V oppositeHit, double t, double oppositeT)
        {
            V p = PositionAlong(s0, s1, t), dir = TangentAlong(s0, s1, t).Normalized;
            V across = (p - PositionAlong(o0, o1, t)).Normalized;
            V q = PositionAlong(o0, o1, oppositeT), qDir = TangentAlong(o0, o1, oppositeT).Normalized;
            V toQ = (q - p).Normalized;
            hit = hit.Normalized; oppositeHit = oppositeHit.Normalized;
            double a = Dot(hit, dir), b = Dot(hit, across);
            V lineEnd = q - oppositeHit * ((p - PositionAlong(o0, o1, t)).Length * 3d);
            double reach = t;
            if (IntersectSegment(s0, q, lineEnd, out double h)) reach = Math.Max(reach, h);
            if (IntersectSegment(s1, q, lineEnd, out h)) reach = Math.Max(reach, h + 1d);
            if (a > 0 && b > 0) b = 1;
            double floor = 0;
            double angleQ = Math.Acos(Sat(Dot(qDir, toQ))), angleP = Math.Acos(Sat(Dot(dir, toQ)));
            double limit = Math.PI / 2d;
            if (angleP > 1e-4) limit = Math.Min(limit, Math.Sin(angleQ) / Math.Tan(angleP) * angleQ);
            if (limit > angleP && angleQ > angleP) floor = Lerp(t, oppositeT, (limit - angleP) / (Math.PI / 2d - angleP));
            t = Lerp(reach, t, Sat(b));
            t = Lerp(t, oppositeT, Sat(Dot(hit, oppositeHit)));
            return Math.Min(oppositeT, Math.Max(floor, t));
        }

        private static double CutOffset(Bz start, Bz end, double so, double eo, double width)
        {
            double length = so >= 1 ? end.Length(so - 1, 1 - eo) : eo >= 1 ? start.Length(so, 2 - eo) : start.Length(so, 1) + end.Length(0, 1 - eo);
            return 1d - (2d - so - eo) * 0.5 / (length / Math.Max(0.01, width) + 1d);
        }

        private static Bz CutBetween(Bz start, Bz end, double so, double eo, double cut)
        {
            if (so >= 1) return end.Cut(so - 1, so - cut);
            if (so > cut) return Fit(start.At(so), start.TangentAt(so).Normalized, end.TangentAt(so - cut).Normalized, end.At(so - cut));
            return start.Cut(so, Math.Min(1d, 1d + cut - eo));
        }

        // The parameter where a curve's direction is half-way between its directions at t0 and t1.
        private static double MiddleTangent(Bz c, double t0, double t1)
        {
            double mid = (t0 + t1) / 2d, t = mid;
            V a = c.TangentAt(t0), b = c.TangentAt(t1);
            if (a.LengthSquared < 1e-30 || b.LengthSquared < 1e-30) return mid;
            a = a.Normalized; b = b.Normalized;
            double weight = Sat(0.5 + Dot(a, b) * 0.5);
            // Over this binary interval the old interpolation with weight 1 returns mid exactly.
            if (weight == 1d && t0 == 0d && t1 == 1d) return mid;
            double lo = t0, hi = t1;
            for (int i = 0; i < 24; i++)
            {
                V m = c.TangentAt(t);
                if (m.LengthSquared < 1e-30) break;
                m = m.Normalized;
                double da = (a - m).LengthSquared, db = (b - m).LengthSquared;
                if (da < db) lo = t;
                else if (da > db) hi = t;
                else break;
                t = (lo + hi) / 2d;
            }
            return Lerp(t, mid, weight);
        }

        // A smooth parallel curve: offset start, middle and end, fitted again (positive is left).
        private static Bz OffsetLeft(Bz c, double offset)
        {
            V t0 = c.StartTangent.Normalized, tm = c.TangentAt(0.5).Normalized, t1 = c.EndTangent.Normalized;
            return Fit(c.A + t0.Left * offset, t0, c.At(0.5) + tm.Left * offset, t1, c.D + t1.Left * offset);
        }

        private static Bz Fit(V start, V startTangent, V middle, V endTangent, V end)
        {
            Bz c = Fit(start, startTangent, endTangent, end);
            V miss = middle - c.At(0.5);
            double fx = Dot(startTangent, miss), fy = Dot(endTangent, miss), k = Dot(startTangent, endTangent);
            double gx = fy * k, gy = fx * k;
            fx *= Math.Abs(fx) / Math.Max(1e-6, 0.375 * (Math.Abs(fx) + Math.Abs(gx)));
            fy *= Math.Abs(fy) / Math.Max(1e-6, 0.375 * (Math.Abs(fy) + Math.Abs(gy)));
            c.B = c.B + startTangent * Math.Max(fx, Math.Min(0d, 1d - (c.A - c.B).Length));
            c.C = c.C + endTangent * Math.Min(fy, Math.Max(0d, (c.D - c.C).Length - 1d));
            return c;
        }

        // A cubic from start to end leaving and arriving along the given unit directions.
        private static Bz Fit(V start, V startTangent, V endTangent, V end)
        {
            double distance = (end - start).Length;
            double s, u;
            if (LineHit(start, startTangent, end, -endTangent, out double ls, out double lu)) { s = Clamp(ls, distance * 0.01, distance); u = Clamp(lu, distance * 0.01, distance); }
            else { s = u = distance * 0.75; }
            double k = Dot(startTangent, endTangent);
            if (k > 0) { double w = Math.Min(1d, k * k), v = distance / Math.Sqrt(2d * k + 2d); s = Lerp(s, v, w); u = Lerp(u, v, w); }
            else if (k < 0) { double w = Math.Min(1d, k * k), v = distance * 1.2071068; s = Lerp(s, v, w); u = Lerp(u, v, w); }
            V f = startTangent * s, g = -endTangent * u;
            double fl = f.Length, gl = g.Length;
            V fd = fl != 0 ? f / fl : NormOrZero(end + g - start, out fl);
            V gd = gl != 0 ? g / gl : NormOrZero(start + f - end, out gl);
            double arm = (fl + gl) / 6d;
            double cosine = Sat(-Dot(fd, gd));
            // At these cosines the half-angle tangent is below the existing 1e-4 threshold.
            if (cosine > 0.999999999d) arm *= 2d;
            else
            {
                double turn = Math.Acos(cosine), half = Math.Tan(turn / 2d);
                arm = half >= 1e-4 ? arm * (4d * Math.Tan(turn / 4d) / half) : arm * 2d;
            }
            return new Bz(start, start + fd * Math.Min(fl, arm), end + gd * Math.Min(gl, arm), end);
        }

        private static V NormOrZero(V v, out double length)
        {
            length = v.Length;
            return length != 0 ? v / length : default;
        }

        // Where the lines p + s*dp and q + u*dq cross (s and u in units of the directions).
        private static bool LineHit(V p, V dp, V q, V dq, out double s, out double u)
        {
            double den = dp.X * dq.Z - dp.Z * dq.X;
            s = u = 0;
            if (den == 0) return false;
            V w = p - q;
            s = (w.Z * dq.X - w.X * dq.Z) / den;
            u = (w.Z * dp.X - w.X * dp.Z) / den;
            return true;
        }

        // Intersection of two cubics by subdividing their control boxes (the game's search order).
        private static bool Intersect(Bz p, Bz q, int depth, out double s, out double u)
        {
            s = u = 0;
            double pminX = Min4(p.A.X, p.B.X, p.C.X, p.D.X), pmaxX = Max4(p.A.X, p.B.X, p.C.X, p.D.X);
            double pminZ = Min4(p.A.Z, p.B.Z, p.C.Z, p.D.Z), pmaxZ = Max4(p.A.Z, p.B.Z, p.C.Z, p.D.Z);
            double qminX = Min4(q.A.X, q.B.X, q.C.X, q.D.X), qmaxX = Max4(q.A.X, q.B.X, q.C.X, q.D.X);
            double qminZ = Min4(q.A.Z, q.B.Z, q.C.Z, q.D.Z), qmaxZ = Max4(q.A.Z, q.B.Z, q.C.Z, q.D.Z);
            if (pminX > qmaxX || pminZ > qmaxZ || qminX > pmaxX || qminZ > pmaxZ) return false;
            if (depth <= 0)
            {
                if (!LineHit(p.A, p.D - p.A, q.A, q.D - q.A, out double a, out double b)) return false;
                V x = p.A + (p.D - p.A) * a;
                if (x.X < pminX || x.X > pmaxX || x.Z < pminZ || x.Z > pmaxZ || x.X < qminX || x.X > qmaxX || x.Z < qminZ || x.Z > qmaxZ) return false;
                s = Sat(a); u = Sat(b);
                return true;
            }
            p.Divide(0.5, out Bz p0, out Bz p1);
            q.Divide(0.5, out Bz q0, out Bz q1);
            if (Intersect(p0, q0, depth - 1, out s, out u)) { s *= 0.5; u *= 0.5; return true; }
            if (Intersect(p0, q1, depth - 1, out s, out u)) { s *= 0.5; u = 0.5 + u * 0.5; return true; }
            if (Intersect(p1, q0, depth - 1, out s, out u)) { s = 0.5 + s * 0.5; u *= 0.5; return true; }
            if (Intersect(p1, q1, depth - 1, out s, out u)) { s = 0.5 + s * 0.5; u = 0.5 + u * 0.5; return true; }
            return false;
        }

        private static bool IntersectSegment(Bz p, V a, V b, out double s)
        {
            double lminX = Math.Min(a.X, b.X), lmaxX = Math.Max(a.X, b.X), lminZ = Math.Min(a.Z, b.Z), lmaxZ = Math.Max(a.Z, b.Z);
            return IntersectSegment(p, a, b, 4, out s, lminX, lmaxX, lminZ, lmaxZ);
        }

        private static bool IntersectSegment(Bz p, V a, V b, int depth, out double s, double lminX, double lmaxX, double lminZ, double lmaxZ)
        {
            s = 0;
            double pminX = Min4(p.A.X, p.B.X, p.C.X, p.D.X), pmaxX = Max4(p.A.X, p.B.X, p.C.X, p.D.X);
            double pminZ = Min4(p.A.Z, p.B.Z, p.C.Z, p.D.Z), pmaxZ = Max4(p.A.Z, p.B.Z, p.C.Z, p.D.Z);
            if (pminX > lmaxX || pminZ > lmaxZ || lminX > pmaxX || lminZ > pmaxZ) return false;
            if (depth <= 0)
            {
                if (!LineHit(p.A, p.D - p.A, a, b - a, out double t, out double v)) return false;
                V x = p.A + (p.D - p.A) * t;
                if (x.X < pminX || x.X > pmaxX || x.Z < pminZ || x.Z > pmaxZ || x.X < lminX || x.X > lmaxX || x.Z < lminZ || x.Z > lmaxZ) return false;
                s = Sat(t);
                return true;
            }
            p.Divide(0.5, out Bz p0, out Bz p1);
            if (IntersectSegment(p0, a, b, depth - 1, out s, lminX, lmaxX, lminZ, lmaxZ)) { s *= 0.5; return true; }
            if (IntersectSegment(p1, a, b, depth - 1, out s, lminX, lmaxX, lminZ, lmaxZ)) { s = 0.5 + s * 0.5; return true; }
            return false;
        }

        private static double Min4(double a, double b, double c, double d) => Math.Min(Math.Min(a, b), Math.Min(c, d));
        private static double Max4(double a, double b, double c, double d) => Math.Max(Math.Max(a, b), Math.Max(c, d));
        private static double Dot(V a, V b) => a.X * b.X + a.Z * b.Z;
        private static double Sat(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
        private static double Lerp(double a, double b, double t) => a + (b - a) * t;

        /// <summary>A horizontal point or vector (x, z).</summary>
        private readonly struct V
        {
            public V(double x, double z) { X = x; Z = z; }
            public V(RoadPoint p) { X = p.X; Z = p.Z; }
            public readonly double X, Z;
            public double LengthSquared => X * X + Z * Z;
            public double Length => Math.Sqrt(X * X + Z * Z);
            public V Normalized => NormalizedOr(default);
            public V NormalizedOr(V fallback) { double l = LengthSquared; return l > 1.1754944E-38 ? this / Math.Sqrt(l) : fallback; }
            /// <summary>Turned a quarter to the left (x right, z forward).</summary>
            public V Left => new V(-Z, X);
            public V Right => new V(Z, -X);
            public static V operator +(V a, V b) => new V(a.X + b.X, a.Z + b.Z);
            public static V operator -(V a, V b) => new V(a.X - b.X, a.Z - b.Z);
            public static V operator -(V a) => new V(-a.X, -a.Z);
            public static V operator *(V a, double k) => new V(a.X * k, a.Z * k);
            public static V operator /(V a, double k) => new V(a.X / k, a.Z / k);
        }

        /// <summary>A horizontal cubic bezier.</summary>
        private struct Bz
        {
            public Bz(V a, V b, V c, V d) { A = a; B = b; C = c; D = d; }
            public V A, B, C, D;
            public Bz Inverted => new Bz(D, C, B, A);
            public V StartTangent => B - A;
            public V EndTangent => D - C;

            public V At(double t)
            {
                double u = 1 - t;
                return A * (u * u * u) + B * (3 * u * u * t) + C * (3 * u * t * t) + D * (t * t * t);
            }

            public V TangentAt(double t)
            {
                double u = 1 - t;
                return (B - A) * (3 * u * u) + (C - B) * (6 * u * t) + (D - C) * (3 * t * t);
            }

            public void Divide(double t, out Bz first, out Bz second)
            {
                V ab = A + (B - A) * t, bc = B + (C - B) * t, cd = C + (D - C) * t;
                V abc = ab + (bc - ab) * t, bcd = bc + (cd - bc) * t, m = abc + (bcd - abc) * t;
                first = new Bz(A, ab, abc, m);
                second = new Bz(m, bcd, cd, D);
            }

            public Bz Cut(double t0, double t1)
            {
                V p0 = At(t0), p3 = At(t1);
                double k = (t1 - t0) / 3d;
                return new Bz(p0, p0 + TangentAt(t0) * k, p3 - TangentAt(t1) * k, p3);
            }

            public static Bz Lerp(Bz p, Bz q, double t) => new Bz(p.A + (q.A - p.A) * t, p.B + (q.B - p.B) * t, p.C + (q.C - p.C) * t, p.D + (q.D - p.D) * t);

            public double Length() => Length(0d, 1d);

            public double Length(double t0, double t1)
            {
                double step = (t1 - t0) / 16d, total = 0;
                V prev = At(t0);
                for (int i = 1; i <= 16; i++) { V p = At(t0 + i * step); total += (p - prev).Length; prev = p; }
                return total;
            }

            /// <summary>The parameter <paramref name="t"/> where the length from <paramref name="t0"/> reaches <paramref name="length"/>.</summary>
            public bool ClampLength(double t0, double t1, double length, out double t)
            {
                t = t0;
                if (length == 0) return true;
                double step = (t1 - t0) / 16d, total = 0, lo = t0;
                V prev = At(t0);
                for (int i = 1; i <= 16; i++)
                {
                    double hi = lo + step;
                    V p = At(hi);
                    double next = total + (p - prev).Length;
                    if (next >= length)
                    {
                        t = Math.Min(Math.Max(lo + (hi - lo) * (length - total) / (next - total), Math.Min(t0, t1)), Math.Max(t0, t1));
                        return true;
                    }
                    lo = hi; prev = p; total = next;
                }
                t = t1;
                return false;
            }

            public double Distance(V point, out double t)
            {
                double best = double.MaxValue;
                t = 0;
                double start = 0;
                V a = A;
                for (int i = 1; i <= 16; i++)
                {
                    double end = i / 16d;
                    V b = At(end);
                    double d = SegmentDistance(a, b, point, out double f);
                    if (d < best) { best = d; t = start + (end - start) * f; }
                    start = end; a = b;
                }
                double h = 1d / 32d;
                for (int j = 0; j < 4; j++)
                {
                    V before = At(Math.Max(0, t - h)), here = At(t), after = At(Math.Min(1, t + h));
                    double d1 = SegmentDistance(here, before, point, out double f1), d2 = SegmentDistance(here, after, point, out double f2);
                    if (d1 < d2) { t = Math.Max(0, t - h * f1); best = d1; }
                    else { t = Math.Min(1, t + h * f2); best = d2; }
                    h *= 0.5;
                }
                return best;
            }

            private static double SegmentDistance(V a, V b, V p, out double f)
            {
                V ab = b - a, ap = p - a;
                double l = ab.LengthSquared;
                f = l != 0 ? Sat(Dot(ab, ap) / l) : 0;
                return (ab * f - ap).Length;
            }
        }

        /// <summary>A segment: a left and a right outline running the same way.</summary>
        private readonly struct Seg
        {
            public Seg(Bz l, Bz r) { L = l; R = r; }
            public readonly Bz L, R;
            // Outline lengths are only needed for visibility and overlap sampling. The temporary
            // directions and half-curves used to build a node never use their lengths.
            public double LengthL => L.Length();
            public double LengthR => R.Length();
            public Seg Inverted => new Seg(R.Inverted, L.Inverted);
        }
    }
}
