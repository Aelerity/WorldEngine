using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Two plan-side rules for where paths meet (ticket #86). In the SF Everything run of 566859c3 the
    /// game forced 1,972 of 15,203 ground path pieces (13%). Two kinds of join stood out:
    /// <list type="bullet">
    /// <item>pieces shorter than the game's shortest path between two path junctions (346): the game
    /// cannot build or force them, and the pieces meeting them were forced at 22%. The two junctions
    /// become one (<see cref="CollapseConnectors"/>).</item>
    /// <item>paths meeting a road at 30-60 degrees: forced at 53-62% against about 22% at a right
    /// angle (the game cuts a path back along the road's outline until they part, so a shallow join
    /// eats the path's end). Such a path turns to meet the road at a right angle for its last metres
    /// (<see cref="SquareRoadJoins"/>; ticket #103 extends it to every road node under 75 degrees,
    /// checked by <see cref="GameShape"/>).</item>
    /// </list>
    /// </summary>
    public static class PathJoins
    {
        /// <summary>A join at a smaller angle to the road is squared (ticket #103: was 60; joins at 60-75 degrees were refused 26-32% of the time, 75 and over 10-19%).</summary>
        public const double SquareBelowDegrees = 75d;

        /// <summary>
        /// Drops each piece shorter than <paramref name="minimum"/> between two path junctions (both
        /// ends met by other pieces, one by at least two others, neither end a road join) and moves the
        /// pieces at its end with fewer arms onto its other end: their end point and the control point
        /// next to it move together, the far ends stay.
        /// </summary>
        /// <returns>Aligned with <paramref name="pieces"/>: null where a piece was dropped, else the piece (moved where needed).</returns>
        public static RoadSubmission?[] CollapseConnectors(IReadOnlyList<RoadSubmission> pieces, Func<RoadSubmission, double> minimum, Func<string, bool> fixedEnd,
            out List<(RoadSubmission Dropped, string Kept, double Moved)> collapsed)
        {
            collapsed = new List<(RoadSubmission, string, double)>();
            var live = pieces.ToArray();
            var at = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            void Add(string id, int i) { if (!at.TryGetValue(id, out List<int>? l)) at.Add(id, l = new List<int>()); if (!l.Contains(i)) l.Add(i); }
            for (int i = 0; i < live.Length; i++) { Add(live[i]!.StartEndpoint, i); Add(live[i]!.EndEndpoint, i); }
            foreach (int i in Enumerable.Range(0, live.Length).OrderBy(i => RoadsFinish.LengthOf(pieces[i])).ToList())
            {
                RoadSubmission? s = live[i];
                if (s == null || s.StartEndpoint == s.EndEndpoint || RoadsFinish.LengthOf(s) >= minimum(s)) continue;
                if (fixedEnd(s.StartEndpoint) || fixedEnd(s.EndEndpoint)) continue;
                List<int> a = at[s.StartEndpoint].Where(j => j != i).ToList(), b = at[s.EndEndpoint].Where(j => j != i).ToList();
                if (a.Count < 1 || b.Count < 1 || Math.Max(a.Count, b.Count) < 2) continue;
                bool keepStart = a.Count >= b.Count;
                string keep = keepStart ? s.StartEndpoint : s.EndEndpoint, gone = keepStart ? s.EndEndpoint : s.StartEndpoint;
                RoadPoint to = keepStart ? s.Start : s.End, from = keepStart ? s.End : s.Start;
                List<int> moving = keepStart ? b : a;
                // Another piece between the two junctions, or one with both ends at the moving one, would shrink to nothing.
                if (moving.Any(j => live[j]!.StartEndpoint == live[j]!.EndEndpoint || live[j]!.StartEndpoint == keep || live[j]!.EndEndpoint == keep)) continue;
                double dx = to.X - from.X, dz = to.Z - from.Z;
                Dictionary<int, RoadSubmission>? moved = new Dictionary<int, RoadSubmission>();
                foreach (int j in moving)
                {
                    RoadSubmission q = live[j]!;
                    bool start = q.StartEndpoint == gone;
                    RoadPoint Shift(RoadPoint p) => new RoadPoint(p.X + dx, p.Z + dz);
                    var r = new RoadSubmission(q.Feature, q.SourceId, q.PieceId, q.PrefabId, start ? keep : q.StartEndpoint, start ? q.EndEndpoint : keep,
                        start ? Shift(q.Start) : q.Start, start ? Shift(q.Control1) : q.Control1, start ? q.Control2 : Shift(q.Control2), start ? q.End : Shift(q.End), q.Name);
                    if (RoadsFinish.LengthOf(r) < 0.5) { moved = null; break; }
                    moved[j] = r;
                }
                if (moved == null) continue;
                live[i] = null;
                at[s.StartEndpoint].Remove(i);
                at[s.EndEndpoint].Remove(i);
                foreach (KeyValuePair<int, RoadSubmission> m in moved) { live[m.Key] = m.Value; Add(keep, m.Key); }
                at.Remove(gone);
                collapsed.Add((s, keep, Math.Sqrt(dx * dx + dz * dz)));
            }
            return live;
        }

        /// <summary>
        /// Turns each path end that leaves a road or track node at less than <see cref="SquareBelowDegrees"/>
        /// to the nearest road arm there to meet that arm at a right angle: the control point next to the
        /// join moves onto the arm's normal, on the path's side. This covers joins between a road's ends,
        /// at road dead ends (the path then leaves the road's end sideways), at road junctions and on
        /// short pieces (ticket #103; before, only through nodes of two road pieces under 60 degrees on
        /// pieces at least twice the reach long were squared).
        /// <para>The control point is tried at its own distance (at least the reach: the road's half
        /// width + the path's), at the reach, then at twice the reach, each at most half the piece's
        /// length. A turn is kept only when the curve stays within the reach of the mapped one, the end
        /// is then more square to every road arm at the node, and <see cref="GameShape"/> expects fewer
        /// folds on the pieces at the path piece's two nodes than before, or none before and after. Of
        /// the turns kept, the one with the fewest folds wins.</para>
        /// </summary>
        /// <param name="roads">The road and ground-level track pieces as the game holds them (split where paths join them between their ends).</param>
        /// <param name="nets">The shape model's view of each road, track and path piece's prefab.</param>
        /// <returns>Aligned with <paramref name="pieces"/>.</returns>
        public static RoadSubmission?[] SquareRoadJoins(IReadOnlyList<RoadSubmission?> pieces, IReadOnlyList<RoadSubmission> roads, Func<RoadSubmission, GameShape.Net> nets,
            out List<(int Index, string Join, double Degrees, string Road)> squared)
        {
            squared = new List<(int, string, double, string)>();
            var result = pieces.ToArray();
            Dictionary<string, List<(RoadSubmission Piece, RoadPoint Away)>> arms = RoadArms(roads);
            var atNode = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission r in roads.Concat(result.Where(p => p != null).Select(p => p!)))
                foreach (string n in Ends(r)) Add(atNode, n, r);
            for (int i = 0; i < result.Length; i++)
            {
                RoadSubmission? s = result[i];
                if (s == null || s.StartEndpoint == s.EndEndpoint) continue;
                foreach (bool atStart in new[] { true, false })
                {
                    string id = atStart ? s.StartEndpoint : s.EndEndpoint;
                    if (!arms.TryGetValue(id, out var at) || !(Leaving(s, atStart) is RoadPoint d)) continue;
                    (double degrees, RoadSubmission road, RoadPoint u) = Nearest(at, d);
                    if (degrees >= SquareBelowDegrees) continue;
                    double reach = nets(road).Width / 2d + nets(s).Width / 2d, length = RoadsFinish.LengthOf(s);
                    RoadPoint e = atStart ? s.Start : s.End, c = atStart ? s.Control1 : s.Control2;
                    double nx = -u.Z, nz = u.X;
                    if (nx * d.X + nz * d.Z < 0) { nx = -nx; nz = -nz; }
                    // Squared to one arm, the path must not end up along another.
                    if (Nearest(at, new RoadPoint(nx, nz)).Degrees <= degrees) continue;
                    double cl = Math.Sqrt((c.X - e.X) * (c.X - e.X) + (c.Z - e.Z) * (c.Z - e.Z));
                    int before = -1, best = int.MaxValue;
                    RoadSubmission? chosen = null;
                    foreach (double distance in new[] { Math.Max(cl, reach), reach, 2d * reach })
                    {
                        double k = Math.Min(distance, length / 2d);
                        var turned = new RoadPoint(e.X + nx * k, e.Z + nz * k);
                        RoadSubmission r = ShapeRepair.Reshaped(s, atStart ? turned : s.Control1, atStart ? s.Control2 : turned);
                        if (Deviation(s, r) > reach) continue;
                        if (before < 0) before = FoldsAround(s, atNode, nets);
                        Replace(atNode, s, r);
                        int after = FoldsAround(r, atNode, nets);
                        Replace(atNode, r, s);
                        if (after > before || after == before && before > 0) continue;
                        if (after < best) { best = after; chosen = r; }
                        if (after == 0) break;
                    }
                    if (chosen == null) continue;
                    Replace(atNode, s, chosen);
                    result[i] = s = chosen;
                    squared.Add((i, id, degrees, road.Feature));
                }
            }
            return result;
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

        // Folds the shape model expects on the pieces at either node of a piece, judged with every
        // piece at those pieces' other nodes too (their cuts depend on both ends).
        private static int FoldsAround(RoadSubmission p, Dictionary<string, List<RoadSubmission>> atNode, Func<RoadSubmission, GameShape.Net> nets)
        {
            var judged = new HashSet<RoadSubmission>();
            foreach (string n in Ends(p)) foreach (RoadSubmission x in atNode[n]) judged.Add(x);
            var context = new HashSet<RoadSubmission>(judged);
            foreach (RoadSubmission x in judged) foreach (string n in Ends(x)) foreach (RoadSubmission y in atNode[n]) context.Add(y);
            return GameShape.Predict(context.ToList(), nets).Count(f => judged.Contains(f.Piece));
        }

        /// <summary>
        /// The ground path ends on a road or track node (roads split where paths join them, as the game
        /// holds them) that leave it at less than <see cref="SquareBelowDegrees"/> to the nearest road arm
        /// there, by the path's end tangent (ticket #103: such ends were refused as an invalid shape
        /// 26-70% of the time, square ones 10-19%).
        /// </summary>
        /// <param name="roads">Every planned road piece and ground-level track piece.</param>
        public static int ObliqueRoadJoins(IReadOnlyList<RoadSubmission> roads, PathsPlan paths)
        {
            Dictionary<string, List<(RoadSubmission Piece, RoadPoint Away)>> arms = RoadArms(PathClashes.SplitAtJoins(roads, paths.Attachments));
            int count = 0;
            foreach (RoadSubmission s in paths.Network.Submissions)
            {
                if (s.Level != 0 || s.StartEndpoint == s.EndEndpoint) continue;
                foreach (bool atStart in new[] { true, false })
                    if (arms.TryGetValue(atStart ? s.StartEndpoint : s.EndEndpoint, out var at) && Leaving(s, atStart) is RoadPoint d && Nearest(at, d).Degrees < SquareBelowDegrees) count++;
            }
            return count;
        }

        // The unit directions road pieces leave each of their nodes in.
        private static Dictionary<string, List<(RoadSubmission Piece, RoadPoint Away)>> RoadArms(IEnumerable<RoadSubmission> roads)
        {
            var arms = new Dictionary<string, List<(RoadSubmission, RoadPoint)>>(StringComparer.Ordinal);
            foreach (RoadSubmission r in roads)
            {
                if (r.StartEndpoint == r.EndEndpoint) continue;
                foreach (bool atStart in new[] { true, false })
                {
                    if (!(Leaving(r, atStart) is RoadPoint d)) continue;
                    string id = atStart ? r.StartEndpoint : r.EndEndpoint;
                    if (!arms.TryGetValue(id, out var l)) arms[id] = l = new List<(RoadSubmission, RoadPoint)>();
                    l.Add((r, d));
                }
            }
            return arms;
        }

        // The road arm whose line lies closest to a direction, and the angle between them (0-90 degrees).
        private static (double Degrees, RoadSubmission Road, RoadPoint Away) Nearest(List<(RoadSubmission Piece, RoadPoint Away)> arms, RoadPoint d)
        {
            (double, RoadSubmission, RoadPoint) best = (90d, arms[0].Piece, arms[0].Away);
            foreach ((RoadSubmission piece, RoadPoint away) in arms)
            {
                double degrees = Math.Acos(Math.Min(1d, Math.Abs(d.X * away.X + d.Z * away.Z))) * 180d / Math.PI;
                if (degrees < best.Item1) best = (degrees, piece, away);
            }
            return best;
        }

        // The unit direction a piece leaves its start (or end) in, by its end tangent.
        private static RoadPoint? Leaving(RoadSubmission s, bool atStart)
        {
            RoadPoint o = atStart ? s.Start : s.End;
            foreach (RoadPoint p in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                double dx = p.X - o.X, dz = p.Z - o.Z, l = Math.Sqrt(dx * dx + dz * dz);
                if (l > 1e-6) return new RoadPoint(dx / l, dz / l);
            }
            return null;
        }

        /// <summary>
        /// Which pieces repeat an earlier one:the same two endpoints (either way round) and middles
        /// within a metre, so one line would be built twice. Two mapped ways can end on one course
        /// between the same two junctions once their ends are moved onto them (Davis Overpass: 13
        /// pairs; Davis tiles: 36, SF tiles: over 400, where sidewalks and crossings carry no tag).
        /// </summary>
        public static bool[] Doubles(IReadOnlyList<RoadSubmission> pieces)
        {
            var result = new bool[pieces.Count];
            var seen = new Dictionary<(string, string), List<RoadPoint>>();
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                if (s.StartEndpoint == s.EndEndpoint) continue;
                var key = string.CompareOrdinal(s.StartEndpoint, s.EndEndpoint) < 0 ? (s.StartEndpoint, s.EndEndpoint) : (s.EndEndpoint, s.StartEndpoint);
                RoadPoint m = RoadsFinish.PointAt(s, 0.5);
                if (!seen.TryGetValue(key, out List<RoadPoint>? middles)) seen.Add(key, middles = new List<RoadPoint>());
                if (middles.Any(o => (o.X - m.X) * (o.X - m.X) + (o.Z - m.Z) * (o.Z - m.Z) <= 1d)) { result[i] = true; continue; }
                middles.Add(m);
            }
            return result;
        }

        // The largest distance between the two curves at the same parameter.
        private static double Deviation(RoadSubmission a, RoadSubmission b)
        {
            double worst = 0;
            for (int k = 1; k < 16; k++)
            {
                RoadPoint p = RoadsFinish.PointAt(a, k / 16d), q = RoadsFinish.PointAt(b, k / 16d);
                worst = Math.Max(worst, Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Z - q.Z) * (p.Z - q.Z)));
            }
            return worst;
        }
    }
}
