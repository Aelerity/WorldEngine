using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket-125: the game cuts each end of an edge back until its outline clears the other arms at
    /// the node (Game.Net.GeometrySystem.CalculateCornerOffset) and caps both cuts together at 0.99 of
    /// the edge (ConformLengths). Where a junction needs more cut than the piece has, the outline
    /// folds back on itself and the game flags the road as an invalid shape
    /// (Game.Net.ValidationHelpers.CheckSegmentShape). Honolulu's Everything run forced 797 roads so.
    /// </summary>
    /// <remarks>
    /// For each fold <see cref="GameShape"/> expects, the folding piece and the arm it meets closest
    /// are repaired where possible:
    /// <list type="bullet">
    /// <item>Lengthened through the plain node at an end, where only the two pieces of one road (or
    /// of two roads running on) meet: the two become one piece when one cubic follows both within
    /// <see cref="ToleranceMetres"/> (same road or same street name only), or the plain node moves
    /// along the next piece. The new node is met straight (both sides share their direction), so the
    /// game cuts nothing there. Heights of raised and lowered pieces stay within
    /// <see cref="HeightToleranceMetres"/>.</item>
    /// <item>Given a narrower road type the road allows (a narrower outline needs a shorter cut).</item>
    /// </list>
    /// Junctions, their positions, traffic directions and every piece's far ends stay as planned. A
    /// repair is kept only when the model expects fewer folds on the pieces around it; each changed
    /// road is reported as approximated.
    /// </remarks>
    public static class FoldRepair
    {
        /// <summary>How far a lengthened piece may stray from the course of the two it replaces.</summary>
        public const double ToleranceMetres = 2d;

        /// <summary>How far a raised or lowered piece's planned height may change where a plain node moves.</summary>
        public const double HeightToleranceMetres = 0.3d;

        /// <summary>The game's composition node offset for every road (catalogue export 2026-11-15), where a catalogue has none.</summary>
        public const double DefaultNodeOffsetMetres = 0.5d;

        private const double MaximumLengthMetres = 200d;
        private const int Passes = 3;
        // A plain node moves at most this far along its road: further, it would stand for another place on the map.
        private const double MaximumMoveMetres = 30d;
        private static readonly double OverlappingCosine = Math.Cos(5d * Math.PI / 180d);
        // A whole join first, then the shortest move: among repairs that clear as many folds, the node moves least.
        private static readonly double[] Fractions = { 1d, 0.15d, 0.3d, 0.5d, 0.75d };

        public const string JoinedNote = "two of its pieces were built as one through a plain node, so that the game can shape the junction at {0}";
        public const string AbsorbedNote = "its piece was built as part of road {0}'s piece (one piece through the plain node between them), so that the game can shape the junction at {1}";
        public const string MovedNote = "the plain node between it and road {0} was moved {1} m along {2}, so that the game can shape the junction at {3}";
        public const string NarrowerNote = "a piece uses the narrower {0} instead of {1}, so that the game can shape the junction at {2}";

        /// <summary>What was repaired, for the progress line.</summary>
        public sealed class Counts
        {
            public int Joined { get; internal set; }
            public int Moved { get; internal set; }
            public int Narrowed { get; internal set; }
        }

        /// <param name="pieces">Every road piece the game will hold at once.</param>
        /// <param name="nets">The model's view of each piece's prefab.</param>
        /// <param name="movable">Pieces whose course and type may change.</param>
        /// <param name="oneWay">Pieces drivable only from their start to their end.</param>
        /// <param name="notes">Per source feature, what was changed (for the report).</param>
        /// <param name="minimumLength">The shortest a piece may be (connected at both ends); no new piece is shorter.</param>
        /// <param name="narrower">The narrower road types (prefab ids, widest first) a piece's road allows; none by default.</param>
        /// <param name="ground">Plan terrain height, for the elevations of raised and lowered pieces cut at a moved node.</param>
        public static IReadOnlyList<RoadSubmission> Run(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, GameShape.Net> nets,
            Func<RoadSubmission, bool> movable, Func<RoadSubmission, bool> oneWay, Dictionary<string, string> notes,
            Func<RoadSubmission, double>? minimumLength = null, Func<RoadSubmission, IReadOnlyList<string>>? narrower = null,
            Func<double, double, double>? ground = null, Counts? counts = null, Func<RoadSubmission, bool>? surfaceStreet = null)
        {
            minimumLength ??= s => 0d;
            var work = new List<RoadSubmission>(pieces);
            var alive = new HashSet<RoadSubmission>(pieces);
            var atNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in work) foreach (string n in Ends(s)) Add(atNode, n, s);
            var context = new Context(nets, movable, oneWay, minimumLength, narrower, ground, surfaceStreet);
            bool any = false;
            HashSet<string>? touched = null; // after the first pass only the nodes a repair changed are judged again
            for (int pass = 0; pass < Passes; pass++)
            {
                bool changed = false;
                IReadOnlyList<GameShape.Fold> found = touched == null ? GameShape.Predict(work, nets, null, ground) : FoldsOn(touched, atNode, nets, ground);
                touched = new HashSet<string>(StringComparer.Ordinal);
                var seen = new HashSet<RoadSubmission>();
                GameShape.Fold[] folds = found.Where(f => alive.Contains(f.Piece) && seen.Add(f.Piece)).ToArray();
                // Every fold's best repair, judged on the plan as it stands (read only, so in parallel);
                // then applied in order, a repair whose surroundings an earlier one changed waiting for the next pass.
                var chosen = new (Move? Best, HashSet<string>? Reach)[folds.Length];
                System.Threading.Tasks.Parallel.For(0, folds.Length, i => chosen[i] = Choose(folds[i], atNode, nets, context));
                var dirty = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < folds.Length; i++)
                {
                    (Move? best, HashSet<string>? reach) = chosen[i];
                    if (best == null) continue;
                    if (reach!.Overlaps(dirty) || best.Removed.Any(r => !alive.Contains(r)))
                    {
                        foreach (string n in Ends(folds[i].Piece)) touched.Add(n);
                        changed = true;
                        continue;
                    }
                    Apply(atNode, best.Removed, best.Added);
                    foreach (RoadSubmission r in best.Removed) { alive.Remove(r); foreach (string n in Ends(r)) dirty.Add(n); }
                    foreach (RoadSubmission a in best.Added) { alive.Add(a); foreach (string n in Ends(a)) { touched.Add(n); dirty.Add(n); } }
                    foreach (KeyValuePair<string, string> n in best.Notes)
                        notes[n.Key] = notes.TryGetValue(n.Key, out string? earlier) && !earlier.Contains(n.Value) ? earlier + "; " + n.Value : n.Value;
                    if (counts != null)
                    {
                        if (best.Kind == Kind.Joined) counts.Joined++;
                        else if (best.Kind == Kind.Moved) counts.Moved++;
                        else counts.Narrowed++;
                    }
                    changed = any = true;
                }
                if (!changed) break;
                work = Ordered(work, alive, atNode);
            }
            return any ? Ordered(work, alive, atNode) : pieces;
        }

        // The move that removes the most folds around one fold, and every node its judgement read.
        private static (Move? Best, HashSet<string>? Reach) Choose(GameShape.Fold fold, Dictionary<string, List<RoadSubmission>> atNode, Func<RoadSubmission, GameShape.Net> nets, Context context)
        {
            var targets = new List<RoadSubmission> { fold.Piece };
            if (fold.Node != null && Partner(fold.Piece, fold.Node, atNode) is RoadSubmission partner)
            {
                // Arms leaving within a few degrees of each other overlap for longer than any piece here could be: the partner is not lengthened.
                RoadPoint u = Leaving(fold.Piece, fold.Piece.StartEndpoint == fold.Node), v = Leaving(partner, partner.StartEndpoint == fold.Node);
                if (u.X * v.X + u.Z * v.Z <= OverlappingCosine) targets.Add(partner);
            }
            RoadPoint at = fold.Node == null ? new RoadPoint(fold.X, fold.Z) : fold.Node == fold.Piece.StartEndpoint ? fold.Piece.Start : fold.Piece.End;
            var moves = new List<Move>();
            foreach (RoadSubmission t in targets)
                foreach (string end in Ends(t))
                    if (atNode[end].Count == 2 && atNode[end].FirstOrDefault(o => !ReferenceEquals(o, t)) is RoadSubmission next)
                        moves.AddRange(JointMoves(t, end, next, at, context));
            foreach (RoadSubmission t in targets) moves.AddRange(Narrowed(t, at, context));
            // A junction can fold the middle of its short edge even when both node outlines pass.
            // Narrowing the arm that needs the cut can leave the folded road's type and course intact.
            foreach (string node in Ends(fold.Piece))
                if (atNode[node].Count >= 3 && Partner(fold.Piece, node, atNode) is RoadSubmission other && !targets.Contains(other))
                {
                    RoadPoint u = Leaving(fold.Piece, fold.Piece.StartEndpoint == node), v = Leaving(other, other.StartEndpoint == node);
                    if (u.X * v.X + u.Z * v.Z >= 0.5d) moves.AddRange(Narrowed(other, at, context));
                }
            if (moves.Count == 0) return (null, null);
            // Each move judged on the nodes it touches: only pieces meeting those nodes can fold differently.
            var before = new Dictionary<string, int>(StringComparer.Ordinal);
            Move? best = null;
            HashSet<string>? bestAround = null;
            int gain = 0;
            foreach (Move m in moves)
            {
                var around = new HashSet<string>(m.Removed.Concat(m.Added).SelectMany(Ends), StringComparer.Ordinal);
                string key = string.Join("|", around.OrderBy(n => n, StringComparer.Ordinal));
                if (!before.TryGetValue(key, out int was)) before[key] = was = FoldsOn(around, atNode, nets, context.Ground).Count;
                if (was <= gain) continue; // cannot remove more folds than the best so far
                int after = FoldsOn(around, atNode, nets, context.Ground, m.Removed, m.Added).Count;
                if (was - after > gain) { gain = was - after; best = m; bestAround = around; }
                if (after == 0) break; // nothing folds around this move any more
            }
            if (best == null) return (null, null);
            // The judgement read the pieces at these nodes and at those pieces' other ends.
            var reach = new HashSet<string>(bestAround!, StringComparer.Ordinal);
            foreach (string n in bestAround!)
                if (atNode.TryGetValue(n, out var l)) foreach (RoadSubmission x in l) foreach (string e in Ends(x)) reach.Add(e);
            foreach (RoadSubmission a in best.Added) foreach (string e in Ends(a)) reach.Add(e);
            return (best, reach);
        }

        private enum Kind { Joined, Moved, Narrowed }

        private sealed class Move
        {
            public Move(Kind kind, List<RoadSubmission> removed, List<RoadSubmission> added, Dictionary<string, string> notes)
            {
                Kind = kind; Removed = removed; Added = added; Notes = notes;
            }

            public Kind Kind { get; }
            public List<RoadSubmission> Removed { get; }
            public List<RoadSubmission> Added { get; }
            public Dictionary<string, string> Notes { get; }
        }

        private sealed class Context
        {
            public Context(Func<RoadSubmission, GameShape.Net> nets, Func<RoadSubmission, bool> movable, Func<RoadSubmission, bool> oneWay,
                Func<RoadSubmission, double> minimum, Func<RoadSubmission, IReadOnlyList<string>>? narrower, Func<double, double, double>? ground,
                Func<RoadSubmission, bool>? surfaceStreet)
            {
                Nets = nets; Movable = movable; OneWay = oneWay; Minimum = minimum; Narrower = narrower; Ground = ground;
                SurfaceStreet = surfaceStreet;
            }

            public Func<RoadSubmission, GameShape.Net> Nets { get; }
            public Func<RoadSubmission, bool> Movable { get; }
            public Func<RoadSubmission, bool> OneWay { get; }
            public Func<RoadSubmission, double> Minimum { get; }
            public Func<RoadSubmission, IReadOnlyList<string>>? Narrower { get; }
            public Func<double, double, double>? Ground { get; }
            public Func<RoadSubmission, bool>? SurfaceStreet { get; }
        }

        // The arm at the node leaving closest to the piece's own end.
        private static RoadSubmission? Partner(RoadSubmission piece, string node, Dictionary<string, List<RoadSubmission>> atNode)
        {
            RoadPoint d = Leaving(piece, piece.StartEndpoint == node);
            RoadSubmission? best = null;
            double bestDot = double.MinValue;
            foreach (RoadSubmission o in atNode[node])
            {
                if (ReferenceEquals(o, piece) || o.StartEndpoint == o.EndEndpoint) continue;
                RoadPoint e = Leaving(o, o.StartEndpoint == node);
                double dot = d.X * e.X + d.Z * e.Z;
                if (dot > bestDot) { bestDot = dot; best = o; }
            }
            return best;
        }

        // The piece lengthened through the plain node at its end "joint" into "next": one piece where
        // the two follow one cubic, or the node moved along next.
        private static IEnumerable<Move> JointMoves(RoadSubmission piece, string joint, RoadSubmission next, RoadPoint at, Context c)
        {
            if (!c.Movable(piece) || !c.Movable(next) || piece.Level != next.Level || piece.StartEndpoint == piece.EndEndpoint || next.StartEndpoint == next.EndEndpoint) yield break;
            if ((SurfaceStreets.IsBlock(piece) || SurfaceStreets.IsBlock(next)) && piece.PieceId != next.PieceId) yield break;
            if (!Equals(piece.TramTracks, next.TramTracks) || !ReferenceEquals(piece.UnmappedCrossing, next.UnmappedCrossing)) yield break;
            bool pieceOneWay = c.OneWay(piece), nextOneWay = c.OneWay(next);
            if (pieceOneWay != nextOneWay) yield break;
            bool pieceForward = piece.EndEndpoint == joint; // walked from its far end to the joint
            bool nextForward = next.StartEndpoint == joint; // walked from the joint on
            if (pieceOneWay && pieceForward != nextForward) yield break; // one-way roads meeting head to head
            string far = pieceForward ? piece.StartEndpoint : piece.EndEndpoint;
            string nextFar = nextForward ? next.EndEndpoint : next.StartEndpoint;
            if (far == nextFar || far == joint || nextFar == joint) yield break;
            GameShape.Net pn = c.Nets(piece), nn = c.Nets(next);
            double tolerance = Math.Min(ToleranceMetres, Math.Min(pn.Width, nn.Width) / 4d);
            double radius = Math.Max(pn.Width, nn.Width) / 2d;
            double pieceLength = RoadsFinish.LengthOf(piece), nextLength = RoadsFinish.LengthOf(next);
            // The course walked from the piece's far end through the joint along next.
            List<RoadPoint> mine = Walk(piece, pieceForward);
            RoadPoint startDir = Unit(mine[0], RoadsFinish.PointAt(piece, pieceForward ? 1e-3 : 1 - 1e-3));
            // One piece only within one road and type: a road never loses its last piece, and no stretch changes type.
            bool sameRoad = piece.Feature == next.Feature && piece.PrefabId == next.PrefabId;
            bool surface = c.SurfaceStreet?.Invoke(piece) == true || c.SurfaceStreet?.Invoke(next) == true;
            foreach (double f in Fractions)
            {
                bool whole = f >= 1d;
                if (whole && !sameRoad) continue;
                if (!whole && surface) continue;
                double along = nextLength * f;
                if (pieceLength + along > MaximumLengthMetres || (!whole && along > MaximumMoveMetres)) continue;
                // The new node's parameter on next (its own direction).
                double tWalk = whole ? 1d : ParameterAt(next, nextForward, along);
                double tNext = nextForward ? tWalk : 1d - tWalk;
                RoadPoint x = whole ? (nextForward ? next.End : next.Start) : RoadsFinish.PointAt(next, tNext);
                RoadSubmission? rest = null;
                if (!whole)
                {
                    rest = nextForward ? RoadsFinish.Segment(next, tNext, 1d, joint, next.EndEndpoint, c.Ground) : RoadsFinish.Segment(next, 0d, tNext, next.StartEndpoint, joint, c.Ground);
                    Carry(rest, next);
                    if (RoadsFinish.LengthOf(rest) < c.Minimum(rest)) continue;
                }
                // Points of the course to fit: the piece, then next up to the new node.
                var points = new List<RoadPoint>(mine);
                int steps = Math.Max(4, (int)Math.Ceiling(32 * f));
                for (int i = 1; i <= steps; i++)
                {
                    double tw = tWalk * i / steps;
                    points.Add(RoadsFinish.PointAt(next, nextForward ? tw : 1d - tw));
                }
                RoadPoint endDir = nextForward ? Unit(RoadsFinish.PointAt(next, Math.Max(0, tNext - 1e-3)), RoadsFinish.PointAt(next, Math.Min(1, tNext + 1e-3)))
                    : Unit(RoadsFinish.PointAt(next, Math.Min(1, tNext + 1e-3)), RoadsFinish.PointAt(next, Math.Max(0, tNext - 1e-3)));
                (RoadPoint a, RoadPoint b, RoadPoint cc, RoadPoint d)? fit = Fit(points, startDir, endDir);
                if (fit == null) continue;
                var (fa, fb, fc, fd) = fit.Value;
                if (Error(fa, fb, fc, fd, points) > tolerance || RoadCurveFit.MinimumRadius(fa, fb, fc, fd) < radius) continue;
                string newEnd = whole ? nextFar : joint;
                RoadSubmission longer = pieceForward
                    ? Copy(piece, piece.PrefabId, far, newEnd, fa, fb, fc, fd)
                    : Copy(piece, piece.PrefabId, newEnd, far, fd, fc, fb, fa);
                if (piece.Level != 0)
                {
                    // A straight grade from the far end to the new node; it may not stray from the old heights at the old node.
                    double hFar = pieceForward ? piece.StartHeightMetres : piece.EndHeightMetres;
                    double eFar = pieceForward ? piece.StartElevationMetres : piece.EndElevationMetres;
                    double hJoint = pieceForward ? piece.EndHeightMetres : piece.StartHeightMetres;
                    // At a moved node the new piece meets the rest of next at the rest's own height there.
                    double hNew = whole ? (nextForward ? next.EndHeightMetres : next.StartHeightMetres) : (nextForward ? rest!.StartHeightMetres : rest!.EndHeightMetres);
                    double eNew = whole ? (nextForward ? next.EndElevationMetres : next.StartElevationMetres)
                        : (nextForward ? rest!.StartElevationMetres : rest!.EndElevationMetres);
                    if (Math.Abs(hFar + (hNew - hFar) * pieceLength / (pieceLength + along) - hJoint) > HeightToleranceMetres) continue;
                    if (pieceForward) { longer.StartHeightMetres = hFar; longer.StartElevationMetres = eFar; longer.EndHeightMetres = hNew; longer.EndElevationMetres = eNew; }
                    else { longer.EndHeightMetres = hFar; longer.EndElevationMetres = eFar; longer.StartHeightMetres = hNew; longer.StartElevationMetres = eNew; }
                }
                var added = new List<RoadSubmission> { longer };
                if (rest != null) added.Add(rest);
                Share(added, piece, next);
                if (RoadsFinish.LengthOf(longer) < c.Minimum(longer)) continue;
                var notes = new Dictionary<string, string>(StringComparer.Ordinal);
                string place = Place(at);
                if (whole && piece.Feature == next.Feature) notes[piece.Feature] = string.Format(CultureInfo.InvariantCulture, JoinedNote, place);
                else if (whole)
                {
                    notes[piece.Feature] = string.Format(CultureInfo.InvariantCulture, JoinedNote, place);
                    notes[next.Feature] = string.Format(CultureInfo.InvariantCulture, AbsorbedNote, piece.SourceId, place);
                }
                else if (piece.Feature == next.Feature)
                    notes[piece.Feature] = string.Format(CultureInfo.InvariantCulture, MovedNote, "between two of its pieces", along.ToString("0", CultureInfo.InvariantCulture), "the road", place).Replace("between it and road between", "between");
                else
                {
                    string moved = string.Format(CultureInfo.InvariantCulture, MovedNote, next.SourceId, along.ToString("0", CultureInfo.InvariantCulture), "it", place);
                    notes[piece.Feature] = moved;
                    notes[next.Feature] = string.Format(CultureInfo.InvariantCulture, MovedNote, piece.SourceId, along.ToString("0", CultureInfo.InvariantCulture), "this road", place);
                }
                yield return new Move(whole ? Kind.Joined : Kind.Moved, new List<RoadSubmission> { piece, next }, added, notes);
            }
        }

        // The piece with each narrower road type its road allows that it is still long enough for.
        private static IEnumerable<Move> Narrowed(RoadSubmission piece, RoadPoint at, Context c)
        {
            if (c.Narrower == null || !c.Movable(piece) || piece.StartEndpoint == piece.EndEndpoint) yield break;
            double radius = RoadCurveFit.MinimumRadius(piece.Start, piece.Control1, piece.Control2, piece.End);
            foreach (string prefab in c.Narrower(piece))
            {
                RoadSubmission n = Copy(piece, prefab, piece.StartEndpoint, piece.EndEndpoint, piece.Start, piece.Control1, piece.Control2, piece.End);
                n.Crossings = piece.Crossings;
                if (RoadsFinish.LengthOf(n) < c.Minimum(n) || radius < c.Nets(n).Width / 2d) continue;
                var notes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [piece.Feature] = string.Format(CultureInfo.InvariantCulture, NarrowerNote, Name(prefab), Name(piece.PrefabId), Place(at))
                };
                yield return new Move(Kind.Narrowed, new List<RoadSubmission> { piece }, new List<RoadSubmission> { n }, notes);
            }
        }

        private static string Name(string prefab) { int i = prefab.IndexOf(':'); return i >= 0 ? prefab.Substring(i + 1) : prefab; }

        private static string Place(RoadPoint p) => "(" + p.X.ToString("0", CultureInfo.InvariantCulture) + ", " + p.Z.ToString("0", CultureInfo.InvariantCulture) + ")";

        // Copies everything but the course, ends and type.
        private static RoadSubmission Copy(RoadSubmission s, string prefab, string start, string end, RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
        {
            var copy = new RoadSubmission(s.Feature, s.SourceId, s.PieceId, prefab, start, end, a, b, c, d, s.Name, s.PredictedRefusal);
            Carry(copy, s);
            if (s.Level != 0)
            {
                copy.Level = s.Level;
                copy.StartHeightMetres = s.StartHeightMetres; copy.EndHeightMetres = s.EndHeightMetres;
                copy.StartElevationMetres = s.StartElevationMetres; copy.EndElevationMetres = s.EndElevationMetres;
            }
            return copy;
        }

        private static void Carry(RoadSubmission part, RoadSubmission from)
        {
            part.TramTracks = from.TramTracks;
            part.UnmappedCrossing = from.UnmappedCrossing;
        }

        // The crossings of the two replaced pieces, each on the new piece nearest to it.
        private static void Share(List<RoadSubmission> added, RoadSubmission a, RoadSubmission b)
        {
            var all = a.Crossings.Concat(b.Crossings).ToList();
            if (all.Count == 0) return;
            var byPiece = added.ToDictionary(s => s, s => new List<RoadCrossing>());
            foreach (RoadCrossing x in all)
            {
                var p = new RoadPoint(x.X, x.Z);
                RoadSubmission near = added.OrderBy(s => Enumerable.Range(0, 17).Min(i => Distance(p, RoadsFinish.PointAt(s, i / 16d)))).First();
                byPiece[near].Add(x);
            }
            foreach (var kv in byPiece) kv.Key.Crossings = kv.Value;
        }

        internal static RoadSubmission? ExtendGroundCourse(RoadSubmission approach, bool atStart, RoadSubmission tip, bool tipStartsAtApproach, double fraction, double width)
        {
            var points = Walk(approach, !atStart);
            for (int i = 1; i <= 8; i++)
                points.Add(RoadsFinish.PointAt(tip, tipStartsAtApproach ? fraction * i / 8 : 1 - fraction * i / 8));
            RoadPoint a = points[0];
            RoadPoint d = points[points.Count - 1];
            double cut = tipStartsAtApproach ? fraction : 1 - fraction;
            RoadPoint tipDirection = Unit(RoadsFinish.PointAt(tip, Math.Max(0, cut - 0.001)),
                RoadsFinish.PointAt(tip, Math.Min(1, cut + 0.001)));
            if (!tipStartsAtApproach) tipDirection = new RoadPoint(-tipDirection.X, -tipDirection.Z);
            var fit = Fit(points, Unit(a, atStart ? approach.Control2 : approach.Control1), tipDirection);
            if (fit == null) return null;
            var (_, b, c, _) = fit.Value;
            if (Error(a, b, c, d, points) > Math.Min(ToleranceMetres, width / 4) || RoadCurveFit.MinimumRadius(a, b, c, d) < width / 2)
                return null;
            return atStart ? Copy(approach, approach.PrefabId, approach.StartEndpoint, approach.EndEndpoint, d, c, b, a)
                : Copy(approach, approach.PrefabId, approach.StartEndpoint, approach.EndEndpoint, a, b, c, d);
        }

        // Points along a piece walked from its far end to the joint (forward: from start to end).
        private static List<RoadPoint> Walk(RoadSubmission s, bool forward)
        {
            var points = new List<RoadPoint>(33);
            for (int i = 0; i <= 32; i++) points.Add(RoadsFinish.PointAt(s, forward ? i / 32d : 1d - i / 32d));
            return points;
        }

        // The walked parameter (0 at the joint) where the length along the piece from the joint reaches "along".
        private static double ParameterAt(RoadSubmission s, bool forward, double along)
        {
            const int n = 128;
            double total = 0;
            RoadPoint prev = RoadsFinish.PointAt(s, forward ? 0 : 1);
            for (int i = 1; i <= n; i++)
            {
                double tw = i / (double)n;
                RoadPoint p = RoadsFinish.PointAt(s, forward ? tw : 1 - tw);
                double step = Distance(prev, p);
                if (total + step >= along) return (i - 1 + (step > 0 ? (along - total) / step : 0)) / n;
                total += step; prev = p;
            }
            return 1d;
        }

        // A cubic from the first to the last point leaving and arriving along the given directions,
        // its handle lengths fitted by least squares over the points (chord-length parameters).
        private static (RoadPoint, RoadPoint, RoadPoint, RoadPoint)? Fit(List<RoadPoint> p, RoadPoint t0, RoadPoint t1)
        {
            RoadPoint a = p[0], d = p[p.Count - 1];
            var u = new double[p.Count];
            double total = 0;
            for (int i = 1; i < p.Count; i++) { total += Distance(p[i - 1], p[i]); u[i] = total; }
            if (total <= 1e-6) return null;
            double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
            for (int i = 0; i < p.Count; i++)
            {
                double t = u[i] / total, s = 1 - t;
                double b0 = s * s * s, b1 = 3 * s * s * t, b2 = 3 * s * t * t, b3 = t * t * t;
                double a1x = t0.X * b1, a1z = t0.Z * b1, a2x = -t1.X * b2, a2z = -t1.Z * b2;
                c00 += a1x * a1x + a1z * a1z; c01 += a1x * a2x + a1z * a2z; c11 += a2x * a2x + a2z * a2z;
                double rx = p[i].X - (a.X * (b0 + b1) + d.X * (b2 + b3)), rz = p[i].Z - (a.Z * (b0 + b1) + d.Z * (b2 + b3));
                x0 += a1x * rx + a1z * rz; x1 += a2x * rx + a2z * rz;
            }
            double det = c00 * c11 - c01 * c01, chord = Distance(a, d);
            double alpha = chord / 3, beta = chord / 3;
            if (Math.Abs(det) > 1e-12)
            {
                double al = (x0 * c11 - x1 * c01) / det, be = (c00 * x1 - c01 * x0) / det;
                if (al > chord * 1e-3 && be > chord * 1e-3 && al < total && be < total) { alpha = al; beta = be; }
            }
            return (a, new RoadPoint(a.X + t0.X * alpha, a.Z + t0.Z * alpha), new RoadPoint(d.X - t1.X * beta, d.Z - t1.Z * beta), d);
        }

        // The farthest of the course points from the curve and of the curve's points from the course.
        private static double Error(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, List<RoadPoint> course)
        {
            var curve = new RoadPoint[49];
            for (int i = 0; i <= 48; i++) curve[i] = Bezier(a, b, c, d, i / 48d);
            double worst = 0;
            foreach (RoadPoint p in course) worst = Math.Max(worst, ToPolyline(p, curve));
            RoadPoint[] line = course.ToArray();
            foreach (RoadPoint q in curve) worst = Math.Max(worst, ToPolyline(q, line));
            return worst;
        }

        private static RoadPoint Bezier(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            double s = 1 - t;
            return new RoadPoint(s * s * s * a.X + 3 * s * s * t * b.X + 3 * s * t * t * c.X + t * t * t * d.X, s * s * s * a.Z + 3 * s * s * t * b.Z + 3 * s * t * t * c.Z + t * t * t * d.Z);
        }

        private static double ToPolyline(RoadPoint p, RoadPoint[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l = dx * dx + dz * dz;
                double t = l == 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l));
                best = Math.Min(best, Distance(p, new RoadPoint(a.X + t * dx, a.Z + t * dz)));
            }
            return best;
        }

        // The pieces still planned, in their original order, new pieces after them.
        private static List<RoadSubmission> Ordered(List<RoadSubmission> work, HashSet<RoadSubmission> alive, Dictionary<string, List<RoadSubmission>> atNode)
        {
            var result = new List<RoadSubmission>();
            var placed = new HashSet<RoadSubmission>();
            foreach (RoadSubmission s in work)
                if (alive.Contains(s) && placed.Add(s)) result.Add(s);
            foreach (List<RoadSubmission> list in atNode.Values)
                foreach (RoadSubmission s in list)
                    if (alive.Contains(s) && placed.Add(s)) result.Add(s);
            return result;
        }

        // Folds the model expects on the pieces meeting the nodes, judged with every piece meeting
        // those pieces' other ends too (their cuts depend on both ends); optionally with a move applied.
        internal static IReadOnlyList<GameShape.Fold> FoldsOn(IEnumerable<string> nodes, Dictionary<string, List<RoadSubmission>> atNode, Func<RoadSubmission, GameShape.Net> nets,
            Func<double, double, double>? ground, List<RoadSubmission>? removed = null, List<RoadSubmission>? added = null,
            Func<RoadSubmission, bool>? present = null)
        {
            IEnumerable<RoadSubmission> At(string n)
            {
                if (atNode.TryGetValue(n, out var l)) foreach (RoadSubmission x in l)
                    if ((removed == null || !removed.Contains(x)) && (present == null || present(x))) yield return x;
                if (added != null) foreach (RoadSubmission a in added) if (a.StartEndpoint == n || a.EndEndpoint == n) yield return a;
            }
            var judged = new HashSet<RoadSubmission>();
            foreach (string n in nodes) foreach (RoadSubmission x in At(n)) judged.Add(x);
            var around = new HashSet<RoadSubmission>(judged);
            foreach (RoadSubmission x in judged) foreach (string n in Ends(x)) foreach (RoadSubmission y in At(n)) around.Add(y);
            return GameShape.PredictLocal(around.ToList(), judged, nets, ground);
        }
        private static RoadPoint Leaving(RoadSubmission s, bool atStart)
        {
            (RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d) = atStart ? (s.Start, s.Control1, s.Control2, s.End) : (s.End, s.Control2, s.Control1, s.Start);
            RoadPoint o = Distance(a, b) > 1e-3 ? b : Distance(a, c) > 1e-3 ? c : d;
            return Unit(a, o);
        }

        private static RoadPoint Unit(RoadPoint a, RoadPoint b)
        {
            double n = Distance(a, b);
            return n < 1e-9 ? new RoadPoint(1, 0) : new RoadPoint((b.X - a.X) / n, (b.Z - a.Z) / n);
        }

        private static IEnumerable<string> Ends(RoadSubmission s) => s.StartEndpoint == s.EndEndpoint ? new[] { s.StartEndpoint } : new[] { s.StartEndpoint, s.EndEndpoint };

        private static void Add(Dictionary<string, List<RoadSubmission>> map, string node, RoadSubmission s)
        {
            if (!map.TryGetValue(node, out var list)) map.Add(node, list = new List<RoadSubmission>());
            list.Add(s);
        }

        private static void Apply(Dictionary<string, List<RoadSubmission>> map, List<RoadSubmission> remove, List<RoadSubmission> add)
        {
            foreach (RoadSubmission r in remove) foreach (string n in Ends(r)) map[n].Remove(r);
            foreach (RoadSubmission a in add) foreach (string n in Ends(a)) Add(map, n, a);
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
