using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket-124: a road leaving another at a shallow angle (an exit ramp off a motorway, a driveway
    /// off a service road) overlaps it for as long as their outlines take to part: an 8 m ramp off a
    /// 16 m motorway at 7 degrees for about 100 m. The game cuts both back that far from the junction
    /// (Game.Net.GeometrySystem.CalculateCornerOffset), and where a piece is shorter than the cut its
    /// outline folds back on itself and the game refuses it as an invalid shape
    /// (Game.Net.ValidationHelpers.CheckSegmentShape). Ticket #93's turns cannot separate arms that
    /// run side by side for most of their length, and ramps never move.
    /// </summary>
    /// <remarks>
    /// The road that leaves is given a short common stem: the wider road carries the shared stretch,
    /// and the narrower one leaves it at a 20 degree lead shortly before the point where the two
    /// outlines part, rejoining its own course there. The carrier is split at the new junction (its
    /// course does not change); the moved road keeps its far end and stays within the overlap of its
    /// mapped course. Traffic directions are respected: a one-way road only shares a stretch the
    /// carrier lets it drive in its direction. A move is kept only when the model
    /// (<see cref="GameShape"/>) expects fewer folds around it; the moved road is reported as
    /// approximated, naming the road that carries its first (or last) metres.
    /// </remarks>
    public static class DivergeStems
    {
        private const double AcuteDegrees = 30d;
        private const double LeadDegrees = 20d;
        private const double SteepestDegrees = 35d;
        private const double ClearanceMetres = 1d;
        private const double ChainMetres = 400d;
        private const int ChainPieces = 4;
        private const int Samples = 64;
        private const int Passes = 2;

        public const string StemNote = "its {0} {1} m run on road {2}, leaving it where the two outlines part, so that the game can shape the junction";

        // A wide fork can reach a second mapped junction before its outlines part. The common-stem
        // pass cannot absorb that junction. Keep it and trim just the branch to join the carrier at
        // its next node, where the branch can leave the shared footprint at a usable angle.
        internal static IReadOnlyList<RoadSubmission> TrimWideForks(IReadOnlyList<RoadSubmission> pieces,
            Func<RoadSubmission, GameShape.Net> nets, Func<RoadSubmission, bool> movable, Func<RoadSubmission, bool> oneWay,
            Func<RoadSubmission, double> minimum, Func<RoadSubmission, IEnumerable<string>> narrower,
            Func<double, double, double>? ground, WaterPlan? water, Dictionary<string, string> notes,
            Func<string, RoadPoint, bool>? withinSource, RoadRepairWater? repairWater = null)
        {
            var atNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission piece in pieces)
                foreach (string end in Ends(piece)) Add(atNode, end, piece);
            var replaced = new Dictionary<RoadSubmission, RoadSubmission>();
            var moved = new HashSet<RoadSubmission>();
            var removed = new HashSet<RoadSubmission>();
            foreach (var join in atNode.ToArray())
            {
                string node = join.Key;
                if (join.Value.Count != 3) continue;
                foreach (RoadSubmission branch in join.Value.ToArray())
                {
                    if (!movable(branch) || branch.Name.Length == 0 || nets(branch).Width < 16 || moved.Contains(branch)) continue;
                    RoadSubmission[] through = join.Value.Where(s => s != branch).ToArray();
                    if (through.Any(s => s.Level != 0 || s.StartEndpoint == s.EndEndpoint || s.Name.Length == 0 || s.Name == branch.Name)
                        || through[0].Name != through[1].Name) continue;
                    bool leaves = branch.StartEndpoint == node;
                    string far = leaves ? branch.EndEndpoint : branch.StartEndpoint;
                    if (atNode[far].Count < 3 || atNode[far].Any(s => !movable(s) && (s.Level != 0 || s.StartEndpoint == s.EndEndpoint)
                        || moved.Contains(s))) continue;
                    foreach (RoadSubmission carrier in through)
                    {
                        if (nets(carrier).Width < nets(branch).Width || GroundRoadRecovery.Angle(carrier, branch, node) >= AcuteDegrees
                            || (oneWay(carrier) && (!oneWay(branch) || (carrier.StartEndpoint == node) != leaves))) continue;
                        double overlap = OutlineOverlapMetres(carrier, branch, nets(carrier).Width, nets(branch).Width);
                        if (overlap < (nets(carrier).Width + nets(branch).Width) / 2) continue;
                        string next = carrier.StartEndpoint == node ? carrier.EndEndpoint : carrier.StartEndpoint;
                        if (next == far || !atNode[next].Any(s => s != carrier && s.Name == carrier.Name && s.Level == 0)) continue;
                        RoadPoint a = carrier.StartEndpoint == next ? carrier.Start : carrier.End;
                        RoadPoint b = leaves ? branch.End : branch.Start;
                        double span = Distance(a, b);
                        if (span >= RoadsFinish.LengthOf(branch) || span <= 0) continue;
                        string[] nearby = atNode[far].SelectMany(Ends).Concat(new[] { node, next }).Distinct().ToArray();
                        var previous = new HashSet<RoadSubmission>(FoldRepair.FoldsOn(nearby, atNode, nets, ground).Select(f => f.Piece));
                        if (span <= 2 * StreetScores.MaximumEndMove && TryJoin()) break;
                        var options = new[] { branch.PrefabId }.Concat(narrower(branch)).ToArray();
                        for (double shift = 0; shift <= StreetScores.MaximumEndMove && !replaced.ContainsKey(branch); shift++)
                        {
                            var end = new RoadPoint(b.X + (b.X - a.X) / span * shift, b.Z + (b.Z - a.Z) / span * shift);
                            if (withinSource?.Invoke(far, end) == false) continue;
                            var arms = shift == 0 ? new List<RoadSubmission>() : atNode[far].Where(s => s != branch).ToList();
                            var shiftedArms = arms.Select(s => MoveGroundEnd(s, far, end)).ToList();
                            if (shiftedArms.Where((s, i) => !Fits(s, arms[i])).Any()) continue;
                            foreach (string prefab in options)
                            {
                                RoadPoint p = leaves ? a : end, q = leaves ? end : a;
                                RoadPoint c1 = new RoadPoint((2 * p.X + q.X) / 3, (2 * p.Z + q.Z) / 3);
                                RoadPoint c2 = new RoadPoint((p.X + 2 * q.X) / 3, (p.Z + 2 * q.Z) / 3);
                                var cut = Keep(new RoadSubmission(branch.Feature, branch.SourceId, branch.PieceId, prefab,
                                    leaves ? next : far, leaves ? far : next, p, c1, c2, q, branch.Name, branch.PredictedRefusal), branch);
                                if (!Fits(cut, branch) || atNode[next].Any(s => StreetScores.StillOverlaps(s, cut, nets(s).Width, nets(cut).Width))
                                    || Enumerable.Range(1, 7).Select(i => RoadsFinish.PointAt(cut, i / 8d)).Any(point =>
                                        Math.Min(ErrorBlame.DistanceToPiece(branch, point.X, point.Z), ErrorBlame.DistanceToPiece(carrier, point.X, point.Z)) > StreetScores.MaximumEndMove)) continue;
                                var remove = arms.Append(branch).ToList();
                                var add = shiftedArms.Append(cut).ToList();
                                if (!Accept(remove, add)) continue;
                                string type = prefab == branch.PrefabId ? "" : $" using the narrower {prefab}";
                                notes[branch.Feature] = FormattableString.Invariant($"its wide fork was trimmed by {RoadsFinish.LengthOf(branch) - span - shift:0.0} m to join {carrier.Feature} where their approaches separate{type}");
                                foreach (RoadSubmission arm in arms)
                                    notes[arm.Feature] = FormattableString.Invariant($"its junction moved {shift:0} m so the nearby wide fork could be trimmed");
                                break;
                            }
                        }
                        if (replaced.ContainsKey(branch)) break;

                        bool TryJoin()
                        {
                            var arms = atNode[next].Concat(atNode[far]).Where(s => s != branch).Distinct().ToList();
                            if (arms.Any(s => s.Level != 0 || moved.Contains(s) || Ends(s).Contains(next) && Ends(s).Contains(far))) return false;
                            var point = new RoadPoint((a.X + b.X) / 2, (a.Z + b.Z) / 2);
                            if (withinSource?.Invoke(next, point) == false || withinSource?.Invoke(far, point) == false) return false;
                            var add = arms.Select(s => Ends(s).Contains(far) ? MoveGroundEnd(s, far, point, next) : MoveGroundEnd(s, next, point)).ToList();
                            if (add.Where((s, i) => !Fits(s, arms[i])).Any() || !Accept(arms.Append(branch).ToList(), add)) return false;
                            foreach (RoadSubmission arm in arms)
                                notes[arm.Feature] = FormattableString.Invariant($"its junction moved {span / 2:0.0} m to share the junction at the end of a wide fork");
                            notes[branch.Feature] = FormattableString.Invariant($"its {RoadsFinish.LengthOf(branch):0.0} m fork approach runs on {carrier.Feature} to the shared junction where their outlines separate");
                            return true;
                        }

                        bool Accept(List<RoadSubmission> remove, List<RoadSubmission> add)
                        {
                            var baseline = new HashSet<RoadSubmission>(previous.Select(s =>
                            {
                                int i = remove.IndexOf(s);
                                return i >= 0 && i < add.Count ? add[i] : s;
                            }));
                            if (FoldRepair.FoldsOn(nearby, atNode, nets, ground, remove, add).Any(f => !baseline.Contains(f.Piece))) return false;
                            if (repairWater != null && add.Where((s, i) => !repairWater.KeepsFreeboard(remove[i], s)).Any()) return false;
                            Apply(atNode, remove, add);
                            for (int i = 0; i < add.Count; i++)
                            {
                                replaced.Add(remove[i], add[i]);
                                moved.Add(add[i]);
                            }
                            if (remove.Count > add.Count) removed.Add(branch);
                            return true;
                        }
                    }
                    if (removed.Contains(branch) || replaced.ContainsKey(branch)) break;
                }
            }
            return replaced.Count == 0 ? pieces : pieces.Where(s => !removed.Contains(s)).Select(s => replaced.TryGetValue(s, out var cut) ? cut : s).ToArray();

            bool Fits(RoadSubmission s, RoadSubmission before) => RoadsFinish.LengthOf(s) + RoadsRetry.LengthToleranceMetres >= minimum(s)
                && RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End) >= nets(s).Width / 2
                && (water == null || !GroundJunctionRepair.EntersWater(before, s, water));
        }

        private static RoadSubmission MoveGroundEnd(RoadSubmission s, string node, RoadPoint point, string? endpoint = null)
        {
            bool atStart = s.StartEndpoint == node;
            RoadPoint from = atStart ? s.Start : s.End;
            RoadPoint Shift(RoadPoint control) => new RoadPoint(control.X + point.X - from.X, control.Z + point.Z - from.Z);
            return Keep(new RoadSubmission(s.Feature, s.SourceId, s.PieceId, s.PrefabId, atStart ? endpoint ?? node : s.StartEndpoint, atStart ? s.EndEndpoint : endpoint ?? node,
                atStart ? point : s.Start, atStart ? Shift(s.Control1) : s.Control1,
                atStart ? s.Control2 : Shift(s.Control2), atStart ? s.End : point, s.Name, s.PredictedRefusal), s);
        }

        internal static double OutlineOverlapMetres(RoadSubmission carrier, RoadSubmission branch, double carrierWidth, double branchWidth)
        {
            double clearance = (carrierWidth + branchWidth) / 2;
            double overlap = 0;
            RoadPoint start = branch.Start;
            for (int i = 1; i <= Samples; i++)
            {
                RoadPoint end = RoadsFinish.PointAt(branch, i / (double)Samples);
                RoadPoint mid = RoadsFinish.PointAt(branch, (i - 0.5) / Samples);
                if (ErrorBlame.DistanceToPiece(carrier, mid.X, mid.Z) < clearance) overlap += Distance(start, end);
                start = end;
            }
            return overlap;
        }

        /// <param name="pieces">Every road piece the game will hold at once.</param>
        /// <param name="nets">The model's view of each piece's prefab.</param>
        /// <param name="movable">Pieces whose course may change (ground roads, ramps included).</param>
        /// <param name="oneWay">Pieces drivable only from their start to their end.</param>
        /// <param name="notes">Per source feature, how the moved road now leaves (for the report).</param>
        /// <param name="splittable">Pieces that may carry a stem (split at its junction, their course kept); any by default.</param>
        /// <param name="minimumLength">The shortest a piece may be (connected at both ends); no new piece is shorter.</param>
        /// <param name="ground">Plan terrain height for the grades of ground pieces.</param>
        public static IReadOnlyList<RoadSubmission> Run(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, GameShape.Net> nets,
            Func<RoadSubmission, bool> movable, Func<RoadSubmission, bool> oneWay, Dictionary<string, string> notes,
            Func<RoadSubmission, bool>? splittable = null, Func<RoadSubmission, double>? minimumLength = null, Func<double, double, double>? ground = null,
            Func<RoadSubmission, bool>? highway = null, Func<RoadSubmission, bool>? highwayRamp = null)
        {
            splittable ??= s => true;
            minimumLength ??= s => 0d;
            var work = new List<RoadSubmission>(pieces);
            var alive = new HashSet<RoadSubmission>(pieces);
            var atNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in work) foreach (string n in Ends(s)) Add(atNode, n, s);
            bool any = false;
            int kept = 0;
            for (int pass = 0; pass < Passes; pass++)
            {
                bool changed = false;
                var tried = new HashSet<string>(StringComparer.Ordinal);
                foreach (GameShape.Fold fold in GameShape.Predict(work, nets, null, ground))
                {
                    if (fold.Node == null || !alive.Contains(fold.Piece) || !tried.Add(fold.Node)) continue;
                    // Each candidate judged on the same nodes; the one leaving fewest folds is kept, if fewer than before.
                    IReadOnlyList<Move> moves = Plan(fold.Node, atNode, nets, movable, oneWay, splittable, kept, highway, highwayRamp);
                    moves = moves.Where(m => m.Added.All(a => RoadsFinish.LengthOf(a) >= minimumLength(a))).ToList();
                    if (moves.Count == 0) continue;
                    var around = new HashSet<string>(moves.SelectMany(m => m.Removed.Concat(m.Added)).SelectMany(Ends), StringComparer.Ordinal);
                    int before = FoldsAround(around, atNode, nets, ground);
                    if (before == 0) continue;
                    Move? move = null;
                    int fewest = before;
                    foreach (Move m in moves)
                    {
                        Apply(atNode, m.Removed, m.Added);
                        int after = FoldsAround(around, atNode, nets, ground);
                        Apply(atNode, m.Added, m.Removed);
                        if (after < fewest) { fewest = after; move = m; }
                    }
                    if (move == null) continue;
                    Apply(atNode, move.Removed, move.Added);
                    foreach (RoadSubmission r in move.Removed) alive.Remove(r);
                    foreach (RoadSubmission a in move.Added) alive.Add(a);
                    notes[move.Feature] = move.Note;
                    foreach (string source in move.Covered)
                        notes[source] = "its short stem is carried by the mainline at the moved ramp join";
                    changed = any = true;
                    kept++;
                }
                if (!changed) break;
                if (any) work = Ordered(work, alive, atNode);
            }
            if (!any) return pieces;
            return Ordered(work, alive, atNode);
        }

        private sealed class Move
        {
            public Move(List<RoadSubmission> removed, List<RoadSubmission> added, string feature, string note, string[] covered)
            {
                Removed = removed; Added = added; Feature = feature; Note = note; Covered = covered;
            }

            public List<RoadSubmission> Removed { get; }
            public List<RoadSubmission> Added { get; }
            public string Feature { get; }
            public string Note { get; }
            public string[] Covered { get; }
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

        private static IReadOnlyList<Move> Plan(string node, Dictionary<string, List<RoadSubmission>> atNode, Func<RoadSubmission, GameShape.Net> nets,
            Func<RoadSubmission, bool> movable, Func<RoadSubmission, bool> oneWay, Func<RoadSubmission, bool> splittable, int serial,
            Func<RoadSubmission, bool>? highway, Func<RoadSubmission, bool>? highwayRamp)
        {
            List<RoadSubmission> arms = atNode[node];
            if (arms.Count < 2) return Array.Empty<Move>();
            // The pair of arms leaving closest together.
            RoadSubmission? p = null, q = null;
            double bestDot = Math.Cos(AcuteDegrees * Math.PI / 180d);
            for (int i = 0; i < arms.Count; i++)
                for (int j = i + 1; j < arms.Count; j++)
                {
                    RoadSubmission a = arms[i], b = arms[j];
                    if (a.StartEndpoint == a.EndEndpoint || b.StartEndpoint == b.EndEndpoint) continue;
                    RoadPoint da = Leaving(a, a.StartEndpoint == node), db = Leaving(b, b.StartEndpoint == node);
                    double dot = da.X * db.X + da.Z * db.Z;
                    if (dot > bestDot) { bestDot = dot; p = a; q = b; }
                }
            if (p == null || q == null) return Array.Empty<Move>();
            // The wider road carries; between equals, the longer.
            double wp = nets(p).Width, wq = nets(q).Width;
            RoadSubmission carrier = wp > wq || (wp == wq && RoadsFinish.LengthOf(p) >= RoadsFinish.LengthOf(q)) ? p : q;
            RoadSubmission moved = ReferenceEquals(carrier, p) ? q : p;
            if (!movable(moved) || moved.Level != 0 || carrier.Level != 0) return Array.Empty<Move>();
            bool onHighway = highway?.Invoke(moved) == true || highway?.Invoke(carrier) == true;
            if (onHighway && (highwayRamp?.Invoke(moved) != true || highway?.Invoke(carrier) != true || highwayRamp(carrier)
                || !oneWay(moved) || !oneWay(carrier))) return Array.Empty<Move>();
            bool leaves = moved.StartEndpoint == node;
            // The moved road's course away from the node: the piece, and the same road on through plain nodes.
            List<(RoadSubmission Piece, bool Forward)> mine = Chain(moved, node, atNode, sameRoad: !onHighway, plainOnly: onHighway);
            int keep = 1;
            while (keep < mine.Count && movable(mine[keep].Piece) && mine[keep].Piece.Level == 0
                && (!onHighway || highwayRamp!(mine[keep].Piece) && nets(mine[keep].Piece).Width == nets(moved).Width)
                && (oneWay(moved) ? oneWay(mine[keep].Piece) && mine[keep].Forward == leaves : !oneWay(mine[keep].Piece))) keep++;
            mine.RemoveRange(keep, mine.Count - keep);
            // The carrier's course away from the node, through plain continuations.
            List<(RoadSubmission Piece, bool Forward)> chain = Chain(carrier, node, atNode, false, plainOnly: onHighway);
            var mineNodes = new HashSet<string>(mine.SelectMany(m => Ends(m.Piece)), StringComparer.Ordinal);
            mineNodes.Remove(node);
            if (chain.Any(c => Ends(c.Piece).Any(mineNodes.Contains))) return Array.Empty<Move>();
            foreach ((RoadSubmission c, bool forward) in chain)
            {
                if (c.Level != 0 || !splittable(c)) return Array.Empty<Move>();
                if (onHighway && (highway?.Invoke(c) != true || highwayRamp!(c) || !oneWay(c))) return Array.Empty<Move>();
                if (!oneWay(moved)) { if (oneWay(c)) return Array.Empty<Move>(); }
                // Leaving: traffic drives from the node along the carrier; arriving: along it to the node.
                else if (oneWay(c) && forward != leaves) return Array.Empty<Move>();
            }
            double clear = (nets(carrier).Width + nets(moved).Width) / 2d + ClearanceMetres;
            (List<RoadPoint> course, List<(int Link, double T)> courseAt, double[] along) = Course(chain);
            (List<RoadPoint> path, List<(int Link, double T)> pathAt, _) = Course(mine);
            // Where the new junction may go: a 20 degree lead before the first point on the moved road
            // (walking from the node) clear of the carrier, or one of the carrier's own nodes before it.
            double qFirst = -1d;
            for (int i = 1; i < path.Count; i++)
            {
                (double d, double s, int seg) = Nearest(path[i], course, along);
                if (d < clear) continue;
                if (seg >= course.Count - 2) return Array.Empty<Move>(); // the outlines part only past the carrier's course
                qFirst = s;
                break;
            }
            if (qFirst < 0) return Array.Empty<Move>(); // the outlines never part
            var candidates = new List<double> { qFirst - clear / Math.Tan(LeadDegrees * Math.PI / 180d) };
            for (int i = 1; i < courseAt.Count; i++)
                if (courseAt[i].Link != courseAt[i - 1].Link && along[i - 1] < qFirst) candidates.Add(along[i - 1]);
            var moves = new List<Move>();
            foreach (double sAlong in candidates)
            {
                Move? m = Build(node + ":" + serial.ToString(CultureInfo.InvariantCulture), node, carrier, moved, leaves, chain, course, courseAt, along, mine, path, pathAt, clear, sAlong);
                if (m != null && onHighway)
                {
                    double[] alongRamp = new double[path.Count];
                    if (m.Added.Where(s => highwayRamp!(s)).Any(s =>
                        Enumerable.Range(0, 17).Any(k => Nearest(RoadsFinish.PointAt(s, k / 16d), path, alongRamp).Distance > StreetScores.MaximumEndMove)
                        || Ends(s).Any(id => id != node && atNode.TryGetValue(id, out var armsAtEnd) && armsAtEnd.Count > 2
                            && chain.Any(c => Ends(c.Piece).Contains(id))))) continue;
                }
                if (m != null) moves.Add(m);
            }
            return moves;
        }

        // Points along a course of pieces walked from the node, with the piece and parameter of each and the distance along.
        private static (List<RoadPoint>, List<(int Link, double T)>, double[]) Course(List<(RoadSubmission Piece, bool Forward)> chain)
        {
            var points = new List<RoadPoint>();
            var at = new List<(int Link, double T)>();
            for (int k = 0; k < chain.Count; k++)
                for (int i = k == 0 ? 0 : 1; i <= Samples; i++)
                {
                    double t = chain[k].Forward ? i / (double)Samples : 1d - i / (double)Samples;
                    points.Add(RoadsFinish.PointAt(chain[k].Piece, t));
                    at.Add((k, t));
                }
            var along = new double[points.Count];
            for (int i = 1; i < points.Count; i++) along[i] = along[i - 1] + Distance(points[i - 1], points[i]);
            return (points, at, along);
        }

        private static Move? Build(string id, string node, RoadSubmission carrier, RoadSubmission moved, bool leaves, List<(RoadSubmission Piece, bool Forward)> chain,
            List<RoadPoint> course, List<(int Link, double T)> courseAt, double[] along,
            List<(RoadSubmission Piece, bool Forward)> mine, List<RoadPoint> path, List<(int Link, double T)> pathAt, double clear, double sAlong)
        {
            if (sAlong < 2d) return null; // the junction is already as wide as a stem would make it
            // The stem rejoins the moved road where it is clear of the carrier, and leaves at most 35 degrees.
            int qi = -1;
            double steepest = clear / Math.Tan(SteepestDegrees * Math.PI / 180d);
            for (int i = 1; i < path.Count; i++)
            {
                (double d, double s, int seg) = Nearest(path[i], course, along);
                if (d < clear || s < sAlong + steepest) continue;
                if (seg >= course.Count - 2) return null;
                qi = i;
                break;
            }
            if (qi < 0) return null;
            // The new junction on the carrier: an existing node of the course within 3 m, or a new split.
            int si = Array.FindIndex(along, a => a >= sAlong - 1e-6);
            if (si <= 0) return null;
            (int link, double tS) = courseAt[si];
            RoadSubmission host = chain[link].Piece;
            bool fwd = chain[link].Forward;
            double hostLength = RoadsFinish.LengthOf(host);
            double fromHostStart = RoadsFinish.LengthOf(RoadsFinish.Segment(host, 0d, tS, host.StartEndpoint, host.EndEndpoint));
            var removed = new List<RoadSubmission>();
            var added = new List<RoadSubmission>();
            string stemNode;
            RoadPoint sPoint;
            if (fromHostStart < 3d || hostLength - fromHostStart < 3d)
            {
                bool atStart = fromHostStart < 3d;
                stemNode = atStart ? host.StartEndpoint : host.EndEndpoint;
                if (stemNode == node) return null;
                sPoint = atStart ? host.Start : host.End;
                tS = atStart ? 0d : 1d;
            }
            else
            {
                stemNode = "stem:" + id;
                RoadSubmission first = Keep(RoadsFinish.Segment(host, 0d, tS, host.StartEndpoint, stemNode), host);
                RoadSubmission second = Keep(RoadsFinish.Segment(host, tS, 1d, stemNode, host.EndEndpoint), host);
                removed.Add(host);
                added.Add(first);
                added.Add(second);
                sPoint = first.End;
            }
            RoadPoint sDir = Tangent(host, tS);
            if (!fwd) sDir = new RoadPoint(-sDir.X, -sDir.Z);
            // The moved road: a stem from the new junction to where the outlines part, then its own course.
            (int mLink, double tq) = pathAt[qi];
            (RoadSubmission piece, bool pForward) = mine[mLink];
            for (int k = 0; k <= mLink; k++) removed.Add(mine[k].Piece);
            double remain = RoadsFinish.LengthOf(pForward ? RoadsFinish.Segment(piece, tq, 1d, "a", "b") : RoadsFinish.Segment(piece, 0d, tq, "a", "b"));
            bool toEnd = remain < 10d;
            if (toEnd) tq = pForward ? 1d : 0d;
            RoadPoint qPoint = RoadsFinish.PointAt(piece, tq);
            RoadPoint qDir = Tangent(piece, tq);
            if (!pForward) qDir = new RoadPoint(-qDir.X, -qDir.Z); // walking away from the node
            string qNode = toEnd ? (pForward ? piece.EndEndpoint : piece.StartEndpoint) : "stem:" + id + ":joint";
            RoadSubmission? stem = Stem(piece.SourceId == moved.SourceId ? moved : piece, sPoint, sDir, qPoint, qDir, leaves, stemNode, qNode);
            if (stem == null) return null;
            added.Add(stem);
            if (!toEnd)
                added.Add(Keep(pForward ? RoadsFinish.Segment(piece, tq, 1d, qNode, piece.EndEndpoint) : RoadsFinish.Segment(piece, 0d, tq, piece.StartEndpoint, qNode), piece));
            // The moved road stays within the overlap of its mapped course (judged with its carrier).
            var now = added.Where(a => a.SourceId == piece.SourceId).Concat(chain.Select(c => c.Piece)).ToArray();
            for (int k = 0; k <= mLink; k++)
                for (int i = 0; i <= 32; i++)
                {
                    RoadPoint m = RoadsFinish.PointAt(mine[k].Piece, i / 32d);
                    double best = double.MaxValue;
                    foreach (RoadSubmission s in now)
                        for (int j = 0; j <= 16; j++) best = Math.Min(best, Distance(m, RoadsFinish.PointAt(s, j / 16d)));
                    if (best > clear) return null;
                }
            string note = string.Format(CultureInfo.InvariantCulture, StemNote, leaves ? "first" : "last",
                sAlong.ToString("0", CultureInfo.InvariantCulture), carrier.SourceId);
            string[] covered = mine.Take(mLink + 1).Select(a => a.Piece.Feature)
                .Where(f => f != moved.Feature).Distinct(StringComparer.Ordinal).ToArray();
            return new Move(removed, added, moved.Feature, note, covered);
        }

        // A piece and the pieces continuing it away from the node (the same road, or the only road on
        // at a plain node; with <paramref name="sameRoad"/>, the same road through plain nodes only),
        // running on within 30 degrees, with the direction each is walked in.
        private static List<(RoadSubmission, bool)> Chain(RoadSubmission start, string node, Dictionary<string, List<RoadSubmission>> atNode, bool sameRoad, bool plainOnly = false)
        {
            var chain = new List<(RoadSubmission, bool)>();
            RoadSubmission c = start;
            bool forward = c.StartEndpoint == node;
            double length = 0d;
            var seen = new HashSet<string>(StringComparer.Ordinal) { node };
            while (true)
            {
                chain.Add((c, forward));
                length += RoadsFinish.LengthOf(c);
                string far = forward ? c.EndEndpoint : c.StartEndpoint;
                if (!seen.Add(far) || length >= ChainMetres || chain.Count >= ChainPieces) break;
                List<RoadSubmission> there = atNode[far];
                if (plainOnly && there.Count != 2) break;
                RoadPoint inDir = Leaving(c, !forward);
                RoadSubmission? next = null;
                foreach (RoadSubmission o in there)
                {
                    if (ReferenceEquals(o, c) || o.StartEndpoint == o.EndEndpoint) continue;
                    if (sameRoad ? there.Count != 2 || o.SourceId != c.SourceId : there.Count != 2 && o.SourceId != c.SourceId) continue;
                    RoadPoint outDir = Leaving(o, o.StartEndpoint == far);
                    if (inDir.X * outDir.X + inDir.Z * outDir.Z > -Math.Cos(AcuteDegrees * Math.PI / 180d)) continue;
                    if (next != null) { next = null; break; }
                    next = o;
                }
                if (next == null) break;
                forward = next.StartEndpoint == far;
                c = next;
            }
            return chain;
        }

        // A cubic from the junction to the point where the outlines part, leaving the carrier at the
        // angle a circular arc between the two tangents would (at least 8, at most 35 degrees).
        private static RoadSubmission? Stem(RoadSubmission moved, RoadPoint s, RoadPoint sDir, RoadPoint q, RoadPoint qDir, bool leaves, string stemNode, string qNode)
        {
            double len = Distance(s, q);
            if (len < 2d) return null;
            double chord = Math.Atan2(sDir.X * (q.Z - s.Z) - sDir.Z * (q.X - s.X), sDir.X * (q.X - s.X) + sDir.Z * (q.Z - s.Z));
            double end = Math.Atan2(sDir.X * qDir.Z - sDir.Z * qDir.X, sDir.X * qDir.X + sDir.Z * qDir.Z);
            double start = 2d * chord - end;
            double sign = Math.Sign(chord);
            if (sign == 0) return null;
            double mag = Math.Max(8d * Math.PI / 180d, Math.Min(35d * Math.PI / 180d, Math.Abs(start)));
            if (Math.Sign(start) != sign) mag = 8d * Math.PI / 180d;
            double a = sign * mag;
            var d0 = new RoadPoint(sDir.X * Math.Cos(a) - sDir.Z * Math.Sin(a), sDir.X * Math.Sin(a) + sDir.Z * Math.Cos(a));
            double h = len / 3d;
            var c1 = new RoadPoint(s.X + d0.X * h, s.Z + d0.Z * h);
            var c2 = new RoadPoint(q.X - qDir.X * h, q.Z - qDir.Z * h);
            RoadSubmission stem = leaves
                ? new RoadSubmission(moved.Feature, moved.SourceId, moved.PieceId, moved.PrefabId, stemNode, qNode, s, c1, c2, q, moved.Name, moved.PredictedRefusal)
                : new RoadSubmission(moved.Feature, moved.SourceId, moved.PieceId, moved.PrefabId, qNode, stemNode, q, c2, c1, s, moved.Name, moved.PredictedRefusal);
            return Keep(stem, moved);
        }

        private static RoadSubmission Keep(RoadSubmission part, RoadSubmission from)
        {
            part.TramTracks = from.TramTracks;
            part.UnmappedCrossing = from.UnmappedCrossing;
            return part;
        }

        private static (double Distance, double Along, int Segment) Nearest(RoadPoint p, List<RoadPoint> line, double[] along)
        {
            double best = double.MaxValue, at = 0d;
            int seg = 0;
            for (int i = 1; i < line.Count; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l = dx * dx + dz * dz;
                double t = l == 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l));
                double d = Distance(p, new RoadPoint(a.X + t * dx, a.Z + t * dz));
                if (d < best) { best = d; at = along[i - 1] + t * Math.Sqrt(l); seg = i - 1; }
            }
            return (best, at, seg);
        }

        private static RoadPoint Tangent(RoadSubmission s, double t)
        {
            double t0 = Math.Max(0, t - 1e-3), t1 = Math.Min(1, t + 1e-3);
            RoadPoint a = RoadsFinish.PointAt(s, t0), b = RoadsFinish.PointAt(s, t1);
            double n = Distance(a, b);
            return n < 1e-9 ? Leaving(s, true) : new RoadPoint((b.X - a.X) / n, (b.Z - a.Z) / n);
        }

        private static RoadPoint Leaving(RoadSubmission s, bool atStart)
        {
            (RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d) = atStart ? (s.Start, s.Control1, s.Control2, s.End) : (s.End, s.Control2, s.Control1, s.Start);
            RoadPoint o = Distance(a, b) > 1e-3 ? b : Distance(a, c) > 1e-3 ? c : d;
            double n = Distance(a, o);
            return n < 1e-9 ? new RoadPoint(1, 0) : new RoadPoint((o.X - a.X) / n, (o.Z - a.Z) / n);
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

        // Folds the model expects on the pieces meeting the nodes, judged with every piece
        // meeting those pieces' other ends too (their cuts depend on both ends).
        private static int FoldsAround(HashSet<string> nodes, Dictionary<string, List<RoadSubmission>> atNode, Func<RoadSubmission, GameShape.Net> nets,
            Func<double, double, double>? ground)
        {
            var judged = new HashSet<RoadSubmission>();
            foreach (string n in nodes) if (atNode.TryGetValue(n, out var l)) foreach (RoadSubmission x in l) judged.Add(x);
            var context = new HashSet<RoadSubmission>(judged);
            foreach (RoadSubmission x in judged) foreach (string n in Ends(x)) if (atNode.TryGetValue(n, out var l)) foreach (RoadSubmission y in l) context.Add(y);
            return GameShape.PredictLocal(context.ToList(), judged, nets, ground).Count;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
