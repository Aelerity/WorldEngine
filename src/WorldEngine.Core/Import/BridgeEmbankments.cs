using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>Builds dry water-bridge approaches as ground roads on a bounded embankment.</summary>
    internal static class BridgeEmbankments
    {
        private const double MaxAbutmentRise = 8.5;
        internal const double MaxFillRise = 9;
        private const double RampReach = 120;
        private const double JunctionReach = 60;
        private const double MaxReach = 180;
        private const double MaxSiteArea = 25000;
        private const double MaxMapArea = 40000;
        private const double SampleStep = 4;
        private const double AbutmentTolerance = 0.5;
        internal const string AdjustedShoreReason = "the short dry tip was carried on the ground approach to an adjusted shore transition";

        private sealed class Road
        {
            public Road(RoadSubmission piece, RoadType type)
            {
                Piece = piece;
                HalfWidth = type.WidthMeters / 2;
                Highway = type.Highway;
                int n = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(piece) / SampleStep));
                Points = Enumerable.Range(0, n + 1).Select(i => RoadsFinish.PointAt(piece, i / (double)n)).ToArray();
            }

            public RoadSubmission Piece { get; }
            public double HalfWidth { get; }
            public bool Highway { get; }
            public RoadPoint[] Points { get; }
        }

        private readonly struct End
        {
            public End(RoadSubmission piece, bool start) { Piece = piece; Start = start; }
            public RoadSubmission Piece { get; }
            public bool Start { get; }
            public string Id => Start ? Piece.StartEndpoint : Piece.EndEndpoint;
            public RoadPoint At => Start ? Piece.Start : Piece.End;
            public double Height => Start ? Piece.StartHeightMetres : Piece.EndHeightMetres;
        }

        private readonly struct ShoreMove
        {
            public ShoreMove(End from, RoadSubmission deck, RoadSubmission approach, RoadSubmission extended)
            { From = from; Deck = deck; Approach = approach; Extended = extended; }

            public End From { get; }
            public RoadSubmission Deck { get; }
            public RoadSubmission Approach { get; }
            public RoadSubmission Extended { get; }
        }

        public static void Apply(RoadsPlan plan, IReadOnlyDictionary<string, int> levels, RoadCatalogue catalogue,
            WaterPlan water, TerrainPlan terrain, List<ReportEntry> report, IEnumerable<string> mappedBridgeSources)
        {
            if (!plan.Submissions.Any(s => s.Level > 0 && (s.UnmappedCrossing != null || s.Crossings.Any(c => c.Beneath == RoadCrossing.Water)))) return;
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var byEnd = plan.Submissions.SelectMany(s => new[] { new End(s, true), new End(s, false) }).ToLookup(e => e.Id, StringComparer.Ordinal);
            var seen = new HashSet<RoadSubmission>();
            var converted = new HashSet<RoadSubmission>();
            var mappedNotes = new Dictionary<string, string>(StringComparer.Ordinal);
            var roadCrossings = new HashSet<string>(plan.Submissions.SelectMany(s => s.Crossings)
                .Where(c => c.Beneath != RoadCrossing.Water).Select(c => c.Beneath), StringComparer.Ordinal);
            var splits = new Dictionary<RoadSubmission, RoadSubmission[]>();
            var mappedBridges = new HashSet<string>(mappedBridgeSources, StringComparer.Ordinal);
            mappedBridges.ExceptWith(plan.Submissions.Where(s => roadCrossings.Contains(s.PieceId)
                || s.Crossings.Any(c => c.Beneath != RoadCrossing.Water)).Select(s => s.SourceId));
            var notes = new List<ReportEntry>();
            var groundForks = new HashSet<string>(StringComparer.Ordinal);
            var approachDecks = new List<(string Source, RoadType Type)>();
            var controlled = new HashSet<string>(plan.ControlSources.Select(c => c.SourceId + ":family:road"), StringComparer.Ordinal);
            double cellArea = terrain.GridSpacingMetres * terrain.GridSpacingMetres;
            var filled = new HashSet<(int Row, int Column)>();
            RaisedShape.Grid? fillRoads = null;
            RaisedShape.Grid IndexFillRoads()
            {
                var grid = new RaisedShape.Grid();
                for (int i = 0; i < plan.Submissions.Count; i++)
                {
                    RoadSubmission road = plan.Submissions[i];
                    if (types.ContainsKey(road.PrefabId)) grid.Add(i, RoadsFinish.Bounds(road, 0));
                }
                return grid;
            }
            bool Wet(RoadPoint p) => water.IsWaterAt(p.X, p.Z);
            var ramps = new HashSet<RoadSubmission>(plan.Submissions.Where(s => s.Level > 0
                && !levels.ContainsKey(s.SourceId) && s.UnmappedCrossing == null
                && types.TryGetValue(s.PrefabId, out RoadType? t) && t.BuildsOnGround && !new Road(s, t).Points.Any(Wet)));

            IEnumerable<End> Ends(RoadSubmission s) => byEnd[s.StartEndpoint].Concat(byEnd[s.EndEndpoint]);
            foreach (RoadSubmission first in plan.Submissions)
            {
                if (filled.Count * cellArea >= MaxMapArea) break;
                if (first.Level <= 0 || ramps.Contains(first) || !seen.Add(first)) continue;
                var group = new List<RoadSubmission> { first };
                for (int i = 0; i < group.Count; i++)
                    foreach (End end in Ends(group[i]))
                        if (end.Piece.Level > 0 && !ramps.Contains(end.Piece) && seen.Add(end.Piece)) group.Add(end.Piece);

                var decks = group.Where(s => s.UnmappedCrossing != null || s.Crossings.Any(c => c.Beneath == RoadCrossing.Water)).ToArray();
                if (decks.Length == 0) continue;
                var groupSet = new HashSet<RoadSubmission>(group);
                bool Eligible(End e)
                {
                    double rise = e.Height - terrain.HeightAt(e.At.X, e.At.Z);
                    return !Wet(e.At) && rise >= 0 && rise <= MaxAbutmentRise
                        && decks.Any(s => Distance(s.Start, e.At) <= JunctionReach || Distance(s.End, e.At) <= JunctionReach);
                }

                var anchors = group.SelectMany(s => new[] { new End(s, true), new End(s, false) })
                    .Where(e => byEnd[e.Id].Any(a => ramps.Contains(a.Piece)) && Eligible(e)).ToArray();
                if (anchors.Length == 0) continue;
                var seeds = anchors.GroupBy(e => e.Id, StringComparer.Ordinal).Select(g => g.OrderByDescending(e => e.Height).First()).ToArray();
                var seedIds = new HashSet<string>(seeds.Select(e => e.Id), StringComparer.Ordinal);

                // A shared ramp toward another water span can stay raised past the local street junction.
                var dry = new HashSet<RoadSubmission>();
                var queue = new Queue<End>(anchors);
                while (queue.Count > 0)
                {
                    End from = queue.Dequeue();
                    foreach (End arm in byEnd[from.Id])
                    {
                        RoadSubmission s = arm.Piece;
                        if (!ramps.Contains(s) || s.Level == 0 || dry.Contains(s) || splits.ContainsKey(s)) continue;
                        var to = new End(s, !arm.Start);
                        if (!seeds.Any(e => Distance(e.At, to.At) <= RampReach)
                            || (!seedIds.Contains(to.Id) && byEnd[to.Id].Any(e => e.Piece.Level < 0 || (e.Piece.Level > 0 && !ramps.Contains(e.Piece)))))
                            continue;
                        dry.Add(s);
                        queue.Enqueue(to);
                    }
                }
                if (dry.Count == 0 || !dry.SelectMany(s => new[] { new End(s, true), new End(s, false) })
                    .Any(e => seeds.Any(a => Distance(a.At, e.At) <= JunctionReach)
                        && byEnd[e.Id].Count(a => !levels.ContainsKey(a.Piece.SourceId) && (a.Piece.Level == 0 || dry.Contains(a.Piece))) >= 3))
                    continue;
                var transitions = dry.SelectMany(Ends).Where(e => e.Piece.Level > 0 && !dry.Contains(e.Piece)).Distinct().ToArray();

                // Try the dry ends of mapped water bridges before falling back to the original embankment.
                var mappedWaterBridges = new HashSet<string>(decks.Where(s => mappedBridges.Contains(s.SourceId)).Select(s => s.SourceId), StringComparer.Ordinal);
                var trial = new Dictionary<RoadSubmission, (End From, RoadSubmission Land, RoadSubmission? Deck)>();
                var shoreMoves = new Dictionary<RoadSubmission, ShoreMove>();
                var junctions = dry.SelectMany(Ends).Select(e => e.Id).Distinct(StringComparer.Ordinal)
                    .Select(id => byEnd[id].Where(e => dry.Contains(e.Piece) || e.Piece.Level == 0).ToArray())
                    .Where(arms => arms.Length >= 3 && arms.All(a => types.ContainsKey(a.Piece.PrefabId)))
                    .Select(arms => (At: arms[0].At, HalfWidth: arms.Max(a => types[a.Piece.PrefabId].WidthMeters / 2))).ToArray();
                foreach (End anchor in transitions.Where(e => seedIds.Contains(e.Id) && mappedWaterBridges.Contains(e.Piece.SourceId)))
                {
                    End end = anchor;
                    while (end.Piece is RoadSubmission s && !trial.ContainsKey(s) && !shoreMoves.ContainsKey(s) && types.TryGetValue(s.PrefabId, out RoadType? type) && type.BuildsOnGround)
                    {
                        var other = new End(s, !end.Start);
                        End next = byEnd[other.Id].FirstOrDefault(e => e.Piece != s && e.Piece.Level > 0 && e.Piece.SourceId == s.SourceId);
                        bool continues = next.Piece != null && byEnd[other.Id].Count() == 2 && Distance(anchor.At, other.At) <= RampReach;
                        if (!DryEnd(end, type, water, terrain.GridSpacingMetres, continues, out var parts, out double dryLength))
                        {
                            if (dryLength > 0)
                            {
                                if (end.Piece == anchor.Piece && dryLength < RoadsCleanup.ConnectedMinimumMeters(type)
                                    && TryMoveShore(end, type, out var move))
                                {
                                    shoreMoves.Add(s, move);
                                    break;
                                }
                                double minimum = RoadsCleanup.ConnectedMinimumMeters(type);
                                mappedNotes[s.Feature] = dryLength < minimum
                                    ? string.Format(CultureInfo.InvariantCulture,
                                        "the bridge keeps its mapped abutment because its {0:0.0} m fully dry end is shorter than the {1:0.0} m minimum for a separate connected road piece",
                                        dryLength, minimum)
                                    : "the bridge keeps its mapped abutment because the dry end cannot be split into buildable pieces with enough dry bank to support the deck";
                            }
                            break;
                        }
                        trial.Add(s, (end, parts.Land, parts.Deck));
                        if (parts.Deck != null) break;
                        end = next;
                    }
                }

                if (shoreMoves.Count > 0)
                {
                    if (TryFill(trial, shoreMoves)) continue;
                    foreach (var move in shoreMoves.Values)
                        mappedNotes[move.From.Piece.Feature] = "the bridge keeps its mapped abutment because the adjusted shore transition could not meet the approach embankment within the fill limits";
                }
                if (trial.Count > 0)
                {
                    if (TryFill(trial)) continue;
                    foreach (RoadSubmission s in trial.Keys)
                        mappedNotes[s.Feature] = "the bridge keeps its mapped abutment because a shorter deck could not meet the approach embankment within the fill limits";
                    trial.Clear();
                }
                TryFill(trial);

                bool TryMoveShore(End end, RoadType deckType, out ShoreMove move)
                {
                    move = default;
                    RoadSubmission deck = end.Piece;
                    if (byEnd[end.Id].Count() != 2 || !end.Id.StartsWith("osm:node:", StringComparison.Ordinal) || controlled.Contains(end.Id)
                        || !junctions.Any(j => Distance(j.At, end.At) < j.HalfWidth + deckType.WidthMeters / 2 + terrain.GridSpacingMetres))
                        return false;
                    End land = byEnd[end.Id].Single(e => e.Piece != deck);
                    RoadSubmission approach = land.Piece;
                    if (!dry.Contains(approach) || approach.Crossings.Count != 0 || approach.UnmappedCrossing != null
                        || roadCrossings.Contains(approach.PieceId) || shoreMoves.Values.Any(m => m.Approach == approach)
                        || !types.TryGetValue(approach.PrefabId, out RoadType? approachType)
                        || approachType.OneWay != deckType.OneWay || (deckType.OneWay && land.Start == end.Start))
                        return false;
                    var deckTypes = new[] { deckType }.Concat(types.Values.Where(t => !deckType.IsRoadBuilder && !t.IsRoadBuilder && t.WidthMeters < deckType.WidthMeters
                        && t.BuildsOnGround && !t.UpgradeOnly && Compatible(t, deckType)
                        && t.ForwardLanes == deckType.ForwardLanes && t.BackwardLanes == deckType.BackwardLanes)
                        .OrderByDescending(t => t.WidthMeters));
                    double length = RoadsFinish.LengthOf(deck);
                    int steps = Math.Max(2, (int)Math.Ceiling(length / 2));
                    foreach (RoadType adjustedType in deckTypes)
                    {
                        double width = Math.Max(approachType.WidthMeters, adjustedType.WidthMeters);
                        double dryFraction = DryFraction(end, water, width, steps);
                        if (dryFraction <= 0 || dryFraction >= 1) continue;
                        for (int step = 4; step >= 1; step--)
                        {
                            double fraction = dryFraction * step / 5;
                            double cut = end.Start ? fraction : 1 - fraction;
                            double along = EndLength(end, fraction);
                            if (along < 1 || along > CrosswalkLayer.MidBlockNodeMetres) continue;
                            RoadPoint at = RoadsFinish.PointAt(deck, cut);
                            double height = deck.HeightAt(cut);
                            // A dry road outline can still sit above a wet corner of the terrain grid.
                            var support = Around(terrain, at, terrain.GridSpacingMetres * Math.Sqrt(2))
                                .Where(cell => !Wet(Position(terrain, cell))).ToDictionary(cell => cell,
                                    cell => Math.Max(terrain.HeightMetres(cell.Row, cell.Column),
                                        Math.Min(height, terrain.HeightMetres(cell.Row, cell.Column) + MaxFillRise)));
                            if (terrain.HeightWithPatch(at, support) < height - AbutmentTolerance) continue;
                            RoadSubmission retainedDeck = end.Start ? RoadsFinish.Segment(deck, cut, 1, deck.StartEndpoint, deck.EndEndpoint)
                                : RoadsFinish.Segment(deck, 0, cut, deck.StartEndpoint, deck.EndEndpoint);
                            retainedDeck.PrefabId = adjustedType.PrefabId;
                            retainedDeck.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(adjustedType);
                            if (RoadsFinish.LengthOf(retainedDeck) < retainedDeck.MinimumLengthMetres
                                || new Road(retainedDeck, adjustedType).Points.Any(p =>
                                    junctions.Any(j => Distance(j.At, p) < j.HalfWidth + adjustedType.WidthMeters / 2))) continue;
                            // The abutment keeps its identity and both courses meet at the translated node.
                            var extended = FoldRepair.ExtendGroundCourse(approach, land.Start, deck, end.Start, fraction, approachType.WidthMeters);
                            if (extended == null || RoadsFinish.LengthOf(extended) < approach.MinimumLengthMetres) continue;
                            var movedLand = new End(extended, land.Start);
                            double dryLand = DryFraction(movedLand, water, approachType.WidthMeters, Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(extended) / 2)));
                            if (EndLength(movedLand, dryLand) < along) continue;
                            retainedDeck.TramTracks = deck.TramTracks;
                            retainedDeck.Crossings = deck.Crossings;
                            extended.MinimumLengthMetres = approach.MinimumLengthMetres;
                            move = new ShoreMove(end, retainedDeck, approach, extended);
                            return true;
                        }
                    }
                    return false;
                }

                bool TryFill(Dictionary<RoadSubmission, (End From, RoadSubmission Land, RoadSubmission? Deck)> ends,
                    Dictionary<RoadSubmission, ShoreMove>? moves = null)
                {
                    var siteDry = new HashSet<RoadSubmission>(dry);
                    var siteGroup = new HashSet<RoadSubmission>(groupSet);
                    var siteTransitions = new HashSet<End>(transitions.Where(e => !ends.ContainsKey(e.Piece)));
                    foreach (var cut in ends.Values)
                    {
                        siteDry.Add(cut.Land);
                        if (cut.Deck != null)
                        {
                            siteGroup.Add(cut.Deck);
                            siteTransitions.Add(new End(cut.Deck, cut.From.Start));
                        }
                        else
                        {
                            var other = new End(cut.Land, !cut.From.Start);
                            siteTransitions.UnionWith(byEnd[other.Id].Where(e => e.Piece.Level > 0 && !ends.ContainsKey(e.Piece)));
                        }
                    }
                    var adjusted = new Dictionary<RoadSubmission, RoadSubmission>();
                    if (moves != null)
                        foreach (var move in moves.Values)
                        {
                            adjusted.Add(move.From.Piece, move.Deck);
                            adjusted.Add(move.Approach, move.Extended);
                            siteDry.Remove(move.Approach);
                            siteDry.Add(move.Extended);
                            siteGroup.Add(move.Deck);
                            siteTransitions.Remove(move.From);
                            siteTransitions.Add(new End(move.Deck, move.From.Start));
                        }
                    // Include ground roads that cross the fill without sharing a node.
                    fillRoads ??= IndexFillRoads();
                    // Match the control-box test after collecting cells. Pad the query for rounding at cell edges.
                    const double queryReach = MaxReach + 1e-7;
                    var near = seeds.SelectMany(a => fillRoads.Nearby((a.At.X - queryReach, a.At.Z - queryReach, a.At.X + queryReach, a.At.Z + queryReach)))
                        .Distinct().OrderBy(i => i).Select(i => plan.Submissions[i]).Where(s => seeds.Any(a => Near(s, a.At, MaxReach)))
                        .SelectMany(s => ends.TryGetValue(s, out var cut) && cut.Deck != null ? new[] { cut.Land, cut.Deck } : new[] { adjusted.TryGetValue(s, out var replacement) ? replacement : s })
                        .Select(s => new Road(s, types[s.PrefabId])).ToArray();
                    double grade = near.Any(r => r.Highway && (r.Piece.Level == 0 || siteDry.Contains(r.Piece)))
                        ? Bridges.MotorwayGrade : Bridges.StreetGrade;
                    // The dry roads can reach another retained deck before they reach the end of the fill.
                    // Grade to that connection as well, within the original abutments' fill area.
                    double Target(RoadPoint p)
                    {
                        double target = double.NegativeInfinity;
                        foreach (End anchor in seeds)
                        {
                            double distance = Distance(anchor.At, p);
                            if (distance <= MaxReach) target = Math.Max(target, anchor.Height - grade * distance);
                        }
                        if (double.IsNegativeInfinity(target)) return target;
                        foreach (End anchor in siteTransitions)
                            target = Math.Max(target, anchor.Height - grade * Distance(anchor.At, p));
                        return target;
                    }
                    double flatMargin = terrain.GridSpacingMetres;
                    var patch = new Dictionary<(int Row, int Column), double>();
                    var targetByCell = new Dictionary<(int Row, int Column), double>();
                    foreach (Road road in near.Where(r => (r.Piece.Level == 0 && !levels.ContainsKey(r.Piece.SourceId)) || siteDry.Contains(r.Piece)))
                        foreach (RoadPoint p in road.Points)
                        {
                            double flat = road.HalfWidth + flatMargin;
                            double reach = flat + ChannelGiveWay.MaxBankMetres;
                            if (!seeds.Any(a => Distance(p, a.At) <= MaxReach + reach)) continue;
                            foreach (var cell in Around(terrain, p, reach))
                            {
                                var at = Position(terrain, cell);
                                if (!targetByCell.TryGetValue(cell, out double target)) targetByCell[cell] = target = Target(at);
                                double h = target - Math.Max(0, Distance(at, p) - flat) / ChannelGiveWay.BankPerMetre;
                                double ground = terrain.HeightMetres(cell.Row, cell.Column);
                                if (h <= ground || Wet(at) || (patch.TryGetValue(cell, out double height) && h <= height)) continue;
                                patch[cell] = h;
                            }
                        }
                    if (patch.Count == 0 || patch.Count * cellArea > MaxSiteArea) return false;

                    // Only the land immediately at a shared abutment supports a kept deck. Leave other
                    // grade-separated roads (and the rest of the water deck) clear of the embankment.
                    var retained = near.Where(r => !siteDry.Contains(r.Piece) && (r.Piece.Level != 0 || levels.ContainsKey(r.Piece.SourceId))).ToArray();
                    bool touchesOtherDeck = false;
                    foreach (Road road in retained)
                    {
                        var supported = siteTransitions.Where(a => a.Piece == road.Piece).Select(a => a.At).ToArray();
                        foreach (RoadPoint p in road.Points)
                            foreach (var cell in Around(terrain, p, road.HalfWidth))
                            {
                                if (!patch.ContainsKey(cell)) continue;
                                if (!siteGroup.Contains(road.Piece) && supported.Length == 0) touchesOtherDeck = true;
                                else if (!supported.Any(a => Distance(a, Position(terrain, cell)) <= road.HalfWidth + flatMargin))
                                    patch.Remove(cell);
                            }
                    }
                    if (touchesOtherDeck || patch.Count == 0 || (filled.Count + patch.Count) * cellArea > MaxMapArea || patch.Keys.Any(filled.Contains)) return false;

                    // A dry abutment can fall between samples that have already started grading down.
                    // Hold its deck height on the permitted fill cells in its interpolation footprint.
                    if (decks.Any(s => levels.TryGetValue(s.SourceId, out int level) && level > 0))
                        foreach (End end in siteTransitions)
                        {
                            if (end.Height - terrain.HeightWithPatch(end.At, patch) <= AbutmentTolerance) continue;
                            double radius = flatMargin * Math.Sqrt(2);
                            foreach (var cell in Around(terrain, end.At, radius))
                                if (patch.TryGetValue(cell, out double height) && height < end.Height &&
                                    Distance(end.At, Position(terrain, cell)) <= radius)
                                    patch[cell] = end.Height;
                        }
                    double heightUnit = terrain.HeightScaleMetres / ushort.MaxValue;
                    double riseMax = patch.Max(p => p.Value - terrain.HeightMetres(p.Key.Row, p.Key.Column));
                    // A small overshoot from moving the fill peak can be clipped to the original cap.
                    if (moves != null && riseMax + heightUnit > MaxFillRise && riseMax + heightUnit <= MaxFillRise + AbutmentTolerance)
                    {
                        foreach (var cell in patch.Keys.ToArray())
                            patch[cell] = Math.Min(patch[cell], terrain.HeightMetres(cell.Row, cell.Column) + MaxFillRise - 2 * heightUnit);
                        riseMax = patch.Max(p => p.Value - terrain.HeightMetres(p.Key.Row, p.Key.Column));
                    }
                    if (riseMax + heightUnit > MaxFillRise || siteTransitions.Any(a => Math.Abs(terrain.HeightWithPatch(a.At, patch) - a.Height) > AbutmentTolerance)) return false;

                    foreach (var p in patch) terrain.RaiseTo(p.Key.Row, p.Key.Column, p.Value);
                    filled.UnionWith(patch.Keys);
                    foreach (RoadSubmission s in siteDry)
                    {
                        converted.Add(s);
                        Ground(s);
                        foreach (RoadSubmission retry in s.RetryParts) Ground(retry);
                    }
                    foreach (Road road in retained.Where(r => siteGroup.Contains(r.Piece) || siteTransitions.Any(a => a.Piece == r.Piece)))
                    {
                        Rebase(road.Piece, terrain, siteTransitions);
                        foreach (RoadSubmission retry in road.Piece.RetryParts) Rebase(retry, terrain, siteTransitions);
                    }
                    foreach (var pair in ends)
                    {
                        var cut = pair.Value;
                        mappedNotes[cut.Land.Feature] = "the dry end of bridge " + cut.Land.Feature + " was built on the approach embankment";
                        if (cut.Deck == null) continue;
                        splits.Add(pair.Key, cut.From.Start ? new[] { cut.Land, cut.Deck } : new[] { cut.Deck, cut.Land });
                        RoadsFinish.AddRetryParts(cut.Land, cut.Land.PieceId, cut.Land.MinimumLengthMetres, terrain.HeightAt);
                        RoadsFinish.AddRetryParts(cut.Deck, cut.Deck.StartEndpoint + ":" + cut.Deck.EndEndpoint, cut.Deck.MinimumLengthMetres, terrain.HeightAt);
                    }
                    if (moves != null)
                    {
                        groundForks.UnionWith(siteDry.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
                        foreach (var move in moves.Values)
                        {
                            var transition = new End(move.Deck, move.From.Start);
                            plan.AdjustedShoreTransitions.Add(transition.Id);
                            approachDecks.Add((move.Approach.SourceId, types[move.Deck.PrefabId]));
                            string note = string.Format(CultureInfo.InvariantCulture, "{0} ({1:0.0} m toward the span)", AdjustedShoreReason, Distance(move.From.At, transition.At));
                            mappedNotes[move.Approach.Feature] = note;
                            mappedNotes[move.From.Piece.Feature] = note + (move.Deck.PrefabId == move.From.Piece.PrefabId ? string.Empty : "; the shortened deck uses " + move.Deck.PrefabId);
                            foreach (var pair in new[] { (Original: move.From.Piece, Piece: move.Deck), (Original: move.Approach, Piece: move.Extended) })
                            {
                                splits.Add(pair.Original, new[] { pair.Piece });
                                RoadsFinish.AddRetryParts(pair.Piece, "shore:" + transition.Id + ":" + pair.Piece.PieceId, pair.Piece.MinimumLengthMetres, terrain.HeightAt);
                            }
                        }
                    }
                    string bridge = decks.OrderByDescending(s => s.Name.Length > 0).First().Feature;
                    notes.Add(new ReportEntry(Outcome.Approximated, "Approach of " + bridge,
                        string.Format(CultureInfo.InvariantCulture, "the approach of {0} was built on raised ground (up to {1:0.0} m) so its junctions stay at ground level; the game keeps roads 8 m over water",
                            bridge, riseMax)));
                    return true;
                }
            }

            if (converted.Count == 0 && mappedNotes.Count == 0) return;
            if (converted.Count > 0)
                plan.Submissions = plan.Submissions.SelectMany(s => splits.TryGetValue(s, out RoadSubmission[]? parts) ? parts : new[] { s })
                    .OrderBy(s => s.Level == 0 ? 0 : s.Level > 0 ? 1 : 2).ToArray();
            if (groundForks.Count > 0)
                ShapeGroundForks(plan, catalogue, terrain, types, roadCrossings, groundForks, approachDecks, mappedNotes);
            var features = new HashSet<string>(converted.Select(s => s.Feature), StringComparer.Ordinal);
            var stillRaised = new HashSet<string>(plan.Submissions.Where(s => s.Level > 0).Select(s => s.Feature), StringComparer.Ordinal);
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped) continue;
                mappedNotes.TryGetValue(e.Feature, out string? mappedNote);
                bool grounded = features.Contains(e.Feature);
                if (!grounded && mappedNote == null) continue;
                if (!grounded || stillRaised.Contains(e.Feature))
                {
                    string note = mappedNote ?? "part of the approach was built at ground level on the embankment";
                    report[i] = new ReportEntry(e.Outcome == Outcome.Forced ? Outcome.Forced : Outcome.Approximated, e.Feature,
                        (e.Reason.Length > 0 ? e.Reason + "; " : string.Empty) + note, e.Count);
                    continue;
                }
                var earlier = e.Reason.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(r => r != Bridges.RampReason && !r.StartsWith(Bridges.SteeperReason, StringComparison.Ordinal)
                        && !r.Contains("where its deck climbed steeper")
                        && !r.StartsWith("the game may refuse a raised piece as an invalid shape", StringComparison.Ordinal));
                report[i] = new ReportEntry(Outcome.Approximated, e.Feature,
                    string.Join("; ", earlier.Append(mappedNote ?? "built at ground level on the approach embankment")), e.Count);
            }
            report.AddRange(notes);
        }

        private static void ShapeGroundForks(RoadsPlan plan, RoadCatalogue catalogue, TerrainPlan terrain, Dictionary<string, RoadType> types,
            HashSet<string> roadCrossings, HashSet<string> groundForks, List<(string Source, RoadType Type)> approachDecks, Dictionary<string, string> mappedNotes)
        {
            var atNode = plan.Submissions.SelectMany(s => new[] { new End(s, true), new End(s, false) }).ToLookup(e => e.Id, StringComparer.Ordinal);
            groundForks.RemoveWhere(id => atNode[id].Count() < 3 || atNode[id].Any(e => e.Piece.Level != 0));
            if (groundForks.Count == 0) return;
            var receivingDecks = approachDecks.ToLookup(a => a.Source, a => a.Type, StringComparer.Ordinal);
            var local = new HashSet<RoadSubmission>(groundForks.SelectMany(id => atNode[id]).Select(e => e.Piece));
            bool CanTurn(RoadSubmission s) => s.Level == 0 && s.Crossings.Count == 0 && s.UnmappedCrossing == null
                && types.ContainsKey(s.PrefabId) && !roadCrossings.Contains(s.PieceId);
            var movable = new HashSet<RoadSubmission>(local.Where(CanTurn));
            for (int depth = 0; depth < 2; depth++)
                local.UnionWith(local.SelectMany(s => atNode[s.StartEndpoint].Concat(atNode[s.EndEndpoint])).Select(e => e.Piece).ToArray());
            var before = local.ToArray();
            var repairNotes = new Dictionary<string, string>(StringComparer.Ordinal);
            var nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
            IReadOnlyList<RoadSubmission> after = ShapeRepair.Run(before, nets, movable.Contains, repairNotes, terrain.HeightAt, groundForks.Contains);
            // A short fork can need a narrower arm as well as a turn. Keep enough lanes for
            // the deck it feeds and keep the approach at the crossing the same width.
            var forks = GameShape.Predict(after, nets, null, terrain.HeightAt).Select(f => f.Node)
                .OfType<string>().Where(groundForks.Contains).Distinct(StringComparer.Ordinal).ToArray();
            foreach (string fork in forks)
            {
                var remaining = GameShape.Predict(after, nets, null, terrain.HeightAt);
                if (!remaining.Any(f => f.Node == fork)) continue;
                var existingFolds = new HashSet<(string, string, string, GameShape.Part)>(remaining.Select(FoldKey));
                foreach (RoadSubmission arm in after.Where(s => (s.StartEndpoint == fork || s.EndEndpoint == fork) && s.Level == 0
                    && !roadCrossings.Contains(s.PieceId) && receivingDecks.Contains(s.SourceId)
                    && !plan.AdjustedShoreTransitions.Contains(s.StartEndpoint) && !plan.AdjustedShoreTransitions.Contains(s.EndEndpoint)))
                {
                    RoadType type = types[arm.PrefabId];
                    bool accepted = false;
                    foreach (RoadType narrower in types.Values.Where(t => !type.IsRoadBuilder && !t.IsRoadBuilder && t.WidthMeters < type.WidthMeters && t.BuildsOnGround && !t.UpgradeOnly
                        && Compatible(t, type) && receivingDecks[arm.SourceId].All(d => t.ForwardLanes >= d.ForwardLanes && t.BackwardLanes >= d.BackwardLanes))
                        .OrderByDescending(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal))
                    {
                        RoadSubmission trial = ShapeRepair.Reshaped(arm, arm.Control1, arm.Control2);
                        trial.PrefabId = narrower.PrefabId;
                        trial.MinimumLengthMetres = RoadsCleanup.ConnectedMinimumMeters(narrower);
                        if (RoadsFinish.LengthOf(trial) < trial.MinimumLengthMetres
                            || RoadCurveFit.MinimumRadius(trial.Start, trial.Control1, trial.Control2, trial.End) < narrower.WidthMeters / 2) continue;
                        var trialNotes = new Dictionary<string, string>(StringComparer.Ordinal);
                        var candidate = ShapeRepair.Run(after.Select(s => s == arm ? trial : s).ToArray(), nets,
                            s => CanTurn(s) && (s.StartEndpoint == fork || s.EndEndpoint == fork),
                            trialNotes, terrain.HeightAt, id => id == fork);
                        var folds = GameShape.Predict(candidate, nets, null, terrain.HeightAt);
                        if (folds.Any(f => f.Node == fork || !existingFolds.Contains(FoldKey(f)))) continue;
                        after = candidate;
                        AppendRepair(arm.Feature, "the approach uses the narrower " + narrower.PrefabId + " at the ground fork to fit the junction");
                        foreach (var note in trialNotes) AppendRepair(note.Key, note.Value);
                        accepted = true;
                        break;
                    }
                    if (accepted) break;
                }
            }
            (string, string, string, GameShape.Part) FoldKey(GameShape.Fold f) =>
                (f.Piece.PieceId, f.Piece.StartEndpoint, f.Piece.EndEndpoint, f.Part);
            void AppendRepair(string feature, string note) =>
                repairNotes[feature] = repairNotes.TryGetValue(feature, out string? prior) ? prior + "; " + note : note;

            var repaired = new Dictionary<RoadSubmission, RoadSubmission>();
            for (int i = 0; i < before.Length; i++)
            {
                if (before[i] == after[i]) continue;
                repaired.Add(before[i], after[i]);
                RoadsFinish.AddRetryParts(after[i], "shore-fork:" + after[i].PieceId + ":" + after[i].StartEndpoint,
                    RoadsCleanup.ConnectedMinimumMeters(types[after[i].PrefabId]), terrain.HeightAt);
            }
            if (repaired.Count > 0)
                plan.Submissions = plan.Submissions.Select(s => repaired.TryGetValue(s, out var shape) ? shape : s).ToArray();
            foreach (var pair in repairNotes)
                mappedNotes[pair.Key] = mappedNotes.TryGetValue(pair.Key, out string? prior) ? prior + "; " + pair.Value : pair.Value;
        }

        private static bool DryEnd(End from, RoadType type, WaterPlan water, double bankMargin, bool continues,
            out (RoadSubmission Land, RoadSubmission? Deck) parts, out double dryLength)
        {
            RoadSubmission s = from.Piece;
            parts = default;
            dryLength = 0;
            double length = RoadsFinish.LengthOf(s), minimum = RoadsCleanup.ConnectedMinimumMeters(type);
            int steps = Math.Max(2, (int)Math.Ceiling(length / 2));
            double Param(double fraction) => from.Start ? fraction : 1 - fraction;
            double dryT = DryFraction(from, water, type.WidthMeters, steps);
            if (dryT <= 0) return false;
            if (dryT >= 1)
            {
                if (!continues || s.Crossings.Count != 0) return false;
                parts = (s, null);
                return true;
            }
            double Along(double fraction) => EndLength(from, fraction);
            dryLength = Along(dryT);
            // Keep enough dry bank to interpolate the abutment height without raising water cells.
            double goal = Math.Min(dryLength - bankMargin, length - minimum);
            if (goal < minimum) return false;
            double low = 0, high = dryT;
            for (int i = 0; i < 12; i++)
            {
                double mid = (low + high) * 0.5;
                if (Along(mid) > goal) high = mid;
                else low = mid;
            }
            double cut = Param(low);
            string joint = "abutment:" + s.PieceId + ":" + from.Id;
            RoadSubmission land = from.Start ? RoadsFinish.Segment(s, 0, cut, s.StartEndpoint, joint, pieceId: joint)
                : RoadsFinish.Segment(s, cut, 1, joint, s.EndEndpoint, pieceId: joint);
            RoadSubmission deck = from.Start ? RoadsFinish.Segment(s, cut, 1, joint, s.EndEndpoint)
                : RoadsFinish.Segment(s, 0, cut, s.StartEndpoint, joint);
            if (RoadsFinish.LengthOf(land) < minimum || RoadsFinish.LengthOf(deck) < minimum) return false;
            land.TramTracks = deck.TramTracks = s.TramTracks;
            land.MinimumLengthMetres = deck.MinimumLengthMetres = minimum;
            deck.Crossings = s.Crossings;
            parts = (land, deck);
            return true;
        }

        private static bool Compatible(RoadType a, RoadType b) => a.OneWay == b.OneWay && a.Highway == b.Highway
            && a.BusLanes == b.BusLanes && a.TramLanes == b.TramLanes && a.BikeLanes == b.BikeLanes;

        private static double EndLength(End end, double fraction) => end.Start
            ? RoadsFinish.Length(end.Piece, 0, fraction) : RoadsFinish.Length(end.Piece, 1 - fraction, 1);

        private static double DryFraction(End from, WaterPlan water, double width, int steps)
        {
            bool WetAt(double fraction) => WetAcross(from.Piece, water, width, from.Start ? fraction : 1 - fraction);
            int dry = 0;
            while (dry <= steps && !WetAt(dry / (double)steps)) dry++;
            if (dry == 0) return 0;
            if (dry > steps) return 1;
            double dryT = (dry - 1) / (double)steps, wetT = dry / (double)steps;
            for (int i = 0; i < 8; i++)
            {
                double mid = (dryT + wetT) * 0.5;
                if (WetAt(mid)) wetT = mid;
                else dryT = mid;
            }
            return dryT;
        }

        internal static bool WetAcross(RoadSubmission s, WaterPlan water, double width, double t)
        {
            RoadPoint p = RoadsFinish.PointAt(s, t);
            RoadPoint a = RoadsFinish.PointAt(s, Math.Max(0, t - 0.01)), b = RoadsFinish.PointAt(s, Math.Min(1, t + 0.01));
            double d = Distance(a, b);
            double dx = d > 0 ? (a.Z - b.Z) * width / (2 * d) : 0;
            double dz = d > 0 ? (b.X - a.X) * width / (2 * d) : 0;
            return water.IsWaterAt(p.X, p.Z) || water.IsWaterAt(p.X + dx, p.Z + dz) || water.IsWaterAt(p.X - dx, p.Z - dz);
        }

        private static bool Near(RoadSubmission s, RoadPoint p, double reach) =>
            p.X >= Math.Min(Math.Min(s.Start.X, s.End.X), Math.Min(s.Control1.X, s.Control2.X)) - reach
            && p.X <= Math.Max(Math.Max(s.Start.X, s.End.X), Math.Max(s.Control1.X, s.Control2.X)) + reach
            && p.Z >= Math.Min(Math.Min(s.Start.Z, s.End.Z), Math.Min(s.Control1.Z, s.Control2.Z)) - reach
            && p.Z <= Math.Max(Math.Max(s.Start.Z, s.End.Z), Math.Max(s.Control1.Z, s.Control2.Z)) + reach;

        private static IEnumerable<(int Row, int Column)> Around(TerrainPlan terrain, RoadPoint at, double radius)
        {
            (int r0, int c0) = terrain.SampleOf(at.X - radius, at.Z + radius);
            (int r1, int c1) = terrain.SampleOf(at.X + radius, at.Z - radius);
            for (int r = Math.Max(0, r0); r <= Math.Min(terrain.Resolution - 1, r1); r++)
                for (int c = Math.Max(0, c0); c <= Math.Min(terrain.Resolution - 1, c1); c++)
                    if (Distance(at, Position(terrain, (r, c))) <= radius) yield return (r, c);
        }

        private static RoadPoint Position(TerrainPlan terrain, (int Row, int Column) cell)
        {
            (double x, double z) = terrain.PositionOf(cell.Row, cell.Column);
            return new RoadPoint(x, z);
        }

        private static void Ground(RoadSubmission s)
        {
            s.Level = 0;
            s.StartHeightMetres = s.EndHeightMetres = s.StartElevationMetres = s.EndElevationMetres = 0;
            s.Crossings = Array.Empty<RoadCrossing>();
        }

        private static void Rebase(RoadSubmission s, TerrainPlan terrain, IReadOnlyCollection<End> anchors)
        {
            double start = terrain.HeightAt(s.Start.X, s.Start.Z), end = terrain.HeightAt(s.End.X, s.End.Z);
            if (anchors.Any(a => a.Id == s.StartEndpoint)) s.StartHeightMetres = start;
            if (anchors.Any(a => a.Id == s.EndEndpoint)) s.EndHeightMetres = end;
            s.StartElevationMetres = s.StartHeightMetres - start;
            s.EndElevationMetres = s.EndHeightMetres - end;
        }

        private static double Distance(RoadPoint a, RoadPoint b) =>
            Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
