using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    internal static class ShortDeadEnds
    {
        internal const double MaximumExtensionMetres = 8d;
        private const double SampleMetres = 0.5d;

        internal sealed class Candidate
        {
            public Candidate(RoadSubmission road, RoadType type, IReadOnlyList<RoadType> alternatives,
                bool tipAtStart, bool mappedTip, bool isolated, bool gradeSeparated, string reason)
            {
                Road = road; Type = type; Alternatives = alternatives; TipAtStart = tipAtStart;
                MappedTip = mappedTip; Isolated = isolated; GradeSeparated = gradeSeparated; Reason = reason;
            }

            public RoadSubmission Road { get; }
            public RoadType Type { get; }
            public IReadOnlyList<RoadType> Alternatives { get; }
            public bool TipAtStart { get; }
            public bool MappedTip { get; }
            public bool Isolated { get; }
            public bool GradeSeparated { get; }
            public string Reason { get; }
        }

        // Check the stubs against the finished roads, so a stub cannot change an existing junction repair.
        internal static void Restore(RoadsPlan plan, IReadOnlyList<Candidate> candidates, RoadCatalogue catalogue,
            WaterPlan? water, TerrainPlan? terrain, double mapSize, List<ReportEntry> report,
            TransportDataset? dataset = null, MapCoordinateContext? context = null)
        {
            if (candidates.Count == 0) return;
            var at = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            var restored = new List<RoadSubmission>();
            var nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
            var types = catalogue.Types.ToLookup(t => t.PrefabId, StringComparer.Ordinal);
            Func<double, double, double>? ground = terrain == null ? null : terrain.HeightAt;
            foreach (RoadSubmission road in plan.Submissions) Index(road);
            var footprints = new Lazy<PathClashes.Grid>(() =>
            {
                var grid = new PathClashes.Grid();
                foreach (RoadSubmission road in plan.Submissions) grid.Add(road, nets(road).Width / 2d);
                foreach (RoadSubmission road in restored) grid.Add(road, nets(road).Width / 2d);
                if (dataset != null && context != null) AddMappedTracksAndPaths(grid, dataset, context, catalogue);
                return grid;
            });

            var results = new Dictionary<string, (HashSet<string> Old, List<string> New, bool Built)>(StringComparer.Ordinal);
            foreach (Candidate candidate in candidates)
            {
                RoadSubmission? road = TryRestore(candidate, out string note);
                if (!results.TryGetValue(candidate.Road.Feature, out var result))
                    result = (new HashSet<string>(StringComparer.Ordinal), new List<string>(), false);
                result.Old.Add(candidate.Reason);
                result.New.Add(road == null ? candidate.Reason + " (" + note + ")" : note);
                result.Built |= road != null;
                results[candidate.Road.Feature] = result;
                if (road == null) continue;
                string junction = candidate.TipAtStart ? road.EndEndpoint : road.StartEndpoint;
                if (at.TryGetValue(junction, out var arms))
                    foreach (RoadSubmission arm in arms)
                        if (types[arm.PrefabId].FirstOrDefault() is RoadType type)
                            arm.MinimumLengthMetres = Math.Max(arm.MinimumLengthMetres, RoadsCleanup.ConnectedMinimumMeters(type));
                if (footprints.IsValueCreated) footprints.Value.Add(road, nets(road).Width / 2d);
                restored.Add(road);
                Index(road);
            }
            if (restored.Count > 0)
                plan.Submissions = plan.Submissions.Where(s => s.Level == 0).Concat(restored)
                    .Concat(plan.Submissions.Where(s => s.Level != 0)).ToArray();
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry entry = report[i];
                if (!results.TryGetValue(entry.Feature, out var result)) continue;
                var notes = entry.Reason.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(note => !result.Old.Contains(note)).Concat(result.New).Distinct(StringComparer.Ordinal);
                report[i] = new ReportEntry(result.Built ? Outcome.Approximated : entry.Outcome, entry.Feature, string.Join("; ", notes), entry.Count);
            }

            void Index(RoadSubmission road)
            {
                foreach (string id in new[] { road.StartEndpoint, road.EndEndpoint })
                {
                    if (!at.TryGetValue(id, out var arms)) at[id] = arms = new List<RoadSubmission>();
                    arms.Add(road);
                }
            }

            RoadSubmission? TryRestore(Candidate c, out string note)
            {
                var s = c.Road;
                string tipId = c.TipAtStart ? s.StartEndpoint : s.EndEndpoint;
                string junctionId = c.TipAtStart ? s.EndEndpoint : s.StartEndpoint;
                RoadPoint tip = c.TipAtStart ? s.Start : s.End;
                RoadPoint junction = c.TipAtStart ? s.End : s.Start;
                at.TryGetValue(junctionId, out var arms);
                note = "its free end is a map boundary or would change the mapped junctions";
                if (!c.MappedTip || at.ContainsKey(tipId)
                    || (arms == null ? !c.Isolated : arms.All(r => r.Level != 0)
                        || arms.Any(r => !Same(junction, r.StartEndpoint == junctionId ? r.Start : r.End)))) return null;
                note = "its bridge or tunnel would need a separate grade plan";
                if (c.GradeSeparated) return null;
                if (arms?.Count == 1)
                {
                    RoadSubmission arm = arms[0];
                    string far = arm.StartEndpoint == junctionId ? arm.EndEndpoint : arm.StartEndpoint;
                    note = "the road at its junction would become too short for the game";
                    if (at[far].Count == 1 && types[arm.PrefabId].FirstOrDefault() is RoadType armType
                        && RoadsFinish.LengthOf(arm) < RoadsCleanup.ConnectedMinimumMeters(armType)) return null;
                }

                RoadType[] narrower = c.Alternatives.Where(t => t.WidthMeters < c.Type.WidthMeters && t.OneWay == c.Type.OneWay
                        && t.Highway == c.Type.Highway && CarRoad(t)).OrderByDescending(t => t.WidthMeters).ToArray();
                double Minimum(RoadType type) => RoadsCleanup.ConnectedMinimumMeters(type) / (arms == null ? 2d : 1d);
                double before = RoadsFinish.LengthOf(s);
                var joined = arms == null ? new HashSet<RoadSubmission>() : new HashSet<RoadSubmission>(arms);
                var neighbours = joined.SelectMany(r => at[r.StartEndpoint].Concat(at[r.EndEndpoint])).Distinct().ToList();
                int? beforeFolds = null;
                bool Folds(RoadSubmission proposal)
                {
                    beforeFolds ??= GameShape.Predict(neighbours, nets, null, ground).Count(f => joined.Contains(f.Piece));
                    return GameShape.Predict(neighbours.Append(proposal).ToArray(), nets, null, ground)
                        .Count(f => f.Piece == proposal || joined.Contains(f.Piece)) > beforeFolds.Value;
                }

                RoadType[] fitting = narrower.Where(t => before >= Minimum(t)).ToArray();
                if (fitting.Length > 0)
                {
                    foreach (RoadType type in fitting.Take(1).Concat(fitting.Reverse()).Distinct())
                    {
                        var road = WithTip(c, type, default, 0d);
                        if (GroundProblem(road, type, water, mapSize) != null || Folds(road)) continue;
                        road.MinimumLengthMetres = Minimum(type);
                        note = "its " + Metres(before) + " dead end was built as " + Name(type) + " at its mapped length";
                        return road;
                    }
                    note = "the narrower types that fit would leave the map, cross water or increase predicted folds";
                    return null;
                }

                RoadType target = narrower.LastOrDefault() ?? c.Type;
                double minimum = Minimum(target);
                note = "no compatible ground-level car road could be used";
                if (!CarRoad(target)) return null;
                note = "reaching the minimum of " + Metres(minimum) + " for " + Name(target) + " would add more than " + Metres(MaximumExtensionMetres);
                if (minimum - before > MaximumExtensionMetres + 1e-8) return null;
                note = "dry ground could not be verified for an extension";
                if (water == null) return null;

                RoadPoint handle = c.TipAtStart ? s.Control1 : s.Control2;
                if (Same(tip, handle)) handle = c.TipAtStart ? s.Control2 : s.Control1;
                if (Same(tip, handle)) handle = junction;
                double length = Distance(tip, handle);
                note = "its free end has no extension direction";
                if (length < 1e-6) return null;
                var direction = new RoadPoint((tip.X - handle.X) / length, (tip.Z - handle.Z) / length);
                double low = 0d, high = MaximumExtensionMetres;
                RoadSubmission stretched = WithTip(c, target, direction, high);
                note = "following its end direction would extend it by more than " + Metres(MaximumExtensionMetres);
                if (RoadsFinish.LengthOf(stretched) < minimum - 1e-8) return null;
                for (int i = 0; i < 22; i++)
                {
                    double middle = (low + high) / 2d;
                    RoadSubmission trial = WithTip(c, target, direction, middle);
                    if (RoadsFinish.LengthOf(trial) < minimum) low = middle;
                    else { high = middle; stretched = trial; }
                }
                double added = RoadsFinish.LengthOf(stretched) - before;
                if (added > MaximumExtensionMetres + 1e-8) return null;
                string? groundProblem = GroundProblem(stretched, target, water, mapSize);
                if (groundProblem != null) { note = groundProblem; return null; }
                note = "the extension would increase predicted folds at the junction or road end";
                if (Folds(stretched)) return null;

                double reach = target.WidthMeters / 2d + PathClashes.ReachMetres;
                note = "the extension would overlap or leave too little clearance to another road, track or path";
                // Check the new footprint, including the end cap, and the changed curve away from existing joins.
                int steps = (int)Math.Ceiling(high / SampleMetres);
                for (int i = 0; i <= steps; i++)
                    if (footprints.Value.Touches(Along(tip, direction, high * i / steps), reach, null)) return null;
                if (Samples(stretched).Any(p => footprints.Value.Touches(p, reach, joined))) return null;
                stretched.MinimumLengthMetres = minimum;
                note = (target == c.Type ? string.Empty : "its " + Metres(before) + " dead end was built as " + Name(target) + "; ")
                    + "its dead end was lengthened by " + Metres(added) + " to the game's minimum of " + Metres(minimum);
                return stretched;
            }
        }

        private static bool CarRoad(RoadType type) => type.BuildsOnGround && !type.UpgradeOnly
            && (type.OneWay ? (type.ForwardLanes ?? 0) + (type.BackwardLanes ?? 0) > 0
                : type.ForwardLanes > 0 && type.BackwardLanes > 0);

        private static RoadSubmission WithTip(Candidate candidate, RoadType type, RoadPoint direction, double metres)
        {
            RoadSubmission s = candidate.Road;
            return new RoadSubmission(s.Feature, s.SourceId, s.PieceId, type.PrefabId, s.StartEndpoint, s.EndEndpoint,
                candidate.TipAtStart ? Along(s.Start, direction, metres) : s.Start,
                candidate.TipAtStart ? Along(s.Control1, direction, metres) : s.Control1,
                candidate.TipAtStart ? s.Control2 : Along(s.Control2, direction, metres),
                candidate.TipAtStart ? s.End : Along(s.End, direction, metres), s.Name);
        }

        private static string? GroundProblem(RoadSubmission road, RoadType type, WaterPlan? water, double mapSize)
        {
            // Use the same playable-area margin as RoadsFinish and cover the new road's whole footprint.
            double limit = mapSize / 2d - type.WidthMeters - RoadsFinish.MapEdgeMarginMetres;
            double half = type.WidthMeters / 2d;
            foreach (RoadPoint p in Samples(road))
            {
                if (Math.Abs(p.X) > limit || Math.Abs(p.Z) > limit) return "the road would leave the playable map";
                if (water == null) continue;
                for (double x = -half; x <= half; x += SampleMetres)
                    for (double z = -half; z <= half; z += SampleMetres)
                        if (x * x + z * z <= half * half && water.IsWaterAt(p.X + x, p.Z + z))
                            return "the road footprint would cross planned water";
            }
            return null;
        }

        private static IEnumerable<RoadPoint> Samples(RoadSubmission s)
        {
            double longest = Math.Max(Distance(s.Start, s.Control1),
                Math.Max(Distance(s.Control1, s.Control2), Distance(s.Control2, s.End)));
            int n = Math.Max(1, (int)Math.Ceiling(3 * longest / SampleMetres));
            for (int i = 0; i <= n; i++) yield return RoadsFinish.PointAt(s, i / (double)n);
        }

        private static void AddMappedTracksAndPaths(PathClashes.Grid grid, TransportDataset dataset, MapCoordinateContext context, RoadCatalogue catalogue)
        {
            // Rail and Paths are planned after Roads, so reserve the mapped corridors conservatively.
            double trackHalf = catalogue.Tracks.Select(t => t.WidthMeters / 2d).DefaultIfEmpty(6d).Max();
            double pathHalf = catalogue.Paths.Select(t => t.WidthMeters / 2d).DefaultIfEmpty(4d).Max();
            var nodes = dataset.Nodes.ToDictionary(n => n.OsmNodeId, n => n.Coordinate);
            foreach (TransportWay way in dataset.Ways)
            {
                double half;
                if (way.Semantics.Railway == "rail" || way.Semantics.Railway == "tram" || way.Semantics.Railway == "light_rail"
                    || way.Semantics.Railway == "preserved" || way.Semantics.Railway == "narrow_gauge") half = trackHalf;
                else if (RoadSelection.Classify(way.Semantics) == RoadSelection.WayKind.Path) half = pathHalf;
                else continue;

                RoadPoint? previous = null;
                foreach (long id in way.OrderedNodeIds)
                {
                    if (!nodes.TryGetValue(id, out var coordinate)) { previous = null; continue; }
                    var at = context.RealToCS2(coordinate);
                    var point = new RoadPoint(at.X, at.Z);
                    if (previous is RoadPoint a)
                    {
                        // Subdivide long diagonals so their bounds cover only nearby grid cells.
                        int steps = Math.Max(1, (int)Math.Ceiling(Distance(a, point) / 32d));
                        RoadPoint last = a;
                        for (int i = 1; i <= steps; i++)
                        {
                            double t = i / (double)steps;
                            var next = new RoadPoint(a.X + (point.X - a.X) * t, a.Z + (point.Z - a.Z) * t);
                            grid.AddSegment(null, last, next, half);
                            last = next;
                        }
                    }
                    previous = point;
                }
            }
        }

        private static bool Same(RoadPoint a, RoadPoint b) => a.X == b.X && a.Z == b.Z;
        private static RoadPoint Along(RoadPoint p, RoadPoint direction, double length) =>
            new RoadPoint(p.X + direction.X * length, p.Z + direction.Z * length);
        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
        private static string Metres(double length) => length.ToString("0.0", CultureInfo.InvariantCulture) + " m";
        private static string Name(RoadType type) => type.PrefabId.Substring(type.PrefabId.IndexOf(':') + 1);
    }
}
