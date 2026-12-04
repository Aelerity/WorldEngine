using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// A ground road that the map joins to another road, but that the plan leaves as a dead end lying on
    /// a road's surface, is joined to that road (2026-12-02).
    ///
    /// The clean-up before this moves and merges junctions and leaves roads out (a turn channel, a short
    /// piece, one side of a divided street). Now and then a side road loses the road it joined that way
    /// and is left ending on the surface of the road beside it with no junction: the game then builds the
    /// two through each other. San Francisco had 45 such ends away from the map's edge.
    ///
    /// Only an end whose OpenStreetMap node carries another road in the source is joined: a true dead
    /// end beside a street (a parking aisle ending at the kerb) stays a dead end. The end moves at most
    /// <see cref="ReachMetres"/>; the road it lies on is cut in two there, or, where that would leave a
    /// piece shorter than the game builds, the end is put on that road's junction when it is near enough.
    /// </summary>
    internal static class LostJoins
    {
        /// <summary>The end lies this near the other road's centre line at most (and on its surface).</summary>
        public const double ReachMetres = 10d;
        /// <summary>An end may move this far along the other road to the junction at its end.</summary>
        public const double AlongMetres = 20d;
        /// <summary>Roads meeting at less than this angle run alongside each other; they are left to the overlap rules.</summary>
        public const double MinimumAngleDegrees = 25d;
        /// <summary>A dead end drawn back off a road it does not join ends this far clear of that road's surface.</summary>
        public const double ClearMetres = 0.5d;
        private const int Samples = 24;
        private const double CellMetres = 48d;

        internal sealed class Result
        {
            public int Cut, OnJunction, DrawnBack;
            public List<string> Examples = new List<string>(), DrawnBackExamples = new List<string>();
            public string Note() => string.Join(". ", new[] { Joins(), Backs() }.Where(n => n.Length > 0));

            private string Backs() => DrawnBack == 0 ? string.Empty
                : "Dead ends on a road: " + DrawnBack + " dead ends that join no other road on the map ended on another road's surface; each is drawn back to end clear of that road: "
                    + string.Join("; ", DrawnBackExamples.Take(15)) + (DrawnBackExamples.Count > 15 ? "; ..." : string.Empty);

            private string Joins() => Cut + OnJunction == 0 ? string.Empty
                : "Lost joins: " + (Cut + OnJunction) + " roads joined to another road on the map were left ending on a road's surface with no junction; each is joined to that road ("
                    + Cut + " with a new junction on it, " + OnJunction + " at the junction at its end): " + string.Join("; ", Examples.Take(30)) + (Examples.Count > 30 ? "; ..." : string.Empty);
        }

        /// <summary>The roads of the source at each of its nodes ("osm:way:1" by node id): what an end was joined to on the map.</summary>
        internal static Func<string, string, bool>? JoinedInSource(Transport.Topology.CanonicalTransportGraph? graph)
        {
            if (graph == null) return null;
            var sourceWays = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var edge in graph.Edges)
                foreach (string node in new[] { edge.FromNodeId, edge.ToNodeId })
                {
                    if (!sourceWays.TryGetValue(node, out HashSet<string>? set)) sourceWays.Add(node, set = new HashSet<string>(StringComparer.Ordinal));
                    set.Add("osm:way:" + edge.SourceWayId.ToString(CultureInfo.InvariantCulture));
                }
            return (node, road) => sourceWays.TryGetValue(node, out HashSet<string>? ways) && ways.Any(w => w != road);
        }

        /// <param name="joined">True when the node (an end's id) carries another road than the given one in the source.</param>
        internal static Result Apply(RoadsPlan plan, RoadCatalogue? catalogue, double mapSizeMetres, List<ReportEntry>? report = null, Func<string, string, bool>? joined = null,
            Func<double, double, double>? ground = null)
        {
            var result = new Result();
            joined ??= JoinedInSource(plan.SourceGraph);
            if (!DoubledRoads.Enabled || catalogue == null || joined == null || plan.Submissions.Count == 0) return result;
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var pieces = plan.Submissions.ToList();
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission p in pieces)
            {
                degree[p.StartEndpoint] = degree.TryGetValue(p.StartEndpoint, out int a) ? a + 1 : 1;
                degree[p.EndEndpoint] = degree.TryGetValue(p.EndEndpoint, out int b) ? b + 1 : 1;
            }
            var grid = new Dictionary<(int, int), List<RoadSubmission>>();
            foreach (RoadSubmission p in pieces) if (Target(p)) Index(p);
            double edge0 = mapSizeMetres / 2d - 30d;
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (RoadSubmission p in pieces.ToArray())
            {
                if (p.Level != 0 || p.RetryOf != null || p.StartEndpoint == p.EndEndpoint || !types.TryGetValue(p.PrefabId, out RoadType? own) || own.Highway) continue;
                foreach (bool atStart in new[] { true, false })
                {
                    string node = atStart ? p.StartEndpoint : p.EndEndpoint, far = atStart ? p.EndEndpoint : p.StartEndpoint;
                    if (degree[node] != 1) continue;
                    RoadPoint end = atStart ? p.Start : p.End;
                    if (mapSizeMetres > 0 && (Math.Abs(end.X) > edge0 || Math.Abs(end.Z) > edge0)) continue;
                    // Joined to another road in the source?

                    RoadSubmission? on = null; double best = double.MaxValue, at = 0;
                    foreach (RoadSubmission o in Near(end))
                    {
                        if (o == p || !pieces.Contains(o) || o.StartEndpoint == far || o.EndEndpoint == far || o.StartEndpoint == node || o.EndEndpoint == node) continue;
                        (double d, double t) = Closest(o, end);
                        if (d > Math.Min(ReachMetres, types[o.PrefabId].WidthMeters / 2d + 2d) || d >= best) continue;
                        on = o; best = d; at = t;
                    }
                    if (on == null) continue;
                    if (!joined(node, p.SourceId))
                    {
                        DrawBack(p, atStart, on, own, end);
                        continue;
                    }
                    RoadPoint foot = RoadsFinish.PointAt(on, at);
                    // Alongside: not a join.
                    RoadPoint ahead = RoadsFinish.PointAt(on, Math.Min(1, at + 0.02)), behind = RoadsFinish.PointAt(on, Math.Max(0, at - 0.02));
                    RoadPoint inner = RoadsFinish.PointAt(p, atStart ? 0.25 : 0.75);
                    if (Angle(ahead.X - behind.X, ahead.Z - behind.Z, inner.X - end.X, inner.Z - end.Z) < MinimumAngleDegrees) continue;

                    double length = RoadsFinish.LengthOf(on), head = length * at, tail = length - head;
                    double minimum = Math.Max(on.MinimumLengthMetres, RoadsCleanup.ConnectedMinimumMeters(types[on.PrefabId]));
                    string where = " near (" + foot.X.ToString("0", CultureInfo.InvariantCulture) + ", " + foot.Z.ToString("0", CultureInfo.InvariantCulture) + ")";
                    // (A Road Builder type's piece is not cut: the plain type it falls back to is kept by piece.)
                    RoadPoint tip = on.Start, toe = on.End;
                    double headChord = Math.Sqrt((foot.X - tip.X) * (foot.X - tip.X) + (foot.Z - tip.Z) * (foot.Z - tip.Z)), tailChord = Math.Sqrt((foot.X - toe.X) * (foot.X - toe.X) + (foot.Z - toe.Z) * (foot.Z - toe.Z));
                    if (Math.Min(head, headChord) >= minimum && Math.Min(tail, tailChord) >= minimum && !types[on.PrefabId].IsRoadBuilder)
                    {
                        // A new junction on the road: it is cut in two at the end's foot, and the end moves onto it.
                        (RoadPoint[] h, RoadPoint[] t) = SplitCubic(on.Start, on.Control1, on.Control2, on.End, at);
                        RoadSubmission first = on.CopyGeometry(), second = on.CopyGeometry();
                        first.Control1 = h[1]; first.Control2 = h[2]; first.End = h[3]; first.EndEndpoint = node;
                        second.Start = t[0]; second.Control1 = t[1]; second.Control2 = t[2]; second.StartEndpoint = node;
                        double retry = on.RetryParts.Count > 0 ? on.RetryParts[0].MinimumLengthMetres : minimum;
                        foreach (RoadSubmission half in new[] { first, second })
                        {
                            half.RetryParts = Array.Empty<RoadSubmission>(); half.FittedLengthMetres = double.NaN;
                            // (Before the plan is finished no piece has the parts it is retried in yet.)
                            if (on.RetryParts.Count > 0) RoadsFinish.AddRetryParts(half, "joined:" + result.Cut.ToString(CultureInfo.InvariantCulture) + (half == first ? "a" : "b"), retry, ground);
                        }
                        int i = pieces.IndexOf(on);
                        pieces[i] = first; pieces.Insert(i + 1, second);
                        Unindex(on); Index(first); Index(second);
                        Move(p, atStart, h[3]);
                        Recut(p, "joined:" + result.Cut.ToString(CultureInfo.InvariantCulture) + "c", ground);
                        degree[node] = 3;
                        result.Cut++;
                        Add(p.Feature, "its end, joined to another road on the map and left ending on " + on.Feature + " with no junction, was moved " + best.ToString("0.0", CultureInfo.InvariantCulture) + " m onto that road and joined to it" + where);
                        Add(on.Feature, "a junction was added" + where + " for " + p.Feature + ", which ended on it with no junction");
                    }
                    else
                    {
                        // Too near that road's end for a junction of its own: the junction at that end, when it is near.
                        bool toStart = head < tail;
                        string junction = toStart ? on.StartEndpoint : on.EndEndpoint;
                        RoadPoint spot = toStart ? on.Start : on.End;
                        double move = Math.Sqrt((spot.X - end.X) * (spot.X - end.X) + (spot.Z - end.Z) * (spot.Z - end.Z));
                        if (move > AlongMetres || junction == far || pieces.Any(q => q != p && (q.StartEndpoint == far && q.EndEndpoint == junction || q.StartEndpoint == junction && q.EndEndpoint == far))) continue;
                        double before = RoadsFinish.LengthOf(p);
                        RoadPoint c1 = p.Control1, c2 = p.Control2;
                        Move(p, atStart, spot);
                        RoadPoint other = atStart ? p.End : p.Start;
                        if (Math.Sqrt((spot.X - other.X) * (spot.X - other.X) + (spot.Z - other.Z) * (spot.Z - other.Z)) < Math.Min(before, Math.Max(p.MinimumLengthMetres, RoadsCleanup.ConnectedMinimumMeters(own))))
                        {
                            if (atStart) p.Start = end; else p.End = end;
                            p.Control1 = c1; p.Control2 = c2;
                            continue;
                        }
                        degree[node] = 0;
                        Recut(p, "onto:" + result.OnJunction.ToString(CultureInfo.InvariantCulture), ground);
                        if (atStart) p.StartEndpoint = junction; else p.EndEndpoint = junction;
                        degree[junction] = degree[junction] + 1;
                        result.OnJunction++;
                        Add(p.Feature, "its end, joined to another road on the map and left ending on " + on.Feature + " with no junction, was moved " + move.ToString("0.0", CultureInfo.InvariantCulture) + " m onto the junction at that road's end" + where);
                    }
                    result.Examples.Add(p.Feature + " onto " + on.Feature + where);
                }
            }
            if (result.Cut + result.OnJunction + result.DrawnBack == 0) return result;
            plan.Submissions = pieces;
            if (report != null)
                for (int i = 0; i < report.Count; i++)
                {
                    ReportEntry e = report[i];
                    if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out List<string>? mine)) continue;
                    string note = string.Join("; ", mine);
                    report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
                }
            return result;

            // A true dead end (it joins nothing on the map) lying on another road's surface: its end is drawn back along its
            // own course until its rounded end is clear of that road. (Moving and merging junctions brings a road up to
            // 20 m nearer a dead end than it was drawn: a parking aisle's end then pokes a metre across the next aisle.)
            void DrawBack(RoadSubmission p, bool atStart, RoadSubmission on, RoadType own, RoadPoint end)
            {
                RoadPoint inner = RoadsFinish.PointAt(p, atStart ? 0.25 : 0.75);
                (double d0, double at0) = Closest(on, end);
                RoadPoint ahead = RoadsFinish.PointAt(on, Math.Min(1, at0 + 0.02)), behind = RoadsFinish.PointAt(on, Math.Max(0, at0 - 0.02));
                if (Angle(ahead.X - behind.X, ahead.Z - behind.Z, inner.X - end.X, inner.Z - end.Z) < MinimumAngleDegrees) return;
                double clear = (types[on.PrefabId].WidthMeters + own.WidthMeters) / 2d + ClearMetres, before = RoadsFinish.LengthOf(p);
                double minimum = Math.Max(p.MinimumLengthMetres, RoadsCleanup.ConnectedMinimumMeters(own));
                const int steps = 96;
                for (int k = 1; k < steps; k++)
                {
                    double t = atStart ? k / (double)steps : 1d - k / (double)steps;
                    double back = before * k / steps;
                    if (back > AlongMetres || before - back < minimum) return;
                    if (Closest(on, RoadsFinish.PointAt(p, t)).Distance < clear) continue;
                    (RoadPoint[] h, RoadPoint[] tl) = SplitCubic(p.Start, p.Control1, p.Control2, p.End, t);
                    RoadPoint[] keep = atStart ? tl : h;
                    double chord = Math.Sqrt((keep[3].X - keep[0].X) * (keep[3].X - keep[0].X) + (keep[3].Z - keep[0].Z) * (keep[3].Z - keep[0].Z));
                    if (chord < minimum) return;
                    bool indexed = Target(p);
                    if (indexed) Unindex(p);
                    p.Start = keep[0]; p.Control1 = keep[1]; p.Control2 = keep[2]; p.End = keep[3];
                    p.FittedLengthMetres = double.NaN;
                    if (indexed) Index(p);
                    Recut(p, "back:" + result.DrawnBack.ToString(CultureInfo.InvariantCulture), ground);
                    result.DrawnBack++;
                    string where = " near (" + end.X.ToString("0", CultureInfo.InvariantCulture) + ", " + end.Z.ToString("0", CultureInfo.InvariantCulture) + ")";
                    result.DrawnBackExamples.Add(p.Feature + " from " + on.Feature + where);
                    Add(p.Feature, "its dead end, which joins no other road on the map, lay on " + on.Feature + where + "; it was drawn back " + back.ToString("0.0", CultureInfo.InvariantCulture) + " m to end clear of that road");
                    return;
                }
            }

            bool Target(RoadSubmission s) => s.Level == 0 && s.RetryOf == null && s.StartEndpoint != s.EndEndpoint && types.TryGetValue(s.PrefabId, out RoadType? t) && !t.Highway;

            IEnumerable<(int, int)> Cells(RoadSubmission s)
            {
                var seen = new HashSet<(int, int)>();
                for (int i = 0; i <= Samples; i++)
                {
                    RoadPoint q = RoadsFinish.PointAt(s, i / (double)Samples);
                    (int, int) cell = ((int)Math.Floor(q.X / CellMetres), (int)Math.Floor(q.Z / CellMetres));
                    if (seen.Add(cell)) yield return cell;
                }
            }

            void Index(RoadSubmission s)
            {
                foreach ((int, int) cell in Cells(s))
                {
                    if (!grid.TryGetValue(cell, out List<RoadSubmission>? list)) grid.Add(cell, list = new List<RoadSubmission>());
                    list.Add(s);
                }
            }

            void Unindex(RoadSubmission s)
            {
                foreach ((int, int) cell in Cells(s)) if (grid.TryGetValue(cell, out List<RoadSubmission>? list)) list.Remove(s);
            }

            IEnumerable<RoadSubmission> Near(RoadPoint q)
            {
                int cx = (int)Math.Floor(q.X / CellMetres), cz = (int)Math.Floor(q.Z / CellMetres);
                var seen = new HashSet<RoadSubmission>();
                for (int x = cx - 1; x <= cx + 1; x++)
                    for (int z = cz - 1; z <= cz + 1; z++)
                        if (grid.TryGetValue((x, z), out List<RoadSubmission>? list))
                            foreach (RoadSubmission s in list.ToArray())
                                if (seen.Add(s)) yield return s;
            }


            void Add(string feature, string note)
            {
                if (!notes.TryGetValue(feature, out List<string>? list)) notes.Add(feature, list = new List<string>());
                if (!list.Contains(note)) list.Add(note);
            }
        }

        // A piece whose course changed: the parts the road tool would retry it in are cut again.
        private static void Recut(RoadSubmission s, string index, Func<double, double, double>? ground)
        {
            if (s.RetryParts.Count == 0) return;
            double minimum = s.RetryParts[0].MinimumLengthMetres;
            s.RetryParts = Array.Empty<RoadSubmission>();
            RoadsFinish.AddRetryParts(s, index, minimum, ground);
        }

        // The end and the handle beside it move together, so the piece keeps its direction there.
        private static void Move(RoadSubmission p, bool atStart, RoadPoint to)
        {
            if (atStart)
            {
                p.Control1 = new RoadPoint(p.Control1.X + to.X - p.Start.X, p.Control1.Z + to.Z - p.Start.Z);
                p.Start = to;
            }
            else
            {
                p.Control2 = new RoadPoint(p.Control2.X + to.X - p.End.X, p.Control2.Z + to.Z - p.End.Z);
                p.End = to;
            }
            p.FittedLengthMetres = double.NaN;
        }

        // The nearest point of the piece's centre line: its distance and curve parameter.
        private static (double Distance, double T) Closest(RoadSubmission s, RoadPoint q)
        {
            double best = double.MaxValue, at = 0;
            RoadPoint a = s.Start;
            for (int i = 1; i <= Samples; i++)
            {
                RoadPoint b = RoadsFinish.PointAt(s, i / (double)Samples);
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double u = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((q.X - a.X) * dx + (q.Z - a.Z) * dz) / l2));
                double ex = q.X - a.X - u * dx, ez = q.Z - a.Z - u * dz, d = Math.Sqrt(ex * ex + ez * ez);
                if (d < best) { best = d; at = (i - 1 + u) / Samples; }
                a = b;
            }
            return (best, at);
        }

        private static double Angle(double ux, double uz, double vx, double vz)
        {
            double lu = Math.Sqrt(ux * ux + uz * uz), lv = Math.Sqrt(vx * vx + vz * vz);
            if (lu <= 0 || lv <= 0) return 90d;
            double cos = Math.Abs(ux * vx + uz * vz) / (lu * lv);
            return Math.Acos(Math.Min(1d, cos)) * 180d / Math.PI;
        }

        private static (RoadPoint[], RoadPoint[]) SplitCubic(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            RoadPoint L(RoadPoint p, RoadPoint q) => new RoadPoint(p.X + (q.X - p.X) * t, p.Z + (q.Z - p.Z) * t);
            RoadPoint ab = L(a, b), bc = L(b, c), cd = L(c, d), abc = L(ab, bc), bcd = L(bc, cd), mid = L(abc, bcd);
            return (new[] { a, ab, abc, mid }, new[] { mid, bcd, cd, d });
        }
    }
}
