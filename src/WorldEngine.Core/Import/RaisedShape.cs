using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The pre-check of raised pieces (bridges and the ramps up to them) against the game's
    /// invalid-shape rule, and its fix: a raised piece leaving a junction alongside another road is
    /// turned away from it, so their road surfaces part before the piece ends.
    /// </summary>
    /// <remarks>
    /// <para>The game's rule (Game.Net.ValidationHelpers, CS2 1.6.4f1; see the overhaul notes,
    /// roads.md): a net edge is refused as an invalid shape when the left or right outline of its
    /// edge geometry, or of the node geometry at either end, runs backwards across eight samples
    /// (CheckSegmentShape tests the horizontal cross product only, so heights, grades and elevations
    /// never enter it), or when a node carrying a FixedNodeSize object is not met straight (no road
    /// type here has one). The node geometry spans the stretch where the surfaces of the roads
    /// meeting there overlap: two roads leaving a junction at an angle under 90 degrees overlap
    /// until their centrelines are half their widths apart, about (w1 + w2) / 2 / sin(angle) along
    /// each. A piece shorter than that is covered by the junction's geometry and its outline folds
    /// back. A bend tighter than half the road's width folds the edge outline itself.</para>
    /// <para>Measured on the in-game Davis Streets run of build f7dd4c60 (the plan replayed from the
    /// game's own download): 44 of 292 raised pieces broke the overlap rule, 24 of them refused
    /// (55%), against 43 of the other 248 (17%); every one of the 24 is a carriageway leaving the
    /// end of a merged divided road within 2 degrees of the other carriageway, or a short arm of a
    /// raised junction of ramps. Ground pieces breaking it: 152 of 408 refused, against 5% overall.</para>
    /// </remarks>
    public static class RaisedShape
    {
        /// <summary>How much of the shorter arm the overlap may span after a turn.</summary>
        private const double Margin = 0.75d;

        /// <summary>The largest turn when fitting a pair of arms, in degrees.</summary>
        public const double MaximumTurnDegrees = 25d;

        private const int MaximumRampTurnDegrees = 35;

        /// <summary>Start of the report note on a raised piece turned away from a road beside it.</summary>
        public const string TurnedReason = "a raised piece's end was turned";
        /// <summary>The report says this of a raised piece the game may still refuse as an invalid shape.</summary>
        public const string RefusedReason = "the game may refuse a raised piece as an invalid shape";

        /// <summary>A raised piece that breaks the game's invalid-shape rule.</summary>
        public sealed class Fold
        {
            internal Fold(RoadSubmission piece, RoadSubmission? other, string node, double angleDegrees, double overlapMetres, double lengthMetres, bool turnable)
            {
                Piece = piece; Other = other; Node = node; AngleDegrees = angleDegrees; OverlapMetres = overlapMetres; LengthMetres = lengthMetres; Turnable = turnable;
            }

            public RoadSubmission Piece { get; }
            /// <summary>The road leaving the junction beside it, or null for a bend tighter than half the width.</summary>
            public RoadSubmission? Other { get; }
            public string Node { get; }
            public double AngleDegrees { get; }
            /// <summary>How far along the piece the two road surfaces overlap (for a bend: the bend radius).</summary>
            public double OverlapMetres { get; }
            public double LengthMetres { get; }
            /// <summary>Whether turning its end by up to <see cref="MaximumTurnDegrees"/> could part the surfaces in time.</summary>
            public bool Turnable { get; }

            public override string ToString() => Piece.PieceId + (Other == null
                ? " bends with a radius of " + Metres(OverlapMetres)
                : " meets " + Other.PieceId + " at " + AngleDegrees.ToString("0.0", CultureInfo.InvariantCulture) + " deg, overlapping " + Metres(OverlapMetres) + " of its " + Metres(LengthMetres));
        }

        /// <summary>
        /// Every raised piece of the plan that breaks the game's invalid-shape rule: one whose road
        /// surface overlaps another road leaving the same junction for longer than the piece is, or
        /// that bends tighter than half its width.
        /// </summary>
        public static IReadOnlyList<Fold> Folds(RoadsPlan plan, RoadCatalogue catalogue)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (catalogue == null) throw new ArgumentNullException(nameof(catalogue));
            var widths = Widths(catalogue);
            var result = new List<Fold>();
            var byNode = Arms(plan.Submissions, widths);
            var seen = new HashSet<RoadSubmission>();
            foreach (var pair in byNode)
                foreach (Arm a in pair.Value.Where(x => x.Piece.Level > 0))
                    foreach (Arm b in pair.Value)
                    {
                        if (ReferenceEquals(a, b) || ReferenceEquals(a.Piece, b.Piece)) continue;
                        double angle = Angle(a, b);
                        double overlap = Overlap(a, b, angle);
                        if (overlap <= a.Length || !seen.Add(a.Piece)) continue;
                        result.Add(new Fold(a.Piece, b.Piece, pair.Key, angle * 180 / Math.PI, overlap, a.Length, NeededTurn(a, b, angle) <= MaximumTurnDegrees * Math.PI / 180 * Turners(a, b)));
                    }
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level > 0 && !seen.Contains(s)))
            {
                double radius = RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End);
                double half = Width(widths, s) / 2;
                if (radius < half) result.Add(new Fold(s, null, s.StartEndpoint, 0, radius, RoadsFinish.LengthOf(s), false));
            }
            return result;
        }

        /// <summary>
        /// Turns the junction end of each raised piece whose surface overlaps a road leaving the same
        /// junction beside it for longer than the piece, away from that road (each raised piece of a
        /// pair takes half the turn, at most <see cref="MaximumTurnDegrees"/> each), so the overlap
        /// ends within three quarters of the shorter of the two. A turn is kept only when the piece
        /// then bends no tighter than half its width and the junction has no more overlaps than
        /// before. Turned pieces are reported approximated. Pieces are neither added nor removed.
        /// </summary>
        internal static RoadsPlan Fix(RoadsPlan plan, RoadCatalogue catalogue, List<ReportEntry> report, ISet<string>? secondaryLinks = null,
            Func<double, double, double>? ground = null)
        {
            if (!plan.Submissions.Any(s => s.Level > 0)) return plan;
            var widths = Widths(catalogue);
            var pieces = plan.Submissions.ToList();
            // The pieces at each junction with a raised piece, by their place in the plan (ends never move).
            var atNode = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
                foreach (string id in new[] { pieces[i].StartEndpoint, pieces[i].EndEndpoint }.Distinct(StringComparer.Ordinal))
                {
                    if (!atNode.TryGetValue(id, out List<int>? list)) atNode.Add(id, list = new List<int>());
                    list.Add(i);
                }
            var grid = new Grid(pieces);
            string[] nodes = atNode.Where(p => p.Value.Any(i => pieces[i].Level > 0)).Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var roadTypes = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
            for (int round = 0; round < 3; round++)
            {
                bool changed = false;
                foreach (string node in nodes)
                {
                    List<Arm> arms = ArmsAt(node, atNode[node], pieces, widths);
                    int before = Overlaps(arms);
                    if (before == 0) continue;
                    if (round == 0 && SpreadFan(arms, node, atNode, pieces, widths, roadTypes, nets, grid, notes, secondaryLinks, ground))
                    {
                        changed = true;
                        continue;
                    }
                    foreach ((int ia, bool sa, int ib, bool sb) in Pairs(arms).Select(p => (p.Item1.Index, p.Item1.AtStart, p.Item2.Index, p.Item2.AtStart)).ToArray())
                    {
                        // Fresh arms: an earlier turn at this node changed the pieces.
                        arms = ArmsAt(node, atNode[node], pieces, widths);
                        Arm x = arms.First(r => r.Index == ia && r.AtStart == sa), y = arms.First(r => r.Index == ib && r.AtStart == sb);
                        double angle = Angle(x, y);
                        double overlap = Overlap(x, y, angle);
                        if ((overlap <= x.Length || x.Piece.Level <= 0) && (overlap <= y.Length || y.Piece.Level <= 0)) continue;
                        int turners = Turners(x, y);
                        double needed = NeededTurn(x, y, angle);
                        double limit = MaximumTurnDegrees * Math.PI / 180;
                        if (turners == 0 || needed > limit * turners) continue;
                        // Away from each other: x turns opposite to the side y lies on, y the other way.
                        double side = Math.Sign(x.Dx * y.Dz - x.Dz * y.Dx);
                        if (side == 0) side = 1;
                        // Both share the turn; else one turns alone (the other may be hemmed in by a third road).
                        var options = new List<(double X, double Y)>();
                        if (turners == 2) options.Add((needed / 2, needed / 2));
                        if (x.Piece.Level > 0 && needed <= limit) options.Add((needed, 0));
                        if (y.Piece.Level > 0 && needed <= limit) options.Add((0, needed));
                        int after = before;
                        List<(int Index, RoadSubmission Piece, RoadSubmission Other, double Turn)>? kept = null;
                        foreach ((double tx, double ty) in options)
                        {
                            var turned = new List<(int Index, RoadSubmission Piece, RoadSubmission Other, double Turn)>();
                            if (tx > 0) turned.Add((x.Index, Turn(x, -side * tx), y.Piece, tx));
                            if (ty > 0) turned.Add((y.Index, Turn(y, side * ty), x.Piece, ty));
                            if (turned.Any(t => RoadCurveFit.MinimumRadius(t.Piece.Start, t.Piece.Control1, t.Piece.Control2, t.Piece.End) < Width(widths, t.Piece) / 2)) continue;
                            var saved = turned.Select(t => (t.Index, Piece: pieces[t.Index])).ToArray();
                            var crossedBefore = new HashSet<(int, int)>(turned.SelectMany(t => grid.Crossings(t.Index, pieces[t.Index], pieces).Select(j => (t.Index, j))));
                            foreach (var t in turned) pieces[t.Index] = t.Piece;
                            // A turn never makes a piece cross a road (or the other turned piece) it did not cross before.
                            bool crossesNew = turned.Any(t => grid.Crossings(t.Index, t.Piece, pieces).Any(j => !crossedBefore.Contains((t.Index, j))));
                            after = Overlaps(ArmsAt(node, atNode[node], pieces, widths));
                            if (after < before && !crossesNew) { kept = turned; break; }
                            foreach (var s in saved) pieces[s.Index] = s.Piece;
                        }
                        if (kept == null) continue;
                        var turnedPieces = kept;
                        // Turned pieces reach cells they did not before; later checks must find them there.
                        foreach (var t in turnedPieces) grid.Add(t.Index, t.Piece);
                        before = after;
                        changed = true;
                        foreach (var t in turnedPieces)
                        {
                            if (!notes.TryGetValue(t.Piece.Feature, out List<string>? list)) notes.Add(t.Piece.Feature, list = new List<string>());
                            string note = TurnedReason + " " + (t.Turn * 180 / Math.PI).ToString("0", CultureInfo.InvariantCulture) + " degrees away from " + t.Other.Feature
                                + ", which leaves the same junction beside it, so their road surfaces part before the piece ends (the game refuses overlapping road surfaces there as an invalid shape)";
                            if (!list.Contains(note)) list.Add(note);
                        }
                    }
                }
                if (!changed) break;
            }
            var fixedPlan = notes.Count == 0 ? plan : new RoadsPlan(pieces, plan.JunctionsMerged, plan.DividedRoadsMerged, plan.DividedRoadsLeft, plan.BridgesPlanned, plan.BridgesSkipped, plan.TunnelsPlanned, plan.TunnelsSkipped)
            { WaterCrossings = plan.WaterCrossings };
            // What no turn could part is said in the report: the game may refuse those pieces.
            foreach (Fold fold in Folds(fixedPlan, catalogue))
            {
                if (!notes.TryGetValue(fold.Piece.Feature, out List<string>? list)) notes.Add(fold.Piece.Feature, list = new List<string>());
                string note = fold.Other == null
                    ? RefusedReason + ": a raised piece bends tighter than half its width"
                    : RefusedReason + ": a raised piece leaves its junction beside " + fold.Other.Feature + " with their road surfaces overlapping along all of it, and no turn within "
                        + MaximumTurnDegrees.ToString(CultureInfo.InvariantCulture) + " degrees parts them without crossing another road";
                if (!list.Contains(note)) list.Add(note);
            }
            if (notes.Count == 0) return plan;
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out List<string>? list)) continue;
                bool shaped = list.Any(n => !n.StartsWith(RefusedReason, StringComparison.Ordinal));
                report[i] = new ReportEntry(e.Outcome == Outcome.Built && shaped ? Outcome.Approximated : e.Outcome, e.Feature, (e.Reason.Length > 0 ? e.Reason + "; " : string.Empty) + string.Join("; ", list), e.Count);
            }
            return fixedPlan;
        }

        // A two-way bridge may reach a junction with three one-way arms on its other side.
        // Fitting all three together keeps the middle arm from blocking both turns.
        private static bool SpreadFan(List<Arm> arms, string node, Dictionary<string, List<int>> atNode,
            List<RoadSubmission> pieces, Dictionary<string, double> widths, Dictionary<string, RoadType> types,
            Func<RoadSubmission, GameShape.Net> nets, Grid grid, Dictionary<string, List<string>> notes, ISet<string>? secondaryLinks,
            Func<double, double, double>? ground)
        {
            if (arms.Count != 4 || node.StartsWith("raised:", StringComparison.Ordinal) || node.StartsWith("divided:", StringComparison.Ordinal)
                || arms.Any(a => a.Piece.Level != arms[0].Piece.Level || a.Piece.Level <= 0 || !types.ContainsKey(a.Piece.PrefabId))) return false;
            Arm[] through = arms.Where(a => !types[a.Piece.PrefabId].OneWay).ToArray();
            if (through.Length != 1) return false;
            Arm[] fan = arms.Where(a => a != through[0]).OrderBy(Bearing).ToArray();
            if (fan.All(a => a.AtStart) || fan.All(a => !a.AtStart) || fan.Any(a => Math.Abs(Bearing(a)) > Math.PI / 3)) return false;
            double Bearing(Arm a) => Math.Atan2(-through[0].Dx * a.Dz + through[0].Dz * a.Dx, -through[0].Dx * a.Dx - through[0].Dz * a.Dz);

            bool IsSecondaryLink(RoadSubmission s) => secondaryLinks?.Contains(s.SourceId) == true;
            bool streetFan = IsSecondaryLink(fan[0].Piece) && IsSecondaryLink(fan[2].Piece);
            var fit = fan.Select(a =>
            {
                RoadType now = types[a.Piece.PrefabId];
                if (now.IsRoadBuilder || IsSecondaryLink(a.Piece)) return now;
                RoadType best = types.Values.Where(t => !t.IsRoadBuilder && t.OneWay && t.Highway == now.Highway && t.ForwardLanes == now.ForwardLanes
                    && t.BusLanes == now.BusLanes && t.TramLanes == now.TramLanes && t.BikeLanes == now.BikeLanes
                    && t.BuildsOnGround && !t.UpgradeOnly && a.Length >= RoadsCleanup.ConnectedMinimumMeters(t))
                    .OrderBy(t => t.WidthMeters).FirstOrDefault() ?? now;
                return best.WidthMeters < now.WidthMeters ? best : now;
            }).ToArray();
            var context = arms.SelectMany(a => atNode[a.Piece.StartEndpoint].Concat(atNode[a.Piece.EndEndpoint])).Distinct().ToArray();
            var foldsBefore = GameShape.Predict(context.Select(i => pieces[i]).ToArray(), nets, null, ground);
            if (!foldsBefore.Any(f => f.Node == node)) return false;
            var beforeCrossings = fan.Select(a => new HashSet<int>(grid.Crossings(a.Index, a.Piece, pieces))).ToArray();
            double radians = Math.PI / 180;
            foreach (var option in Fits())
            {
                int[] turns = { option.Turn - option.Spread, option.Turn, option.Turn + option.Spread };
                RoadSubmission[] candidate = fan.Select((a, i) =>
                    Turn(a, turns[i] * radians, fit[i].PrefabId, i == 1 ? 1d : option.Near, i == 1 ? 1d : option.Far)).ToArray();
                if (candidate.Where((s, i) => RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End) < fit[i].WidthMeters / 2
                    || RoadsFinish.LengthOf(s) < RoadsCleanup.ConnectedMinimumMeters(fit[i])).Any()) continue;
                for (int i = 0; i < fan.Length; i++) pieces[fan[i].Index] = candidate[i];
                if (Overlaps(ArmsAt(node, atNode[node], pieces, widths)) == 0
                    && !fan.Where((a, i) => grid.Crossings(a.Index, candidate[i], pieces).Any(j => !beforeCrossings[i].Contains(j))).Any())
                {
                    var folds = GameShape.Predict(context.Select(i => pieces[i]).ToArray(), nets, null, ground);
                    bool valid = folds.All(f => foldsBefore.Any(b => b.Piece.PieceId == f.Piece.PieceId && b.Part == f.Part)
                        && (!candidate.Contains(f.Piece) || (option.Near != 1d && !IsSecondaryLink(f.Piece))));
                    if (valid)
                    {
                        for (int i = 0; i < fan.Length; i++)
                        {
                            grid.Add(fan[i].Index, candidate[i]);
                            if (turns[i] == 0 && candidate[i].PrefabId == fan[i].Piece.PrefabId) continue;
                            if (!notes.TryGetValue(candidate[i].Feature, out var list)) notes.Add(candidate[i].Feature, list = new List<string>());
                            string change = turns[i] == 0 ? "narrowed" : candidate[i].PrefabId == fan[i].Piece.PrefabId ? "turned" : "turned and narrowed";
                            list.Add("a raised piece's end was " + change + " with the other arms of its bridge junction so their surfaces part before the pieces end");
                        }
                        if (option.Near != 1d)
                            foreach (var fold in folds.Where(f => f.Node == node))
                            {
                                if (!notes.TryGetValue(fold.Piece.Feature, out var list)) notes.Add(fold.Piece.Feature, list = new List<string>());
                                list.Add(RefusedReason + ": its outline may still fold at the bridge junction");
                            }
                        return true;
                    }
                }
                for (int i = 0; i < fan.Length; i++) pieces[fan[i].Index] = fan[i].Piece;
            }
            return false;

            IEnumerable<(int Turn, int Spread, double Near, double Far)> Fits()
            {
                for (int middle = 0; middle <= 20; middle += 5)
                    foreach (int turn in middle == 0 ? new[] { 0 } : new[] { middle, -middle })
                        for (int spread = 5; Math.Abs(turn) + spread <= MaximumTurnDegrees; spread += 5)
                            yield return (turn, spread, 1d, 1d);

                if (!streetFan) yield break;
                // Longer handles give short street ramps room to turn away while keeping the same end tangents
                // at their far junctions. The ordinary turn is tried first.
                for (int spread = 25; spread <= MaximumRampTurnDegrees; spread += 5)
                {
                    yield return (0, spread, 1.5d, 1d);
                    yield return (0, spread, 2d, 1.25d);
                    yield return (0, spread, 2d, 1.5d);
                }
            }
        }

        // The plan's pieces as polylines in 32 m cells, to find what a turned piece would cross.
        internal sealed class Grid
        {
            private const double Cell = 32d;
            private const int Steps = 24;
            private readonly Dictionary<(int, int), List<int>> _cells = new Dictionary<(int, int), List<int>>();

            public Grid() { }

            public Grid(List<RoadSubmission> pieces)
            {
                for (int i = 0; i < pieces.Count; i++) Add(i, pieces[i]);
            }

            public void Add(int i, RoadSubmission piece)
            {
                Add(i, Bounds(piece, 10d));
            }

            public void Add(int i, (double MinX, double MinZ, double MaxX, double MaxZ) bounds)
            {
                for (int x = Key(bounds.MinX); x <= Key(bounds.MaxX); x++)
                    for (int z = Key(bounds.MinZ); z <= Key(bounds.MaxZ); z++)
                    {
                        if (!_cells.TryGetValue((x, z), out List<int>? list)) _cells.Add((x, z), list = new List<int>());
                        if (!list.Contains(i)) list.Add(i);
                    }
            }

            public IEnumerable<int> Nearby(RoadSubmission piece, double reach) => Nearby(Bounds(piece, reach));

            public IEnumerable<int> Nearby((double MinX, double MinZ, double MaxX, double MaxZ) bounds)
            {
                var near = new HashSet<int>();
                for (int x = Key(bounds.MinX); x <= Key(bounds.MaxX); x++)
                    for (int z = Key(bounds.MinZ); z <= Key(bounds.MaxZ); z++)
                        if (_cells.TryGetValue((x, z), out var list)) near.UnionWith(list);
                return near.OrderBy(i => i);
            }

            private static (double MinX, double MinZ, double MaxX, double MaxZ) Bounds(RoadSubmission piece, double reach)
            {
                RoadPoint[] line = Line(piece);
                return (line.Min(p => p.X) - reach, line.Min(p => p.Z) - reach, line.Max(p => p.X) + reach, line.Max(p => p.Z) + reach);
            }

            // The other pieces the piece (standing at plan place index) crosses away from the ends they share
            // (sampled as the plan checks sample them; passing close beside is not crossing).
            public List<int> Crossings(int index, RoadSubmission piece, List<RoadSubmission> pieces)
            {
                RoadPoint[] line = Line(piece);
                var near = new HashSet<int>();
                foreach (RoadPoint p in line)
                    if (_cells.TryGetValue((Key(p.X), Key(p.Z)), out List<int>? list)) near.UnionWith(list);
                var n = new List<int>();
                foreach (int j in near)
                {
                    if (j == index) continue;
                    RoadSubmission q = pieces[j];
                    var shared = new List<RoadPoint>();
                    if (q.StartEndpoint == piece.StartEndpoint || q.EndEndpoint == piece.StartEndpoint) shared.Add(piece.Start);
                    if (q.StartEndpoint == piece.EndEndpoint || q.EndEndpoint == piece.EndEndpoint) shared.Add(piece.End);
                    RoadPoint[] other = Line(q);
                    bool crosses = false;
                    for (int a = 0; a + 1 < line.Length && !crosses; a++)
                        for (int b = 0; b + 1 < other.Length && !crosses; b++)
                            if (Intersect(line[a], line[a + 1], other[b], other[b + 1], out RoadPoint at) && shared.All(s => Distance(s, at) > 1d)) crosses = true;
                    if (crosses) n.Add(j);
                }
                return n;
            }

            private static int Key(double v) => (int)Math.Floor(v / Cell);

            private static RoadPoint[] Line(RoadSubmission s)
            {
                var line = new RoadPoint[Steps + 1];
                for (int k = 0; k <= Steps; k++) line[k] = RoadsFinish.PointAt(s, k / (double)Steps);
                return line;
            }

            private static bool Intersect(RoadPoint p1, RoadPoint p2, RoadPoint q1, RoadPoint q2, out RoadPoint at)
            {
                at = default;
                double rx = p2.X - p1.X, rz = p2.Z - p1.Z, sx = q2.X - q1.X, sz = q2.Z - q1.Z;
                double d = rx * sz - rz * sx;
                if (Math.Abs(d) < 1e-12) return false;
                double qx = q1.X - p1.X, qz = q1.Z - p1.Z;
                double u = (qx * sz - qz * sx) / d, v = (qx * rz - qz * rx) / d;
                if (u < 0 || u > 1 || v < 0 || v > 1) return false;
                at = new RoadPoint(p1.X + rx * u, p1.Z + rz * u);
                return true;
            }
        }

        private sealed class Arm
        {
            public Arm(int index, RoadSubmission piece, bool atStart, double halfWidth)
            {
                Index = index; Piece = piece; AtStart = atStart; HalfWidth = halfWidth;
                (Dx, Dz) = Direction(piece, atStart);
                Length = RoadsFinish.LengthOf(piece);
            }
            /// <summary>The piece's place in the plan, or -1.</summary>
            public int Index { get; }
            public RoadSubmission Piece { get; }
            public bool AtStart { get; }
            public double HalfWidth { get; }
            public double Dx { get; }
            public double Dz { get; }
            public double Length { get; }
        }

        // The arms at each junction with a raised piece.
        private static Dictionary<string, List<Arm>> Arms(IReadOnlyList<RoadSubmission> pieces, Dictionary<string, double> widths)
        {
            var result = new Dictionary<string, List<Arm>>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                if (s.StartEndpoint == s.EndEndpoint) continue;
                Add(s.StartEndpoint, new Arm(i, s, true, Width(widths, s) / 2));
                Add(s.EndEndpoint, new Arm(i, s, false, Width(widths, s) / 2));
            }
            foreach (string id in result.Where(p => p.Value.All(a => a.Piece.Level <= 0)).Select(p => p.Key).ToArray()) result.Remove(id);
            return result;

            void Add(string id, Arm arm)
            {
                if (!result.TryGetValue(id, out List<Arm>? list)) result.Add(id, list = new List<Arm>());
                list.Add(arm);
            }
        }

        private static List<Arm> ArmsAt(string node, List<int> indices, List<RoadSubmission> pieces, Dictionary<string, double> widths)
        {
            var result = new List<Arm>();
            foreach (int i in indices)
            {
                RoadSubmission s = pieces[i];
                if (s.StartEndpoint == s.EndEndpoint) continue;
                if (s.StartEndpoint == node) result.Add(new Arm(i, s, true, Width(widths, s) / 2));
                if (s.EndEndpoint == node) result.Add(new Arm(i, s, false, Width(widths, s) / 2));
            }
            return result;
        }
        private static IEnumerable<(Arm, Arm)> Pairs(List<Arm> arms)
        {
            for (int i = 0; i < arms.Count; i++)
                for (int j = i + 1; j < arms.Count; j++)
                    if (!ReferenceEquals(arms[i].Piece, arms[j].Piece) && (arms[i].Piece.Level > 0 || arms[j].Piece.Level > 0))
                        yield return (arms[i], arms[j]);
        }

        // Raised arms at a node whose surface overlaps another arm for longer than the arm.
        private static int Overlaps(List<Arm> arms)
        {
            int n = 0;
            foreach (Arm a in arms.Where(x => x.Piece.Level > 0))
                if (arms.Any(b => !ReferenceEquals(a.Piece, b.Piece) && Overlap(a, b, Angle(a, b)) > a.Length)) n++;
            return n;
        }

        private static int Turners(Arm a, Arm b) => (a.Piece.Level > 0 ? 1 : 0) + (b.Piece.Level > 0 ? 1 : 0);

        private static double Angle(Arm a, Arm b) => Math.Acos(Math.Max(-1d, Math.Min(1d, a.Dx * b.Dx + a.Dz * b.Dz)));

        private static double Overlap(Arm a, Arm b, double angle) =>
            angle >= Math.PI / 2 ? 0d : (a.HalfWidth + b.HalfWidth) / Math.Max(Math.Sin(angle), 1e-9);

        // The extra angle (radians) at which the overlap ends within the margin of the shorter arm.
        private static double NeededTurn(Arm a, Arm b, double angle)
        {
            double shorter = Math.Min(a.Piece.Level > 0 ? a.Length : double.PositiveInfinity, b.Piece.Level > 0 ? b.Length : double.PositiveInfinity);
            shorter = Math.Min(shorter, Math.Min(a.Length, b.Length) / Margin);
            double sine = (a.HalfWidth + b.HalfWidth) / (Margin * shorter);
            if (sine >= 1) return double.PositiveInfinity;
            return Math.Max(0d, Math.Asin(sine) - angle);
        }

        // The piece with its end at the arm's node turned by the angle (radians, counter-clockwise):
        // the handle at that end rotates about the end. The fan fit can also lengthen the handles.
        private static RoadSubmission Turn(Arm arm, double angle, string? prefab = null, double near = 1d, double far = 1d)
        {
            RoadSubmission s = arm.Piece;
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            RoadPoint Rotate(RoadPoint p, RoadPoint about)
            {
                double x = p.X - about.X, z = p.Z - about.Z;
                return new RoadPoint(about.X + (x * cos - z * sin) * near, about.Z + (x * sin + z * cos) * near);
            }
            RoadPoint Reach(RoadPoint p, RoadPoint about) => new RoadPoint(about.X + (p.X - about.X) * far, about.Z + (p.Z - about.Z) * far);
            RoadPoint c1 = s.Control1, c2 = s.Control2;
            if (arm.AtStart)
            {
                if (Distance(c1, s.Start) > 1e-6)
                {
                    c1 = Rotate(c1, s.Start);
                    if (far != 1d) c2 = Reach(c2, s.End);
                }
                else c2 = Rotate(c2, s.Start);
            }
            else
            {
                if (Distance(c2, s.End) > 1e-6)
                {
                    c2 = Rotate(c2, s.End);
                    if (far != 1d) c1 = Reach(c1, s.Start);
                }
                else c1 = Rotate(c1, s.End);
            }
            var turned = new RoadSubmission(s.Feature, s.SourceId, s.PieceId, prefab ?? s.PrefabId, s.StartEndpoint, s.EndEndpoint, s.Start, c1, c2, s.End, s.Name, s.PredictedRefusal)
            {
                Level = s.Level,
                TramTracks = s.TramTracks,
                UnmappedCrossing = s.UnmappedCrossing,
                StartElevationMetres = s.StartElevationMetres,
                EndElevationMetres = s.EndElevationMetres,
                StartHeightMetres = s.StartHeightMetres,
                EndHeightMetres = s.EndHeightMetres,
                Crossings = s.Crossings
            };
            return turned;
        }

        private static (double, double) Direction(RoadSubmission s, bool atStart)
        {
            RoadPoint o = atStart ? s.Start : s.End;
            foreach (RoadPoint p in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                double d = Distance(o, p);
                if (d > 1e-6) return ((p.X - o.X) / d, (p.Z - o.Z) / d);
            }
            return (1d, 0d);
        }

        private static Dictionary<string, double> Widths(RoadCatalogue catalogue) =>
            catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().WidthMeters, StringComparer.Ordinal);

        private static double Width(Dictionary<string, double> widths, RoadSubmission s) => widths.TryGetValue(s.PrefabId, out double w) ? w : 16d;

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static string Metres(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + " m";
    }
}
