using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Raised highway carriageways beside their opposite carriageway (same name, same level, the
    /// other way) whose decks would overlap it by more than <see cref="OverlapMetres"/> drop to the
    /// next narrower one-way highway type when that one keeps within it (ticket #84).
    /// </summary>
    /// <remarks>
    /// SF Everything, 2141335f: the Central Freeway's 3-lane decks (16 m) run 10-11 m apart and were
    /// refused as invalid shapes and for clearance. Of raised highway pieces overlapping their opposite
    /// carriageway by 4-6 m the game flagged 82%, by 2-4 m 53%, by 0-2 m 23%, of those apart 7%. Runs
    /// after the bridges are planned: a narrower deck only clears more than the wider one it was planned
    /// with (narrowing before the plan changed which crossings SF's I-80/US-101 stack had to clear, and
    /// left 77 of its roads out). Only one lane is dropped; a pair closer than that stays as it is.
    /// </remarks>
    internal static class RaisedTwins
    {
        public const double OverlapMetres = 2d;

        public const string Reason = "uses the narrower {0} on {1} raised pieces: its opposite carriageway runs {2} m away, so the {3} decks would overlap by more than 2 m, which the game refuses";

        internal static RoadsPlan Narrow(RoadsPlan plan, RoadCatalogue catalogue, List<ReportEntry> report,
            IReadOnlyDictionary<string, CarriagewayFacts>? facts = null)
        {
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            bool Deck(RoadSubmission s) => s.Level > 0 && s.Name.Length != 0 && types.TryGetValue(s.PrefabId, out RoadType? t) && t.Highway && t.OneWay
                && s.Feature.IndexOf("_link)", StringComparison.Ordinal) < 0
                // A deck merged with the one beside it (ticket #90) is not also narrowed.
                && !s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal);
            var notes = new Dictionary<string, (string Type, string From, int Count, double Gap)>(StringComparer.Ordinal);
            foreach (IGrouping<(string, int), RoadSubmission> group in plan.Submissions.Where(Deck).GroupBy(s => (s.Name, s.Level)))
            {
                RoadSubmission[] same = group.ToArray();
                if (same.Length < 2) continue;
                var lines = same.ToDictionary(s => s, s => Samples(s, 8));
                var changes = new List<(RoadSubmission Piece, RoadType To, double Gap)>();
                foreach (RoadSubmission piece in same)
                {
                    RoadType type = types[piece.PrefabId];
                    double gap = double.MaxValue;
                    foreach (RoadSubmission other in same)
                    {
                        if (other.SourceId == piece.SourceId) continue;
                        if ((piece.End.X - piece.Start.X) * (other.End.X - other.Start.X) + (piece.End.Z - piece.Start.Z) * (other.End.Z - other.Start.Z) >= 0) continue;
                        for (int i = 2; i <= 6; i++) gap = Math.Min(gap, DistanceToPolyline(lines[piece][i], lines[other]));
                    }
                    if (gap == double.MaxValue || type.WidthMeters <= gap + OverlapMetres) continue;
                    int lanes = type.ForwardLanes ?? 0;
                    RoadType? to = catalogue.Types
                        .Where(t => t.Highway && t.OneWay && !t.UpgradeOnly && t.BuildsOnGround && t.ForwardLanes == lanes - 1 && t.WidthMeters <= gap + OverlapMetres)
                        .Where(t => facts == null || !facts.TryGetValue(piece.SourceId, out var fact) || Highways.AllowsType(fact, t))
                        .OrderByDescending(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal).FirstOrDefault();
                    if (to != null) changes.Add((piece, to, gap));
                }
                // Decided on the plan as it was, then applied (each pair sees the other's planned width).
                foreach ((RoadSubmission piece, RoadType to, double gap) in changes)
                {
                    string from = Short(piece.PrefabId);
                    piece.PrefabId = to.PrefabId;
                    notes[piece.Feature] = notes.TryGetValue(piece.Feature, out var n)
                        ? (n.Type, n.From, n.Count + 1, Math.Min(n.Gap, gap)) : (Short(to.PrefabId), from, 1, gap);
                }
            }
            if (notes.Count == 0) return plan;
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out var n)) continue;
                string note = string.Format(CultureInfo.InvariantCulture, Reason, n.Type, n.Count, n.Gap.ToString("0.0", CultureInfo.InvariantCulture), n.From);
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, (e.Reason.Length > 0 ? e.Reason + "; " : string.Empty) + note, e.Count);
            }
            return plan;
        }

        // A short through piece between raised junctions can be closer to the opposite deck
        // than even the narrower type fits. Move both joins with all their arms so the piece
        // can keep carrying traffic between them.
        internal static HashSet<RoadSubmission> Spread(RoadsPlan plan, RoadCatalogue catalogue, IReadOnlyDictionary<string, string> highways,
            Func<double, double, double> ground, List<ReportEntry> report, RoadRepairWater? water = null)
        {
            var pieces = plan.Submissions.ToArray();
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out var type) ? type.WidthMeters : 8d;
            bool Motorway(RoadSubmission s) => highways.TryGetValue(s.SourceId, out string road) && road == "motorway";
            var atNode = pieces.SelectMany((s, i) => SubmissionBatches.Endpoints(s).Select(id => (id, i))).ToLookup(a => a.id, a => a.i);
            var mapped = new Lazy<Dictionary<string, Cs2HorizontalCoordinate>>(() => plan.SourceGraph!.Nodes
                .ToDictionary(n => n.StableId, n => plan.SourceContext!.LocalToCS2(n.Coordinate), StringComparer.Ordinal));
            var moved = new HashSet<string>(StringComparer.Ordinal);
            var separated = new HashSet<RoadSubmission>();
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            var decks = pieces.Select((s, i) => (s, i)).Where(p => p.s.Level > 0 && Motorway(p.s) && p.s.Name.Length != 0
                && types.TryGetValue(p.s.PrefabId, out var type) && type.OneWay).ToArray();
            var parallel = new HashSet<RoadSubmission>(StreetScores.ParallelOverlaps(decks.Select(d => d.s).ToArray(), Width)
                .Where(p => p.A.Name == p.B.Name && p.A.Level == p.B.Level).SelectMany(p => new[] { p.A, p.B }));
            foreach (var (original, index) in decks)
            {
                if (!parallel.Contains(original) || pieces[index] != original || moved.Contains(original.StartEndpoint) || moved.Contains(original.EndEndpoint)
                    || RoadsFinish.LengthOf(original) > 4 * Width(original)) continue;
                var arms = atNode[original.StartEndpoint].Concat(atNode[original.EndEndpoint]).Distinct().ToArray();
                if (!HasThroughArm(original.StartEndpoint) || !HasThroughArm(original.EndEndpoint)
                    || arms.Any(i => pieces[i].Level <= 0)) continue;
                var box = RoadsFinish.Bounds(original, Width(original) / 2 + StreetScores.MaximumEndMove);
                int[] near = arms.Concat(Enumerable.Range(0, pieces.Length).Where(i => pieces[i].Level >= 0 && InBox(pieces[i]))).Distinct().ToArray();
                var local = near.Select(i => pieces[i]).ToArray();
                var changing = new HashSet<int>(arms.Select(i => Array.IndexOf(near, i)));
                int target = Array.IndexOf(near, index);
                var overlaps = Clash(local, changing);
                var opposite = overlaps.Where(o => o.A == target || o.B == target)
                    .Select(o => local[o.A == target ? o.B : o.A]).FirstOrDefault(p => IsOpposite(p)
                        && StreetScores.ParallelOverlapMetres(original, p, Width(original) - 2 * OverlapMetres, Width(p), 8) >= 8);
                if (opposite == null) continue;

                var old = new HashSet<(int, int)>(overlaps.Select(o => (o.A, o.B)));
                RoadSubmission[] blockers = overlaps.Where(o => o.A == target || o.B == target)
                    .Select(o => local[o.A == target ? o.B : o.A]).Where(p => !Motorway(p)).ToArray();
                double length = StreetScores.Distance(original.Start, original.End);
                if (length <= 0) continue;
                double nx = (original.End.Z - original.Start.Z) / length, nz = (original.Start.X - original.End.X) / length;
                RoadPoint mid = RoadsFinish.PointAt(original, 0.5);
                RoadPoint other = Enumerable.Range(0, 33).Select(i => RoadsFinish.PointAt(opposite, i / 32d))
                    .OrderBy(p => StreetScores.Distance(p, mid)).First();
                double away = (mid.X - other.X) * nx + (mid.Z - other.Z) * nz < 0 ? -1 : 1;
                RoadType current = types[original.PrefabId];
                var widths = new[] { current }.Concat(catalogue.Types.Where(t => t.Highway && t.OneWay && t.BuildsOnGround && !t.UpgradeOnly
                    && t.WidthMeters < current.WidthMeters && t.ForwardLanes == current.ForwardLanes - 1)
                    .OrderByDescending(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal));
                foreach (RoadType type in widths)
                {
                    for (double distance = type == current ? 1 : 0; distance <= StreetScores.MaximumEndMove; distance++)
                    {
                        var delta = new RoadPoint(nx * distance * away, nz * distance * away);
                        RoadPoint Shift(RoadPoint p) => new RoadPoint(p.X + delta.X, p.Z + delta.Z);
                        if (!WithinCap(original.StartEndpoint, Shift(original.Start)) || !WithinCap(original.EndEndpoint, Shift(original.End))) continue;
                        RoadSubmission[] trial = local.Select((s, i) => changing.Contains(i) ? Move(s) : s).ToArray();
                        // Keep existing multi-level crossings clear. Same-level ramps can make room
                        // for the through deck in the following clearance pass when they already block it.
                        if (changing.Any(i => !Fits(local[i], trial[i]))) continue;
                        Clearance.Overlap[] clashes = Clash(trial, changing);
                        if (clashes.Any(o =>
                            !old.Contains((o.A, o.B)) && !AlreadyBlocked(local[o.A], local[o.B])
                            || o.A == target && IsOpposite(local[o.B]) || o.B == target && IsOpposite(local[o.A]))) continue;
                        if (water != null && changing.Any(i => !water.KeepsFreeboard(local[i], trial[i]))) continue;
                        foreach (var clash in clashes.Where(o => !old.Contains((o.A, o.B))))
                            separated.Add(Motorway(trial[clash.A]) ? trial[clash.A] : trial[clash.B]);
                        foreach (int i in changing)
                        {
                            pieces[near[i]] = trial[i];
                            if (i == target) separated.Add(trial[i]);
                            RoadsFinish.AddRetryParts(trial[i], "spread:" + near[i].ToString(CultureInfo.InvariantCulture),
                                local[i].RetryParts.FirstOrDefault()?.MinimumLengthMetres ?? trial[i].MinimumLengthMetres, ground);
                            string narrower = trial[i].PrefabId == local[i].PrefabId ? "" : $" using the narrower {trial[i].PrefabId}";
                            notes[trial[i].Feature] = FormattableString.Invariant($"a raised carriageway join moved {distance:0} m sideways to clear its opposing deck{narrower}");
                        }
                        moved.Add(original.StartEndpoint);
                        moved.Add(original.EndEndpoint);
                        break;

                        RoadSubmission Move(RoadSubmission s)
                        {
                            bool ms = IsMovedEnd(s.StartEndpoint), me = IsMovedEnd(s.EndEndpoint);
                            RoadPoint start = ms ? Shift(s.Start) : s.Start, end = me ? Shift(s.End) : s.End;
                            var road = new RoadSubmission(s.Feature, s.SourceId, s.PieceId, s == original ? type.PrefabId : s.PrefabId, s.StartEndpoint, s.EndEndpoint,
                                start, ms ? Shift(s.Control1) : s.Control1, me ? Shift(s.Control2) : s.Control2, end, s.Name, s.PredictedRefusal)
                            {
                                Level = s.Level, TramTracks = s.TramTracks, Crossings = s.Crossings, UnmappedCrossing = s.UnmappedCrossing,
                                StartHeightMetres = s.StartHeightMetres, EndHeightMetres = s.EndHeightMetres,
                                StartElevationMetres = ms ? s.StartHeightMetres - ground(start.X, start.Z) : s.StartElevationMetres,
                                EndElevationMetres = me ? s.EndHeightMetres - ground(end.X, end.Z) : s.EndElevationMetres,
                                MinimumLengthMetres = s == original ? RoadsCleanup.ConnectedMinimumMeters(type) : s.MinimumLengthMetres,
                            };
                            return road;
                        }
                    }
                    if (moved.Contains(original.StartEndpoint)) break;
                }

                bool IsMovedEnd(string id) => id == original.StartEndpoint || id == original.EndEndpoint;
                bool AlreadyBlocked(RoadSubmission a, RoadSubmission b)
                {
                    if (a.Level != b.Level || Motorway(a) == Motorway(b)) return false;
                    RoadSubmission other = Motorway(a) ? b : a;
                    return blockers.Any(s => s.SourceId == other.SourceId || Width(other) < Width(original) && plan.ShareSourceNode(s, other));
                }
                bool HasThroughArm(string id) => atNode[id].Any(i => i != index && Motorway(pieces[i])
                    && (pieces[i].StartEndpoint == id) != (original.StartEndpoint == id));
                bool IsOpposite(RoadSubmission p) => Motorway(p) && p.Name == original.Name && p.Level == original.Level
                    && types.TryGetValue(p.PrefabId, out var type) && type.OneWay
                    && (p.End.X - p.Start.X) * (original.End.X - original.Start.X)
                        + (p.End.Z - p.Start.Z) * (original.End.Z - original.Start.Z) < 0;
                bool InBox(RoadSubmission road)
                {
                    var b = RoadsFinish.Bounds(road, Width(road) / 2 + StreetScores.MaximumEndMove);
                    return box.MinX <= b.MaxX && box.MaxX >= b.MinX && box.MinZ <= b.MaxZ && box.MaxZ >= b.MinZ;
                }
            }
            if (notes.Count == 0) return separated;
            water?.KeepFlowOrder();
            plan.Submissions = pieces;
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out string note)) continue;
                report[i] = new ReportEntry(Outcome.Approximated, e.Feature, e.Reason.Length == 0 ? note : e.Reason + "; " + note, e.Count);
            }
            return separated;

            bool WithinCap(string id, RoadPoint point) => !mapped.Value.TryGetValue(id, out var source)
                || StreetScores.Distance(point, new RoadPoint(source.X, source.Z)) <= StreetScores.MaximumEndMove;
            bool Fits(RoadSubmission before, RoadSubmission after)
            {
                double length = RoadsFinish.LengthOf(after);
                double rise = Math.Abs(after.StartHeightMetres - after.EndHeightMetres);
                return length + RoadsRetry.LengthToleranceMetres >= after.MinimumLengthMetres
                    && rise / length <= Math.Max(Bridges.GameSteepestGrade, rise / RoadsFinish.LengthOf(before)) + 1e-6
                    && RoadCurveFit.MinimumRadius(after.Start, after.Control1, after.Control2, after.End) >= Width(after) / 2;
            }
            Clearance.Overlap[] Clash(RoadSubmission[] local, HashSet<int> changing) => Clearance.Overlaps(local, Width, ground,
                pairFilter: (i, j) => changing.Contains(i) || changing.Contains(j)).Where(o =>
            {
                var m = Clearance.Measure(o, (i, t, g) => local[i].Level > 0 ? local[i].HeightAt(t) : g, local, types,
                    i => Clearance.Elevated(local[i], ground));
                return m.Gap < m.Need;
            }).ToArray();
        }

        // "Highway Oneway - 2 lanes" for "RoadPrefab:Highway Oneway - 2 lanes".
        private static string Short(string prefabId) => prefabId.Substring(prefabId.IndexOf(':') + 1);

        private static RoadPoint[] Samples(RoadSubmission s, int steps)
        {
            var points = new RoadPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps, u = 1 - t;
                double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                points[i] = new RoadPoint(a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X, a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
            }
            return points;
        }

        private static double DistanceToPolyline(RoadPoint p, RoadPoint[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                double ex = a.X + dx * t - p.X, ez = a.Z + dz * t - p.Z;
                best = Math.Min(best, Math.Sqrt(ex * ex + ez * ez));
            }
            return best;
        }
    }
}
