using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket #91: raised pieces whose outline runs over another road without their centre lines
    /// crossing (a deck along a street beneath it, a ramp beside a road, a deck over the edge of
    /// another) are raised to the game's clearance over it where they can be. The bridge plan clears
    /// only the roads its centre line crosses; the game compares outlines (see <see cref="Clearance"/>).
    /// </summary>
    /// <remarks>
    /// <para>SF Everything (build 8f90ff74): of the planned pairs 2-7 m apart where the outlines overlap,
    /// 290 of 295 did not cross at their centre lines, and 245 of them carried a "not enough clearance"
    /// refusal; pairs 8-8.5 m apart over 13th Street were not refused (the game wants 7 m).</para>
    /// <para>Only joins where nothing but raised pieces meet move, and only up: a junction with a
    /// ground road, a tunnel or a road end keeps its height, so no road changes its topology, and every
    /// piece stays within its grade (or its planned slope where that is steeper). A join is raised only
    /// where that clears a pair the game would refuse, and never where it makes another pair short of
    /// clearance (twin decks side by side, a road over the deck).</para>
    /// </remarks>
    public static class DeckClearance
    {
        /// <summary>Planned over the game's own need, as <see cref="Bridges.RoadClearanceMetres"/> keeps 1.5 m over its 7 m.</summary>
        public const double MarginMetres = Bridges.RoadClearanceMetres - Clearance.UnknownNeedMetres;

        /// <summary>
        /// Short of the game's need by less than this still counts as short: the game refused SF's
        /// US 101 link 395566672 over 13th Street, planned 7.1 m over it (the game's terrain and the
        /// plan's differ by some decimetres).
        /// </summary>
        public const double CountMarginMetres = 0.5d;

        /// <summary>The report note on a road raised by this rule.</summary>
        public const string Reason = "raised by up to {0} m where its outline runs over {1}, to meet the game's clearance";

        private const int Rounds = 12;
        private const double ClearanceRampGrade = 0.12;
        internal const double InterchangeRampGrade = 0.18; // Leave room below the game's 20% road grade limit.

        /// <summary>Raises what it can; returns how many pairs short of clearance were cleared and how many remain.</summary>
        internal static (int Cleared, int Left) Raise(RoadsPlan plan, RoadCatalogue catalogue, Func<double, double, double>? ground,
            List<ReportEntry> report, IReadOnlyDictionary<string, int> sourceLevels, HashSet<string>? interchangeLinks = null,
            IReadOnlyList<Clearance.Overlap>? finalOverlaps = null, Func<RoadSubmission, RoadSubmission, bool>? protect = null,
            RoadRepairWater? water = null)
        {
            IReadOnlyList<RoadSubmission> pieces = plan.Submissions;
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Func<double, double, double> g = ground ?? ((x, z) => 0d);
            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : 8d;
            IReadOnlyList<Clearance.Overlap> overlaps = finalOverlaps ?? Clearance.Overlaps(pieces, Width, g);
            if (overlaps.Count == 0) return (0, 0);
            var protectedPairs = protect == null ? null : new HashSet<Clearance.Overlap>(overlaps.Where(o => protect(pieces[o.A], pieces[o.B])));

            // Joins: the pieces meeting there, and their planned height (one per join).
            var (at, h0, groundAt) = RaisedJoins(pieces);
            bool Movable(string id) => at[id].Count >= 2 && at[id].All(i => pieces[i].Level > 0);
            var midGround = pieces.Select(s => { if (s.Level <= 0) return 0d; RoadPoint m = RoadsFinish.PointAt(s, 0.5); return g(m.X, m.Z); }).ToArray();

            // Each raised piece's steepest slope: its grade, or its planned slope where steeper.
            var lengths = new double[pieces.Count];
            double Slope(int i, double allowance)
            {
                RoadSubmission s = pieces[i];
                types.TryGetValue(s.PrefabId, out RoadType? type);
                double grade = type?.Highway == true ? Bridges.MotorwayGrade : Bridges.StreetGrade;
                double maximum = type?.MaxSlope ?? Bridges.GameSteepestGrade;
                double permitted = Math.Max(grade, allowance);
                if (maximum > 0) permitted = Math.Min(permitted, maximum);
                double original = Math.Abs(s.EndHeightMetres - s.StartHeightMetres);
                return lengths[i] <= 0 ? 0 : Math.Max(permitted, original / lengths[i]);
            }

            Func<int, double, double, double> HeightWith(Dictionary<string, double> h) => (i, t, groundHere) =>
            {
                RoadSubmission s = pieces[i];
                if (s.Level <= 0) return groundHere;
                double a = h[s.StartEndpoint], b = h[s.EndEndpoint];
                return a + (b - a) * t;
            };
            Func<int, bool> ElevatedWith(Dictionary<string, double> h) => i =>
            {
                RoadSubmission s = pieces[i];
                if (s.Level <= 0) return false;
                double a = h[s.StartEndpoint], b = h[s.EndEndpoint];
                return Math.Max(Math.Max(a - groundAt[s.StartEndpoint], b - groundAt[s.EndEndpoint]), (a + b) / 2 - midGround[i]) >= Clearance.ElevatedMetres - 1e-9;
            };
            bool Short(Clearance.Overlap o, Dictionary<string, double> h, out (int Upper, int Lower, double Gap, RoadPoint At, double Need, double Bottom) m)
            {
                Func<int, bool> elevated = ElevatedWith(h);
                bool protectedPair = protectedPairs?.Contains(o) == true;
                m = Clearance.Measure(o, HeightWith(h), pieces, types, elevated, actualUpperRange: protectedPair);
                if (protectedPair && pieces[m.Upper].Level > 0)
                    return m.Gap < m.Need + CountMarginMetres;
                return elevated(m.Upper) && m.Gap >= m.Bottom && m.Gap < m.Need + CountMarginMetres;
            }

            int SourceLevel(int i) => sourceLevels.TryGetValue(pieces[i].SourceId, out int level) ? level : 0;
            bool MappedAbove(int upper, int lower) => SourceLevel(upper) > Math.Max(0, SourceLevel(lower));
            var before = overlaps.Where(o => Short(o, h0, out var m)
                && (protectedPairs == null || protectedPairs.Contains(o))
                && (interchangeLinks == null || interchangeLinks.Contains(pieces[m.Upper].SourceId) && MappedAbove(m.Upper, m.Lower))).ToList();
            if (before.Count == 0) return (0, 0);

            // Where the source orders two decks, the upper ramp may use a little more of the
            // grade available in the game to clear the lower road without moving its touchdown.
            var rampGrade = new HashSet<int>();
            var interchangeGrade = new HashSet<string>(StringComparer.Ordinal);
            foreach (Clearance.Overlap o in before)
            {
                Short(o, h0, out var m);
                RoadSubmission upper = pieces[m.Upper];
                if (!MappedAbove(m.Upper, m.Lower)) continue;
                if (interchangeLinks?.Contains(upper.SourceId) == true) interchangeGrade.Add(upper.SourceId);
                if (Math.Abs(upper.StartElevationMetres - upper.EndElevationMetres) > 0.5)
                    rampGrade.Add(m.Upper);
            }
            double RampSlope(int i)
            {
                double grade = interchangeGrade.Contains(pieces[i].SourceId) ? InterchangeRampGrade
                    : rampGrade.Contains(i) ? ClearanceRampGrade : 0;
                return Slope(i, grade);
            }

            for (int i = 0; i < pieces.Count; i++)
                if (pieces[i].Level > 0) lengths[i] = RoadsFinish.LengthOf(pieces[i]);
            var slopes = lengths.Select((length, i) => length > 0 ? RampSlope(i) : 0).ToArray();

            var fixedJoins = new HashSet<string>(h0.Keys.Where(id => !Movable(id)), StringComparer.Ordinal);
            Dictionary<string, double> heights = h0;
            for (int round = 0; round < Rounds; round++)
            {
                // What each short pair wants of its upper piece's joins.
                var target = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (Clearance.Overlap o in before)
                {
                    Short(o, h0, out var m);
                    RoadSubmission up = pieces[m.Upper];
                    bool rs = !fixedJoins.Contains(up.StartEndpoint), re = !fixedJoins.Contains(up.EndEndpoint);
                    if (!rs && !re) continue;
                    var height = HeightWith(h0);
                    bool needsElevated = protectedPairs != null && !ElevatedWith(h0)(m.Upper);
                    double endWeight = interchangeGrade.Contains(up.SourceId) ? 0.1 : 0.25;
                    foreach (var s in o.Samples)
                    {
                        bool aUp = m.Upper == o.A;
                        double tu = aUp ? s.Ta : s.Tb;
                        double below = aUp ? height(o.B, s.Tb, s.GroundB) : height(o.A, s.Ta, s.GroundA);
                        double needed = below + m.Need + MarginMetres;
                        if (needsElevated)
                            needed = Math.Max(needed, (aUp ? s.GroundA : s.GroundB) + Clearance.ElevatedMetres);
                        double deficit = needed - height(m.Upper, tu, 0);
                        if (deficit <= 0) continue;
                        if (rs && re) { Want(target, up.StartEndpoint, h0[up.StartEndpoint] + deficit); Want(target, up.EndEndpoint, h0[up.EndEndpoint] + deficit); }
                        else if (rs && 1 - tu >= endWeight) Want(target, up.StartEndpoint, h0[up.StartEndpoint] + deficit / (1 - tu));
                        else if (re && tu >= endWeight) Want(target, up.EndEndpoint, h0[up.EndEndpoint] + deficit / tu);
                    }
                }
                if (target.Count == 0) { heights = h0; break; }
                heights = Fit(h0, target, fixedJoins, at, pieces, i => slopes[i], i => slopes[i], lengths);

                // An approach may cap one join before its target is reached. Let the other join
                // supply the missing rise at the overlap instead of applying the same lift to both.
                var extra = new Dictionary<string, double>(StringComparer.Ordinal);
                var fittedHeight = HeightWith(heights);
                foreach (Clearance.Overlap o in before)
                {
                    if (!Short(o, heights, out var m)) continue;
                    RoadSubmission up = pieces[m.Upper];
                    if (interchangeLinks != null && (!interchangeGrade.Contains(up.SourceId) || !MappedAbove(m.Upper, m.Lower))) continue;
                    string start = up.StartEndpoint, end = up.EndEndpoint;
                    double endWeight = interchangeGrade.Contains(up.SourceId) ? 0.1 : 0.25;
                    foreach (var s in o.Samples)
                    {
                        bool aUp = m.Upper == o.A;
                        double t = aUp ? s.Ta : s.Tb;
                        double lower = aUp ? fittedHeight(o.B, s.Tb, s.GroundB) : fittedHeight(o.A, s.Ta, s.GroundA);
                        double deficit = lower + m.Need + CountMarginMetres - fittedHeight(m.Upper, t, 0);
                        if (deficit <= 0) continue;
                        if (t >= endWeight && !fixedJoins.Contains(end) && target.TryGetValue(start, out double a) && heights[start] + 0.01 < a)
                            Want(extra, end, heights[end] + deficit / t);
                        if (1 - t >= endWeight && !fixedJoins.Contains(start) && target.TryGetValue(end, out double b) && heights[end] + 0.01 < b)
                            Want(extra, start, heights[start] + deficit / (1 - t));
                    }
                }
                if (extra.Count != 0)
                {
                    foreach (var p in extra) Want(target, p.Key, p.Value);
                    heights = Fit(h0, target, fixedJoins, at, pieces, i => slopes[i], i => slopes[i], lengths);
                }

                var changed = new HashSet<string>(heights.Where(p => p.Value > h0[p.Key] + 0.01).Select(p => p.Key), StringComparer.Ordinal);
                if (changed.Count == 0) break;
                // Joins whose raise makes another pair short are kept where they are; so are joins whose
                // raise clears nothing.
                var freeze = new HashSet<string>(StringComparer.Ordinal);
                if (water != null) FreezeWetJoins(pieces, at, heights, changed, freeze, water);
                if (protectedPairs != null)
                    foreach (string id in changed.SelectMany(n => at[n]).Distinct().SelectMany(i => Ends(pieces[i])).Distinct())
                    {
                        List<int> arms = at[id];
                        if (arms.Count != 2 || arms.Any(i => pieces[i].Level <= 0 || !types.TryGetValue(pieces[i].PrefabId, out var type) || !type.Highway)) continue;
                        if (!HighwayGrades.Reverses(Away(arms[0], h0), Away(arms[1], h0))
                            && HighwayGrades.Reverses(Away(arms[0], heights), Away(arms[1], heights)))
                            foreach (string end in arms.SelectMany(i => Ends(pieces[i])))
                                if (changed.Contains(end)) freeze.Add(end);

                        double Away(int i, Dictionary<string, double> profile)
                        {
                            RoadSubmission s = pieces[i];
                            bool start = s.StartEndpoint == id;
                            RoadPoint near = RoadsFinish.PointAt(s, start ? 0.25 : 0.75);
                            double distance = StreetScores.Distance(near, start ? s.Start : s.End);
                            return distance > 0.5 ? (profile[start ? s.EndEndpoint : s.StartEndpoint] - profile[id]) / (4 * distance) : 0;
                        }
                    }
                var useful = new HashSet<string>(StringComparer.Ordinal);
                foreach (Clearance.Overlap o in overlaps)
                {
                    RoadSubmission a = pieces[o.A], b = pieces[o.B];
                    if (!Touches(a, changed) && !Touches(b, changed)) continue;
                    bool was = Short(o, h0, out var m0), now = Short(o, heights, out var m);
                    // Worse: newly short, or closer than before and not clear of the margin (a road over the
                    // raised deck, or the lower of two stacked decks raised into the upper).
                    bool reversed = m.Upper != m0.Upper && SourceLevel(m.Upper) < SourceLevel(m.Lower);
                    bool worse = reversed || (now && !was) || (m.Gap < m0.Gap - 0.01 && m.Gap < m.Need + MarginMetres);
                    if (worse)
                    {
                        foreach (string id in Ends(a).Concat(Ends(b)))
                            if (changed.Contains(id)) freeze.Add(id);
                    }
                    else if (was && !now && m.Gap >= m.Need + CountMarginMetres)
                    {
                        foreach (string id in Ends(pieces[m.Upper])) useful.Add(id);
                    }
                }
                // A join raised only to carry the grade to a useful one is useful too.
                foreach (string id in changed) if (!useful.Contains(id) && Carries(id, useful, heights, h0, at, pieces)) useful.Add(id);
                foreach (string id in changed) if (!useful.Contains(id)) freeze.Add(id);
                if (freeze.Count == 0) break;
                fixedJoins.UnionWith(freeze);
                heights = h0;
            }

            var raisedBy = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var p in heights) if (p.Value > h0[p.Key] + 0.01) raisedBy[p.Key] = p.Value - h0[p.Key];
            if (raisedBy.Count == 0) return (0, before.Count);
            water?.KeepFlowOrder();
            var cleared = before.Where(o => !Short(o, heights, out _)).ToList();
            int left = overlaps.Count(o => Short(o, heights, out _));

            // Apply: every piece at a raised join, raised there.
            var notes = new Dictionary<string, (double Most, SortedSet<string> Over)>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                double ds = raisedBy.TryGetValue(s.StartEndpoint, out double a) ? a : 0, de = raisedBy.TryGetValue(s.EndEndpoint, out double b) ? b : 0;
                if (ds == 0 && de == 0) continue;
                s.StartHeightMetres += ds; s.StartElevationMetres += ds;
                s.EndHeightMetres += de; s.EndElevationMetres += de;
                if (s.RetryParts.Count > 0)
                    RoadsFinish.AddRetryParts(s, "clearance:" + i.ToString(CultureInfo.InvariantCulture), s.RetryParts[0].MinimumLengthMetres, ground);
                if (!notes.TryGetValue(s.Feature, out var n)) notes.Add(s.Feature, n = (0, new SortedSet<string>(StringComparer.Ordinal)));
                notes[s.Feature] = (Math.Max(n.Most, Math.Max(ds, de)), n.Over);
            }
            foreach (Clearance.Overlap o in cleared)
            {
                Short(o, h0, out var m);
                if (notes.TryGetValue(pieces[m.Upper].Feature, out var n)) n.Over.Add(pieces[m.Lower].Feature);
            }
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out var n)) continue;
                string over = n.Over.Count == 0 ? "the roads beside it" : string.Join(", ", n.Over.Take(3)) + (n.Over.Count > 3 ? " and " + (n.Over.Count - 3).ToString(CultureInfo.InvariantCulture) + " more" : string.Empty);
                string note = string.Format(CultureInfo.InvariantCulture, Reason, n.Most.ToString("0.0", CultureInfo.InvariantCulture), over);
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, (e.Reason.Length > 0 ? e.Reason + "; " : string.Empty) + note, e.Count);
            }
            return (cleared.Count, left);
        }

        /// <summary>The report note on a road whose deck was raised to take out a step.</summary>
        // A deck lowered to ease a step keeps at least this much above the ground (or what it had, if less).
        private const double LowestLoweredDeckMetres = 5d;

        public const string StepReason = "raised or lowered by up to {0} m where its deck climbed steeper than the game's 20% in one piece (two parts of the bridge plan meeting), so the climb spreads along the deck";

        /// <summary>
        /// Ticket #110 (SF's Hospital Curve and the I 280 / King Street decks, the owner, 2026-11-14): where two
        /// parts of the bridge plan meet, a deck piece could climb 30-44% in one 27 m piece (I 80
        /// 154966358 from 13 m to 25.7 m; the John F Foran carriageways and their ramps from 10.6 m to
        /// 21.9 m beside each other), a cliff in the deck. The lower side is raised: its joins where
        /// nothing but raised pieces meet move up until that piece climbs at most the game's steepest
        /// grade, carried back along the deck at each piece's own grade (or its planned slope where
        /// steeper). Where raising cannot take the step (a road over the lower side), the higher side is
        /// lowered the same way, never under 5 m above the ground. Junctions with a ground road, tunnels
        /// and road ends keep their height, and a join is kept where moving it would bring a road short of clearance.
        /// </summary>
        internal static int SmoothSteps(RoadsPlan plan, RoadCatalogue catalogue, Func<double, double, double>? ground, List<ReportEntry> report,
            Func<RoadSubmission, bool>? targetRoad = null, RoadRepairWater? water = null)
        {
            IReadOnlyList<RoadSubmission> pieces = plan.Submissions;
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            Func<double, double, double> g = ground ?? ((x, z) => 0d);
            double[] lengths = pieces.Select(s => s.Level > 0 ? RoadsFinish.LengthOf(s) : 0d).ToArray();
            double Grade(int i) => types.TryGetValue(pieces[i].PrefabId, out RoadType? t) && t.Highway ? Bridges.MotorwayGrade : Bridges.StreetGrade;
            double Planned(int i) => lengths[i] <= 0 ? 0 : Math.Abs(pieces[i].EndHeightMetres - pieces[i].StartHeightMetres) / lengths[i];
            const double steepest = Bridges.GameSteepestGrade;
            var steep = Enumerable.Range(0, pieces.Count).Where(i => pieces[i].Level > 0 && lengths[i] > 1 && Planned(i) > steepest + 0.005
                && (targetRoad == null || targetRoad(pieces[i]))).ToList();
            if (steep.Count == 0) return 0;

            var (at, h0, groundAt) = RaisedJoins(pieces);
            bool Movable(string id) => at[id].Count >= 2 && at[id].All(i => pieces[i].Level > 0);
            // After fitting a continuous merged deck, its adjacent subdivisions can share a
            // remaining step within the game's grade limit instead of carrying it in one piece.
            double ApproachGrade(int i)
            {
                RoadSubmission s = pieces[i];
                if (targetRoad?.Invoke(s) != true || !s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, System.StringComparison.Ordinal)) return Grade(i);
                double? limit = types.TryGetValue(s.PrefabId, out RoadType? type) ? type.MaxSlope : null;
                return limit > 0 ? System.Math.Min(limit.Value, steepest) : steepest;
            }
            // Up: the steep piece at the game's steepest, every other piece at its grade (or its planned slope where steeper).
            var steepSet = new HashSet<int>(steep);
            double UpSlope(int i) => steepSet.Contains(i) ? steepest : Math.Max(ApproachGrade(i), Planned(i));
            // Ceiling: no piece next to a join that stays gets steeper than it is planned (or its grade).
            double CeilingSlope(int i) => Math.Max(ApproachGrade(i), Planned(i));
            var fixedJoins = new HashSet<string>(h0.Keys.Where(id => !Movable(id)), StringComparer.Ordinal);

            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : 8d;
            List<Clearance.Overlap> overlaps = Clearance.Overlaps(pieces, Width, g);
            var midGround = pieces.Select(s => { if (s.Level <= 0) return 0d; RoadPoint m = RoadsFinish.PointAt(s, 0.5); return g(m.X, m.Z); }).ToArray();
            Func<int, double, double, double> HeightWith(Dictionary<string, double> h) => (i, t, groundHere) =>
            {
                RoadSubmission s = pieces[i];
                if (s.Level <= 0) return groundHere;
                double a = h[s.StartEndpoint], b = h[s.EndEndpoint];
                return a + (b - a) * t;
            };
            Func<int, bool> ElevatedWith(Dictionary<string, double> h) => i =>
            {
                RoadSubmission s = pieces[i];
                if (s.Level <= 0) return false;
                double a = h[s.StartEndpoint], b = h[s.EndEndpoint];
                return Math.Max(Math.Max(a - groundAt[s.StartEndpoint], b - groundAt[s.EndEndpoint]), (a + b) / 2 - midGround[i]) >= Clearance.ElevatedMetres - 1e-9;
            };
            (bool Short, double Gap, double Need) Measure(Clearance.Overlap o, Dictionary<string, double> h)
            {
                Func<int, bool> elevated = ElevatedWith(h);
                var m = Clearance.Measure(o, HeightWith(h), pieces, types, elevated);
                return (elevated(m.Upper) && m.Gap >= m.Bottom && m.Gap < m.Need + CountMarginMetres, m.Gap, m.Need);
            }

            // One direction: down works on negated heights, so Fit's "raise" lowers the higher join.
            Dictionary<string, double> Solve(Dictionary<string, double> baseH, bool down)
            {
                var stillSteep = steep.Where(i => Math.Abs(baseH[pieces[i].EndEndpoint] - baseH[pieces[i].StartEndpoint]) / lengths[i] > steepest + 0.005).ToList();
                var fixedHere = new HashSet<string>(fixedJoins, StringComparer.Ordinal);
                double sign = down ? -1 : 1;
                var signed = baseH.ToDictionary(p => p.Key, p => sign * p.Value, StringComparer.Ordinal);
                Dictionary<string, double> result = baseH;
                for (int round = 0; round < Rounds; round++)
                {
                    // Up: each steep piece's lower join wants the higher one less the steepest climb; down: the higher join wants the lower one plus it.
                    var target = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (int i in stillSteep)
                    {
                        RoadSubmission s = pieces[i];
                        (string low, string high) = baseH[s.StartEndpoint] < baseH[s.EndEndpoint] ? (s.StartEndpoint, s.EndEndpoint) : (s.EndEndpoint, s.StartEndpoint);
                        string moving = down ? high : low;
                        double want = down ? baseH[low] + steepest * lengths[i] : baseH[high] - steepest * lengths[i];
                        if (!fixedHere.Contains(moving)) Want(target, moving, sign * want);
                    }
                    if (target.Count == 0) return baseH;
                    result = Fit(signed, target, fixedHere, at, pieces, UpSlope, CeilingSlope, lengths).ToDictionary(p => p.Key, p => sign * p.Value, StringComparer.Ordinal);
                    var changed = new HashSet<string>(result.Where(p => Math.Abs(p.Value - baseH[p.Key]) > 0.01).Select(p => p.Key), StringComparer.Ordinal);
                    if (changed.Count == 0) return baseH;
                    // A join whose move brings another road short of clearance stays; so does one lowered under a low deck's height.
                    var freeze = new HashSet<string>(StringComparer.Ordinal);
                    if (water != null) FreezeWetJoins(pieces, at, result, changed, freeze, water);
                    if (down)
                        foreach (string id in changed)
                            if (result[id] - groundAt[id] < Math.Min(LowestLoweredDeckMetres, baseH[id] - groundAt[id])) freeze.Add(id);
                    foreach (Clearance.Overlap o in overlaps)
                    {
                        RoadSubmission a = pieces[o.A], b = pieces[o.B];
                        if (!Touches(a, changed) && !Touches(b, changed)) continue;
                        var was = Measure(o, baseH);
                        var now = Measure(o, result);
                        if ((now.Short && !was.Short) || (now.Gap < was.Gap - 0.01 && now.Gap < now.Need + MarginMetres))
                            foreach (string id in Ends(a).Concat(Ends(b)))
                                if (changed.Contains(id)) freeze.Add(id);
                    }
                    if (freeze.Count == 0) return result;
                    fixedHere.UnionWith(freeze);
                    result = baseH;
                }
                return result;
            }
            // Raising first (a deck lifted clear stays clear); a step raising cannot take (a road above) has its higher side lowered.
            Dictionary<string, double> heights = Solve(Solve(h0, false), true);

            var raisedBy = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var p in heights) if (Math.Abs(p.Value - h0[p.Key]) > 0.01) raisedBy[p.Key] = p.Value - h0[p.Key];
            if (raisedBy.Count == 0) return 0;
            water?.KeepFlowOrder();
            var notes = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                double ds = raisedBy.TryGetValue(s.StartEndpoint, out double a) ? a : 0, de = raisedBy.TryGetValue(s.EndEndpoint, out double b) ? b : 0;
                if (ds == 0 && de == 0) continue;
                s.StartHeightMetres += ds; s.StartElevationMetres += ds;
                s.EndHeightMetres += de; s.EndElevationMetres += de;
                if (s.RetryParts.Count > 0)
                    RoadsFinish.AddRetryParts(s, "deck-step:" + i.ToString(CultureInfo.InvariantCulture), s.RetryParts[0].MinimumLengthMetres, ground);
                notes[s.Feature] = Math.Max(notes.TryGetValue(s.Feature, out double n) ? n : 0, Math.Max(Math.Abs(ds), Math.Abs(de)));
            }
            int smoothed = steep.Count(i => Planned(i) <= steepest + 0.005);
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out double most)) continue;
                string note = string.Format(CultureInfo.InvariantCulture, StepReason, most.ToString("0.0", CultureInfo.InvariantCulture));
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, (e.Reason.Length > 0 ? e.Reason + "; " : string.Empty) + note, e.Count);
            }
            return smoothed;
        }

        private static (Dictionary<string, List<int>> Arms, Dictionary<string, double> Heights, Dictionary<string, double> Ground)
            RaisedJoins(IReadOnlyList<RoadSubmission> pieces)
        {
            var arms = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var heights = new Dictionary<string, double>(StringComparer.Ordinal);
            var ground = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
            {
                if (s.Level <= 0) continue;
                Add(s.StartEndpoint, s.StartHeightMetres, s.StartElevationMetres);
                Add(s.EndEndpoint, s.EndHeightMetres, s.EndElevationMetres);
            }
            // Ground arms can hold a raised join fixed. Collect them at just those joins.
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                if (arms.TryGetValue(s.StartEndpoint, out var start)) start.Add(i);
                if (arms.TryGetValue(s.EndEndpoint, out var end)) end.Add(i);
            }
            return (arms, heights, ground);

            void Add(string id, double height, double elevation)
            {
                if (arms.ContainsKey(id)) return;
                arms.Add(id, new List<int>());
                heights.Add(id, height);
                ground.Add(id, height - elevation);
            }
        }

        private static void Want(Dictionary<string, double> target, string id, double height)
        {
            if (!target.TryGetValue(id, out double h) || height > h) target[id] = height;
        }

        private static void FreezeWetJoins(IReadOnlyList<RoadSubmission> pieces, Dictionary<string, List<int>> at,
            Dictionary<string, double> heights, HashSet<string> changed, HashSet<string> freeze, RoadRepairWater water)
        {
            foreach (int i in changed.SelectMany(id => at[id]).Distinct())
            {
                RoadSubmission road = pieces[i];
                if (water.KeepsFreeboard(road, heights[road.StartEndpoint], heights[road.EndEndpoint])) continue;
                foreach (string id in Ends(road))
                    if (changed.Contains(id)) freeze.Add(id);
            }
        }

        private static IEnumerable<string> Ends(RoadSubmission s) => new[] { s.StartEndpoint, s.EndEndpoint };

        private static bool Touches(RoadSubmission s, HashSet<string> ids) => ids.Contains(s.StartEndpoint) || ids.Contains(s.EndEndpoint);

        // Whether a raised join is held up by a useful neighbour's grade (lowering it back would pull that one down).
        private static bool Carries(string id, HashSet<string> useful, Dictionary<string, double> heights, Dictionary<string, double> h0,
            Dictionary<string, List<int>> at, IReadOnlyList<RoadSubmission> pieces)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { id };
            var queue = new Queue<string>();
            queue.Enqueue(id);
            while (queue.Count > 0)
            {
                string u = queue.Dequeue();
                foreach (int i in at[u])
                {
                    string v = pieces[i].StartEndpoint == u ? pieces[i].EndEndpoint : pieces[i].StartEndpoint;
                    if (!heights.ContainsKey(v) || heights[v] <= h0[v] + 0.01 || !seen.Add(v)) continue;
                    if (useful.Contains(v)) return true;
                    queue.Enqueue(v);
                }
            }
            return false;
        }

        /// <summary>
        /// The heights: as high as the targets want (and their grades carry to the joins around them),
        /// no higher than every fixed join allows through the grades, never below the plan.
        /// </summary>
        private static Dictionary<string, double> Fit(Dictionary<string, double> h0, Dictionary<string, double> target, HashSet<string> fixedJoins,
            Dictionary<string, List<int>> at, IReadOnlyList<RoadSubmission> pieces, Func<int, double> slope, Func<int, double> ceilingSlope, double[] lengths)
        {
            Func<string, IEnumerable<(string To, double W)>> Next(Func<int, double> by) => u => NextOf(u, by);
            IEnumerable<(string To, double W)> NextOf(string u, Func<int, double> by)
            {
                foreach (int i in at[u])
                {
                    RoadSubmission s = pieces[i];
                    if (s.Level <= 0) continue;
                    string v = s.StartEndpoint == u ? s.EndEndpoint : s.StartEndpoint;
                    if (v != u && h0.ContainsKey(v)) yield return (v, by(i) * lengths[i]);
                }
            }
            // Up: the most any target needs here (its height less the grade on the way), over movable joins.
            var up = Spread(target.Where(p => !fixedJoins.Contains(p.Key)).Select(p => (p.Key, -p.Value)), id => !fixedJoins.Contains(id), Next(slope))
                .ToDictionary(p => p.Key, p => -p.Value, StringComparer.Ordinal);
            // Ceiling: the least any fixed join allows (its height plus the grade on the way).
            var reach = new HashSet<string>(up.Keys, StringComparer.Ordinal);
            var ceiling = Spread(fixedJoins.Where(h0.ContainsKey).Select(id => (id, h0[id])), id => true, Next(ceilingSlope), reach);
            var heights = new Dictionary<string, double>(h0, StringComparer.Ordinal);
            foreach (var p in up)
            {
                if (fixedJoins.Contains(p.Key)) continue;
                double c = ceiling.TryGetValue(p.Key, out double v) ? v : double.PositiveInfinity;
                heights[p.Key] = Math.Max(h0[p.Key], Math.Min(p.Value, c));
            }
            return heights;
        }

        // Least value reached from the sources, each adding the edge weight on the way (Dijkstra).
        private static Dictionary<string, double> Spread(IEnumerable<(string Id, double Value)> sources, Func<string, bool> through,
            Func<string, IEnumerable<(string To, double W)>> next, HashSet<string>? only = null)
        {
            var best = new Dictionary<string, double>(StringComparer.Ordinal);
            var queue = new SortedSet<(double V, string Id)>(Comparer<(double, string)>.Create((x, y) => { int c = x.Item1.CompareTo(y.Item1); return c != 0 ? c : string.CompareOrdinal(x.Item2, y.Item2); }));
            foreach ((string id, double v) in sources)
                if (!best.TryGetValue(id, out double b) || v < b) { if (best.ContainsKey(id)) queue.Remove((b, id)); best[id] = v; queue.Add((v, id)); }
            while (queue.Count > 0)
            {
                var top = queue.Min;
                queue.Remove(top);
                foreach ((string to, double w) in next(top.Id))
                {
                    if (!through(to)) continue;
                    double v = top.V + w;
                    if (best.TryGetValue(to, out double b) && b <= v) continue;
                    // The ceiling is only needed where something is raised (and the joins on the way).
                    if (best.ContainsKey(to)) queue.Remove((b, to));
                    best[to] = v;
                    queue.Add((v, to));
                }
            }
            if (only == null) return best;
            return best.Where(p => only.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }
    }
}
