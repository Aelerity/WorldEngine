using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The offline predictor of the ground path pieces the game will object to (ticket #92), from the
    /// in-game placement flags of build 8f90ff74 (San Francisco and Monaco at Everything, Davis at
    /// Streets, every flagged piece matched to the replayed plan). A ground path piece was set aside
    /// in the first pass at these rates:
    /// <list type="bullet">
    /// <item>its outline touches a road's outline away from its own joins: 26-35% (none: 5-8%);</item>
    /// <item>it ends unjoined where its outline reaches into a road's: 23-27%;</item>
    /// <item>it ends unjoined against another path's outline: 29-41% in San Francisco and Monaco;</item>
    /// <item><see cref="ShapeModel"/> folds, with the roads split where paths join them: 21-27%.</item>
    /// </list>
    /// Pieces with none of these were flagged at 5-8%, at no geometric feature the plan can see.
    /// </summary>
    public static class PathClashes
    {
        /// <summary>An outline closer than this to a road's counts as touching it (the game's surfaces are drawn with some slack).</summary>
        public const double ToleranceMetres = 0.25d;

        /// <summary>A path end this much beyond a road's or a path's outline still counts as against it.</summary>
        public const double ReachMetres = 0.5d;

        private const double SampleMetres = 2d;

        /// <summary>What the predictor finds in a plan.</summary>
        public sealed class Counts
        {
            /// <summary>Ground path pieces looked at.</summary>
            public int Pieces { get; internal set; }
            /// <summary>Pieces the shape model expects to fold (roads split at path joins).</summary>
            public int Folds { get; internal set; }
            /// <summary>Pieces whose outline touches a road's away from their own joins.</summary>
            public int OnRoadOutline { get; internal set; }
            /// <summary>Of those, pieces with half or more of their samples on a road's outline.</summary>
            public int MostlyOnRoadOutline { get; internal set; }
            /// <summary>Path nodes not joined to a road whose outline reaches into a road's.</summary>
            public int EndsAgainstRoads { get; internal set; }
            /// <summary>Path dead ends against another path's outline, with no node shared.</summary>
            public int DeadEndsAgainstPaths { get; internal set; }
            /// <summary>Pieces with any of the above: the expected clashes.</summary>
            public int Expected { get; internal set; }

            public override string ToString() => Expected + " expected clashes of " + Pieces + " ground pieces (" + Folds + " folds, " + OnRoadOutline + " on a road's outline ("
                + MostlyOnRoadOutline + " mostly), " + EndsAgainstRoads + " ends against a road, " + DeadEndsAgainstPaths + " dead ends against a path)";
        }

        /// <summary>The clashes the game can be expected to flag among a plan's ground path pieces.</summary>
        /// <param name="roads">Every planned road piece and ground-level track piece (paths join them).</param>
        /// <param name="width">The prefab width of a road, track or path piece.</param>
        public static Counts Predict(IReadOnlyList<RoadSubmission> roads, PathsPlan paths, Func<RoadSubmission, double> width)
        {
            RoadSubmission[] ground = roads.Where(r => r.Level == 0).ToArray();
            List<RoadSubmission> split = SplitAtJoins(roads, paths.Attachments);
            RoadSubmission[] pieces = paths.Network.Submissions.Where(s => s.Level == 0 && s.StartEndpoint != s.EndEndpoint).ToArray();
            var counts = new Counts { Pieces = pieces.Length };
            var flagged = new HashSet<RoadSubmission>();
            var folds = new HashSet<RoadSubmission>(ShapeModel.Predict(split.Concat(paths.Network.Submissions).ToList(), width).Select(f => f.Piece));
            foreach (RoadSubmission s in pieces) if (folds.Contains(s)) { counts.Folds++; flagged.Add(s); }

            var roadGrid = new Grid();
            foreach (RoadSubmission r in ground) roadGrid.Add(r, width(r) / 2d);
            var joined = new HashSet<string>(ground.SelectMany(r => new[] { r.StartEndpoint, r.EndEndpoint }).Concat(paths.Attachments.Select(a => a.Endpoint)), StringComparer.Ordinal);
            var roadHalfAt = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (RoadSubmission r in split.Where(r => r.Level == 0))
                foreach (string id in new[] { r.StartEndpoint, r.EndEndpoint }) roadHalfAt[id] = Math.Max(roadHalfAt.TryGetValue(id, out double h) ? h : 0, width(r) / 2d);

            // Outlines touching a road's away from the piece's own joins (where it crosses the road's outline to its centre).
            foreach (RoadSubmission s in pieces)
            {
                double half = width(s) / 2d;
                double clearStart = roadHalfAt.TryGetValue(s.StartEndpoint, out double hs) ? hs + 1d : 0d, clearEnd = roadHalfAt.TryGetValue(s.EndEndpoint, out double he) ? he + 1d : 0d;
                int n = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres)), samples = 0, on = 0;
                for (int i = 0; i <= n; i++)
                {
                    RoadPoint p = RoadsFinish.PointAt(s, i / (double)n);
                    if (Distance(p, s.Start) < clearStart || Distance(p, s.End) < clearEnd) continue;
                    samples++;
                    if (roadGrid.Touches(p, half - ToleranceMetres, null)) on++;
                }
                if (on == 0) continue;
                counts.OnRoadOutline++;
                if (on * 2 >= samples) counts.MostlyOnRoadOutline++;
                flagged.Add(s);
            }

            // Path nodes not joined to a road, against a road's or (dead ends) another path's outline.
            var arms = new Dictionary<string, List<(RoadSubmission Piece, RoadPoint At)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
                foreach ((string id, RoadPoint p) in new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                {
                    if (!arms.TryGetValue(id, out var l)) arms[id] = l = new List<(RoadSubmission, RoadPoint)>();
                    l.Add((s, p));
                }
            // Every level: a bridge's or a tunnel's ground end is no dead end.
            var allArms = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission s in paths.Network.Submissions)
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint }) allArms[id] = (allArms.TryGetValue(id, out int c) ? c : 0) + 1;
            var pathGrid = new Grid();
            foreach (RoadSubmission s in pieces) pathGrid.Add(s, width(s) / 2d);
            foreach (KeyValuePair<string, List<(RoadSubmission Piece, RoadPoint At)>> node in arms)
            {
                if (joined.Contains(node.Key) || allArms[node.Key] != node.Value.Count) continue;
                RoadPoint p = node.Value[0].At;
                double half = node.Value.Max(a => width(a.Piece) / 2d);
                if (roadGrid.Touches(p, half + ReachMetres, null))
                {
                    counts.EndsAgainstRoads++;
                    foreach (var a in node.Value) flagged.Add(a.Piece);
                    continue;
                }
                if (node.Value.Count != 1) continue;
                RoadSubmission own = node.Value[0].Piece;
                string other = own.StartEndpoint == node.Key ? own.EndEndpoint : own.StartEndpoint;
                var near = new HashSet<RoadSubmission>(arms.TryGetValue(other, out var o) ? o.Select(a => a.Piece) : Enumerable.Empty<RoadSubmission>()) { own };
                if (pathGrid.Touches(p, half + ReachMetres, near))
                {
                    counts.DeadEndsAgainstPaths++;
                    flagged.Add(own);
                }
            }
            counts.Expected = flagged.Count;
            return counts;
        }

        /// <summary>The road pieces as the game holds them: a ground road is split where a path joins it between its ends.</summary>
        public static List<RoadSubmission> SplitAtJoins(IEnumerable<RoadSubmission> roads, IEnumerable<PathAttachment> attachments)
        {
            var at = attachments.GroupBy(a => a.Road).ToDictionary(g => g.Key, g => g.OrderBy(a => a.RoadT).ToList());
            var split = new List<RoadSubmission>();
            foreach (RoadSubmission r in roads)
            {
                if (r.Level != 0 || !at.TryGetValue(r, out List<PathAttachment>? joins)) { split.Add(r); continue; }
                double t0 = 0; string from = r.StartEndpoint;
                foreach (PathAttachment a in joins.Where(a => a.RoadT > 1e-6 && a.RoadT < 1 - 1e-6))
                {
                    split.Add(RoadsFinish.Segment(r, t0, a.RoadT, from, a.Endpoint));
                    t0 = a.RoadT; from = a.Endpoint;
                }
                split.Add(RoadsFinish.Segment(r, t0, 1d, from, r.EndEndpoint));
            }
            return split;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        // Pieces as short straight segments with their half widths, in 32 m cells.
        internal sealed class Grid
        {
            private const double Cell = 32d;
            private readonly List<(RoadSubmission? Piece, RoadPoint A, RoadPoint B, double Half)> _segments = new List<(RoadSubmission?, RoadPoint, RoadPoint, double)>();
            private readonly Dictionary<(int, int), List<int>> _cells = new Dictionary<(int, int), List<int>>();
            private double _maxHalf;

            public void Add(RoadSubmission s, double half)
            {
                int n = Math.Max(4, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres));
                RoadPoint previous = s.Start;
                for (int i = 1; i <= n; i++)
                {
                    RoadPoint p = i == n ? s.End : RoadsFinish.PointAt(s, i / (double)n);
                    AddSegment(s, previous, p, half);
                    previous = p;
                }
            }

            internal void AddSegment(RoadSubmission? s, RoadPoint a, RoadPoint b, double half)
            {
                _maxHalf = Math.Max(_maxHalf, half);
                int k = _segments.Count;
                _segments.Add((s, a, b, half));
                for (int x = CellOf(Math.Min(a.X, b.X)); x <= CellOf(Math.Max(a.X, b.X)); x++)
                    for (int z = CellOf(Math.Min(a.Z, b.Z)); z <= CellOf(Math.Max(a.Z, b.Z)); z++)
                    {
                        if (!_cells.TryGetValue((x, z), out List<int>? l)) _cells[(x, z)] = l = new List<int>();
                        l.Add(k);
                    }
            }

            /// <summary>Whether a piece's centre line (not one of <paramref name="except"/>) lies within its half width + <paramref name="margin"/> of the point.</summary>
            public bool Touches(RoadPoint p, double margin, HashSet<RoadSubmission>? except)
            {
                double radius = _maxHalf + Math.Max(0, margin);
                for (int x = CellOf(p.X - radius); x <= CellOf(p.X + radius); x++)
                    for (int z = CellOf(p.Z - radius); z <= CellOf(p.Z + radius); z++)
                    {
                        if (!_cells.TryGetValue((x, z), out List<int>? l)) continue;
                        foreach (int k in l)
                        {
                            var s = _segments[k];
                            if (s.Piece != null && except != null && except.Contains(s.Piece)) continue;
                            double dx = s.B.X - s.A.X, dz = s.B.Z - s.A.Z, l2 = dx * dx + dz * dz;
                            double f = l2 > 0 ? Math.Max(0, Math.Min(1, ((p.X - s.A.X) * dx + (p.Z - s.A.Z) * dz) / l2)) : 0;
                            if (Distance(p, new RoadPoint(s.A.X + dx * f, s.A.Z + dz * f)) < s.Half + margin) return true;
                        }
                    }
                return false;
            }

            private static int CellOf(double v) => (int)Math.Floor(v / Cell);
        }
    }
}
