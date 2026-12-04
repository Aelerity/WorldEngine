using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Two ground roads running between the same two junctions with their surfaces on each other all the
    /// way are built as one road (2026-12-02).
    ///
    /// Where the two carriageways of a divided street end up with both ends on the same junctions (the
    /// junctions at each end were merged, or one block of the street was merged and the next was not),
    /// the plan held two roads on one line: 63 pairs in San Francisco (Portola Drive, Dolores Street,
    /// Jamestown Avenue), 16 in Monaco. The game builds both, one through the other. Here one of the two is
    /// kept: a two-way road over a one-way one, else the wider; two one-way roads in opposite directions
    /// become one two-way road with a road type the plan already uses on the ground.
    ///
    /// Highways are left alone (their carriageways stay divided), and so is a pair far enough apart to be
    /// two roads round an island. It runs before the plan is finished (sharp ends turned, pieces cut at
    /// water, short dead ends restored), so that what is one road does not depend on that finishing.
    /// </summary>
    public static class DoubledRoads
    {
        /// <summary>Switches the step off (doubled=off in experiments.txt).</summary>
        public static bool Enabled = true;
        /// <summary>The two surfaces must overlap by this much everywhere along the pair.</summary>
        internal const double OverlapMetres = 1d;
        private const int Samples = 12;

        internal sealed class Result
        {
            public int Pairs, LeftOut, MadeTwoWay, JoinedPast;
            public List<string> Examples = new List<string>();

            public string Note() => Pairs == 0 ? (JoinedPast == 0 ? string.Empty : "Doubled roads: " + JoinedPast + " roads ran past a junction of the road they lay on without joining it; each is joined there")
                : (JoinedPast == 0 ? string.Empty : "Doubled roads: " + JoinedPast + " roads ran past a junction of the road they lay on without joining it; each is joined there. ") + "Doubled roads: " + Pairs + " pairs of roads ran between the same two junctions on top of each other (the two sides of a divided street whose ends were merged, a service road drawn along a street); each pair is built as one road ("
                    + MadeTwoWay + " as a two-way road in place of two one-way roads, " + (LeftOut - MadeTwoWay) + " keeping the wider or two-way road of the two): "
                    + string.Join("; ", Examples.Take(30)) + (Examples.Count > 30 ? "; ..." : string.Empty);
        }

        internal static Result Apply(RoadsPlan plan, RoadCatalogue? catalogue, List<ReportEntry>? report = null, Func<double, double, double>? ground = null,
            Func<RoadSubmission, string?>? classOf = null)
        {
            var result = new Result();
            if (!Enabled || catalogue == null || plan.Submissions.Count == 0) return result;
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var halves = new HashSet<RoadSubmission>();
            if (classOf == null)
            {
                IReadOnlyDictionary<string, string> highways = plan.SourceHighways();
                classOf = road => highways.TryGetValue(road.SourceId, out string? highway) ? highway : null;
            }
            // Two public streets are never made one for lying on each other (ticket 126: every street is kept). The two
            // roads of a pair are one street (one name, or one way drawn out and back), or one of them is a service
            // road or a link, which gives way to the street it lies on.
            bool Minor(RoadSubmission road) => classOf(road) is string highway && (highway == "service" || highway.EndsWith("_link", StringComparison.Ordinal));
            bool OneStreet(RoadSubmission a, RoadSubmission b) => a.SourceId == b.SourceId || a.Name.Length > 0 && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            // A road carrying tram tracks stays as it is: the Rail Layer joins its tracks to the tracks beside it by its ends.
            bool Kin(RoadSubmission a, RoadSubmission b) => a.TramTracks == RoadTramTracks.None && b.TramTracks == RoadTramTracks.None && (OneStreet(a, b) || Minor(a) || Minor(b));
            // A piece of one street may stand for a piece of another that lies on it between the same two junctions, as long
            // as the other street has pieces left elsewhere: the street is still on the map (Oak Park Drive on Clarendon
            // Avenue in San Francisco, where the two meet).
            string Street(RoadSubmission p) => p.Name.Length > 0 ? "name:" + p.Name.ToUpperInvariant() : p.SourceId;
            bool Trams(RoadSubmission a, RoadSubmission b) => a.TramTracks != RoadTramTracks.None || b.TramTracks != RoadTramTracks.None;
            List<RoadSubmission> pieces = plan.Submissions.ToList();
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            // Two-way types the plan already builds on the ground: the choices for two one-way roads made one.
            RoadType[] twoWay = pieces.Where(p => p.Level == 0).Select(p => p.PrefabId).Distinct(StringComparer.Ordinal)
                .Select(id => types.TryGetValue(id, out RoadType? t) ? t : null).Where(t => t != null && !t.OneWay && !t.Highway && !t.UpgradeOnly && t.BuildsOnGround && !t.IsRoadBuilder)
                .Select(t => t!).OrderBy(t => t.WidthMeters).ToArray();
            for (int pass = 0; pass < 3 && JoinPast(pieces, types, halves, result, Add, ground, Kin); pass++) { }
            var left = pieces.Where(p => p.RetryOf == null).GroupBy(Street, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var blocks = pieces.GroupBy(p => p.PieceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var between = new Dictionary<(string, string), List<RoadSubmission>>();
            foreach (RoadSubmission p in pieces)
            {
                if (p.Level != 0 || p.StartEndpoint == p.EndEndpoint || p.RetryOf != null) continue;
                if (!types.TryGetValue(p.PrefabId, out RoadType? type) || type.Highway) continue;
                (string, string) key = string.CompareOrdinal(p.StartEndpoint, p.EndEndpoint) < 0 ? (p.StartEndpoint, p.EndEndpoint) : (p.EndEndpoint, p.StartEndpoint);
                if (!between.TryGetValue(key, out List<RoadSubmission>? list)) between.Add(key, list = new List<RoadSubmission>());
                list.Add(p);
            }
            var gone = new HashSet<RoadSubmission>();
            foreach (List<RoadSubmission> list in between.Values.Where(l => l.Count > 1))
            {
                for (int i = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        RoadSubmission a = list[i], b = list[j];
                        if (gone.Contains(a) || gone.Contains(b)) continue;
                        bool kin = Kin(a, b);
                        if (!kin && Trams(a, b)) continue;
                        RoadType ta = types[a.PrefabId], tb = types[b.PrefabId];
                        if (Apart(a, b) >= (ta.WidthMeters + tb.WidthMeters) / 2d - OverlapMetres) continue;
                        // A tram street keeps its tracks: only a pair without them, or with the tracks on the road kept.
                        bool opposite = a.StartEndpoint != b.StartEndpoint;
                        RoadSubmission keep, drop;
                        RoadType? made = null;
                        bool leaves = false;
                        if (!OneStreet(a, b) && Minor(a) != Minor(b))
                        {
                            // A service road or link on a street: the street stays as it is.
                            keep = Minor(a) ? b : a; drop = keep == a ? b : a;
                            if (drop.TramTracks != RoadTramTracks.None && keep.TramTracks == RoadTramTracks.None) continue;
                        }
                        else if (ta.OneWay && tb.OneWay && opposite)
                        {
                            if (a.TramTracks != RoadTramTracks.None || b.TramTracks != RoadTramTracks.None) continue;
                            keep = Lanes(ta) >= Lanes(tb) ? a : b; drop = keep == a ? b : a;
                            // A street planned as one block of several pieces keeps one type along it. A piece of such a block
                            // that carries both directions here is a block by itself from now on (Lombard Street, Van Ness
                            // Avenue and Webster Street in San Francisco, whose other pieces stay one-way side by side).
                            leaves = halves.Contains(keep) ? SurfaceStreets.IsBlock(keep) : blocks[keep.PieceId] != (keep.PieceId == drop.PieceId ? 2 : 1);
                            int forward = Lanes(types[keep.PrefabId]), backward = Lanes(types[drop.PrefabId]);
                            // (The game's shortest piece is measured straight between the ends.)
                            double length = Math.Min(RoadsFinish.LengthOf(keep), Math.Sqrt((keep.End.X - keep.Start.X) * (keep.End.X - keep.Start.X) + (keep.End.Z - keep.Start.Z) * (keep.End.Z - keep.Start.Z)));
                            made = twoWay.Where(t => RoadsCleanup.ConnectedMinimumMeters(t) <= length + 1e-6)
                                .OrderBy(t => Math.Abs((t.ForwardLanes ?? 1) - forward) + Math.Abs((t.BackwardLanes ?? 1) - backward))
                                // Of types with the same lanes, the one nearest the wider carriageway's width (a street's two sides
                                // become a street, not an alley: Church Street in San Francisco).
                                .ThenBy(t => Math.Abs(t.WidthMeters - Math.Max(ta.WidthMeters, tb.WidthMeters))).ThenByDescending(t => t.WidthMeters).FirstOrDefault();
                            if (made == null) continue;
                        }
                        else
                        {
                            // The two-way road, else the wider; of two alike the first.
                            keep = ta.OneWay != tb.OneWay ? (ta.OneWay ? b : a) : (tb.WidthMeters > ta.WidthMeters ? b : a);
                            drop = keep == a ? b : a;
                            if (drop.TramTracks != RoadTramTracks.None && keep.TramTracks == RoadTramTracks.None) continue;
                        }
                        if (!kin)
                        {
                            if (left[Street(drop)] < 2) continue;
                            left[Street(drop)]--;
                        }
                        gone.Add(drop);
                        result.Pairs++; result.LeftOut++;
                        if (made != null)
                        {
                            if (leaves) keep.PieceId = keep.PieceId + ":both:" + result.Pairs.ToString(CultureInfo.InvariantCulture);
                            keep.PrefabId = made.PrefabId;
                            keep.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(made);
                            // (The parts the road tool would retry it in, where that tool builds the roads, are cut again for the type.)
                            if (keep.RetryParts.Count > 0)
                            {
                                keep.RetryParts = Array.Empty<RoadSubmission>();
                                RoadsFinish.AddRetryParts(keep, "doubled:" + result.Pairs.ToString(CultureInfo.InvariantCulture), keep.MinimumLengthMetres, ground);
                            }
                            result.MadeTwoWay++;
                        }
                        string where = " near (" + ((a.Start.X + a.End.X) / 2d).ToString("0", CultureInfo.InvariantCulture) + ", " + ((a.Start.Z + a.End.Z) / 2d).ToString("0", CultureInfo.InvariantCulture) + ")";
                        result.Examples.Add(drop.Feature + " on " + keep.Feature + where);
                        Add(drop.Feature, "a piece lay on " + keep.Feature + " between the same two junctions" + where + ": the two are built as one road"
                            + (made != null ? " (two-way, " + made.PrefabId + ")" : string.Empty));
                        Add(keep.Feature, made != null ? "a piece carries both directions (" + made.PrefabId + ") where " + drop.Feature + " lay on it between the same two junctions" + where
                            : "a piece stands for " + drop.Feature + " too, which lay on it between the same two junctions" + where);
                    }
            }
            if (gone.Count == 0 && halves.Count == 0) return result;
            plan.Submissions = pieces.Where(p => !gone.Contains(p)).ToList();
            if (report != null)
                for (int i = 0; i < report.Count; i++)
                {
                    ReportEntry e = report[i];
                    if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out List<string>? mine)) continue;
                    string note = string.Join("; ", mine);
                    report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
                }
            return result;

            void Add(string feature, string note)
            {
                if (!notes.TryGetValue(feature, out List<string>? list)) notes.Add(feature, list = new List<string>());
                if (!list.Contains(note)) list.Add(note);
            }

        }

        /// <summary>
        /// Two ground roads leaving one junction that cross each other further on are aimed straight at their far
        /// ends from that junction, so they fan out instead of crossing.
        ///
        /// The two carriageways of a divided street whose ends were moved onto one merged junction keep the
        /// directions they had side by side, and so cross a few metres from it (Alemany Boulevard, Market
        /// Street, 3rd Street: 46 pairs in San Francisco). Two lines from one point to two different points
        /// cannot cross. Only the handle at the shared junction moves; where that is not enough, the far one too.
        /// </summary>
        internal static int Uncross(RoadsPlan plan, List<ReportEntry>? report = null, Func<double, double, double>? ground = null)
        {
            if (!Enabled) return 0;
            var at = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission p in plan.Submissions)
            {
                if (p.Level != 0 || p.RetryOf != null || p.StartEndpoint == p.EndEndpoint) continue;
                foreach (string node in new[] { p.StartEndpoint, p.EndEndpoint })
                {
                    if (!at.TryGetValue(node, out List<RoadSubmission>? list)) at.Add(node, list = new List<RoadSubmission>());
                    list.Add(p);
                }
            }
            int count = 0;
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            HashSet<string> raised = RaisedEnds(plan.Submissions);
            foreach (KeyValuePair<string, List<RoadSubmission>> node in at)
            {
                List<RoadSubmission> list = node.Value;
                if (list.Count < 2 || list.Count > 12 || raised.Contains(node.Key)) continue;
                // (Aiming one pair apart can lay a road across a third at the junction: the pairs are looked at again.)
                for (int pass = 0, changed = 1; pass < 3 && changed > 0; pass++)
                for (int i = changed = 0; i < list.Count; i++)
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        RoadSubmission a = list[i], b = list[j];
                        // (Two roads between the same two junctions are a pair for Apply, or a loop round an island.)
                        // (A tram street keeps its course: the tracks beside it were joined to its ends as they are.)
                        if (Other(a, node.Key) == Other(b, node.Key) || a.TramTracks != RoadTramTracks.None || b.TramTracks != RoadTramTracks.None) continue;
                        RoadPoint shared = a.StartEndpoint == node.Key ? a.Start : a.End;
                        if (!Cross(a, b, shared, out RoadPoint where)) continue;
                        RoadPoint a1 = a.Control1, a2 = a.Control2, b1 = b.Control1, b2 = b.Control2;
                        Aim(a, node.Key, false); Aim(b, node.Key, false);
                        if (Cross(a, b, shared, out _) && !raised.Contains(Other(a, node.Key)) && !raised.Contains(Other(b, node.Key))) { Aim(a, node.Key, true); Aim(b, node.Key, true); }
                        if (Cross(a, b, shared, out _))
                        {
                            // (Still crossing: a loop back through itself. It stays as it was drawn and is reported as a crossing.)
                            a.Control1 = a1; a.Control2 = a2; b.Control1 = b1; b.Control2 = b2;
                            continue;
                        }
                        count++; changed++;
                        foreach (RoadSubmission moved in new[] { a, b })
                        {
                            moved.FittedLengthMetres = double.NaN;
                            if (moved.RetryParts.Count == 0) continue;
                            double minimum = moved.RetryParts[0].MinimumLengthMetres;
                            moved.RetryParts = Array.Empty<RoadSubmission>();
                            RoadsFinish.AddRetryParts(moved, "aimed:" + count.ToString(CultureInfo.InvariantCulture) + (moved == a ? "a" : "b"), minimum, ground);
                        }
                        string spot = " near (" + where.X.ToString("0", CultureInfo.InvariantCulture) + ", " + where.Z.ToString("0", CultureInfo.InvariantCulture) + ")";
                        Add(a.Feature, "a piece is aimed straight from the junction it shares with " + b.Feature + ", which it crossed" + spot);
                        Add(b.Feature, "a piece is aimed straight from the junction it shares with " + a.Feature + ", which it crossed" + spot);
                    }
            }
            if (report != null && notes.Count > 0)
                for (int i = 0; i < report.Count; i++)
                {
                    ReportEntry e = report[i];
                    if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out List<string>? mine)) continue;
                    string note = string.Join("; ", mine);
                    report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
                }
            return count;

            void Add(string feature, string note)
            {
                if (!notes.TryGetValue(feature, out List<string>? list)) notes.Add(feature, list = new List<string>());
                if (!list.Contains(note)) list.Add(note);
            }
        }

        // The junctions a bridge or tunnel piece ends on. The shape the game gives a raised piece depends on the roads
        // beside it at its ends, and what the report says of it was worked out with those roads as they were: a road
        // there keeps its type and direction.
        private static HashSet<string> RaisedEnds(IEnumerable<RoadSubmission> pieces) =>
            new HashSet<string>(pieces.Where(p => p.Level != 0).SelectMany(p => new[] { p.StartEndpoint, p.EndEndpoint }), StringComparer.Ordinal);

        private static string Other(RoadSubmission s, string node) => s.StartEndpoint == node ? s.EndEndpoint : s.StartEndpoint;

        // The handle at the given junction (or both) laid on the straight line between the piece's ends.
        private static void Aim(RoadSubmission s, string node, bool both)
        {
            var c1 = new RoadPoint(s.Start.X + (s.End.X - s.Start.X) / 3d, s.Start.Z + (s.End.Z - s.Start.Z) / 3d);
            var c2 = new RoadPoint(s.Start.X + (s.End.X - s.Start.X) * 2d / 3d, s.Start.Z + (s.End.Z - s.Start.Z) * 2d / 3d);
            if (both || s.StartEndpoint == node) s.Control1 = c1;
            if (both || s.EndEndpoint == node) s.Control2 = c2;
        }

        // True when the two centre lines cross further than a metre from the junction they share.
        private static bool Cross(RoadSubmission a, RoadSubmission b, RoadPoint shared, out RoadPoint where)
        {
            RoadPoint[] pa = Line(a), pb = Line(b);
            for (int i = 0; i + 1 < pa.Length; i++)
                for (int j = 0; j + 1 < pb.Length; j++)
                {
                    double ux = pa[i + 1].X - pa[i].X, uz = pa[i + 1].Z - pa[i].Z, vx = pb[j + 1].X - pb[j].X, vz = pb[j + 1].Z - pb[j].Z;
                    double det = ux * vz - uz * vx;
                    if (Math.Abs(det) < 1e-9) continue;
                    double x = pb[j].X - pa[i].X, z = pb[j].Z - pa[i].Z;
                    double t = (x * vz - z * vx) / det, u = (x * uz - z * ux) / det;
                    if (t < 0 || t > 1 || u < 0 || u > 1) continue;
                    where = new RoadPoint(pa[i].X + t * ux, pa[i].Z + t * uz);
                    double dx = where.X - shared.X, dz = where.Z - shared.Z;
                    if (dx * dx + dz * dz > 1d) return true;
                }
            where = shared;
            return false;
        }

        /// <summary>
        /// A ground road lying on two others that meet at a junction between its own two ends is cut at that
        /// junction and joined to it, so each half is one of a pair between the same two junctions.
        ///
        /// Where one block of a divided street was merged and the next was not, a carriageway is left running past
        /// the merged street's junction with a side street: Taraval Street at 36th and 37th Avenue in San Francisco,
        /// where the side streets crossed it with no junction.
        /// </summary>
        private static bool JoinPast(List<RoadSubmission> pieces, Dictionary<string, RoadType> types, HashSet<RoadSubmission> halves, Result result, Action<string, string> add, Func<double, double, double>? ground,
            Func<RoadSubmission, RoadSubmission, bool> kin)
        {
            bool Fits(RoadSubmission p) => p.Level == 0 && p.StartEndpoint != p.EndEndpoint && p.RetryOf == null && types.TryGetValue(p.PrefabId, out RoadType? t) && !t.Highway;
            var at = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            // (A Road Builder type's piece is not cut: the plain type it falls back to is kept by piece.)
            foreach (RoadSubmission p in pieces)
            {
                if (!Fits(p)) continue;
                foreach (string node in new[] { p.StartEndpoint, p.EndEndpoint })
                {
                    if (!at.TryGetValue(node, out List<RoadSubmission>? list)) at.Add(node, list = new List<RoadSubmission>());
                    list.Add(p);
                }
            }
            bool any = false;
            HashSet<string> raisedEnds = RaisedEnds(pieces);
            foreach (RoadSubmission p in pieces.ToArray())
            {
                if (!Fits(p) || !at[p.StartEndpoint].Contains(p)) continue;
                string u = p.StartEndpoint, w = p.EndEndpoint;
                RoadType type = types[p.PrefabId];
                if (type.IsRoadBuilder) continue;
                RoadPoint[] line = Line(p);
                RoadSubmission? first = null, second = null;
                foreach (RoadSubmission q1 in at[u])
                {
                    if (q1 == p || !kin(p, q1)) continue;
                    string v = Other(q1, u);
                    if (v == w || v == u || raisedEnds.Contains(v)) continue;
                    foreach (RoadSubmission q2 in at[v])
                    {
                        if (q2 == q1 || q2 == p || Other(q2, v) != w || !kin(p, q2)) continue;
                        RoadPoint[] chain = Towards(q1, v).Concat(Towards(q2, w)).ToArray();
                        double reach = (type.WidthMeters + Math.Max(types[q1.PrefabId].WidthMeters, types[q2.PrefabId].WidthMeters)) / 2d - OverlapMetres;
                        if (Math.Max(Furthest(line, chain), Furthest(chain, line)) >= reach) continue;
                        first = q1; second = q2;
                        break;
                    }
                    if (first != null) break;
                }
                if (first == null || second == null) continue;
                string middle = Other(first, u);
                RoadPoint spot = first.StartEndpoint == middle ? first.Start : first.End;
                // The piece takes the course of the two roads it lies on, in two halves that meet at their junction. (Cut
                // where it passed the junction and bent onto it, a half came out with a bend tighter than the road is
                // wide: Old Davis Road in Davis, 13 m from the junction of the link it lay on.)
                RoadSubmission head = p.CopyGeometry(), tail = p.CopyGeometry();
                Course(head, first, u, middle); Course(tail, second, middle, w);
                double minimum = RoadsCleanup.ConnectedMinimumMeters(type);
                if (Chord(head) < minimum || Chord(tail) < minimum) continue;
                double retry = p.RetryParts.Count > 0 ? p.RetryParts[0].MinimumLengthMetres : minimum;
                foreach (RoadSubmission half in new[] { head, tail })
                {
                    half.RetryParts = Array.Empty<RoadSubmission>(); half.FittedLengthMetres = double.NaN; halves.Add(half);
                    // (Before the plan is finished no piece has the parts it is retried in yet.)
                    if (p.RetryParts.Count > 0) RoadsFinish.AddRetryParts(half, "past:" + result.JoinedPast.ToString(CultureInfo.InvariantCulture) + (half == head ? "a" : "b"), retry, ground);
                }
                int index = pieces.IndexOf(p);
                pieces[index] = head; pieces.Insert(index + 1, tail);
                at[u].Remove(p); at[w].Remove(p);
                at[u].Add(head); at[middle].Add(head); at[middle].Add(tail); at[w].Add(tail);
                halves.Remove(p);
                result.JoinedPast++;
                any = true;
                string where = " near (" + spot.X.ToString("0", CultureInfo.InvariantCulture) + ", " + spot.Z.ToString("0", CultureInfo.InvariantCulture) + ")";
                add(p.Feature, "a piece ran past the junction" + where + " on " + first.Feature + ", lying on that road, without joining it; it is joined to that junction");
            }
            return any;
        }

        private static double Chord(RoadSubmission s) => Math.Sqrt((s.End.X - s.Start.X) * (s.End.X - s.Start.X) + (s.End.Z - s.Start.Z) * (s.End.Z - s.Start.Z));

        // Gives the piece the course of another, running from one of that road's ends to the other.
        private static void Course(RoadSubmission piece, RoadSubmission of, string from, string to)
        {
            bool forward = of.StartEndpoint == from;
            piece.Start = forward ? of.Start : of.End; piece.Control1 = forward ? of.Control1 : of.Control2;
            piece.Control2 = forward ? of.Control2 : of.Control1; piece.End = forward ? of.End : of.Start;
            piece.StartEndpoint = from; piece.EndEndpoint = to;
        }

        // The piece's centre line, running towards the given end.
        private static RoadPoint[] Towards(RoadSubmission s, string end) => s.EndEndpoint == end ? Line(s) : Line(s).Reverse().ToArray();

        private static int Lanes(RoadType type) => Math.Max(1, (type.ForwardLanes ?? 1) + (type.OneWay ? 0 : type.BackwardLanes ?? 0));

        // The furthest any point of one centre line lies from the other (both ways).
        private static double Apart(RoadSubmission a, RoadSubmission b)
        {
            RoadPoint[] pa = Line(a), pb = Line(b);
            return Math.Max(Furthest(pa, pb), Furthest(pb, pa));
        }

        private static RoadPoint[] Line(RoadSubmission s) => Enumerable.Range(0, Samples + 1).Select(i => RoadsFinish.PointAt(s, i / (double)Samples)).ToArray();

        private static double Furthest(RoadPoint[] from, RoadPoint[] to)
        {
            double worst = 0d;
            foreach (RoadPoint p in from)
            {
                double best = double.MaxValue;
                for (int k = 0; k + 1 < to.Length; k++)
                {
                    double dx = to[k + 1].X - to[k].X, dz = to[k + 1].Z - to[k].Z, l2 = dx * dx + dz * dz;
                    double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - to[k].X) * dx + (p.Z - to[k].Z) * dz) / l2));
                    double ex = p.X - to[k].X - t * dx, ez = p.Z - to[k].Z - t * dz;
                    best = Math.Min(best, Math.Sqrt(ex * ex + ez * ez));
                }
                worst = Math.Max(worst, best);
            }
            return worst;
        }
    }
}
