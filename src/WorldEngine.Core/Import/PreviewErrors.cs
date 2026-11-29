using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>A temporary edge of a preview, as the Mod reads it from the game (ticket #84).</summary>
    public sealed class PreviewEdge
    {
        public PreviewEdge(long id, long start, long end, RoadPoint a, RoadPoint middle, RoadPoint d)
        {
            Id = id; Start = start; End = end; A = a; Middle = middle; D = d;
        }

        public long Id { get; }
        public long Start { get; }
        public long End { get; }
        public RoadPoint A { get; }
        public RoadPoint Middle { get; }
        public RoadPoint D { get; }

        /// <summary>The batch piece its seed decodes to (SubmissionSeeds.TryPiece), or -1.</summary>
        public int SeedPiece { get; set; } = -1;

        /// <summary>A built edge copied into the preview (Temp.m_Original set): never a piece's own.</summary>
        public bool Copy { get; set; }

        /// <summary>The edge owning this one (a side net, AuxiliaryNet), or -1.</summary>
        public long OwnerEdge { get; set; } = -1;

        /// <summary>
        /// A copy the game changed: Temp flags other than none (Combine, Modify, Replace, Upgrade ...).
        /// A copy without flags keeps the built edge's curve (GenerateEdgesSystem.DuplicateEdge, 1.6.4f1).
        /// </summary>
        public bool Changed { get; set; }

        /// <summary>A side net's owner definition: the main course's start and end (OwnerDefinition), when its owner is not known yet.</summary>
        public RoadPoint? OwnerStart { get; set; }
        public RoadPoint? OwnerEnd { get; set; }
    }

    /// <summary>The batch pieces an error is pinned on, and how.</summary>
    public readonly struct BlameResult
    {
        public BlameResult(IReadOnlyList<int> pieces, BlameHow how, bool own) { Pieces = pieces; How = how; Own = own; }

        /// <summary>Indexes into the preview's pieces (its batch, in seed order).</summary>
        public IReadOnlyList<int> Pieces { get; }
        public BlameHow How { get; }

        /// <summary>The error sits on the piece's own course, not on something it meets.</summary>
        public bool Own { get; }

        public override string ToString() => How + " [" + string.Join(",", Pieces.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "]" + (Own ? " own" : "");
    }

    /// <summary>
    /// One preview's temporary edges and nodes and the batch pieces that made it, and the piece(s) each
    /// game error belongs to (ticket #84). A preview holds more than the batch's own edges: the game
    /// copies every built edge at a node a course touches, the built neighbours of a road a course
    /// splits and the nodes attached to them, built nodes within the course's local-connect reach, and
    /// the course's side nets (Game.Tools GenerateNodesSystem.AddConnectedNodes / AddConnectedEdges /
    /// AddNodesForLocalConnect, CourseSplitSystem.AddCourse with AuxiliaryNet, 1.6.4f1). Validation
    /// checks all of them, so each of those errors is pinned on the piece whose course brought it in:
    /// <list type="number">
    /// <item>own edge: its seed names the piece and it lies on the piece's curve (or it is a side net
    /// owned by such an edge, or whose owner definition is the piece's course);</item>
    /// <item>junction / disturbed edge: the pieces whose own edges end at the node or at the edge's nodes;</item>
    /// <item>connected: the nearest pieces through the preview's temporary edges, up to
    /// <see cref="WalkEdges"/> edges away (a built road beyond the one a path split);</item>
    /// <item>own course off its curve: its seed names a piece within reach;</item>
    /// <item>position: the nearest piece within its half width + <see cref="ReachMetres"/> of the edge
    /// or node; with only a mark, within the piece's own width;</item>
    /// <item>else unmapped: the Mod splits the batch in halves.</item>
    /// </list>
    /// Before the position rules (ticket #86): an invalid shape on an unchanged copy of a built road
    /// (no Temp flags, and only copies at both its nodes) is that road's own, already there before the
    /// batch: the game pulls built roads near a course's ends and along it into the preview
    /// (GenerateNodesSystem.AddEdgesForLocalConnectOrAttachment, AddNodesForLocalConnect) and validates
    /// them again; their curve and their node cuts are unchanged, and the shape check is horizontal
    /// geometry only (ValidationHelpers.ValidateEdge). Such an error is pinned on no piece and splits nothing.
    /// Likewise (issue #78) an invalid shape on any edge that is not a batch piece's own whose mark lies
    /// near a mark a piece forced earlier left (<see cref="ForcedShapeMarks"/>), checked before the
    /// junction, disturbed-edge and walk rules: a split half or changed copy of a forced road still carries its old fold.
    /// </summary>
    public sealed class PreviewErrors
    {
        /// <summary>
        /// How far beside a course the game pulls built nodes into its preview: half width + 4 m, + 8 m
        /// beside zoned roads (GenerateNodesSystem.AddNodesForLocalConnect, 1.6.4f1).
        /// </summary>
        public const double ReachMetres = 12.0;

        /// <summary>The longest walk through the preview's edges to a piece's own edge.</summary>
        public const int WalkEdges = 3;

        private readonly IReadOnlyList<RoadSubmission> _pieces;
        private readonly Func<RoadSubmission, double> _halfWidth;
        private readonly Dictionary<long, RoadPoint> _nodes = new Dictionary<long, RoadPoint>();
        private readonly Dictionary<long, PreviewEdge> _edges = new Dictionary<long, PreviewEdge>();
        private readonly Dictionary<long, List<PreviewEdge>> _edgesAt = new Dictionary<long, List<PreviewEdge>>();
        private readonly Dictionary<long, int> _ownCache = new Dictionary<long, int>();

        private readonly ForcedShapeMarks? _forced;

        /// <param name="forced">Marks left by pieces forced earlier in the Import (issue #78), or null.</param>
        public PreviewErrors(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, double> halfWidth, ForcedShapeMarks? forced = null)
        {
            _pieces = pieces ?? throw new ArgumentNullException(nameof(pieces));
            _halfWidth = halfWidth ?? throw new ArgumentNullException(nameof(halfWidth));
            _forced = forced;
        }

        public int EdgeCount => _edges.Count;

        /// <summary>A temporary node and its position.</summary>
        public void AddNode(long id, double x, double z) => _nodes[id] = new RoadPoint(x, z);

        public void AddEdge(PreviewEdge edge)
        {
            _edges[edge.Id] = edge;
            foreach (long node in new[] { edge.Start, edge.End }.Distinct())
            {
                if (!_edgesAt.TryGetValue(node, out List<PreviewEdge>? list)) _edgesAt.Add(node, list = new List<PreviewEdge>());
                list.Add(edge);
            }
        }

        /// <summary>An error on a temporary edge, with its mark (Icon.m_Location) when known.</summary>
        /// <param name="invalidShape">The error is an invalid shape (ErrorType.InvalidShape).</param>
        public BlameResult OnEdge(long id, RoadPoint? mark, bool invalidShape = false)
        {
            if (!_edges.TryGetValue(id, out PreviewEdge? edge)) return AtMark(mark);
            for (int hop = 0; hop < 4 && edge.OwnerEdge >= 0 && _edges.TryGetValue(edge.OwnerEdge, out PreviewEdge? owner); hop++) edge = owner;
            int own = Own(edge);
            if (own >= 0) return One(own, BlameHow.OwnEdge, true);
            if (edge.OwnerStart.HasValue && edge.OwnerEnd.HasValue)
            {
                for (int i = 0; i < _pieces.Count; i++)
                    if (ErrorBlame.OnPiece(_pieces[i], edge.OwnerStart.Value.X, edge.OwnerStart.Value.Z) && ErrorBlame.OnPiece(_pieces[i], edge.OwnerEnd.Value.X, edge.OwnerEnd.Value.Z))
                        return One(i, BlameHow.OwnEdge, true);
            }
            // Issue #78: an old fold of a piece forced earlier, raised again on an edge the batch changed
            // (a split half, a modified copy) or merely reached; the batch's own edges were handled above.
            if (invalidShape && mark.HasValue && _forced != null && _forced.Near(mark.Value)) return new BlameResult(Array.Empty<int>(), BlameHow.PreExisting, false);
            var meeting = new SortedSet<int>();
            foreach (long node in new[] { edge.Start, edge.End }) AddOwnAt(node, edge.Id, meeting);
            if (meeting.Count > 0) return new BlameResult(meeting.ToList(), BlameHow.DisturbedEdge, false);
            List<int> walked = Walk(new[] { edge.Start, edge.End }, new HashSet<long> { edge.Id });
            if (walked.Count > 0) return new BlameResult(walked, BlameHow.Connected, false);
            if (invalidShape && Unchanged(edge)) return new BlameResult(Array.Empty<int>(), BlameHow.PreExisting, false);
            if (edge.SeedPiece >= 0 && edge.SeedPiece < _pieces.Count && !edge.Copy
                && Distance(_pieces[edge.SeedPiece], edge) <= _halfWidth(_pieces[edge.SeedPiece]) + ReachMetres)
                return One(edge.SeedPiece, BlameHow.OwnEdge, true);
            int near = Nearest(new[] { edge.A, edge.Middle, edge.D }, ReachMetres, 1.0);
            return near >= 0 ? One(near, BlameHow.Position, false) : AtMark(mark);
        }

        /// <summary>An error on a temporary node.</summary>
        public BlameResult OnNode(long id, RoadPoint? mark)
        {
            var meeting = new SortedSet<int>();
            AddOwnAt(id, -1, meeting);
            if (meeting.Count > 0) return new BlameResult(meeting.ToList(), BlameHow.Junction, false);
            List<int> walked = Walk(new[] { id }, new HashSet<long>());
            if (walked.Count > 0) return new BlameResult(walked, BlameHow.Connected, false);
            if (_nodes.TryGetValue(id, out RoadPoint at))
            {
                int near = Nearest(new[] { at }, ReachMetres, 1.0);
                if (near >= 0) return One(near, BlameHow.Position, false);
            }
            return AtMark(mark);
        }

        /// <summary>An error known only by its mark: the nearest piece within its own width.</summary>
        public BlameResult AtMark(RoadPoint? mark)
        {
            if (!mark.HasValue) return new BlameResult(Array.Empty<int>(), BlameHow.Unmapped, false);
            int near = Nearest(new[] { mark.Value }, 0, 2.0);
            return near >= 0 ? One(near, BlameHow.Position, false) : new BlameResult(Array.Empty<int>(), BlameHow.Unmapped, false);
        }

        // A built road copied as it is: no Temp flags, and every edge at both its nodes a copy too.
        private bool Unchanged(PreviewEdge edge)
        {
            if (!edge.Copy || edge.Changed) return false;
            foreach (long node in new[] { edge.Start, edge.End })
                if (_edgesAt.TryGetValue(node, out List<PreviewEdge>? here) && here.Any(e => !e.Copy || e.Changed)) return false;
            return true;
        }

        // The piece an edge is the own course of: its seed names the piece and it lies on its curve.
        private int Own(PreviewEdge edge)
        {
            if (_ownCache.TryGetValue(edge.Id, out int cached)) return cached;
            int result = -1;
            if (!edge.Copy && edge.SeedPiece >= 0 && edge.SeedPiece < _pieces.Count && ErrorBlame.OnPiece(_pieces[edge.SeedPiece], edge.Middle.X, edge.Middle.Z))
                result = edge.SeedPiece;
            _ownCache[edge.Id] = result;
            return result;
        }

        private void AddOwnAt(long node, long except, ISet<int> result)
        {
            if (!_edgesAt.TryGetValue(node, out List<PreviewEdge>? edges)) return;
            foreach (PreviewEdge e in edges)
            {
                if (e.Id == except) continue;
                int own = Own(e);
                if (own >= 0) result.Add(own);
            }
        }

        // Breadth first through temporary edges; the pieces whose own edges are reached first.
        private List<int> Walk(IEnumerable<long> from, HashSet<long> seenEdges)
        {
            var frontier = new HashSet<long>(from);
            var seenNodes = new HashSet<long>(frontier);
            for (int depth = 0; depth < WalkEdges && frontier.Count > 0; depth++)
            {
                var found = new SortedSet<int>();
                var next = new HashSet<long>();
                foreach (long node in frontier)
                {
                    if (!_edgesAt.TryGetValue(node, out List<PreviewEdge>? edges)) continue;
                    foreach (PreviewEdge e in edges)
                    {
                        if (!seenEdges.Add(e.Id)) continue;
                        int own = Own(e);
                        if (own >= 0) { found.Add(own); continue; }
                        foreach (long n in new[] { e.Start, e.End }) if (seenNodes.Add(n)) next.Add(n);
                    }
                }
                if (found.Count > 0) return found.ToList();
                frontier = next;
            }
            return new List<int>();
        }

        // The piece nearest the points, within factor x its half width + extra metres.
        private int Nearest(IReadOnlyList<RoadPoint> points, double extra, double widthFactor)
        {
            int best = -1;
            double bestDistance = double.MaxValue;
            for (int i = 0; i < _pieces.Count; i++)
            {
                double d = points.Min(p => ErrorBlame.DistanceToPiece(_pieces[i], p.X, p.Z));
                if (d <= widthFactor * _halfWidth(_pieces[i]) + extra && d < bestDistance) { best = i; bestDistance = d; }
            }
            return best;
        }

        private static double Distance(RoadSubmission s, PreviewEdge e) =>
            Math.Min(ErrorBlame.DistanceToPiece(s, e.Middle.X, e.Middle.Z), Math.Min(ErrorBlame.DistanceToPiece(s, e.A.X, e.A.Z), ErrorBlame.DistanceToPiece(s, e.D.X, e.D.Z)));

        private static BlameResult One(int piece, BlameHow how, bool own) => new BlameResult(new[] { piece }, how, own);
    }
}
