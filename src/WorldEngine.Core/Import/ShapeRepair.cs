using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket #93: ground roads the game would refuse as an invalid shape at a junction get the end
    /// at that junction turned a little away from the arm it meets at a sharp angle. Two roads
    /// leaving a junction close together overlap for a long way (16 m roads at 30 degrees for about
    /// 30 m); the game cuts both back until their outlines part, and where the next junction comes
    /// sooner than that the junction's outline folds back on itself (<see cref="GameShape"/>).
    /// Turning the end widens the angle, so the cut-back fits.
    /// </summary>
    /// <remarks>
    /// Only the control point next to the junction moves: the junction and both ends stay where they
    /// are, so the network's topology does not change. A turn is kept only when the model expects
    /// fewer folds at the piece's junctions afterwards and the road stays within half its width of
    /// its planned course; the piece is then reported as approximated.
    /// </remarks>
    public static class ShapeRepair
    {
        /// <summary>The turns tried, smallest first (degrees).</summary>
        private static readonly double[] TurnsDegrees = { 5d, 10d, 15d, 20d, 25d, 30d, 35d, 40d };

        /// <summary>Two passes over the folds: a turn can make room for a neighbour's.</summary>
        private const int Passes = 2;
        private static readonly double[] OriginalHandle = { 1d };
        private static readonly double[] EmbankmentHandles = { 1d, 0.85d };

        public const string TurnedNote = "its end at a sharp junction is turned {0}° away from the road it meets there, so that the game can shape the junction";

        /// <param name="pieces">Every road piece the game will hold at once.</param>
        /// <param name="nets">The model's view of each piece's prefab.</param>
        /// <param name="movable">Pieces whose ends may be turned (ground roads; bridges, tunnels and ramps keep their mapped course).</param>
        /// <param name="notes">Per source feature, what was turned (for the report).</param>
        public static IReadOnlyList<RoadSubmission> Run(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, GameShape.Net> nets,
            Func<RoadSubmission, bool> movable, Dictionary<string, string> notes,
            Func<double, double, double>? ground = null, Func<string, bool>? junction = null)
        {
            var work = pieces.ToList();
            var index = new Dictionary<RoadSubmission, int>();
            var atNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            for (int i = 0; i < work.Count; i++)
            {
                index[work[i]] = i;
                foreach (string n in Ends(work[i])) Add(atNode, n, work[i]);
            }
            var turned = new Dictionary<string, double>(StringComparer.Ordinal);
            // At an embankment, try shortening a handle if turning it on its own leaves a fold.
            double[] scales = ground == null ? OriginalHandle : EmbankmentHandles;
            for (int pass = 0; pass < Passes; pass++)
            {
                bool changed = false;
                foreach (GameShape.Fold fold in GameShape.Predict(work, nets, null, ground))
                {
                    if (fold.Node == null || junction?.Invoke(fold.Node) == false || !index.ContainsKey(fold.Piece)) continue;
                    RoadSubmission p = fold.Piece;
                    string node = fold.Node;
                    RoadSubmission? q = Nearest(p, node, atNode[node]);
                    if (q == null) continue;
                    if (!index.ContainsKey(q)) continue;
                    int before = FoldsAround(p, q, atNode, nets, ground);
                    if (before == 0) continue;
                    bool moveP = movable(p) && p.StartEndpoint != p.EndEndpoint, moveQ = movable(q) && q.StartEndpoint != q.EndEndpoint;
                    // One arm turned, then the other, then both (each by the angle), smallest angle first.
                    List<(RoadSubmission Old, RoadSubmission New)>? best = null;
                    double bestDegrees = 0d;
                    bool[] tryP = { true, false, true }, tryQ = { false, true, true };
                    foreach (double deg in TurnsDegrees)
                    {
                        foreach (double scale in scales)
                        {
                            for (int k = 0; k < 3 && best == null; k++)
                            {
                                if ((tryP[k] && !moveP) || (tryQ[k] && !moveQ)) continue;
                                var change = new List<(RoadSubmission Old, RoadSubmission New)>();
                                RoadSubmission? tp = tryP[k] ? Turned(p, node, q, deg, nets(p).Width / 2d, scale) : null;
                                RoadSubmission? tq = tryQ[k] ? Turned(q, node, p, deg, nets(q).Width / 2d, scale) : null;
                                if ((tryP[k] && tp == null) || (tryQ[k] && tq == null)) continue;
                                if (tp != null) change.Add((p, tp));
                                if (tq != null) change.Add((q, tq));
                                foreach (var c in change) Replace(atNode, c.Old, c.New);
                                int after = FoldsAround(tp ?? p, tq ?? q, atNode, nets, ground);
                                foreach (var c in change) Replace(atNode, c.New, c.Old);
                                if (after < before) { best = change; bestDegrees = deg; }
                            }
                            if (best != null) break;
                        }
                        if (best != null) break;
                    }
                    if (best == null) continue;
                    foreach ((RoadSubmission old, RoadSubmission fresh) in best)
                    {
                        Replace(atNode, old, fresh);
                        int at = index[old];
                        index.Remove(old);
                        index[fresh] = at;
                        work[at] = fresh;
                        turned[fresh.Feature] = Math.Max(turned.TryGetValue(fresh.Feature, out double d) ? d : 0d, bestDegrees);
                    }
                    changed = true;
                }
                if (!changed) break;
            }
            foreach (KeyValuePair<string, double> t in turned)
                notes[t.Key] = string.Format(CultureInfo.InvariantCulture, TurnedNote, t.Value.ToString("0", CultureInfo.InvariantCulture));
            return work;
        }

        private static IEnumerable<string> Ends(RoadSubmission s) => s.StartEndpoint == s.EndEndpoint ? new[] { s.StartEndpoint } : new[] { s.StartEndpoint, s.EndEndpoint };

        private static void Add(Dictionary<string, List<RoadSubmission>> map, string node, RoadSubmission s)
        {
            if (!map.TryGetValue(node, out var list)) map.Add(node, list = new List<RoadSubmission>());
            list.Add(s);
        }

        private static void Replace(Dictionary<string, List<RoadSubmission>> map, RoadSubmission old, RoadSubmission fresh)
        {
            foreach (string n in Ends(old))
            {
                List<RoadSubmission> list = map[n];
                list[list.IndexOf(old)] = fresh;
            }
        }

        // Folds the model expects on the pieces meeting either end of the piece, judged with every
        // piece meeting those pieces' other ends too (their cuts depend on both ends).
        private static int FoldsAround(RoadSubmission p, RoadSubmission q, Dictionary<string, List<RoadSubmission>> atNode, Func<RoadSubmission, GameShape.Net> nets, Func<double, double, double>? ground)
        {
            var judged = new HashSet<RoadSubmission>();
            foreach (string n in Ends(p).Concat(Ends(q))) foreach (RoadSubmission x in atNode[n]) judged.Add(x);
            var context = new HashSet<RoadSubmission>(judged);
            foreach (RoadSubmission x in judged) foreach (string n in Ends(x)) foreach (RoadSubmission y in atNode[n]) context.Add(y);
            return GameShape.Predict(context.ToList(), nets, null, ground).Count(f => judged.Contains(f.Piece));
        }

        // The arm at the node leaving closest in direction to the piece.
        private static RoadSubmission? Nearest(RoadSubmission p, string node, List<RoadSubmission> arms)
        {
            RoadPoint dp = Leaving(p, node == p.StartEndpoint);
            RoadSubmission? best = null;
            double bestDot = double.NegativeInfinity;
            foreach (RoadSubmission a in arms)
            {
                if (ReferenceEquals(a, p)) continue;
                foreach (bool atStart in new[] { true, false })
                {
                    if ((atStart ? a.StartEndpoint : a.EndEndpoint) != node) continue;
                    RoadPoint da = Leaving(a, atStart);
                    double dot = dp.X * da.X + dp.Z * da.Z;
                    if (dot > bestDot) { bestDot = dot; best = a; }
                }
            }
            return best;
        }

        // The unit direction a piece leaves its start (or end) in.
        private static RoadPoint Leaving(RoadSubmission s, bool atStart)
        {
            (RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d) = atStart ? (s.Start, s.Control1, s.Control2, s.End) : (s.End, s.Control2, s.Control1, s.Start);
            RoadPoint o = Distance(a, b) > 1e-3 ? b : Distance(a, c) > 1e-3 ? c : d;
            double n = Distance(a, o);
            return n < 1e-9 ? new RoadPoint(1, 0) : new RoadPoint((o.X - a.X) / n, (o.Z - a.Z) / n);
        }

        // The piece with its end at the node turned by the angle away from the other arm (the control
        // point next to the node rotated about it), or null when it would stray further than allowed.
        private static RoadSubmission? Turned(RoadSubmission s, string node, RoadSubmission other, double degrees, double allowed, double scale)
        {
            bool atStart = node == s.StartEndpoint;
            RoadPoint mine = Leaving(s, atStart);
            RoadPoint theirs = Leaving(other, node == other.StartEndpoint);
            double side = mine.X * theirs.Z - mine.Z * theirs.X;
            double r = degrees * Math.PI / 180d * (side > 0 ? -1d : 1d);
            RoadPoint pivot = atStart ? s.Start : s.End, handle = atStart ? s.Control1 : s.Control2;
            double hx = handle.X - pivot.X, hz = handle.Z - pivot.Z;
            if (hx * hx + hz * hz < 1e-6) return null;
            var moved = new RoadPoint(pivot.X + scale * (hx * Math.Cos(r) - hz * Math.Sin(r)), pivot.Z + scale * (hx * Math.Sin(r) + hz * Math.Cos(r)));
            RoadSubmission t = Reshaped(s, atStart ? moved : s.Control1, atStart ? s.Control2 : moved);
            if (s.MinimumLengthMetres > 0 && RoadsFinish.LengthOf(t) < s.MinimumLengthMetres) return null;
            // Never bend tighter than half the road's width (the game folds such a bend), unless it already was.
            double radius = RoadCurveFit.MinimumRadius(t.Start, t.Control1, t.Control2, t.End);
            if (radius < allowed && radius < RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End)) return null;
            for (int i = 1; i < 16; i++)
                if (Distance(RoadsFinish.PointAt(s, i / 16d), RoadsFinish.PointAt(t, i / 16d)) > allowed) return null;
            return t;
        }

        internal static RoadSubmission Reshaped(RoadSubmission s, RoadPoint c1, RoadPoint c2) =>
            new RoadSubmission(s.Feature, s.SourceId, s.PieceId, s.PrefabId, s.StartEndpoint, s.EndEndpoint, s.Start, c1, c2, s.End, s.Name, s.PredictedRefusal)
            {
                TramTracks = s.TramTracks,
                Level = s.Level,
                StartElevationMetres = s.StartElevationMetres,
                EndElevationMetres = s.EndElevationMetres,
                StartHeightMetres = s.StartHeightMetres,
                EndHeightMetres = s.EndHeightMetres,
                Crossings = s.Crossings,
                UnmappedCrossing = s.UnmappedCrossing,
                MinimumLengthMetres = s.MinimumLengthMetres,
            };

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
